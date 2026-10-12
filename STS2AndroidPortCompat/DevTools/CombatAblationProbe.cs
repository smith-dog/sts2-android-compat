using System;
using System.Collections.Generic;
using Godot;
using HarmonyLib;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// TASK-051, diagnostics-only (DevTools/** is not compiled into the stable flavour).
//
// Ablate ONE drawing knob at a time inside the live fight and price it with the same units the combat
// readout already uses (gpu ms/frame from the viewport render-time query, frame interval, draws, prims),
// so a heavy encounter can be attributed to a named node instead of "this fight is heavy".
//
// Why this exists after the menu ladder (F419-F424): mounting the extracted creature scenes on the main
// menu proved the draw happens (visible_canvas 66->226) yet measured gpu=9.32/11.30 ms - the menu floor -
// while the fight itself runs at gpu=29.46-48.63 ms (F411). The cost needs the combat composition, so the
// ladder has to run there. Extracting Spine creature scenes additionally aborted the process (JVM fatal
// after the scene's own embedded _ready raced its async skeleton load), which the menu must never touch
// again; ablating a node that is already alive and already loaded has no such surface.
//
// Gate: preload_diag_combat_ablate = "" (off, default) | "<filter>" (match substring on the C# script type
// name, the native class name, or the node's own texture resource path; e.g. "decimillipede") - append
// "+spine" to also run the knob that hides the whole SpineSprite. That last one blanks the monster for
// 6 s, i.e. it can cost him the fight, so it is opt-in by design and the other knobs stay cosmetic.
//
// Knob order is randomized (fixed seed) with extra baseline blocks interleaved, because the fight is not a
// steady state: the encounter itself changes what is on screen between blocks, so an unrandomized order
// would attribute that drift to whichever knob ran first.
//
// Safety contract: every mutation is recorded as (node, property, original) and written back before the
// next block, on abort, and on room change. Nothing here persists to disk and nothing edits settings.
public static class CombatAblationProbe
{
    private const string AblateKey = "preload_diag_combat_ablate";
    private const double BlockMs = 6000.0;
    private const double RestoreGapMs = 700.0;
    private const double WaitForAnchorsMaxSec = 180.0;
    private const int BlocksPerKnob = 2;
    private const int BaselineBlocks = 3;
    private const int PlanSeed = 20261012;
    private const int MaxNamedMatches = 6;

    private sealed class Restoration
    {
        public Restoration(Node node, string property, Variant original)
        {
            Node = node;
            Property = property;
            Original = original;
        }

        public Node Node { get; }
        public string Property { get; }
        public Variant Original { get; }
    }

    private sealed class Knob
    {
        public Knob(string name, string kind)
        {
            Name = name;
            Kind = kind;
        }

        public string Name { get; }

        // particles | slots | screen_readers | visuals - decides which property gets ablated.
        public string Kind { get; }
        public List<Node> Matches = new List<Node>();
    }

    private static SceneTree _tree;
    private static Node _room;

    // Match targets are looked for under the combat room; if the room holds none of them (the visuals can be
    // parented above the room node), the walk falls back to the tree root so one fight is not wasted. The
    // fallback is logged, because ablating from the root can also reach UI nodes.
    private static Node _walkRoot;
    private static string _filter = "";
    private static bool _spineKnobAllowed;
    private static bool _running;
    private static Rid _measureViewport;
    private static bool _measuring;
    private static readonly List<Restoration> Pending = new List<Restoration>();

    public static void Apply(Harmony harmony)
    {
        string spec = AndroidSettingsBridge.GetString(AblateKey, "");
        if (string.IsNullOrWhiteSpace(spec))
            return;
        var roomType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom");
        if (roomType == null)
        {
            PatchHelper.Log($"{nameof(CombatAblationProbe)}: NCombatRoom not found, ladder not armed.");
            return;
        }
        PatchHelper.Patch(harmony, roomType, "_Ready",
            postfix: PatchHelper.Method(typeof(CombatAblationProbe), nameof(CombatRoomReadyPostfix)));
        PatchHelper.Log($"{nameof(CombatAblationProbe)}: armed on NCombatRoom._Ready, {AblateKey}=\"{spec}\"");
    }

    private static void CombatRoomReadyPostfix(Node __instance)
    {
        if (__instance == null || _running)
            return;
        _ = RunRoomAsync(__instance);
    }

    private static async System.Threading.Tasks.Task RunRoomAsync(Node room)
    {
        _running = true;
        try
        {
            _tree = room.GetTree();
            _room = room;
            _walkRoot = room;
            string spec = AndroidSettingsBridge.GetString(AblateKey, "");
            _spineKnobAllowed = spec.Contains("+spine", StringComparison.OrdinalIgnoreCase);
            _filter = spec.Split('+')[0].Trim();
            if (_tree == null || string.IsNullOrEmpty(_filter))
            {
                Stop("no-tree-or-filter");
                return;
            }

            List<Knob> knobs = await WaitForKnobsAsync();
            if (knobs == null)
            {
                Stop("room_gone_while_waiting");
                return;
            }
            knobs.RemoveAll(knob => knob.Matches.Count == 0);
            if (knobs.Count == 0)
            {
                PatchHelper.Log($"[VfxAblate] no live node matched \"{_filter}\" in this room, no ladder. " +
                                $"seen={DescribeRoom()}");
                Stop("nothing_matched");
                return;
            }

            EnableRenderTimeMeasurement();
            PatchHelper.Log($"[VfxAblate] start room={room.GetType().Name} filter={_filter} " +
                            $"knobs={knobs.Count} block_ms={BlockMs:F0} seed={PlanSeed} spine_knob={_spineKnobAllowed}");
            foreach (Knob knob in knobs)
                PatchHelper.Log($"[VfxAblate] plan knob={knob.Name} kind={knob.Kind} matches={knob.Matches.Count} " +
                                $"nodes={DescribeNodes(knob.Matches)}");

            foreach (int index in BuildPlan(knobs.Count))
            {
                if (!GodotObject.IsInstanceValid(_room))
                {
                    PatchHelper.Log("[VfxAblate] room gone, ladder stopped early.");
                    break;
                }
                Knob knob = index < 0 ? null : knobs[index];
                await RunBlockAsync(knob);
            }
            Stop("completed");
        }
        catch (Exception exception)
        {
            RestoreAll();
            PatchHelper.Log($"[VfxAblate] ladder failed: {exception.GetType().Name} {exception.Message}");
            _running = false;
        }
    }

    // Re-resolved per block: the fight spawns and frees particle nodes continuously, so a match list taken
    // once at the start would silently stop covering the systems that matter.
    private static async System.Threading.Tasks.Task<List<Knob>> WaitForKnobsAsync()
    {
        double start = Time.GetTicksMsec();
        double deadline = start + WaitForAnchorsMaxSec * 1000.0;
        bool widened = false;
        while (true)
        {
            await _tree.ToSignal(_tree, SceneTree.SignalName.ProcessFrame);
            if (!GodotObject.IsInstanceValid(_room))
                return null;
            List<Knob> knobs = BuildKnobs();
            if (AnyMatch(knobs))
                return knobs;
            // The room may simply not be the parent of the visuals. Give it 10 s to build, then check the
            // tree root once and stay there only if that is where the matches actually live.
            if (!widened && Time.GetTicksMsec() > start + 10000.0)
            {
                widened = true;
                _walkRoot = _tree.Root;
                List<Knob> wide = BuildKnobs();
                if (AnyMatch(wide))
                {
                    PatchHelper.Log("[VfxAblate] no match under NCombatRoom after 10s, widened the walk to the " +
                                    "tree root (ablating from there can also reach UI items).");
                    return wide;
                }
                _walkRoot = _room;
            }
            if (Time.GetTicksMsec() >= deadline)
                return knobs;
        }
    }

    private static bool AnyMatch(List<Knob> knobs)
    {
        foreach (Knob knob in knobs)
        {
            if (knob.Matches.Count > 0)
                return true;
        }
        return false;
    }

    private static List<Knob> BuildKnobs()
    {
        var particles = new Knob("particles_off", "particles");
        var slots = new Knob("slot_nodes_hidden", "slots");
        var readers = new Knob("screen_readers_hidden", "screen_readers");
        var visuals = new Knob("spine_visuals_hidden", "visuals");

        List<Node> anchors = FindAnchors();
        HashSet<Node> visualsRoots = new HashSet<Node>(anchors);
        foreach (Node anchor in anchors)
        {
            Node root = VisualRootOf(anchor);
            if (root != null)
                visualsRoots.Add(root);
        }

        foreach (Node node in Descendants(_walkRoot))
        {
            if (IsParticles(node) && (MatchesFilter(node) || InsideAny(node, visualsRoots)))
                particles.Matches.Add(node);
            if (node.GetClass().IndexOf("SpineSlot", StringComparison.OrdinalIgnoreCase) >= 0 && InsideAny(node, visualsRoots))
                slots.Matches.Add(node);
            if (_spineKnobAllowed && visualsRoots.Contains(node))
                visuals.Matches.Add(node);
            if (node is CanvasItem canvasItem && IsScreenReader(canvasItem))
                readers.Matches.Add(canvasItem);
        }
        return new List<Knob> { particles, slots, readers, visuals };
    }

    private static List<Node> FindAnchors()
    {
        var found = new List<Node>();
        foreach (Node node in Descendants(_walkRoot))
        {
            if (MatchesFilter(node))
                found.Add(node);
        }
        return found;
    }

    private static bool MatchesFilter(Node node)
    {
        if (string.IsNullOrEmpty(_filter))
            return false;
        if (node.GetType().Name.IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0)
            return true;
        if (node.GetClass().IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0)
            return true;
        return TexturePath(node).IndexOf(_filter, StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static string TexturePath(Node node)
    {
        try
        {
            Variant texture = node.Get("texture");
            if (texture.VariantType != Variant.Type.Object)
                return "";
            GodotObject source = texture.AsGodotObject();
            return source is Resource resource ? resource.ResourcePath.ToString() : "";
        }
        catch
        {
            return "";
        }
    }

    // The SpineSprite that draws this anchor's skeleton, or the anchor's own parent when the anchor is not
    // inside a spine scene at all.
    private static Node VisualRootOf(Node node)
    {
        Node current = node;
        while (current != null && GodotObject.IsInstanceValid(current) && !ReferenceEquals(current, _walkRoot))
        {
            if (current.GetClass().IndexOf("Spine", StringComparison.OrdinalIgnoreCase) >= 0)
                return current;
            current = current.GetParent();
        }
        return node.GetParent();
    }

    private static bool InsideAny(Node node, HashSet<Node> roots)
    {
        Node current = node.GetParent();
        while (current != null && GodotObject.IsInstanceValid(current))
        {
            if (roots.Contains(current))
                return true;
            if (ReferenceEquals(current, _walkRoot))
                return false;
            current = current.GetParent();
        }
        return false;
    }

    private static bool IsParticles(Node node) => node.GetClass().EndsWith("Particles2D", StringComparison.Ordinal);

    // A CanvasItem whose own material runs a shader that reads the framebuffer: the classic per-pixel bill,
    // and it is invisible to draw/primitive counts because the cost is taps, not geometry.
    private static bool IsScreenReader(CanvasItem item)
    {
        try
        {
            if (!(item.Material is ShaderMaterial shaderMaterial) || shaderMaterial.Shader == null)
                return false;
            string path = shaderMaterial.Shader.ResourcePath.ToString();
            return path.IndexOf("screen", StringComparison.OrdinalIgnoreCase) >= 0
                   || path.IndexOf("distortion", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch
        {
            return false;
        }
    }

    private static IEnumerable<Node> Descendants(Node root)
    {
        if (root == null || !GodotObject.IsInstanceValid(root))
            yield break;
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            Node node = stack.Pop();
            foreach (Node child in node.GetChildren())
            {
                yield return child;
                stack.Push(child);
            }
        }
    }

    private static List<int> BuildPlan(int knobs)
    {
        var indices = new List<int>();
        for (int i = 0; i < BaselineBlocks; i++)
            indices.Add(-1);
        for (int k = 0; k < knobs; k++)
            for (int repeat = 0; repeat < BlocksPerKnob; repeat++)
                indices.Add(k);
        var random = new Random(PlanSeed);
        for (int i = indices.Count - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (indices[i], indices[j]) = (indices[j], indices[i]);
        }
        return indices;
    }

    private static async System.Threading.Tasks.Task RunBlockAsync(Knob knob)
    {
        List<Node> targets = knob == null ? new List<Node>() : RebuildMatches(knob);
        int ablated = knob == null ? 0 : Apply(knob, targets);
        string label = knob == null ? "BASELINE" : knob.Name;
        PatchHelper.Log($"[VfxAblate] begin \"{label}\" matched={(knob == null ? 0 : targets.Count)} ablated={ablated}");

        double start = Time.GetTicksMsec();
        double previousTick = start;
        double sumMs = 0.0, maxMs = 0.0, sumGpu = 0.0, maxGpu = 0.0, sumCpuRender = 0.0;
        int frames = 0, samples = 0;
        while (true)
        {
            await _tree.ToSignal(_tree, SceneTree.SignalName.ProcessFrame);
            double now = Time.GetTicksMsec();
            if (now - start >= BlockMs)
                break;
            double frameMs = now - previousTick;
            previousTick = now;
            sumMs += frameMs;
            if (frameMs > maxMs)
                maxMs = frameMs;
            frames++;
            (double gpu, double cpu, bool ok) = ReadRenderTimes();
            if (ok)
            {
                sumGpu += gpu;
                sumCpuRender += cpu;
                if (gpu > maxGpu)
                    maxGpu = gpu;
                samples++;
            }
        }

        double gpuAvg = samples > 0 ? sumGpu / samples : -1.0;
        double frameAvg = frames > 0 ? sumMs / frames : 0.0;
        PatchHelper.Log($"[VfxAblate] block \"{label}\" frames={frames} wall_ms={Time.GetTicksMsec() - start:F0} " +
                        $"matched={(knob == null ? 0 : targets.Count)} ablated={ablated} restored={Pending.Count} " +
                        $"frame_avg_ms={frameAvg:F2} frame_max_ms={maxMs:F1} " +
                        $"gpu_avg_ms={gpuAvg:F2} gpu_max_ms={maxGpu:F2} render_cpu_avg_ms={(samples > 0 ? sumCpuRender / samples : -1):F2} " +
                        $"draws={Monitor(Performance.Monitor.RenderTotalDrawCallsInFrame)} prims={Monitor(Performance.Monitor.RenderTotalPrimitivesInFrame)}");
        // The cross-check that this block really drew less: without it a flat reading could equally mean
        // "the knob is cheap" or "the knob never took effect".
        try
        {
            VfxTreeScanProbe.ScanAndLog("ablate_" + label, frames, frameAvg, gpuAvg, _room.GetType().Name, _tree);
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[VfxAblate] scan failed: {exception.GetType().Name} {exception.Message}");
        }

        int restored = RestoreAll();
        PatchHelper.Log($"[VfxAblate] end \"{label}\" restored={restored}");
        await DelayAsync(RestoreGapMs);
    }

    // Re-resolve the same knob right before it is applied so a match list cannot go stale mid-fight.
    private static List<Node> RebuildMatches(Knob knob)
    {
        foreach (Knob fresh in BuildKnobs())
        {
            if (fresh.Kind == knob.Kind)
                return fresh.Matches;
        }
        return new List<Node>();
    }

    private static int Apply(Knob knob, List<Node> targets)
    {
        int touched = 0;
        foreach (Node node in targets)
        {
            if (!GodotObject.IsInstanceValid(node))
                continue;
            try
            {
                switch (knob.Kind)
                {
                    case "particles":
                        Variant amount = node.Get("amount");
                        if (amount.VariantType != Variant.Type.Int)
                            break;
                        Pending.Add(new Restoration(node, "amount", amount));
                        node.Set("amount", 0);
                        touched++;
                        break;
                    case "slots":
                    case "visuals":
                    case "screen_readers":
                        if (!(node is CanvasItem canvasItem) || !canvasItem.Visible)
                            break;
                        Pending.Add(new Restoration(node, "visible", canvasItem.Visible));
                        canvasItem.Visible = false;
                        touched++;
                        break;
                }
            }
            catch (Exception exception)
            {
                PatchHelper.Log($"[VfxAblate] apply failed on {node.GetName()} ({node.GetClass()}): " +
                                $"{exception.GetType().Name} {exception.Message}");
            }
        }
        return touched;
    }

    private static int RestoreAll()
    {
        int restored = 0;
        for (int i = Pending.Count - 1; i >= 0; i--)
        {
            Restoration entry = Pending[i];
            Pending.RemoveAt(i);
            if (!GodotObject.IsInstanceValid(entry.Node))
                continue;
            try
            {
                entry.Node.Set(entry.Property, entry.Original);
                restored++;
            }
            catch
            {
                // A property the engine refuses to write back is reported by the next block's scan.
            }
        }
        return restored;
    }

    private static string DescribeNodes(List<Node> nodes)
    {
        var parts = new List<string>();
        for (int i = 0; i < nodes.Count && i < MaxNamedMatches; i++)
        {
            Node node = nodes[i];
            string texture = TexturePath(node);
            if (texture.Length > 0)
                texture = "@" + System.IO.Path.GetFileNameWithoutExtension(texture);
            parts.Add($"{node.GetName()}:{node.GetType().Name}/{node.GetClass()}{texture}");
        }
        string suffix = nodes.Count > MaxNamedMatches ? $"...+{nodes.Count - MaxNamedMatches}" : "";
        return string.Join("|", parts) + suffix;
    }

    private static string DescribeRoom()
    {
        int nodes = 0, particles = 0, spineSlots = 0;
        foreach (Node node in Descendants(_walkRoot))
        {
            nodes++;
            if (IsParticles(node))
                particles++;
            if (node.GetClass().IndexOf("SpineSlot", StringComparison.OrdinalIgnoreCase) >= 0)
                spineSlots++;
        }
        return $"room_nodes={nodes} particles={particles} spine_slots={spineSlots}";
    }

    private static async System.Threading.Tasks.Task DelayAsync(double ms)
    {
        double until = Time.GetTicksMsec() + ms;
        while (Time.GetTicksMsec() < until)
            await _tree.ToSignal(_tree, SceneTree.SignalName.ProcessFrame);
    }

    private static (double Gpu, double Cpu, bool Ok) ReadRenderTimes()
    {
        if (_measureViewport.Id == 0UL)
            return (-1.0, -1.0, false);
        try
        {
            double gpu = RenderingServer.Singleton.ViewportGetMeasuredRenderTimeGpu(_measureViewport);
            double cpu = RenderingServer.Singleton.ViewportGetMeasuredRenderTimeCpu(_measureViewport);
            return gpu < 0.0 ? (-1.0, -1.0, false) : (gpu, cpu, true);
        }
        catch
        {
            return (-1.0, -1.0, false);
        }
    }

    private static void EnableRenderTimeMeasurement()
    {
        try
        {
            Window window = _tree?.Root;
            if (window == null)
                return;
            _measureViewport = window.GetViewportRid();
            RenderingServer.Singleton.ViewportSetMeasureRenderTime(_measureViewport, true);
            _measuring = true;
            PatchHelper.Log($"[VfxAblate] render-time measurement enabled viewport={_measureViewport.Id} " +
                            "(absolute ms include the timestamp-query overhead; compare blocks within this fight only)");
        }
        catch (Exception exception)
        {
            _measureViewport = default;
            PatchHelper.Log($"[VfxAblate] measurement enable failed: {exception.GetType().Name} {exception.Message}");
        }
    }

    private static string Monitor(Performance.Monitor id)
    {
        try
        {
            return Performance.GetMonitor(id).ToString("F0");
        }
        catch
        {
            return "n/a";
        }
    }

    private static void Stop(string reason)
    {
        int restored = RestoreAll();
        if (_measuring && _measureViewport.Id != 0UL)
        {
            try
            {
                RenderingServer.Singleton.ViewportSetMeasureRenderTime(_measureViewport, false);
            }
            catch
            {
                // A leftover flag only costs the rest of this session some measurement overhead.
            }
        }
        _measuring = false;
        _running = false;
        PatchHelper.Log($"[VfxAblate] done reason={reason} restored={restored} t={Time.GetTicksMsec()}");
    }
}
