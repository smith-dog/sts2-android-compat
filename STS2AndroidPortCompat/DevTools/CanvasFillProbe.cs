using System;
using System.Collections.Generic;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// Slow-frame attribution for screen fill. Draws, primitives and render-pass structure were all
// measured flat across the ~43ms frames, so the one render-side quantity left that can cost a
// fixed amount regardless of draw count is how much screen area a frame actually blends.
//
// Two entry points on purpose: the stall path alone gives no baseline (a busy scene is only
// distinguishable from a healthy one if healthy frames are sampled too), so Sample() rides the
// periodic cadence and reports the same fields with why=ok.
//
// Area is Control/Sprite2D bounds folded through the canvas transform: for GpuParticles2D that is
// the visibility bounding box, an UPPER bound on fill, never the particles themselves - reported in
// its own field so it cannot be mistaken for blended area. Items faded below MinAlpha are drawn and
// shaded but not counted into overdraw, so they get their own fields and a leading "!" in the top
// list. Read-only, throttled, never throws.
public static class CanvasFillProbe
{
    private const ulong StallIntervalMs = 500UL;
    private const ulong OkIntervalMs = 2000UL;
    public const int PeriodicEveryFrames = 120;
    private const int MaxNodes = 30000;
    private const int TopCount = 6;
    private const float MinAlpha = 0.02f;

    private static ulong _lastStallMs;
    private static ulong _lastOkMs;

    public static void ScanOnStall(double frameMs, int frame, string phase)
    {
        Scan("stall", frameMs, frame, phase, StallIntervalMs, ref _lastStallMs);
    }

    public static void Sample(double frameMs, int frame, string phase)
    {
        if (frame % PeriodicEveryFrames != 0)
            return;
        Scan("ok", frameMs, frame, phase, OkIntervalMs, ref _lastOkMs);
    }

    private static void Scan(string why, double frameMs, int frame, string phase, ulong minInterval, ref ulong lastMs)
    {
        if (!AndroidSettingsBridge.GetBool("preload_diag_fill_scan", false))
            return;
        ulong now = Time.GetTicksMsec();
        if (lastMs != 0UL && now - lastMs < minInterval)
            return;

        try
        {
            if (Walk(why, frameMs, frame, phase))
                lastMs = Time.GetTicksMsec();
        }
        catch (Exception exception)
        {
            // A diagnosis probe must never take the game down; a failed walk just costs us data.
            PatchHelper.Log($"[FillScan] walk failed: {exception.Message}");
        }
    }

    private static bool Walk(string why, double frameMs, int frame, string phase)
    {
        SceneTree tree = Engine.GetMainLoop() as SceneTree;
        if (tree?.Root == null)
            return false;

        Vector2 screen = tree.Root.GetVisibleRect().Size;
        double screenArea = (double)screen.X * screen.Y;
        if (screenArea <= 1.0)
            return false;

        double sum = 0.0;
        double particleArea = 0.0;
        double fadedArea = 0.0;
        int walked = 0, visible = 0, fullScreen = 0, blended = 0, faded = 0, backBuffers = 0;
        List<(double Area, string Name)> top = new();

        Stack<Node> stack = new();
        stack.Push(tree.Root);
        while (stack.Count > 0 && walked < MaxNodes)
        {
            Node node = stack.Pop();
            walked++;
            foreach (Node child in node.GetChildren())
                stack.Push(child);

            if (node is BackBufferCopy copy && copy.IsVisibleInTree())
                backBuffers++;

            if (node is not CanvasItem item || !item.IsVisibleInTree())
                continue;
            Color modulate = item.Modulate;
            if (modulate.A < MinAlpha)
            {
                // Nearly-transparent does not mean nearly-free: the item is still submitted and its
                // pixels are still shaded, so a full-screen layer faded to 0.01 costs full shading
                // while being invisible to overdraw. Reported separately, never summed into overdraw.
                double fa = ScreenArea(item);
                if (fa > 0.0)
                {
                    faded++;
                    fadedArea += fa;
                    top.Add((fa, $"!{Describe(node)}:a{modulate.A:F3}"));
                }
                continue;
            }

            double area = ScreenArea(item);
            if (area <= 0.0)
                continue;

            visible++;
            if (node is GpuParticles2D)
                particleArea += area;
            else
                sum += area;
            if (area >= 0.8 * screenArea)
                fullScreen++;
            if (modulate.A < 0.98f)
                blended++;

            top.Add((area, Describe(node)));
        }

        if (visible == 0)
            return false;
        top.Sort((a, b) => b.Area.CompareTo(a.Area));
        List<string> names = new();
        for (int i = 0; i < Math.Min(TopCount, top.Count); i++)
            names.Add($"{top[i].Name}={top[i].Area / screenArea:F2}");

        PatchHelper.Log($"[FillScan] {why} frame={frame} ms={frameMs:F1} phase={phase} overdraw={sum / screenArea:F2} " +
            $"screen={screen.X}x{screen.Y} visible={visible} fullscreen_items={fullScreen} " +
            $"alpha_items={blended} particles_bbox={particleArea / screenArea:F2} " +
            $"faded_items={faded} faded_area={fadedArea / screenArea:F2} bbc={backBuffers} " +
            $"walked={walked} top={string.Join("|", names)}");
        return true;
    }

    private static double ScreenArea(CanvasItem item)
    {
        // Determinant of the canvas-space transform converts a local rect into screen pixels.
        double scale2 = System.Math.Abs(item.GetGlobalTransformWithCanvas().Determinant());
        if (scale2 <= 0.0)
            return 0.0;

        Vector2 size = default;
        switch (item)
        {
            case Control control:
                size = control.Size;
                break;
            case Sprite2D sprite:
                if (sprite.RegionEnabled)
                    size = sprite.RegionRect.Size;
                else if (sprite.Texture != null)
                    size = sprite.Texture.GetSize();
                break;
            case GpuParticles2D particles:
                size = particles.VisibilityRect.Size;
                break;
            default:
                return 0.0;
        }
        return (double)size.X * size.Y * scale2;
    }

    private static string Describe(Node node)
    {
        string type = node.GetType().Name;
        string name = node is Control control && control.Name != null ? $"{type}:{control.Name}" : type;
        // Screen area says how much a layer covers, not what it costs per pixel: the measured
        // plateaus had identical area with 8x the shading work. The shader a big layer renders with
        // is therefore part of its identity.
        string shader = string.Empty;
        if (node is CanvasItem item && item.Material is ShaderMaterial material && material.Shader != null)
        {
            string path = material.Shader.ResourcePath;
            if (string.IsNullOrEmpty(path))
                path = "(embedded)";
            int slash = path.LastIndexOf('/');
            shader = "@" + (slash >= 0 ? path[(slash + 1)..] : path);
        }
        return $"{name}{shader}";
    }
}
