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
// The knobs: CPU/GPU particle amount=0; GPU process-material collision_mode=0 for EVERY GPU system in the
// room; CPU-particle collision_mode=0 as its own knob - CPU particles keep collision on the NODE, so a
// GPU-only census proves nothing about them and the feelers are CPU systems; SpineSlot nodes hidden;
// screen-reading-shader items hidden; and per owning creature either the sprite hidden (default, behind
// +spine) or only its animation frozen (+lean), plus an all-roots freeze block outside lean mode. The census
// line runs in every mode and prints collision_mode for both families, so "do the feelers collide?" is
// answered from a number, not from which valve happens to be installed (vfx_particle_rigid_off rewrites only
// NVfxParticleSystem._Ready, and that is a GPU-side lever anyway).
//
// Units, so this is not compared against the wrong baseline: gpu_avg_ms here is a block MEAN from the
// viewport render-time query, while the 29.46-48.63 ms in F411 were per-frame STALL readings. The
// comparable quantity for both is "does the frame make the 16.67 ms vsync deadline": a mean of 19 ms is
// already a 33 ms frame regime, a mean of 14.4 ms is a 16.7 ms regime.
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
    private const int MaxVisualGroups = 6;

    // The freeze knob has to find a property on a native module class we have no compile-time binding for,
    // so it tries these in order and reports which one took. fps/time_scale stop only the skeleton's own
    // animation while leaving the node drawing; process_mode is the last resort because it also freezes
    // child nodes (inherited), which is a different measurement.
    private static readonly string[] FreezeProperties = { "fps", "time_scale" };
    private static string _freezeMethod = "none";

    private sealed class Restoration
    {
        public Restoration(Node node, string property, Variant original, bool viaMethod = false)
        {
            Node = node;
            Property = property;
            Original = original;
            ViaMethod = viaMethod;
        }

        public Node Node { get; }
        public string Property { get; }
        public Variant Original { get; }

        // SpineSprite exposes some of its levers only as methods (set_time_scale), and writing them as if
        // they were properties would throw at restore time - i.e. the node would stay frozen after the block.
        public bool ViaMethod { get; }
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

        // Census only: every GPU particle system in the room, so "is there an unpatched collision surface
        // here" is answered from the log instead of inferred from which block happened to be cheap.
        public List<Node> AllGpuInRoom = new List<Node>();
    }

    private static SceneTree _tree;
    private static Node _room;

    // Match targets are looked for under the combat room; if the room holds none of them (the visuals can be
    // parented above the room node), the walk falls back to the tree root so one fight is not wasted. The
    // fallback is logged, because ablating from the root can also reach UI nodes.
    private static Node _walkRoot;
    private static string _filter = "";
    private static bool _spineKnobAllowed;

    // "+lean" in the gate value drops the families this fight already answered (CPU-particle amount, GPU
    // collision - which had nothing to ablate - , slot visibility, screen readers) so one fight spends its
    // 90 seconds on the question still open: is the skeleton cost linear per creature, and is it vertex
    // regeneration or per-draw submission.
    private static bool _lean;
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
            _lean = spec.Contains("+lean", StringComparison.OrdinalIgnoreCase);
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
                            $"knobs={knobs.Count} block_ms={BlockMs:F0} seed={PlanSeed} spine_knob={_spineKnobAllowed} lean={_lean}");
            foreach (Knob knob in knobs)
                PatchHelper.Log($"[VfxAblate] plan knob={knob.Name} kind={knob.Kind} matches={knob.Matches.Count} " +
                                $"nodes={DescribeNodes(knob.Matches)}");
            LogCollisionCensus();
            LogSpineProperties(knobs);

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
        var collision = new Knob("gpu_collision_off", "collision");
        var cpuCollision = new Knob("cpu_particles_collision_off", "cpu_collision");
        var slots = new Knob("slot_nodes_hidden", "slots");
        var readers = new Knob("screen_readers_hidden", "screen_readers");
        var frozen = new Knob("spine_anim_frozen", "freeze");
        var perGroup = new Dictionary<string, Knob>(StringComparer.Ordinal);

        // Only the Spine ancestor of each anchor, never the anchor itself: the coarse "hide the body" knob has
        // to mean "hide the skeleton draws", not "hide every node the filter happened to name".
        var visualsRoots = new HashSet<Node>();
        foreach (Node anchor in FindAnchors())
        {
            Node root = VisualRootOf(anchor);
            if (root != null && IsSpineSprite(root))
                visualsRoots.Add(root);
        }

        // One knob per owning creature, so "whose motion pays" is answerable instead of "the centipede pays".
        // In lean mode these freeze the animation (nothing is hidden); outside lean they hide the sprite,
        // which blanks part of the monster for 6 s and therefore stays behind the +spine opt-in.
        bool groupHides = !_lean;
        if (!groupHides || _spineKnobAllowed)
        {
            foreach (Node root in visualsRoots)
            {
                // Group by the owner node, which is what makes the label mean something: the SpineSprite of a
                // centipede segment is called "Visuals" and its parent is the creature visuals node.
                string group = root.GetParent()?.GetName().ToString() ?? root.GetName().ToString();
                if (!perGroup.TryGetValue(group, out Knob knob))
                {
                    if (perGroup.Count >= MaxVisualGroups)
                    {
                        PatchHelper.Log($"[VfxAblate] visual groups capped at {MaxVisualGroups}, group {group} not ladderred.");
                        continue;
                    }
                    knob = groupHides ? new Knob($"spine_off_{group}", "visuals") : new Knob($"spine_freeze_{group}", "freeze");
                    perGroup[group] = knob;
                }
                knob.Matches.Add(root);
            }
        }
        if (!_lean)
        {
            foreach (Node root in visualsRoots)
                frozen.Matches.Add(root);
        }

        foreach (Node node in Descendants(_walkRoot))
        {
            if (IsParticles(node) && (MatchesFilter(node) || InsideAny(node, visualsRoots)))
            {
                particles.Matches.Add(node);
                if (node.GetClass().StartsWith("GPUParticles", StringComparison.OrdinalIgnoreCase))
                    collision.Matches.Add(node);
            }
            if (node.GetClass().StartsWith("GPUParticles", StringComparison.OrdinalIgnoreCase))
                collision.AllGpuInRoom.Add(node);
            // CPU particles keep collision on the NODE, not on a process material, so a GPU-only census reads
            // zero and proves nothing about them. This is the feeler question asked directly.
            if (IsParticles(node) && !node.GetClass().StartsWith("GPUParticles", StringComparison.OrdinalIgnoreCase)
                && ReadNumericProp(node, "collision_mode") > 0.0)
                cpuCollision.Matches.Add(node);
            if (node.GetClass().IndexOf("SpineSlot", StringComparison.OrdinalIgnoreCase) >= 0 && InsideAny(node, visualsRoots))
                slots.Matches.Add(node);
            if (node is CanvasItem canvasItem && IsScreenReader(canvasItem))
                readers.Matches.Add(canvasItem);
        }
        // The collision question is not scoped to the creature: the slime case was ONE system somewhere in
        // the frame arming a whole-frame cost, so this knob takes every GPU system in the room.
        foreach (Node gpu in collision.AllGpuInRoom)
        {
            if (!collision.Matches.Contains(gpu))
                collision.Matches.Add(gpu);
        }

        var knobs = new List<Knob>();
        if (!_lean)
            knobs.AddRange(new[] { particles, collision, slots, readers });
        knobs.Add(cpuCollision);
        foreach (Knob knob in perGroup.Values)
            knobs.Add(knob);
        knobs.Add(frozen);
        return knobs;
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
    // inside a spine scene at all. "Spine" alone is not enough: SpineBoneNode/SpineSlotNode also match it, and
    // the round that measured them proved hiding a bone node changes nothing at all (draws and primitives
    // identical to baseline), so treating one as a drawing root would price a node that draws nothing.
    private static Node VisualRootOf(Node node)
    {
        Node current = node;
        while (current != null && GodotObject.IsInstanceValid(current) && !ReferenceEquals(current, _walkRoot))
        {
            if (IsSpineSprite(current))
                return current;
            current = current.GetParent();
        }
        return node.GetParent();
    }

    private static bool IsSpineSprite(Node node) => node.GetClass().IndexOf("SpineSprite", StringComparison.OrdinalIgnoreCase) >= 0;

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
        _freezeMethod = "none";
        int ablated = knob == null ? 0 : Apply(knob, targets);
        string label = knob == null ? "BASELINE" : knob.Name;
        PatchHelper.Log($"[VfxAblate] begin \"{label}\" matched={(knob == null ? 0 : targets.Count)} ablated={ablated}");

        double start = Time.GetTicksMsec();
        double previousTick = start;
        double sumMs = 0.0, maxMs = 0.0, sumGpu = 0.0, maxGpu = 0.0, sumCpuRender = 0.0;
        double sumDraws = 0.0, sumPrims = 0.0;
        int frames = 0, samples = 0, counterSamples = 0;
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
            // Averaged on purpose: the first round sampled these once at block end, and every block - hid
            // 71 draws or hid nothing at all - reported draws=725, so a snapshot cannot discriminate.
            try
            {
                sumDraws += Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame);
                sumPrims += Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame);
                counterSamples++;
            }
            catch
            {
                // A missing counter only costs this block its draws/prims average, not its frame numbers.
            }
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
                        $"matched={(knob == null ? 0 : targets.Count)} ablated={ablated} restored={Pending.Count} frozen_via={_freezeMethod} " +
                        $"frame_avg_ms={frameAvg:F2} frame_max_ms={maxMs:F1} " +
                        $"gpu_avg_ms={gpuAvg:F2} gpu_max_ms={maxGpu:F2} render_cpu_avg_ms={(samples > 0 ? sumCpuRender / samples : -1):F2} " +
                        $"draws_avg={(counterSamples > 0 ? sumDraws / counterSamples : -1):F1} prims_avg={(counterSamples > 0 ? sumPrims / counterSamples : -1):F0} counters={counterSamples}/{frames}");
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
    // Matched by name, not kind: the per-segment knobs share the "visuals" kind.
    private static List<Node> RebuildMatches(Knob knob)
    {
        foreach (Knob fresh in BuildKnobs())
        {
            if (fresh.Name == knob.Name)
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
                    case "freeze":
                        if (FreezeNode(node))
                            touched++;
                        break;
                    case "collision":
                        if (PatchCollisionOff(node))
                            touched++;
                        break;
                    case "cpu_collision":
                        Variant mode = node.Get("collision_mode");
                        if (mode.VariantType != Variant.Type.Int)
                            break;
                        Pending.Add(new Restoration(node, "collision_mode", mode));
                        node.Set("collision_mode", 0);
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
                if (entry.ViaMethod)
                    entry.Node.Call(entry.Property, entry.Original);
                else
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

    // The collision axis, reported before any knob runs. Why it is separate: our shipped valve
    // vfx_particle_rigid_off only rewrites systems created through NVfxParticleSystem._Ready, so a system
    // authored directly in a creature or spine scene would keep RIGID collision and never be touched - the
    // same shape as the slime bug (one emitting system = a fixed multi-ms frame cost) on a surface the
    // valve cannot reach. This line answers "how many GPU systems are alive, how many of them collide, and
    // are there collision/attractor nodes in the room" without waiting for a block to infer it.
    // Freezes the skeleton's animation while leaving every attachment drawn. Returns false when the node
    // accepts none of the levers, which the block line reports as ablated=0 rather than as a clean result.
    //
    // Order matters and is measured, not assumed: the property list this SpineSprite actually exposes has no
    // "fps" and no writable "time_scale", so the property probes below are the fallback and process_mode is
    // the last resort - process_mode=Disabled also stops child nodes, which would silently freeze the CPU
    // particles living under the skeleton and mix two different costs into one block. The method pair
    // get_time_scale/set_time_scale does exist on the class, so it is tried first: it stops only this
    // sprite's animation while children keep processing.
    private static bool FreezeNode(Node node)
    {
        if (node.HasMethod("get_time_scale") && node.HasMethod("set_time_scale"))
        {
            try
            {
                Variant current = node.Call("get_time_scale");
                Pending.Add(new Restoration(node, "set_time_scale", current, viaMethod: true));
                node.Call("set_time_scale", 0.0001f);
                _freezeMethod = "set_time_scale(method)";
                return true;
            }
            catch
            {
                // Fall through to the property levers.
            }
        }
        foreach (string property in FreezeProperties)
        {
            try
            {
                Variant current = node.Get(property);
                if (current.VariantType != Variant.Type.Float && current.VariantType != Variant.Type.Int)
                    continue;
                Pending.Add(new Restoration(node, property, current));
                node.Set(property, property == "fps" ? 1.0f : 0.0001f);
                _freezeMethod = property;
                return true;
            }
            catch
            {
                // The native module class simply has no such property.
            }
        }
        try
        {
            if (node.ProcessMode != Node.ProcessModeEnum.Inherit)
                return false;
            Pending.Add(new Restoration(node, "process_mode", (int)node.ProcessMode));
            node.ProcessMode = Node.ProcessModeEnum.Disabled;
            _freezeMethod = "process_mode(children inherit too)";
            return true;
        }
        catch
        {
            return false;
        }
    }

    // SpineSprite is a native module class with no compile-time binding here, so the knob cannot assume
    // which lever exists. This line is the answer to "did the freeze knob fail because nothing is frozen,
    // or because the class exposes no animation-speed property at all".
    private static void LogSpineProperties(List<Knob> knobs)
    {
        Node target = null;
        foreach (Knob knob in knobs)
        {
            if (knob.Kind != "freeze" || knob.Matches.Count == 0)
                continue;
            target = knob.Matches[0];
        }
        if (target == null)
        {
            // Lean mode does not build the all-roots freeze block, but the lever question is still open, so
            // find any live SpineSprite rather than skipping the discovery line.
            foreach (Node node in Descendants(_walkRoot))
            {
                if (IsSpineSprite(node))
                {
                    target = node;
                    break;
                }
            }
        }
        if (target == null)
        {
            PatchHelper.Log("[VfxAblate] no spine node to freeze (filter matched no SpineSprite), freeze knob inert this fight.");
            return;
        }
        var methods = new List<string>();
        try
        {
            foreach (Godot.Collections.Dictionary entry in target.GetMethodList())
            {
                if (!entry.TryGetValue("name", out Variant name))
                    continue;
                methods.Add(name.AsString());
                if (methods.Count >= 40)
                    break;
            }
        }
        catch (Exception exception)
        {
            methods.Add($"unavailable:{exception.GetType().Name}");
        }
        PatchHelper.Log($"[VfxAblate] spine_node name={target.GetName()} class={target.GetClass()} " +
                        $"update_mode={ReadProp(target, "update_mode")} time_scale={CallSafe(target, "get_time_scale")} " +
                        $"props={DescribeProperties(target)}");
        PatchHelper.Log($"[VfxAblate] spine_methods={string.Join(",", methods)}");
        // The feelers are fxnode1..4, and those are SpineBoneNodes. Whether "just the feelers stop moving" is
        // even addressable depends on what a bone node exposes, so dump one instead of guessing at it.
        foreach (Node node in Descendants(_walkRoot))
        {
            if (node.GetClass().IndexOf("SpineBoneNode", StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            PatchHelper.Log($"[VfxAblate] bone_node name={node.GetName()} class={node.GetClass()} " +
                            $"parent={node.GetParent()?.GetName()} props={DescribeProperties(node)}");
            return;
        }
    }

    private static string CallSafe(Node node, string method)
    {
        try
        {
            return node.Call(method).ToString();
        }
        catch (Exception exception)
        {
            return $"unavailable:{exception.GetType().Name}";
        }
    }

    private static string DescribeProperties(Node node)
    {
        try
        {
            var names = new List<string>();
            foreach (Godot.Collections.Dictionary entry in node.GetPropertyList())
            {
                if (!entry.TryGetValue("name", out Variant name))
                    continue;
                names.Add(name.AsString());
                if (names.Count >= 40)
                    break;
            }
            return string.Join(",", names);
        }
        catch (Exception exception)
        {
            return $"unavailable:{exception.GetType().Name}";
        }
    }

    private static void LogCollisionCensus()
    {
        int cpu = 0, gpu = 0, gpuColliding = 0, cpuColliding = 0, collisionNodes = 0, reported = 0;
        foreach (Node node in Descendants(_walkRoot))
        {
            string nativeClass = node.GetClass();
            bool isGpu = nativeClass.StartsWith("GPUParticles", StringComparison.OrdinalIgnoreCase);
            if (nativeClass.IndexOf("ParticlesCollision", StringComparison.OrdinalIgnoreCase) >= 0
                || nativeClass.IndexOf("ParticlesAttractor", StringComparison.OrdinalIgnoreCase) >= 0)
                collisionNodes++;
            if (!IsParticles(node))
                continue;
            string mode;
            if (isGpu)
            {
                gpu++;
                mode = ReadMaterialProp(node, "collision_mode");
            }
            else
            {
                cpu++;
                mode = ReadProp(node, "collision_mode");
            }
            bool colliding = mode != "0" && mode != "n/a";
            if (colliding)
            {
                if (isGpu)
                    gpuColliding++;
                else
                    cpuColliding++;
            }
            if (reported++ < MaxNamedMatches || colliding)
            {
                PatchHelper.Log($"[VfxAblate] {((isGpu) ? "gpu" : "cpu")}_system name={node.GetName()} class={nativeClass} " +
                                $"amount={ReadProp(node, "amount")} lifetime={ReadProp(node, "lifetime")} " +
                                $"emitting={ReadProp(node, "emitting")} preprocess={ReadProp(node, "preprocess")} " +
                                $"collision_mode={mode} trap={(isGpu ? ReadMaterialProp(node, "trap") : ReadProp(node, "trap"))} " +
                                $"collision_base_width={ReadProp(node, "collision_base_width")} " +
                                $"local_coords={ReadProp(node, "local_coords")} " +
                                $"texture={System.IO.Path.GetFileNameWithoutExtension(TexturePath(node))} parent={node.GetParent()?.GetName()}");
            }
        }
        PatchHelper.Log($"[VfxAblate] census particles_cpu={cpu} particles_gpu={gpu} gpu_with_collision={gpuColliding} " +
                        $"cpu_with_collision={cpuColliding} collision_or_attractor_nodes={collisionNodes} " +
                        $"rigid_valve_scope=NVfxParticleSystem._Ready");
    }

    // Visual-preserving on purpose: collision_mode=0 changes nothing about how the particles look, only
    // whether the system pays for a collision solve. The material is a shared sub-resource, so the knob
    // swaps in a duplicate and the restore table writes the ORIGINAL material object back.
    private static bool PatchCollisionOff(Node node)
    {
        Variant material = node.Get("process_material");
        if (material.VariantType != Variant.Type.Object)
            return false;
        GodotObject source = material.AsGodotObject();
        if (source == null || !source.HasMethod("duplicate"))
            return false;
        string mode = ReadMaterialProp(node, "collision_mode");
        if (mode == "0" || mode == "n/a")
            return false;
        GodotObject copy = source.Call("duplicate").AsGodotObject();
        if (copy == null)
            return false;
        copy.Set("collision_mode", 0);
        Pending.Add(new Restoration(node, "process_material", material));
        node.Set("process_material", copy);
        return true;
    }

    private static string ReadMaterialProp(Node node, string property)
    {
        try
        {
            Variant material = node.Get("process_material");
            if (material.VariantType != Variant.Type.Object)
                return "n/a";
            GodotObject source = material.AsGodotObject();
            return source?.Get(property).ToString() ?? "n/a";
        }
        catch
        {
            return "n/a";
        }
    }

    // -1 when the property does not exist or is not numeric, so a missing lever can never be read as "off".
    private static double ReadNumericProp(Node node, string property)
    {
        try
        {
            Variant value = node.Get(property);
            return value.VariantType switch
            {
                Variant.Type.Int => value.AsInt32(),
                Variant.Type.Float => value.AsSingle(),
                _ => -1.0,
            };
        }
        catch
        {
            return -1.0;
        }
    }

    private static string ReadProp(Node node, string property)
    {
        try
        {
            return node.Get(property).ToString();
        }
        catch
        {
            return "n/a";
        }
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
