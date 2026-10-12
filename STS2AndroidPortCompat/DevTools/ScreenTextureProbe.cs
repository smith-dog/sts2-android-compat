using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// Slow-frame attribution for screen-texture passes. The measured plateaus multiply the shading
// counters (SP x8.5, LRZ x8.3) while draws, primitives, blended screen area, texture memory and
// even the core clock stay identical - so whatever multiplies there cannot be seen by counting
// items or pixels of items. In the Forward Mobile renderer a canvas shader that declares
// `hint_screen_texture` forces the whole screen to be copied to a texture at that point of the
// draw order, then sampled per pixel: cost scales with the number of such items alive, not with
// their area. This probe reports exactly that number and names the owners.
//
// The screen-reading set is not guessed at runtime: it is the list of overlay shaders whose source
// declares hint_screen_texture (grep of overlay/shaders/mobile_compat), so a hit is a fact about
// the shipped resource, not an inference. Read-only, throttled, never throws.
public static class ScreenTextureProbe
{
    public const int PeriodicEveryFrames = 120;

    private const ulong StallIntervalMs = 500UL;
    private const int TopCount = 6;

    private static readonly HashSet<string> ScreenShaderLeafs = new(StringComparer.Ordinal)
    {
        "card_canvas_group_blur_compat.gdshader",
        "dark_blur_compat.gdshader",
        "doom_overlay_compat.gdshader",
        "overlay_blend_compat.gdshader",
        "radial_blur_compat.gdshader",
        "sand_fall_post_compat.gdshader",
        "scream_distortion_compat.gdshader",
        "screen_chromatic_aberration_compat.gdshader",
        "screen_distortion_compat.gdshader",
        "water_reflection_post_compat.gdshader",
    };

    private static readonly string[] ProbeParams = ["lod", "radius", "blur_power", "amount", "strength", "scale", "intensity"];

    private static ulong _lastStallMs;
    private static bool _enabled;

    public static void ScanOnStall(double frameMs, int frame, string phase)
    {
        Scan("stall", frameMs, frame, phase, StallIntervalMs, ref _lastStallMs);
    }

    public static void Sample(double frameMs, int frame, string phase)
    {
        if (frame % PeriodicEveryFrames != 0)
            return;
        Scan("ok", frameMs, frame, phase, 0UL, ref _lastStallMs);
    }

    private static void Scan(string why, double frameMs, int frame, string phase, ulong minInterval, ref ulong lastMs)
    {
        if (!_enabled)
        {
            _enabled = AndroidSettingsBridge.GetBool("preload_diag_screen_tex", false);
            if (!_enabled)
                return;
            PatchHelper.Log($"[ScreenTex] probe armed, {ScreenShaderLeafs.Count} screen-reading shaders known: {string.Join(",", ScreenShaderLeafs)}.");
        }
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
            PatchHelper.Log($"[ScreenTex] walk failed: {exception.Message}");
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

        List<(double Area, string Entry)> hits = new();
        Dictionary<string, int> byShader = new();
        Dictionary<string, int> allLeafs = new();
        int items = 0, walked = 0;
        Stack<Node> stack = new();
        stack.Push(tree.Root);
        while (stack.Count > 0 && walked < 30000)
        {
            Node node = stack.Pop();
            walked++;
            foreach (Node child in node.GetChildren())
                stack.Push(child);

            if (node is not CanvasItem item || !item.IsVisibleInTree())
                continue;
            if (item.Modulate.A < 0.02f)
                continue;
            Shader shader = (item.Material as ShaderMaterial)?.Shader;
            if (shader == null)
                continue;
            string leaf = ShaderLeaf(item);
            double area = ScreenArea(item);
            if (area <= 0.0)
                continue;
            // Every live shader is counted, not only the ones on my known list: the first round with
            // this probe returned alive=0 across all combat samples while the shading counters were x8,
            // and the filter itself was the only thing that could have hidden the answer (the game
            // ships inline VisualShader resources, whose ResourcePath is empty).
            allLeafs.TryGetValue(leaf, out int seen);
            allLeafs[leaf] = seen + 1;
            if (!ReadsScreen(shader, leaf))
                continue;
            items++;
            byShader.TryGetValue(leaf, out int count);
            byShader[leaf] = count + 1;
            hits.Add((area, $"{LeafOwner(node)}@{leaf}:{ShortParams(item)}={area / screenArea:F2}"));
        }

        hits.Sort((a, b) => b.Area.CompareTo(a.Area));
        List<string> names = new();
        for (int i = 0; i < Math.Min(TopCount, hits.Count); i++)
            names.Add(hits[i].Entry);
        List<string> kinds = new();
        foreach (KeyValuePair<string, int> pair in byShader)
            kinds.Add($"{pair.Key}x{pair.Value}");
        PatchHelper.Log($"[ScreenTex] {why} frame={frame} ms={frameMs:F1} phase={phase} alive={items} " +
            $"area={Sum(hits) / screenArea:F2} kinds={(kinds.Count == 0 ? "none" : string.Join(",", kinds))} " +
            $"shader_items={allLeafs.Values.Sum()} shaders={TopLeaves(allLeafs)} " +
            $"walked={walked} top={(names.Count == 0 ? "none" : string.Join("|", names))}");
        return true;
    }

    // A shader reads the screen if it declares hint_screen_texture. For the file-backed ones that is
    // already known from the shipped source; inline VisualShader resources have no path, so their
    // generated code is inspected once per shader object and cached.
    private static readonly Dictionary<Godot.GodotObject, bool> ScreenReaderCache = new();

    private static bool ReadsScreen(Shader shader, string leaf)
    {
        if (ScreenShaderLeafs.Contains(leaf))
            return true;
        if (ScreenReaderCache.TryGetValue(shader, out bool cached))
            return cached;
        bool reads = false;
        try
        {
            string code = shader.GetCode();
            reads = code != null && code.Contains("hint_screen_texture");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[ScreenTex] GetCode failed for {leaf}: {exception.Message}");
        }
        ScreenReaderCache[shader] = reads;
        return reads;
    }

    private static string TopLeaves(Dictionary<string, int> leafs)
    {
        List<KeyValuePair<string, int>> ordered = new(leafs);
        ordered.Sort((a, b) => b.Value.CompareTo(a.Value));
        List<string> parts = new();
        for (int i = 0; i < Math.Min(8, ordered.Count); i++)
            parts.Add($"{ordered[i].Key}x{ordered[i].Value}");
        return parts.Count == 0 ? "none" : string.Join(",", parts);
    }

    private static double Sum(List<(double Area, string Entry)> hits)
    {
        double total = 0.0;
        foreach ((double area, string _) in hits)
            total += area;
        return total;
    }

    private static string ShaderLeaf(CanvasItem item)
    {
        Shader shader = (item.Material as ShaderMaterial)?.Shader;
        if (shader == null)
            return null;
        string path = shader.ResourcePath.ToString();
        if (string.IsNullOrEmpty(path))
            return "(embedded)";
        int slash = path.LastIndexOf('/');
        return path[(slash + 1)..];
    }

    private static string LeafOwner(Node node)
    {
        string type = node.GetType().Name;
        string name = node is Control control && !string.IsNullOrEmpty(control.Name) ? control.Name.ToString() : node.Name.ToString();
        Node parent = node.GetParent();
        return parent == null ? $"{type}:{name}" : $"{parent.Name}:{type}:{name}";
    }

    // The cost of a screen pass is set by its own parameters (mip level, tap offsets), and those
    // live on the material, not in the tree, so they are read here rather than inferred.
    private static string ShortParams(CanvasItem item)
    {
        if (item.Material is not ShaderMaterial material)
            return string.Empty;
        List<string> parts = new();
        foreach (string key in ProbeParams)
        {
            Variant value = material.Get($"shader_parameter/{key}");
            if (value.VariantType == Variant.Type.Nil)
                continue;
            parts.Add($"{key}={value}");
            if (parts.Count == 3)
                break;
        }
        return parts.Count == 0 ? string.Empty : string.Join(" ", parts);
    }

    private static double ScreenArea(CanvasItem item)
    {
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
            default:
                return 0.0;
        }
        return (double)size.X * size.Y * scale2;
    }
}
