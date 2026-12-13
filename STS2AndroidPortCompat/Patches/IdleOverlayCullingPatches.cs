using System;
using System.Collections.Generic;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.Patches;

/// <summary>
/// Stops the renderer from filling the screen with layers nobody can see.
///
/// TASK-107 measured the combat frame with the full-screen layer probe: the overlay stack holds several
/// full-screen nodes that are drawn every frame while their modulate alpha is exactly 0 - the transition
/// gradient, the overlay and capstone backstops, the simple transition rect. Hiding the four UI
/// TextureRects alone was worth 7-12 ms of GPU per frame, and the ColorRect group another 0-7 ms.
///
/// A CanvasItem whose modulate alpha is 0 is invisible together with its whole subtree, so switching it
/// off changes nothing on screen; the renderer simply stops submitting the quad. The node is switched
/// back on the same frame its alpha becomes non-zero, so a fade-in still starts on the frame the game
/// intends. Only large items are considered (the cost is fill, so small sprites are not worth the scan).
///
/// Measured result (2026-12-14): no GPU change at all - the renderer already skips items whose modulate
/// alpha is 0, so the probe's "hide the idle overlays" win came from visible TextureRects, not from the
/// transparent ones. The unit therefore ships DISABLED (idle_overlay_culling_enabled defaults to false)
/// and stays as a documented, reversible experiment.
/// Original note: the key turns the whole thing off if a node ever turns out to be
/// read by game logic through Visible.
/// </summary>
public static class IdleOverlayCullingPatches
{
    private const string Key = "idle_overlay_culling_enabled";
    private const int RescanFrames = 120;
    private const double MinAreaFraction = 0.05;
    private const float AlphaEpsilon = 0.001f;

    private static readonly List<CanvasItem> Candidates = new List<CanvasItem>();
    private static readonly List<CanvasItem> Hidden = new List<CanvasItem>();
    private static bool _installed;
    private static bool _enabled;
    private static int _frame;
    private static int _hiddenTotal;

    public static void Apply()
    {
        if (_installed)
            return;
        _enabled = AndroidSettingsBridge.GetBool(Key, false);
        if (!_enabled)
        {
            PatchHelper.Log($"[IdleCull] disabled by {Key}.");
            return;
        }
        _installed = true;
        try
        {
            Callable.From(Install).CallDeferred();
        }
        catch (Exception exception)
        {
            _installed = false;
            PatchHelper.Log($"[IdleCull] schedule failed: {exception.Message}");
        }
    }

    private static void Install()
    {
        try
        {
            SceneTree tree = Engine.GetMainLoop() as SceneTree;
            if (tree == null)
            {
                _installed = false;
                return;
            }
            tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(OnFrame));
            PatchHelper.Log("[IdleCull] armed on SceneTree.process_frame.");
        }
        catch (Exception exception)
        {
            _installed = false;
            PatchHelper.Log($"[IdleCull] install failed: {exception}");
        }
    }

    private static void OnFrame()
    {
        if (!_enabled)
            return;
        try
        {
            SceneTree tree = Engine.GetMainLoop() as SceneTree;
            if (tree == null)
                return;
            _frame++;
            if (_frame % RescanFrames == 1)
                Rescan(tree);

            for (int i = Candidates.Count - 1; i >= 0; i--)
            {
                CanvasItem item = Candidates[i];
                if (!GodotObject.IsInstanceValid(item))
                {
                    Candidates.RemoveAt(i);
                    continue;
                }
                bool invisible = IsEffectivelyInvisible(item);
                bool hidden = Hidden.Contains(item);
                if (invisible && !hidden && item.Visible)
                {
                    item.Visible = false;
                    Hidden.Add(item);
                    _hiddenTotal++;
                }
                else if (!invisible && hidden)
                {
                    item.Visible = true;
                    Hidden.Remove(item);
                }
            }
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[IdleCull] frame failed: {exception.GetType().Name} {exception.Message}");
            _enabled = false;
        }
    }

    private static void Rescan(SceneTree tree)
    {
        Candidates.Clear();
        Rect2 viewport = tree.Root.GetVisibleRect();
        if (viewport.Size.X <= 0f || viewport.Size.Y <= 0f)
            return;
        double viewportArea = viewport.Size.X * viewport.Size.Y;
        Collect(tree.Root, viewport, viewportArea);
        if (_frame % (RescanFrames * 10) == 1)
            PatchHelper.Log($"[IdleCull] candidates={Candidates.Count} currently_hidden={Hidden.Count} total_hidden={_hiddenTotal}");
    }

    private static void Collect(Node node, Rect2 viewport, double viewportArea)
    {
        if (!GodotObject.IsInstanceValid(node))
            return;
        if (node is CanvasItem item && item.IsVisibleInTree() && TryGetArea(item, out double area))
        {
            if (area / viewportArea >= MinAreaFraction)
                Candidates.Add(item);
        }
        foreach (Node child in node.GetChildren())
            Collect(child, viewport, viewportArea);
    }

    private static bool TryGetArea(CanvasItem item, out double area)
    {
        area = 0.0;
        try
        {
            if (item is Control control)
            {
                Vector2 size = control.GetGlobalRect().Size;
                area = size.X * size.Y;
                return area > 0.0;
            }
            if (item is Sprite2D sprite)
            {
                Rect2 local = sprite.GetRect();
                Transform2D transform = item.GetGlobalTransformWithCanvas();
                Vector2 scale = transform.Scale;
                area = local.Size.X * local.Size.Y * Math.Abs(scale.X * scale.Y);
                return area > 0.0;
            }
        }
        catch
        {
            // A node that cannot report its size is not worth the scan.
        }
        return false;
    }

    private static bool IsEffectivelyInvisible(CanvasItem item)
    {
        // modulate is inherited by the whole subtree, so a zero here hides the item and everything under it.
        if (item.Modulate.A <= AlphaEpsilon)
            return true;
        // self_modulate only affects the item itself: safe only when nothing is parented to it.
        if (item.SelfModulate.A <= AlphaEpsilon && item.GetChildCount() == 0)
            return true;
        // A ColorRect with a transparent colour and no material draws a quad that shows nothing.
        if (item is ColorRect rect && rect.Color.A <= AlphaEpsilon && rect.Material == null && item.GetChildCount() == 0)
            return true;
        return false;
    }
}
