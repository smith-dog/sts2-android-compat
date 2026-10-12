using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// Slow-frame attribution for the shape that survives the round-12 calibration: six independent
// pixel-side countables (RAS g7_c2/c10/c12, RB g11_c1, UCHE g8_c9, LRZ g25_c17/c18) are FLAT
// (x0.91-0.96) between smooth and plateau combat seconds while the shader core runs x7.0 and the
// texture unit x2.9 on them. So the same pixels execute far more work - which means either a
// different code path or a different shader variant of the same material.
//
// v2 of this probe had two blind spots that could hide exactly that, and v3 removes both:
//   * it dumped ONE representative instance per shader leaf, so a change in the POPULATION of
//     parameter combinations (two materials with the same leaf but different uniforms, i.e.
//     different branch bodies and different texture-tap counts) was invisible;
//   * it never read CanvasItem.TextureFilter / MaterialFilter, which is what makes Godot pick a
//     different compiled variant for the same material (mip/aniso filtering costs more texture
//     fetches and more instructions per fragment - the signature in the counters).
// Now every live instance is hashed into (filter state + full non-sampler uniform tuple) and the
// counts per distinct combination are printed. Read-only, throttled, never throws.
public static class ShaderParamProbe
{
    public const int PeriodicEveryFrames = 120;

    private const ulong StallIntervalMs = 500UL;
    private const int MaxLeaves = 10;
    private const int MaxTuplesPerLeaf = 4;
    private const int MaxParamsPerLeaf = 12;
    private const int MaxValueChars = 24;
    private const int MaxLineChars = 1700;

    private static readonly Regex UniformDecl = new(@"uniform\s+(?<type>[A-Za-z0-9_]+)\s+(?<name>[A-Za-z0-9_]+)",
        RegexOptions.Compiled);

    private static readonly Dictionary<Shader, string[]> UniformCache = new();
    private static readonly Dictionary<Shader, bool> ScreenReaderCache = new();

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
            _enabled = AndroidSettingsBridge.GetBool("preload_diag_shader_param", false);
            if (!_enabled)
                return;
            PatchHelper.Log("[ShaderParam] probe armed v3 (per-instance variant + uniform tuples).");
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
            PatchHelper.Log($"[ShaderParam] walk failed: {exception.Message}");
        }
    }

    private static bool Walk(string why, double frameMs, int frame, string phase)
    {
        SceneTree tree = Engine.GetMainLoop() as SceneTree;
        if (tree?.Root == null)
            return false;

        Dictionary<string, int> leafCount = new();
        Dictionary<string, Dictionary<string, int>> tuples = new();
        Dictionary<string, int> passLeafs = new();
        Dictionary<string, double> leafArea = new();
        Dictionary<string, string> leafOwner = new();
        double screenArea = (double)tree.Root.GetVisibleRect().Size.X * tree.Root.GetVisibleRect().Size.Y;
        double particleFill = 0.0;
        List<(double Area, string Desc)> partHits = new();
        if (screenArea <= 1.0)
            return false;
        double totalArea;
        int walked = 0, particles = 0, particleAmount = 0, emitting = 0, cpuParticles = 0;
        int multiMesh = 0, multiMeshInstances = 0, spine = 0, passItems = 0, passScreen = 0, screenItems = 0;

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

            // Native class names and property paths are used instead of the C# binding types: the
            // generator renames them (GPUParticles2D -> GpuParticles2D), and this probe must not
            // fail to compile over a casing choice.
            string cls = node.GetClass();
            if (cls.EndsWith("Particles2D", StringComparison.Ordinal))
            {
                particles++;
                Variant amount = item.Get("amount");
                if (amount.VariantType == Variant.Type.Int)
                    particleAmount += (int)amount;
                bool nowEmitting = item.HasMethod("is_emitting") && (bool)item.Call("is_emitting");
                if (nowEmitting)
                    emitting++;
                if (cls.StartsWith("CPU", StringComparison.Ordinal))
                    cpuParticles++;
                // v5: the fill meter above only knows Control and Sprite2D rects, and a Particles2D node
                // has NO Size - so every particle quad has been reading as zero area in every round so far
                // (the third recurrence of that mistake, after prims and the rect-area regression). A
                // particle system shades `amount` quads of its own texture size, scaled, so estimate it:
                // this is the one population that can carry the plateau's multi-tap fragments and was
                // structurally invisible until now.
                int quadAmount = nowEmitting && amount.VariantType == Variant.Type.Int ? (int)amount : 0;
                Vector2 particleTex = Vector2.Zero;
                Variant particleTexture = item.Get("texture");
                if (particleTexture.VariantType == Variant.Type.Object &&
                    particleTexture.AsGodotObject() is Texture2D texture2)
                    particleTex = texture2.GetSize();
                float scaleAmount = 1f;
                Variant scaleValue = item.Get("scale_amount");
                if (scaleValue.VariantType == Variant.Type.Float || scaleValue.VariantType == Variant.Type.Int)
                    scaleAmount = (float)scaleValue;
                double particleScale2 = System.Math.Abs(item.GetGlobalTransformWithCanvas().Determinant());
                double particleArea = quadAmount * (double)particleTex.X * particleTex.Y *
                    scaleAmount * scaleAmount * particleScale2;
                if (particleArea > 0.0)
                {
                    particleFill += particleArea;
                    partHits.Add((particleArea, $"{node.Name}:{cls}/{quadAmount}x{(int)particleTex.X}x" +
                        $"{(int)particleTex.Y}sa{scaleAmount:F2}"));
                }
                // A particle system's pixels are shaded by the material on its DRAW PASS, not by
                // CanvasItem.Material, so the leaf walk cannot see them.
                for (int pass = 1; pass <= 3; pass++)
                {
                    Variant materialValue = item.Get($"draw_pass_{pass}");
                    if (materialValue.VariantType != Variant.Type.Object)
                        continue;
                    GodotObject material = materialValue.AsGodotObject();
                    if (material == null)
                        continue;
                    Variant shaderValue = material.Get("shader");
                    if (shaderValue.VariantType != Variant.Type.Object ||
                        shaderValue.AsGodotObject() is not Shader passShader)
                        continue;
                    passItems++;
                    string passLeaf = Leaf(passShader);
                    passLeafs.TryGetValue(passLeaf, out int seenPass);
                    passLeafs[passLeaf] = seenPass + 1;
                    if (ReadsScreen(passShader, passLeaf))
                        passScreen++;
                }
            }
            else if (cls == "MultiMeshInstance2D")
            {
                Variant resource = item.Get("multimesh");
                if (resource.VariantType == Variant.Type.Object && resource.AsGodotObject() is GodotObject mesh)
                {
                    multiMesh++;
                    multiMeshInstances += (int)mesh.Call("get_instance_count");
                }
            }
            else if (cls.IndexOf("Spine", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                spine++;
            }

            if (item.Material is not ShaderMaterial material2 || material2.Shader == null)
                continue;
            Shader shader = material2.Shader;
            string leaf = Leaf(shader);
            leafCount.TryGetValue(leaf, out int seen);
            leafCount[leaf] = seen + 1;
            double area = ScreenArea(item);
            if (area > 0.0)
            {
                leafArea.TryGetValue(leaf, out double seenArea);
                leafArea[leaf] = seenArea + area;
                if (!leafOwner.ContainsKey(leaf))
                    leafOwner[leaf] = Owner(node);
            }
            if (ReadsScreen(shader, leaf))
                screenItems++;

            // One entry per live instance: the variant is picked by the item's filter state plus the
            // material's own uniform values, so both go into the key.
            string key = $"tf={(int)item.Get("texture_filter")};mf={(int)item.Get("material_filter")};" + Values(material2, leaf);
            if (!tuples.TryGetValue(leaf, out Dictionary<string, int> bucket))
            {
                bucket = new Dictionary<string, int>();
                tuples[leaf] = bucket;
            }
            bucket.TryGetValue(key, out int hits);
            bucket[key] = hits + 1;
        }

        int shaderItems = 0;
        foreach (int count in leafCount.Values)
            shaderItems += count;
        totalArea = 0.0;
        foreach (double area in leafArea.Values)
            totalArea += area;

        PatchHelper.Log($"[ShaderParam] {why} frame={frame} ms={frameMs:F1} phase={phase} " +
            $"draws={(int)Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame)} " +
            $"prims={(long)Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame)} " +
            $"objs={(int)Performance.GetMonitor(Performance.Monitor.RenderTotalObjectsInFrame)} " +
            $"shader_items={shaderItems} screen={screenItems} part={particles}/{particleAmount}/{emitting} " +
            $"cpu_part={cpuParticles} dp={passItems}/{passScreen} dp_leafs={PassLeaves(passLeafs)} " +
            $"mm={multiMesh}/{multiMeshInstances} spine={spine} walked={walked} params={Dump(leafCount, tuples)}");

        // v4: the calibrated combat reading says the plateau is the SAME pixels shaded ~5.9x harder per
        // fragment, so the item that matters is the one covering the most screen - and a big-area item is
        // exactly what a count-ranked list truncates away (MaxLeaves kept the ten most numerous leaves,
        // which are the card and text sprites, not the full-screen layers). This line ranks by area.
        PatchHelper.Log($"[ShaderParamA] {why} frame={frame} phase={phase} fill={totalArea / screenArea:F2} " +
            $"pfill={particleFill / screenArea:F2} part_top={TopParts(partHits, screenArea)} " +
            $"byarea={DumpByArea(leafArea, leafCount, leafOwner, screenArea)}");
        return true;
    }

    // Screen area of a canvas item in the same units the calibration used: the item's own rect (or its
    // sprite region) times the canvas scale actually in effect.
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

    private static string Owner(Node node)
    {
        string name = node is Control control && !string.IsNullOrEmpty(control.Name)
            ? control.Name.ToString()
            : node.Name.ToString();
        Node parent = node.GetParent();
        return parent == null ? $"{node.GetClass()}:{name}" : $"{parent.Name}:{node.GetClass()}:{name}";
    }

    // Biggest particle systems by estimated shaded area, in screens, with the numbers that made them up.
    private static string TopParts(List<(double Area, string Desc)> hits, double screenArea)
    {
        if (hits.Count == 0)
            return "none";
        hits.Sort((a, b) => b.Area.CompareTo(a.Area));
        System.Text.StringBuilder text = new();
        for (int i = 0; i < System.Math.Min(3, hits.Count); i++)
        {
            if (i > 0)
                text.Append('|');
            text.Append(hits[i].Desc).Append('=').Append((hits[i].Area / screenArea).ToString("F2"));
        }
        return text.Append($" of {hits.Count} emitting").ToString();
    }

    private static string DumpByArea(Dictionary<string, double> leafArea, Dictionary<string, int> leafCount,
        Dictionary<string, string> leafOwner, double screenArea)
    {
        List<KeyValuePair<string, double>> ordered = new(leafArea);
        ordered.Sort((a, b) => b.Value.CompareTo(a.Value));
        System.Text.StringBuilder text = new();
        for (int i = 0; i < Math.Min(MaxLeaves, ordered.Count); i++)
        {
            if (i > 0)
                text.Append('|');
            string leaf = ordered[i].Key;
            leafCount.TryGetValue(leaf, out int count);
            leafOwner.TryGetValue(leaf, out string owner);
            text.Append(leaf).Append('#').Append(count).Append('#')
                .Append((ordered[i].Value / screenArea).ToString("F2")).Append("scr#").Append(owner);
        }
        string result = text.ToString();
        return result.Length > MaxLineChars ? result[..MaxLineChars] + "...trunc" : result;
    }

    private static string PassLeaves(Dictionary<string, int> leafs)
    {
        if (leafs.Count == 0)
            return "none";
        List<KeyValuePair<string, int>> ordered = new(leafs);
        ordered.Sort((a, b) => b.Value.CompareTo(a.Value));
        StringBuilder text = new();
        for (int i = 0; i < Math.Min(6, ordered.Count); i++)
        {
            if (i > 0)
                text.Append(',');
            text.Append(ordered[i].Key).Append('x').Append(ordered[i].Value);
        }
        return text.ToString();
    }

    // leaf#instances#tuple xN;tuple xN  - tuples ordered by how many instances carry them.
    private static string Dump(Dictionary<string, int> leafCount, Dictionary<string, Dictionary<string, int>> tuples)
    {
        List<KeyValuePair<string, int>> ordered = new(leafCount);
        ordered.Sort((a, b) => b.Value.CompareTo(a.Value));
        StringBuilder text = new();
        for (int i = 0; i < Math.Min(MaxLeaves, ordered.Count); i++)
        {
            string leaf = ordered[i].Key;
            if (i > 0)
                text.Append('|');
            text.Append(leaf).Append('#').Append(ordered[i].Value).Append('#');
            if (!tuples.TryGetValue(leaf, out Dictionary<string, int> bucket))
                continue;
            List<KeyValuePair<string, int>> byHits = new(bucket);
            byHits.Sort((a, b) => b.Value.CompareTo(a.Value));
            for (int t = 0; t < Math.Min(MaxTuplesPerLeaf, byHits.Count); t++)
            {
                if (t > 0)
                    text.Append(';');
                text.Append(byHits[t].Key).Append("x").Append(byHits[t].Value);
            }
            if (byHits.Count > MaxTuplesPerLeaf)
                text.Append(";+").Append(byHits.Count - MaxTuplesPerLeaf).Append("more");
        }
        string result = text.ToString();
        return result.Length > MaxLineChars ? result[..MaxLineChars] + "...trunc" : result;
    }

    private static string Values(ShaderMaterial material, string leaf)
    {
        List<string> parts = new();
        foreach (string name in Uniforms(material.Shader, leaf))
        {
            Variant value = material.Get($"shader_parameter/{name}");
            if (value.VariantType == Variant.Type.Nil)
                continue;
            string text = value.ToString().Replace('\n', ' ');
            if (text.Length > MaxValueChars)
                text = text[..MaxValueChars];
            parts.Add($"{name}={text}");
            if (parts.Count == MaxParamsPerLeaf)
                break;
        }
        return parts.Count == 0 ? "-" : string.Join(";", parts);
    }

    // Declared uniforms of a shader, in source order, samplers excluded (their values are texture
    // objects, which say nothing about cost but would dominate the line).
    private static string[] Uniforms(Shader shader, string leaf)
    {
        if (shader == null)
            return Array.Empty<string>();
        if (UniformCache.TryGetValue(shader, out string[] cached))
            return cached;
        List<string> names = new();
        try
        {
            string code = shader.GetCode() ?? string.Empty;
            foreach (Match match in UniformDecl.Matches(code))
            {
                string type = match.Groups["type"].Value;
                if (type.Contains("sampler", StringComparison.OrdinalIgnoreCase))
                    continue;
                names.Add(match.Groups["name"].Value);
            }
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[ShaderParam] uniform scan failed for {leaf}: {exception.Message}");
        }
        string[] array = names.ToArray();
        UniformCache[shader] = array;
        return array;
    }

    // Screen reads come in two spellings: the hint on a uniform, or the deprecated SCREEN_TEXTURE
    // built-in. Either one makes the Forward Mobile renderer copy the whole screen at that point of
    // the draw order.
    private static bool ReadsScreen(Shader shader, string leaf)
    {
        if (ScreenReaderCache.TryGetValue(shader, out bool cached))
            return cached;
        bool reads = false;
        try
        {
            string code = shader.GetCode() ?? string.Empty;
            reads = code.Contains("hint_screen_texture", StringComparison.OrdinalIgnoreCase) ||
                code.Contains("SCREEN_TEXTURE", StringComparison.Ordinal);
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[ShaderParam] GetCode failed for {leaf}: {exception.Message}");
        }
        ScreenReaderCache[shader] = reads;
        return reads;
    }

    private static string Leaf(Shader shader)
    {
        string path = shader.ResourcePath.ToString();
        if (string.IsNullOrEmpty(path))
            return "(embedded)";
        int slash = path.LastIndexOf('/');
        return path[(slash + 1)..];
    }
}
