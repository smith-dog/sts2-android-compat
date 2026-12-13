using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using STS2Mobile.Android;

namespace STS2Mobile.Patches;

/// <summary>
/// Merges the static layers of a combat background into one baked quad.
///
/// TASK-107 measured where a combat frame goes: hiding the seven background base textures alone dropped the
/// GPU from 22.6 ms to 8.7 ms and the frame from ~25 ms to 17.4 ms, i.e. the bases are ~14 ms of the frame -
/// more than creatures, particles and HUD together. They are static PNGs stacked in draw order, so the same
/// pixels can be produced once, into a texture, and drawn as a single quad.
///
/// What is merged: TextureRects whose texture lives under res://images/rooms/ and that carry no material
/// (a ShaderMaterial means the layer animates, e.g. the water reflection on the back layer). Their children
/// - particles and reflection sprites - are NOT merged and keep drawing: a base is switched off through its
/// own self_modulate alpha, which hides only the item and leaves its children visible.
///
/// Draw order changes for those children: they used to be drawn between two bases and are now drawn over
/// the merged background. That is the one visual consequence, and it is why the unit ships behind a key and
/// is validated with before/after screenshots before being enabled by default.
///
/// combat_background_merge_enabled (default true). Validated on device 2026-12-14: 5-7 static base layers
/// merge per room, the combat GPU median drops from ~24 ms to 18.7 ms (28 windows), and before/after
/// screenshots of the same room show the same background. The key stays as the rollback valve.
/// </summary>
public static class CombatBackgroundMerge
{
    private const string Key = "combat_background_merge_enabled";
    private const int SettleFrames = 45;
    private const int BakeFrames = 3;
    private const string HolderName = "AndroidMergedBackground";

    private static bool _running;

    public static void Apply(Harmony harmony)
    {
        if (!AndroidSettingsBridge.GetBool(Key, true))
            return;
        PatchHelper.Patch(harmony, typeof(NCombatRoom), "_Ready",
            postfix: PatchHelper.Method(typeof(CombatBackgroundMerge), nameof(RoomReadyPostfix)));
        PatchHelper.Log($"{nameof(CombatBackgroundMerge)}: armed on NCombatRoom._Ready ({Key}=true).");
    }

    private static void RoomReadyPostfix(NCombatRoom __instance)
    {
        if (__instance == null || _running)
            return;
        _ = RunAsync(__instance);
    }

    private static async Task RunAsync(Node room)
    {
        _running = true;
        try
        {
            SceneTree tree = room.GetTree();
            if (tree == null)
                return;
            for (int i = 0; i < SettleFrames; i++)
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            if (!GodotObject.IsInstanceValid(room))
                return;

            Node background = FindBackground(room);
            if (background == null)
                return;
            List<TextureRect> bases = CollectStaticBases(background);
            if (bases.Count < 2)
            {
                PatchHelper.Log($"[BgMerge] only {bases.Count} static base layer(s), nothing to merge.");
                return;
            }

            Rect2 visible = tree.Root.GetVisibleRect();
            var viewport = new SubViewport
            {
                Name = "AndroidBackgroundBake",
                Size = new Vector2I((int)visible.Size.X, (int)visible.Size.Y),
                TransparentBg = true,
                RenderTargetUpdateMode = SubViewport.UpdateMode.Once,
                Disable3D = true,
            };
            background.AddChild(viewport);
            var holder = new Control
            {
                Name = "BakeHolder",
                LayoutMode = 1,
                AnchorRight = 1f,
                AnchorBottom = 1f,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            viewport.AddChild(holder);
            foreach (TextureRect layer in bases)
            {
                Rect2 rect = layer.GetGlobalRect();
                var copy = new TextureRect
                {
                    Name = layer.Name,
                    Texture = layer.Texture,
                    ExpandMode = layer.ExpandMode,
                    StretchMode = layer.StretchMode,
                    Modulate = layer.Modulate,
                    SelfModulate = layer.SelfModulate,
                    Position = rect.Position,
                    Size = rect.Size,
                    MouseFilter = Control.MouseFilterEnum.Ignore,
                };
                holder.AddChild(copy);
            }
            for (int i = 0; i < BakeFrames; i++)
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);

            // The quad goes where the first merged base sits in the tree, so everything drawn before that
            // base (the water layer and its particles) stays behind it and everything after keeps its order.
            // TopLevel would be simpler but draws over the HUD, and the baked pixels are in canvas
            // coordinates, so the parent's transform is compensated by hand instead.
            Node anchor = bases[0].GetParent() ?? background;
            Transform2D anchorGlobal = ((CanvasItem)anchor).GetGlobalTransformWithCanvas();
            Vector2 basisX = anchorGlobal.X;
            Vector2 basisY = anchorGlobal.Y;
            float anchorRotation = Mathf.Atan2(basisY.X, basisX.X);
            if (Mathf.Abs(anchorRotation) > 0.01f)
            {
                PatchHelper.Log($"[BgMerge] background container is rotated ({anchorRotation:F3} rad), merge skipped.");
                return;
            }
            Vector2 anchorScale = new Vector2(basisX.Length(), basisY.Length());
            if (Mathf.Abs(anchorScale.X) < 0.0001f || Mathf.Abs(anchorScale.Y) < 0.0001f)
            {
                PatchHelper.Log("[BgMerge] background container has a degenerate scale, merge skipped.");
                return;
            }
            var merged = new TextureRect
            {
                Name = HolderName,
                Texture = viewport.GetTexture(),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale,
                Position = anchorGlobal.AffineInverse() * Vector2.Zero,
                Size = new Vector2(visible.Size.X / Mathf.Abs(anchorScale.X), visible.Size.Y / Mathf.Abs(anchorScale.Y)),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            anchor.AddChild(merged);
            anchor.MoveChild(merged, bases[0].GetIndex());

            foreach (TextureRect layer in bases)
            {
                if (!GodotObject.IsInstanceValid(layer))
                    continue;
                // Dropping the texture is what actually stops the draw; an alpha-0 item is only skipped by
                // the renderer when its modulate is zero, and this path must not depend on that.
                layer.Texture = null;
                Color self = layer.SelfModulate;
                layer.SelfModulate = new Color(self.R, self.G, self.B, 0f);
            }
            PatchHelper.Log($"[BgMerge] merged {bases.Count} static base layers into one quad " +
                            $"({(int)visible.Size.X}x{(int)visible.Size.Y}); children keep drawing.");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[BgMerge] failed: {exception.GetType().Name} {exception.Message}");
        }
        finally
        {
            _running = false;
        }
    }

    private static Node FindBackground(Node room)
    {
        foreach (Node node in AllDescendants(room))
        {
            if (node.Name.ToString().Contains("Bg", StringComparison.OrdinalIgnoreCase))
                return node;
        }
        return null;
    }

    private static List<TextureRect> CollectStaticBases(Node background)
    {
        var result = new List<TextureRect>();
        foreach (Node node in AllDescendants(background))
        {
            if (node is not TextureRect layer || !layer.IsVisibleInTree())
                continue;
            if (layer.Material != null)
                continue;
            if (layer.Texture == null || !layer.Texture.ResourcePath.Contains("/rooms/", StringComparison.OrdinalIgnoreCase))
                continue;
            result.Add(layer);
        }
        return result;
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
}
