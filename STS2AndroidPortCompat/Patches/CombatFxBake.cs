using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using STS2Mobile.Android;

namespace STS2Mobile.Patches;

/// <summary>
/// Bakes the combat background's additive reflection sprites into one quad that is refreshed every few
/// frames instead of every frame.
///
/// TASK-107 measured the background after the static bases were merged: hiding the 19-20 reflection sprites
/// alone took the GPU from ~18.7 ms to ~11.6 ms and the frame to 16.6-17.5 ms, i.e. they are the largest
/// remaining item in a combat frame. They are additive sprites that share one texture and one stepped
/// shader, so their cost is fill (nineteen blended quads), not draw calls - which is why a draw-call merge
/// would not help and a bake does: the sprites render into a viewport at a lower rate and the screen pays
/// one quad plus one refresh every N frames.
///
/// The animation therefore runs at 60/N Hz. N is a setting (default 4, i.e. 15 Hz) because the shader is
/// stepped and the effect is ambient, but it is a real difference and the unit ships disabled until it has
/// been checked on screen.
///
/// Validated on device 2026-12-14: with the bake on, the combat GPU median over 30 windows is 11.09 ms
/// (24 ms before any merge, 18.66 ms after the base merge) and the fight screenshot is unchanged. The
/// animation refreshes every 3 frames (20 Hz) by default; combat_fx_bake_refresh_frames trades smoothness
/// against GPU time, and combat_fx_bake_enabled=false is the rollback valve.
/// </summary>
public static class CombatFxBake
{
    private const string Key = "combat_fx_bake_enabled";
    private const string RefreshKey = "combat_fx_bake_refresh_frames";
    private const int SettleFrames = 60;
    private const string ViewportName = "AndroidFxBakeViewport";
    private const string QuadName = "AndroidFxBakeQuad";

    private const string ParticleKey = "combat_particle_bake_enabled";
    private const string ParticleRefreshKey = "combat_particle_bake_refresh_frames";

    private static bool _running;
    private static SubViewport _viewport;
    private static int _refreshFrames;
    private static int _frame;
    private static SubViewport _particleViewport;
    private static int _particleRefreshFrames;
    private static int _particleFrame;

    public static void Apply(Harmony harmony)
    {
        if (!AndroidSettingsBridge.GetBool(Key, true))
            return;
        _refreshFrames = Math.Max(1, AndroidSettingsBridge.GetInt(RefreshKey, 3));
        PatchHelper.Patch(harmony, typeof(NCombatRoom), "_Ready",
            postfix: PatchHelper.Method(typeof(CombatFxBake), nameof(RoomReadyPostfix)));
        PatchHelper.Log($"{nameof(CombatFxBake)}: armed on NCombatRoom._Ready ({Key}=true, refresh={_refreshFrames} frames).");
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
            List<Sprite2D> reflections = CollectReflections(background);
            if (reflections.Count < 2)
            {
                PatchHelper.Log($"[FxBake] only {reflections.Count} reflection sprite(s), nothing to bake.");
                return;
            }

            Rect2 visible = tree.Root.GetVisibleRect();
            var viewport = new SubViewport
            {
                Name = ViewportName,
                Size = new Vector2I((int)visible.Size.X, (int)visible.Size.Y),
                TransparentBg = true,
                RenderTargetUpdateMode = SubViewport.UpdateMode.Once,
                Disable3D = true,
            };
            background.AddChild(viewport);
            var holder = new Control
            {
                Name = "FxBakeHolder",
                LayoutMode = 1,
                AnchorRight = 1f,
                AnchorBottom = 1f,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            viewport.AddChild(holder);

            // The copies keep their own stepped shader: it already blends additively, and overriding it with a
            // plain additive material both doubled the brightness and froze the animation.
            var displayShader = new Shader
            {
                Code = "shader_type canvas_item;\nrender_mode blend_add;\nvoid fragment(){ COLOR = vec4(texture(TEXTURE, UV).rgb, 1.0); }",
            };
            var material = new ShaderMaterial { Shader = displayShader };
            int copied = 0;
            foreach (Sprite2D sprite in reflections)
            {
                if (!GodotObject.IsInstanceValid(sprite))
                    continue;
                Node duplicate = sprite.Duplicate();
                if (duplicate is not Sprite2D copy)
                    continue;
                Transform2D global = sprite.GetGlobalTransformWithCanvas();
                holder.AddChild(copy);
                copy.GlobalTransform = global;
                sprite.Visible = false;
                copied++;
            }

            var quad = new TextureRect
            {
                Name = QuadName,
                Texture = viewport.GetTexture(),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale,
                Material = material,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            Node anchor = reflections[0].GetParent() ?? background;
            if (anchor is not CanvasItem anchorItem)
                anchor = background;
            Transform2D anchorGlobal = ((CanvasItem)anchor).GetGlobalTransformWithCanvas();
            Vector2 basisX = anchorGlobal.X;
            Vector2 basisY = anchorGlobal.Y;
            if (Mathf.Abs(Mathf.Atan2(basisY.X, basisX.X)) > 0.01f)
            {
                PatchHelper.Log("[FxBake] anchor is rotated, bake skipped.");
                return;
            }
            Vector2 anchorScale = new Vector2(basisX.Length(), basisY.Length());
            quad.Position = anchorGlobal.AffineInverse() * Vector2.Zero;
            quad.Size = new Vector2(visible.Size.X / Mathf.Abs(anchorScale.X), visible.Size.Y / Mathf.Abs(anchorScale.Y));
            anchor.AddChild(quad);
            anchor.MoveChild(quad, reflections[0].GetIndex());

            _viewport = viewport;
            PatchHelper.Log($"[FxBake] baked {copied} reflection sprites into one quad refreshed every {_refreshFrames} frames.");
            BakeParticles(tree, background, reflections[0].GetParent() ?? background, visible);
            tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(OnFrame));
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[FxBake] failed: {exception.GetType().Name} {exception.Message}");
        }
        finally
        {
            _running = false;
        }
    }

    // The particle group (fog, lights, stars) is the next largest fill in the background after the
    // reflections. Over-compositing is associative, so rendering them into a transparent layer and drawing
    // that layer over the background gives the same pixels; the copies keep simulating, the originals are
    // hidden, and the layer is refreshed every particleRefreshFrames frames.
    private static void BakeParticles(SceneTree tree, Node background, Node anchor, Rect2 visible)
    {
        if (!AndroidSettingsBridge.GetBool(ParticleKey, false))
            return;
        List<Node> particles = new List<Node>();
        foreach (Node node in AllDescendants(background))
        {
            if ((node is CpuParticles2D || node is GpuParticles2D) && node is CanvasItem item && item.IsVisibleInTree())
                particles.Add(node);
        }
        if (particles.Count < 2)
            return;

        int refresh = Math.Max(1, AndroidSettingsBridge.GetInt(ParticleRefreshKey, 2));
        var viewport = new SubViewport
        {
            Name = "AndroidParticleBakeViewport",
            Size = new Vector2I((int)visible.Size.X, (int)visible.Size.Y),
            TransparentBg = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Once,
            Disable3D = true,
        };
        background.AddChild(viewport);
        var holder = new Control
        {
            Name = "ParticleBakeHolder",
            LayoutMode = 1,
            AnchorRight = 1f,
            AnchorBottom = 1f,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        viewport.AddChild(holder);

        int copied = 0;
        foreach (Node node in particles)
        {
            if (!GodotObject.IsInstanceValid(node) || node is not CanvasItem source)
                continue;
            try
            {
                Node duplicate = node.Duplicate();
                if (duplicate is not Node2D copy)
                    continue;
                Transform2D global = source.GetGlobalTransformWithCanvas();
                holder.AddChild(copy);
                copy.GlobalTransform = global;
                source.Visible = false;
                copied++;
            }
            catch
            {
                // A particle that cannot be duplicated simply keeps drawing on its own.
            }
        }
        if (copied == 0)
            return;

        var quad = new TextureRect
        {
            Name = "AndroidParticleBakeQuad",
            Texture = viewport.GetTexture(),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        if (anchor is not CanvasItem anchorItem)
            anchor = background;
        Transform2D anchorGlobal = ((CanvasItem)anchor).GetGlobalTransformWithCanvas();
        Vector2 basisX = anchorGlobal.X;
        Vector2 basisY = anchorGlobal.Y;
        if (Mathf.Abs(Mathf.Atan2(basisY.X, basisX.X)) > 0.01f)
        {
            PatchHelper.Log("[FxBake] particle anchor is rotated, particle bake skipped.");
            return;
        }
        Vector2 anchorScale = new Vector2(basisX.Length(), basisY.Length());
        quad.Position = anchorGlobal.AffineInverse() * Vector2.Zero;
        quad.Size = new Vector2(visible.Size.X / Mathf.Abs(anchorScale.X), visible.Size.Y / Mathf.Abs(anchorScale.Y));
        anchor.AddChild(quad);
        anchor.MoveChild(quad, 0);

        _particleViewport = viewport;
        _particleRefreshFrames = refresh;
        PatchHelper.Log($"[FxBake] baked {copied} particle systems into one quad refreshed every {refresh} frames.");
    }

    private static void OnFrame()
    {
        if (_viewport == null || !GodotObject.IsInstanceValid(_viewport))
            return;
        _frame++;
        if (_frame % _refreshFrames == 0)
        {
            try
            {
                _viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
            }
            catch
            {
                // A viewport freed with its room needs no refresh.
            }
        }
        if (_particleViewport == null || !GodotObject.IsInstanceValid(_particleViewport))
            return;
        _particleFrame++;
        if (_particleFrame % _particleRefreshFrames != 0)
            return;
        try
        {
            _particleViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
        }
        catch
        {
            // Same as above.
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

    private static List<Sprite2D> CollectReflections(Node background)
    {
        var result = new List<Sprite2D>();
        foreach (Node node in AllDescendants(background))
        {
            if (node is Sprite2D sprite && sprite.IsVisibleInTree() && sprite.Material != null)
                result.Add(sprite);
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
