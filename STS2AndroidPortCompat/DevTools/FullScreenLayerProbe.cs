using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// TASK-107, diagnostics-only (DevTools/** is not compiled into the stable flavour).
//
// The combat ablation ladder (CombatAblationProbe) can only reach nodes whose C# type, native class or
// texture path contains a filter string, and its visual knobs require a SpineSprite ancestor. That covers
// creatures, particles and slots - and it measured them: the biggest single lever in a real fight was
// -3.60 ms GPU out of a ~21 ms frame, with particles/slots/animation at ~0. So the remaining ~15 ms is
// not a creature at all, and the only thing left that is large enough to be it is full-screen fill:
// background, floor, vignette, HUD panels.
//
// This unit prices exactly that. It finds every CanvasItem whose on-screen rectangle covers most of the
// viewport, keeps only the topmost of each stack (hiding a child whose parent is also a candidate would
// double count), and then measures the GPU time with each one hidden, interleaved with baseline blocks
// because a fight is not a steady state. One block hides all of them at once, which is the number that
// answers "how much of the frame is fill at all".
//
// Gate: preload_diag_layer_probe (bool, default off). Block length: preload_diag_layer_probe_block_ms.
// Safety: every hide is written back in a finally, on abort and on room change; nothing persists to disk.
public static class FullScreenLayerProbe
{
    private const string Key = "preload_diag_layer_probe";
    private const string BlockKey = "preload_diag_layer_probe_block_ms";
    private const double CoverThreshold = 0.30;
    private const int CensusLimit = 90;
    private const int SettleFrames = 90;
    private const int LayersPerRoom = 3;

    private static bool _running;
    private static bool _allMeasured;
    private static int _nextLayer;
    private static Rid _viewport;

    private sealed class Layer
    {
        public CanvasItem Item;
        public string Name;
        public string Class;
        public double Cover;
        public bool WasVisible;
    }

    public static void Apply(Harmony harmony)
    {
        if (!AndroidSettingsBridge.GetBool(Key, false))
            return;
        var roomType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom");
        if (roomType == null)
        {
            PatchHelper.Log($"{nameof(FullScreenLayerProbe)}: NCombatRoom not found, probe not armed.");
            return;
        }
        PatchHelper.Patch(harmony, roomType, "_Ready",
            postfix: PatchHelper.Method(typeof(FullScreenLayerProbe), nameof(RoomReadyPostfix)));
        PatchHelper.Log($"{nameof(FullScreenLayerProbe)}: armed on NCombatRoom._Ready ({Key}=true).");
    }

    private static void RoomReadyPostfix(Node __instance)
    {
        if (__instance == null || _running)
            return;
        _ = RunAsync(__instance);
    }

    private static async Task RunAsync(Node room)
    {
        _running = true;
        var hidden = new List<Layer>();
        SceneTree tree = room.GetTree();
        double blockMs = Math.Max(500.0, AndroidSettingsBridge.GetInt(BlockKey, 2500));
        try
        {
            if (tree == null)
                return;
            _viewport = tree.Root.GetViewportRid();
            RenderingServer.Singleton.ViewportSetMeasureRenderTime(_viewport, true);
            for (int i = 0; i < SettleFrames; i++)
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            if (!GodotObject.IsInstanceValid(room))
                return;

            List<Layer> census = new List<Layer>();
            Collect(tree.Root, tree.Root.GetVisibleRect(), census);
            census.Sort((a, b) => b.Cover.CompareTo(a.Cover));
            PatchHelper.Log($"[LayerProbe] room={room.GetType().Name} census={census.Count} block_ms={blockMs:F0}");
            for (int i = 0; i < census.Count && i < CensusLimit; i++)
            {
                Layer layer = census[i];
                PatchHelper.Log($"[LayerProbe] census[{i}] name={layer.Name} class={layer.Class} cover={layer.Cover:P0} " +
                                $"contains_room={(ContainsNode(layer.Item, room) ? 1 : 0)} " +
                                $"modulate_a={layer.Item.Modulate.A:F3} self_a={layer.Item.SelfModulate.A:F3} " +
                                $"material={(layer.Item.Material != null ? layer.Item.Material.GetClass() : "none")} " +
                                $"children={layer.Item.GetChildCount()} path={layer.Item.GetPath()}");
            }

            // A candidate whose subtree contains the room hides the whole fight, so it only belongs in the
            // "all hidden" floor block; the per-layer blocks need layers that leave the room on screen.
            List<Layer> layers = new List<Layer>();
            foreach (Layer layer in census)
            {
                if (!ContainsNode(layer.Item, room))
                    layers.Add(layer);
            }
            PatchHelper.Log($"[LayerProbe] per-layer candidates={layers.Count}");

            // Three group blocks answer the question the per-layer ladder cannot: how much of the frame is
            // the combat scene itself (background layers + creatures + vfx), how much is the HUD/overlay
            // stack, and what is left when neither is drawn. Groups are used because the fight drifts too
            // much between blocks for a single 1-3 ms layer to be measurable, and because hiding one
            // container at a time kept missing the one that actually holds the drawing nodes.
            bool fxOnly = string.Equals(AndroidSettingsBridge.GetString("preload_diag_layer_probe_mode", "full"), "fx", StringComparison.OrdinalIgnoreCase);
            if (fxOnly)
            {
                await MeasureFxGroupsAsync(tree, room, blockMs);
                return;
            }
            await MeasureAsync(tree, blockMs, "BASELINE", null);
            List<Layer> fresh = FreshLayers(tree, room);
            var scene = new List<Layer>();
            var ui = new List<Layer>();
            foreach (Layer layer in fresh)
            {
                if (IsSceneLayer(layer.Name))
                    scene.Add(layer);
                else
                    ui.Add(layer);
            }
            PatchHelper.Log($"[LayerProbe] groups scene={scene.Count} ui={ui.Count}");

            HideAll(scene, hidden);
            await MeasureAsync(tree, blockMs, "HIDE_SCENE", hidden.Count);
            Restore(hidden);
            hidden.Clear();
            await MeasureAsync(tree, blockMs, "BASELINE", null);

            HideAll(ui, hidden);
            await MeasureAsync(tree, blockMs, "HIDE_UI", hidden.Count);
            Restore(hidden);
            hidden.Clear();
            await MeasureAsync(tree, blockMs, "BASELINE", null);

            // The UI group mixes real HUD content with overlays that should not be costing anything
            // (backstops, transition rects, the warmup mask). Splitting it by class separates "the hand of
            // cards is expensive" from "we are filling the screen with rectangles nobody can see".
            var rects = new List<Layer>();
            var textures = new List<Layer>();
            var others = new List<Layer>();
            foreach (Layer layer in ui)
            {
                if (string.Equals(layer.Class, "ColorRect", StringComparison.Ordinal))
                    rects.Add(layer);
                else if (string.Equals(layer.Class, "TextureRect", StringComparison.Ordinal))
                    textures.Add(layer);
                else
                    others.Add(layer);
            }
            PatchHelper.Log($"[LayerProbe] ui split colorrect={rects.Count} texturerect={textures.Count} other={others.Count}");
            HideAll(rects, hidden);
            await MeasureAsync(tree, blockMs, "HIDE_UI_COLORRECT", hidden.Count);
            Restore(hidden);
            hidden.Clear();
            HideAll(textures, hidden);
            await MeasureAsync(tree, blockMs, "HIDE_UI_TEXTURERECT", hidden.Count);
            Restore(hidden);
            hidden.Clear();
            HideAll(others, hidden);
            await MeasureAsync(tree, blockMs, "HIDE_UI_OTHER", hidden.Count);
            Restore(hidden);
            hidden.Clear();
            await MeasureAsync(tree, blockMs, "BASELINE", null);

            HideAll(scene, hidden);
            HideAll(ui, hidden);
            await MeasureAsync(tree, blockMs, "HIDE_BOTH", hidden.Count);
            Restore(hidden);
            hidden.Clear();
            await MeasureAsync(tree, blockMs, "BASELINE", null);

            // The background is the largest part of the scene and the only part that can be merged without
            // touching gameplay: its base images are static PNGs, its particles and reflection sprites are
            // not. Pricing the two groups separately decides whether a merge is worth its risk.
            var bases = new List<CanvasItem>();
            var fx = new List<CanvasItem>();
            CollectBackgroundGroups(room, bases, fx);
            PatchHelper.Log($"[LayerProbe] background groups bases={bases.Count} fx={fx.Count}");
            if (bases.Count > 0)
            {
                HideItems(bases, hidden);
                await MeasureAsync(tree, blockMs, "HIDE_BG_BASES", hidden.Count);
                Restore(hidden);
                hidden.Clear();
                await MeasureAsync(tree, blockMs, "BASELINE", null);
            }
            if (fx.Count > 0)
            {
                HideItems(fx, hidden);
                await MeasureAsync(tree, blockMs, "HIDE_BG_FX", hidden.Count);
                Restore(hidden);
                hidden.Clear();
                await MeasureAsync(tree, blockMs, "BASELINE", null);
            }


            // Individual layers still get a turn, three per room, so a single expensive layer cannot hide
            // inside a group that averages out.
            for (int i = 0; i < LayersPerRoom && fresh.Count > 0; i++)
            {
                if (!GodotObject.IsInstanceValid(room))
                    break;
                Layer layer = ui.Count > 0 ? ui[_nextLayer % ui.Count] : fresh[_nextLayer % fresh.Count];
                _nextLayer++;
                if (!GodotObject.IsInstanceValid(layer.Item))
                    continue;
                try
                {
                    await MeasureAsync(tree, blockMs, "BASELINE", null);
                    Hide(layer, hidden);
                    if (hidden.Count == 0)
                        continue;
                    await MeasureAsync(tree, blockMs, "HIDE:" + layer.Name + "/" + layer.Class, 1);
                }
                catch (Exception exception)
                {
                    PatchHelper.Log($"[LayerProbe] layer block skipped ({layer.Name}): {exception.GetType().Name}");
                }
                finally
                {
                    Restore(hidden);
                    hidden.Clear();
                }
            }
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[LayerProbe] failed: {exception.GetType().Name} {exception.Message}");
        }
        finally
        {
            Restore(hidden);
            try
            {
                if (_viewport.Id != 0UL)
                    RenderingServer.Singleton.ViewportSetMeasureRenderTime(_viewport, false);
            }
            catch
            {
                // A leftover flag only costs the rest of this session some measurement overhead.
            }
            _running = false;
        }
    }

    private static async Task MeasureAsync(SceneTree tree, double blockMs, string label, int? hiddenCount)
    {
        double start = Time.GetTicksMsec();
        double previous = start;
        double sumGpu = 0.0, sumCpu = 0.0, sumFrame = 0.0, sumDraws = 0.0;
        int frames = 0, samples = 0;
        while (true)
        {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            double now = Time.GetTicksMsec();
            if (now - start >= blockMs)
                break;
            sumFrame += now - previous;
            previous = now;
            frames++;
            try
            {
                sumDraws += Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame);
                double gpu = RenderingServer.Singleton.ViewportGetMeasuredRenderTimeGpu(_viewport);
                double cpu = RenderingServer.Singleton.ViewportGetMeasuredRenderTimeCpu(_viewport);
                if (gpu >= 0.0)
                {
                    sumGpu += gpu;
                    sumCpu += cpu;
                    samples++;
                }
            }
            catch
            {
                // A missing counter only costs this block its averages.
            }
        }
        PatchHelper.Log($"[LayerProbe] block \"{label}\" frames={frames} wall_ms={Time.GetTicksMsec() - start:F0} " +
                        $"hidden={(hiddenCount.HasValue ? hiddenCount.Value : 0)} " +
                        $"frame_avg_ms={(frames > 0 ? sumFrame / frames : 0):F2} " +
                        $"gpu_avg_ms={(samples > 0 ? sumGpu / samples : -1):F2} " +
                        $"render_cpu_avg_ms={(samples > 0 ? sumCpu / samples : -1):F2} " +
                        $"draws_avg={(frames > 0 ? sumDraws / frames : -1):F1} samples={samples}/{frames}");
    }

    private static void CollectBackgroundGroups(Node room, List<CanvasItem> bases, List<CanvasItem> fx)
    {
        Node background = null;
        foreach (Node node in AllDescendants(room))
        {
            if (node.Name.ToString().Contains("Bg", StringComparison.OrdinalIgnoreCase))
            {
                background = node;
                break;
            }
        }
        if (background == null)
            return;
        foreach (Node node in AllDescendants(background))
        {
            if (node is not CanvasItem item || !item.IsVisibleInTree())
                continue;
            string texture = "";
            if (item is TextureRect textureRect && textureRect.Texture != null)
                texture = textureRect.Texture.ResourcePath;
            else if (item is Sprite2D sprite && sprite.Texture != null)
                texture = sprite.Texture.ResourcePath;
            // A base whose texture was dropped by CombatBackgroundMerge draws nothing and must not be
            // counted as an effect.
            if (item is TextureRect mergedAway && mergedAway.Texture == null)
                continue;
            if (item is TextureRect && texture.Contains("/rooms/", StringComparison.OrdinalIgnoreCase))
                bases.Add(item);
            else
                fx.Add(item);
        }
    }

    private static IEnumerable<Node> AllDescendants(Node root)
    {
        foreach (Node child in root.GetChildren())
        {
            yield return child;
            foreach (Node grandchild in AllDescendants(child))
                yield return grandchild;
        }
    }

    private static async Task MeasureFxGroupsAsync(SceneTree tree, Node room, double blockMs)
    {
        var hidden = new List<Layer>();
        var bases = new List<CanvasItem>();
        var fx = new List<CanvasItem>();
        CollectBackgroundGroups(room, bases, fx);
        var reflections = new List<CanvasItem>();
        var particles = new List<CanvasItem>();
        var shaderLayers = new List<CanvasItem>();
        foreach (CanvasItem item in fx)
        {
            if (item is Sprite2D)
                reflections.Add(item);
            else if (item is CpuParticles2D || item is GpuParticles2D)
                particles.Add(item);
            else if (item is TextureRect shaderRect && shaderRect.Material != null)
                shaderLayers.Add(item);
        }
        PatchHelper.Log($"[LayerProbe] fx split bases={bases.Count} reflections={reflections.Count} particles={particles.Count} shader_layers={shaderLayers.Count}");
        try
        {
            foreach (var group in new[] { ("HIDE_BG_REFLECTIONS", reflections), ("HIDE_BG_PARTICLES", particles), ("HIDE_BG_SHADER_LAYERS", shaderLayers) })
            {
                if (group.Item2.Count == 0 || !GodotObject.IsInstanceValid(room))
                    continue;
                await MeasureAsync(tree, blockMs, "BASELINE", null);
                HideItems(group.Item2, hidden);
                if (hidden.Count == 0)
                    continue;
                await MeasureAsync(tree, blockMs, group.Item1, hidden.Count);
                Restore(hidden);
                hidden.Clear();
            }
            await MeasureAsync(tree, blockMs, "BASELINE", null);
        }
        finally
        {
            Restore(hidden);
        }
    }

    private static void HideItems(List<CanvasItem> items, List<Layer> hidden)
    {
        foreach (CanvasItem item in items)
        {
            if (!GodotObject.IsInstanceValid(item))
                continue;
            try
            {
                var layer = new Layer { Item = item, Name = item.Name.ToString(), Class = item.GetClass(), WasVisible = item.Visible };
                item.Visible = false;
                hidden.Add(layer);
            }
            catch
            {
                // A node freed between collection and hide is simply not part of this block.
            }
        }
    }

    private static void Hide(Layer layer, List<Layer> hidden)
    {
        if (!GodotObject.IsInstanceValid(layer.Item))
            return;
        layer.WasVisible = layer.Item.Visible;
        layer.Item.Visible = false;
        hidden.Add(layer);
    }

    private static void HideAll(List<Layer> layers, List<Layer> hidden)
    {
        foreach (Layer layer in layers)
            Hide(layer, hidden);
    }

    private static void Restore(List<Layer> hidden)
    {
        foreach (Layer layer in hidden)
        {
            try
            {
                if (GodotObject.IsInstanceValid(layer.Item))
                    layer.Item.Visible = layer.WasVisible;
            }
            catch
            {
                // A node freed mid-block cannot be restored and needs none.
            }
        }
        hidden.Clear();
    }

    private static readonly string[] SceneLayerNames =
    {
        "CombatSceneContainer", "A", "B", "C", "CombatVfxContainer", "BackCombatVfxContainer",
    };

    private static bool IsSceneLayer(string name)
    {
        foreach (string scene in SceneLayerNames)
        {
            if (string.Equals(name, scene, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static List<Layer> FreshLayers(SceneTree tree, Node room)
    {
        var all = new List<Layer>();
        Collect(tree.Root, tree.Root.GetVisibleRect(), all);
        var result = new List<Layer>();
        foreach (Layer layer in all)
        {
            if (!ContainsNode(layer.Item, room))
                result.Add(layer);
        }
        return result;
    }

    private static bool ContainsNode(Node ancestor, Node node)
    {
        Node current = node;
        while (current != null)
        {
            if (ReferenceEquals(current, ancestor))
                return true;
            current = current.GetParent();
        }
        return false;
    }

    private static List<Layer> CollectLayers(SceneTree tree)
    {
        var result = new List<Layer>();
        Rect2 viewport = tree.Root.GetVisibleRect();
        if (viewport.Size.X <= 0f || viewport.Size.Y <= 0f)
            return result;
        var all = new List<Layer>();
        Collect(tree.Root, viewport, all);
        // Keep only the topmost candidate of each stack: hiding a child whose ancestor is also hidden
        // measures nothing new and would double count.
        foreach (Layer layer in all)
        {
            bool coveredByAncestor = false;
            Node parent = layer.Item.GetParent();
            while (parent != null)
            {
                if (parent is CanvasItem canvas && all.Exists(other => ReferenceEquals(other.Item, canvas)))
                {
                    coveredByAncestor = true;
                    break;
                }
                parent = parent.GetParent();
            }
            if (!coveredByAncestor)
                result.Add(layer);
        }
        result.Sort((a, b) => b.Cover.CompareTo(a.Cover));
        return result;
    }

    private static void Collect(Node node, Rect2 viewport, List<Layer> into)
    {
        if (!GodotObject.IsInstanceValid(node))
            return;
        if (node is CanvasItem item && item.IsVisibleInTree() && TryGetScreenRect(item, out Rect2 rect))
        {
            Rect2 overlap = rect.Intersection(viewport);
            double cover = overlap.Size.X * overlap.Size.Y / (viewport.Size.X * viewport.Size.Y);
            if (cover >= CoverThreshold)
            {
                into.Add(new Layer
                {
                    Item = item,
                    Name = item.Name.ToString(),
                    Class = item.GetClass(),
                    Cover = cover,
                });
            }
        }
        foreach (Node child in node.GetChildren())
            Collect(child, viewport, into);
    }

    private static bool TryGetScreenRect(CanvasItem item, out Rect2 rect)
    {
        rect = default;
        try
        {
            if (item is Control control)
            {
                rect = control.GetGlobalRect();
                return rect.Size.X > 0f && rect.Size.Y > 0f;
            }
            if (item is Sprite2D sprite)
            {
                Rect2 local = sprite.GetRect();
                Transform2D transform = item.GetGlobalTransformWithCanvas();
                rect = BoundingRect(transform, local);
                return rect.Size.X > 0f && rect.Size.Y > 0f;
            }
        }
        catch
        {
            // A node that cannot report its rectangle is simply not a candidate.
        }
        return false;
    }

    private static Rect2 BoundingRect(Transform2D transform, Rect2 local)
    {
        Vector2 a = transform * local.Position;
        Vector2 b = transform * new Vector2(local.Position.X + local.Size.X, local.Position.Y);
        Vector2 c = transform * new Vector2(local.Position.X, local.Position.Y + local.Size.Y);
        Vector2 d = transform * (local.Position + local.Size);
        float minX = Math.Min(Math.Min(a.X, b.X), Math.Min(c.X, d.X));
        float maxX = Math.Max(Math.Max(a.X, b.X), Math.Max(c.X, d.X));
        float minY = Math.Min(Math.Min(a.Y, b.Y), Math.Min(c.Y, d.Y));
        float maxY = Math.Max(Math.Max(a.Y, b.Y), Math.Max(c.Y, d.Y));
        return new Rect2(minX, minY, maxX - minX, maxY - minY);
    }
}
