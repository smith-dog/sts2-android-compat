using System;
using System.Collections.Generic;
using System.Text;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// Slow-frame attribution for render-side hitches: a frame can be GPU-saturated (locked gpu ms,
// unchanged draws/prims, full clock) with no engine metric naming the cause, and the only state
// that differs from its neighbours is which VFX nodes and shaders are alive AND VISIBLE in the
// tree. The first version counted materials on hidden nodes too and could not separate the room's
// permanent (hidden) RadialBlur from an active pass; only visible-in-tree entries render, so only
// those are reported. Read-only, throttled.
public static class VfxTreeScanProbe
{
    private const ulong MinIntervalMs = 3000UL;
    public const int PeriodicEveryFrames = 120;

    private static ulong _lastLogMs;
    private static bool _overdrawDecisionMade;

    // Captures the ACTUAL frame the GPU choked on: no adb screencap timing races, no overdraw
    // debug mode needed. Capped and throttled; each capture costs a GPU->CPU readback (~tens of
    // ms) so it must only happen on already-slow frames.
    private const int MaxCaptures = 12;
    private const ulong CaptureIntervalMs = 5000UL;
    private static int _capturesLeft = MaxCaptures;
    private static ulong _lastCaptureMs;

    public static void ScanAndLog(string reason, int frame, double frameMs, double gpuMs, string phase, SceneTree tree)
    {
        if (!_overdrawDecisionMade)
        {
            _overdrawDecisionMade = true;
            // Overdraw debug view replaces every fragment shader with a layer-count color: a
            // persistent plateau under it indicts fill/overdraw, a disappearing one indicts shader
            // ALU cost. Diagnostics only, gated like the other diag keys.
            if (tree.Root != null && AndroidSettingsBridge.GetBool("preload_diag_overdraw", false))
            {
                RenderingServer.ViewportSetDebugDraw(tree.Root.GetViewportRid(), RenderingServer.ViewportDebugDraw.Overdraw);
                PatchHelper.Log("[VfxScan] overdraw debug draw enabled (visuals are diagnostic-only).");
            }
        }
        ulong now = Time.GetTicksMsec();
        if (_lastLogMs != 0UL && now - _lastLogMs < MinIntervalMs)
            return;
        try
        {
            Scan(tree, reason, frame, frameMs, gpuMs, phase);
            _lastLogMs = Time.GetTicksMsec();
        }
        catch (Exception exception)
        {
            // A diagnosis probe must never take the game down; a failed walk just costs us data.
            PatchHelper.Log($"[VfxScan] walk failed: {exception.Message}");
        }
        if (reason == "stall" && gpuMs > 35.0)
            TryCaptureFrame(frame, gpuMs, tree);
    }

    private static void TryCaptureFrame(int frame, double gpuMs, SceneTree tree)
    {
        if (_capturesLeft <= 0)
            return;
        ulong now = Time.GetTicksMsec();
        if (_lastCaptureMs != 0UL && now - _lastCaptureMs < CaptureIntervalMs)
            return;
        _lastCaptureMs = now;
        try
        {
            Viewport viewport = tree.Root;
            Godot.Texture2D texture = viewport.GetTexture();
            if (texture == null)
                return;
            Image image = texture.GetImage();
            if (image == null)
                return;
            string path = $"user://diag-stall-{frame}-gpu{gpuMs:F0}.png";
            image.SavePng(path);
            _capturesLeft--;
            PatchHelper.Log($"[VfxScan] stall frame captured: {path} (left={_capturesLeft}).");
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[VfxScan] capture failed: {exception.Message}");
        }
    }

    private static void Scan(SceneTree tree, string reason, int frame, double frameMs, double gpuMs, string phase)
    {
        Node root = tree.Root;
        if (root == null)
            return;
        // path -> (visible instance count, first node name that uses it)
        Dictionary<string, (int Count, string Node)> shaders = new();
        Dictionary<string, int> vfx = new();
        List<string> particles = new();
        int backBuffers = 0;
        int nodeCount = 0;
        int visibleCanvas = 0;
        int plainLights = 0;
        int shadowLights = 0;
        int occluders = 0;
        Stack<Node> stack = new();
        stack.Push(root);
        while (stack.Count > 0)
        {
            Node node = stack.Pop();
            nodeCount++;
            string typeName = node.GetType().Name;
            if (node is BackBufferCopy backBufferCopy)
            {
                if (backBufferCopy.IsVisibleInTree())
                    backBuffers++;
            }
            if (typeName.Contains("Vfx"))
            {
                vfx.TryGetValue(typeName, out int count);
                vfx[typeName] = count + 1;
            }
            // Particle emitters render through their own draw pass and mostly without a canvas
            // shader, so they are invisible to the material scan yet are the prime suspect for a
            // content-independent GPU cost that lives exactly as long as a hit effect ("持续一段
            // 时间"). Report amount/lifetime/texture/family for every visible emitter.
            if (node is GpuParticles2D gpuParticles && gpuParticles.IsVisibleInTree())
            {
                particles.Add(DescribeParticles(gpuParticles.Amount, gpuParticles.Lifetime, gpuParticles.Emitting,
                    gpuParticles.Texture?.ResourcePath, gpuParticles.Material, node));
            }
            else if (node is CpuParticles2D cpuParticles && cpuParticles.IsVisibleInTree())
            {
                particles.Add(DescribeParticles(cpuParticles.Amount, cpuParticles.Lifetime, cpuParticles.Emitting,
                    cpuParticles.Texture?.ResourcePath, cpuParticles.Material, node));
            }
            else if (typeName == "NVfxParticleSystem")
            {
                particles.Add($"wrap:{node.Get("_lifetime").AsSingle():F1}s@{node.GetParent()?.Name}");
            }
            // The engine's 2D SDF pass (occluder distance field, recomputed inside the vp_begin ->
            // Cull 2D Lights window) only runs when shadow-casting lights and occluders are both alive,
            // and its occluder loop walks every occluder of every canvas, so the counts are what decide
            // whether a stall in that window can be SDF at all.
            if (node is Light2D light && light.Enabled && light.IsVisibleInTree())
            {
                if (light.ShadowEnabled)
                    shadowLights++;
                else
                    plainLights++;
            }
            else if (node is LightOccluder2D occluder && occluder.IsVisibleInTree())
            {
                occluders++;
            }
            if (node is CanvasItem canvasItem)
            {
                // Hidden nodes (and their whole subtrees, which inherit invisibility) render
                // nothing; skipping their material state is what separates an active screen pass
                // from the room's permanent hidden effect nodes.
                if (!canvasItem.IsVisibleInTree())
                    continue;
                visibleCanvas++;
                if (canvasItem.Material is ShaderMaterial shaderMaterial && shaderMaterial.Shader != null)
                {
                    string path = shaderMaterial.Shader.ResourcePath;
                    if (string.IsNullOrEmpty(path))
                        path = "(embedded)";
                    int slash = path.LastIndexOf('/');
                    string leaf = slash >= 0 ? path[(slash + 1)..] : path;
                    shaders.TryGetValue(leaf, out var entry);
                    shaders[leaf] = (entry.Count + 1, entry.Node ?? canvasItem.Name);
                }
            }
            int childCount = node.GetChildCount();
            for (int i = 0; i < childCount; i++)
                stack.Push(node.GetChild(i));
        }
        // Renderer state comes right after the timing fields: in combat the shader/vfx/parts
        // lists alone exceed logcat's line limit and used to truncate this section away.
        PatchHelper.Log($"[VfxScan] {reason} frame={frame} ms={frameMs:F0} gpu={gpuMs:F1} phase={phase} {RendererState(tree)} lights={plainLights}+{shadowLights}sh occluders={occluders} nodes={nodeCount} visible_canvas={visibleCanvas} bbc_visible={backBuffers} shaders={Format(shaders)} vfx={Format(vfx)} parts={string.Join("|", particles)}.");
    }

    // State the tree walk cannot see: 3D object count, texture/buffer memory (streaming thrash
    // inflates GPU wall time without touching draws/prims), viewport MSAA toggles, and the active
    // camera transform (zoom/pan multiplies sprite screen coverage on the tiled renderer).
    private static string RendererState(SceneTree tree)
    {
        try
        {
            double objects = Performance.GetMonitor(Performance.Monitor.RenderTotalObjectsInFrame);
            double texMem = Performance.GetMonitor(Performance.Monitor.RenderTextureMemUsed);
            double bufMem = Performance.GetMonitor(Performance.Monitor.RenderBufferMemUsed);
            Viewport viewport = tree.Root;
            string msaa = $"{viewport.Get("msaa_2d")}/{viewport.Get("msaa_3d")}";
            Camera2D camera = viewport.GetCamera2D();
            string cameraState = camera == null
                ? "none"
                : $"{camera.GlobalPosition.X:F0},{camera.GlobalPosition.Y:F0} zoom={camera.Zoom.X:F2}";
            return $"objs={objects:F0} texmem={texMem / 1048576.0:F0}MB bufmem={bufMem / 1048576.0:F0}MB msaa={msaa} cam={cameraState}";
        }
        catch (Exception exception)
        {
            return $"renderer_state_failed:{exception.Message}";
        }
    }

    private static string DescribeParticles(int amount, double lifetime, bool emitting, string texture, Material material, Node node)
    {
        string textureLeaf = string.IsNullOrEmpty(texture) ? "-" : texture[(texture.LastIndexOf('/') + 1)..];
        string shaderLeaf = "-";
        if (material is ShaderMaterial shaderMaterial && shaderMaterial.Shader != null)
        {
            string path = shaderMaterial.Shader.ResourcePath;
            shaderLeaf = string.IsNullOrEmpty(path) ? "(embedded)" : path[(path.LastIndexOf('/') + 1)..];
        }
        else if (material != null)
        {
            shaderLeaf = material.GetType().Name;
        }
        string family = node.GetParent()?.Name ?? "-";
        string state = emitting ? "E" : "e";
        return $"{node.GetType().Name[..2].ToUpperInvariant()}:{amount}x{lifetime:F1}s{state}@{textureLeaf}@{shaderLeaf}@{family}";
    }

    private static string Format(Dictionary<string, (int Count, string Node)> entries)
    {
        if (entries.Count == 0)
            return "none";
        List<string> parts = new(entries.Count);
        foreach (KeyValuePair<string, (int Count, string Node)> entry in entries)
            parts.Add($"{entry.Key}x{entry.Value.Count}@{entry.Value.Node}");
        parts.Sort(StringComparer.Ordinal);
        return string.Join(",", parts);
    }

    private static string Format(Dictionary<string, int> entries)
    {
        if (entries.Count == 0)
            return "none";
        List<string> parts = new(entries.Count);
        foreach (KeyValuePair<string, int> entry in entries)
            parts.Add($"{entry.Key}x{entry.Value}");
        parts.Sort(StringComparer.Ordinal);
        return string.Join(",", parts);
    }
}
