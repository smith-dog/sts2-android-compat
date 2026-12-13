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
// "+lean" trims the knob set to the questions still open in this fight, and "+full" (with +lean) puts the
// already-answered skeleton levers back for a first run on a different encounter.
//
// Knob order is randomized (fixed seed) with extra baseline blocks interleaved, because the fight is not a
// steady state: the encounter itself changes what is on screen between blocks, so an unrandomized order
// would attribute that drift to whichever knob ran first.
//
// The knobs: CPU/GPU particle amount=0; GPU process-material collision_mode=0 for EVERY GPU system in the
// room; CPU-particle collision_mode=0 as its own knob - CPU particles keep collision on the NODE, so a
// GPU-only census proves nothing about them and the feelers are CPU systems; SpineSlot nodes hidden;
// screen-reading-shader items hidden; and per owning creature the sprite hidden (default, behind +spine).
// +lean now runs the four levers whose question is still open, because the earlier families have their
// answers: spine_update_mode_off on all matched sprites (the anchor: -4 ms of process CPU, floor frames),
// the same lever on ONE creature group (is that tax per skeleton?), bone_scale_off_particle_attach (the
// feelers - the marker NODES are called fxnode1..4 while the BONES they track are particle_attach_1..4, and
// find_bone needs the bone's name), and the baselines. Every block also reports per-thread CPU (cpu_threads=)
// so the remaining ms can be attributed to a named thread instead of to "the process".
// The census line runs in every mode and prints collision_mode for both families.
//
// Units, so this is not compared against the wrong baseline: gpu_avg_ms here is a block MEAN from the
// viewport render-time query, while the 29.46-48.63 ms in F411 were per-frame STALL readings. The
// comparable quantity for both is "does the frame make the 16.67 ms vsync deadline": a mean of 19 ms is
// already a 33 ms frame regime, a mean of 14.4 ms is a 16.7 ms regime.
//
// And that is precisely why the frame column stopped being enough: vsync makes 16.6 ms a FLOOR, so once every
// lever reaches it the ladder can only say "both are enough", never "which is expensive" - which is what the
// main_cpu_ms_per_frame / all_cpu_ms_per_frame columns are for. They are the reason this round re-runs levers
// that already have their answer.
//
// Why the skeleton levers run side by side now (the Round D / Round E contradiction): both stops the
// animation, and they disagreed. process_mode=Disabled on the sprite gave a clean 60.1 fps with draws,
// prims and visible_canvas identical to baseline; set_time_scale(0.0001) in the next fight, same
// instrument, moved 19.70 ms to 17.32/18.38 ms only. So the bill is not "the pose changes every frame" -
// it is per-frame work that happens whether or not the animation advances, and process_mode also removes
// it because it switches off the whole subtree. The three new levers cut that overlap apart while drawing
// normally: descendants-only process off (child nodes' _process), update_mode (the sprite's own skeleton
// update), and feeler bone scale=0 (one bone's attachments).
//
// Safety contract: every mutation is recorded as (node, property, original) and written back before the
// next block, on abort, and on room change. Nothing here persists to disk and nothing edits settings.
public static class CombatAblationProbe
{
    private const string AblateKey = "preload_diag_combat_ablate";
    // Block length is a setting because the shipped 6 s block cannot finish inside one unattended fight
    // (a human-paced bot fight lasts ~30 s, the ladder needs 90-130 s), so the ladder never produced data.
    // preload_diag_combat_ablate_block_ms shortens the block; the plan is re-seeded per room so successive
    // rooms cover the knobs the previous one ran out of time for.
    private static double BlockMs => Math.Max(500.0, AndroidSettingsBridge.GetInt("preload_diag_combat_ablate_block_ms", 6000));
    private static int _roomSequence;
    private const double RestoreGapMs = 700.0;
    private const double WaitForAnchorsMaxSec = 180.0;
    private const int BlocksPerKnob = 2;
    // Three again: this round runs four levers, so 3 + 4x2 = 11 blocks (~74 s) still fits one encounter, and
    // the drift in these fights (26.6 ms to 29.7 ms between two baseline blocks of the same round) is what
    // makes extra baseline samples worth more than extra knobs.
    private const int BaselineBlocks = 3;
    private const int PlanSeed = 20261012;
    private const int MaxNamedMatches = 6;
    private const int MaxVisualGroups = 6;
    private const int MaxFeelerBones = 8;
    private const int MaxPerGroupManualKnobs = 2;

    // Print EVERY thread at or above this share, not the top three: in the heaviest block of round 8 the three
    // printed threads summed 18.5 of 25.6 ms/frame, so 7 ms of real work sat unlisted - and "where does the
    // time go" is exactly the question this column exists to answer.
    private const double MinThreadMillisPerFrame = 0.1;
    private const int MaxThreadEntries = 12;

    // The feeler attachments hang on the bones the markers call particle_attach_1..4 (the marker NODES are
    // named fxnode1..4, which is what made the first two versions of this filter find nothing).
    private const string FeelerBonePrefix = "particle_attach";

    // Preference order for reading the update_mode enum: the first option whose label matches wins, so an
    // explicit "disabled" beats a looser "off"/"never" wording.
    private static readonly string[] UpdateOffNeedles = { "disabled", "manual", "never", "when_not", "none", "off" };

    // Resolved at fight start from the native enum's own hint string. -1 = no non-updating option found, or
    // the sprite is already in it, in which case there is deliberately no update_mode block.
    private static int _updateModeOffValue = -1;
    private static string _updateModeOffLabel = "unresolved";

    // The freeze knob has to find a property on a native module class we have no compile-time binding for,
    // so it tries these in order and reports which one took. fps/time_scale stop only the skeleton's own
    // animation while leaving the node drawing; process_mode is the last resort because it also freezes
    // child nodes (inherited), which is a different measurement.
    private static readonly string[] FreezeProperties = { "fps", "time_scale" };
    private static string _freezeMethod = "none";

    private sealed class Restoration
    {
        // A GodotObject, not a Node: the feeler lever writes to a SpineBone, which is a plain native object
        // owned by the skeleton rather than a node in the tree.
        public Restoration(GodotObject node, string property, Variant original, bool viaMethod = false)
        {
            Node = node;
            Property = property;
            Original = original;
            ViaMethod = viaMethod;
        }

        public GodotObject Node { get; }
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

    // "+full" puts back the levers this fight already answered (subtree / sprite+subtree / markers-only), so
    // the same decomposition can be re-run on a DIFFERENT encounter without editing the instrument.
    private static bool _full;
    private static bool _running;
    private static Rid _measureViewport;
    private static bool _measuring;
    private static string _pid;
    private static string _pidThreadName;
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
        _roomSequence++;
        try
        {
            _tree = room.GetTree();
            _room = room;
            _walkRoot = room;
            string spec = AndroidSettingsBridge.GetString(AblateKey, "");
            _spineKnobAllowed = spec.Contains("+spine", StringComparison.OrdinalIgnoreCase);
            _lean = spec.Contains("+lean", StringComparison.OrdinalIgnoreCase);
            _full = spec.Contains("+full", StringComparison.OrdinalIgnoreCase);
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
            // Discovery BEFORE the plan is final: the update_mode option and the feeler bone names come out of
            // the live native classes, and whether those knobs exist at all is only known after this line.
            LogSpineProperties(knobs);
            LogCollisionCensus();
            knobs = BuildKnobs();
            knobs.RemoveAll(knob => knob.Matches.Count == 0);
            PatchHelper.Log($"[VfxAblate] start room={room.GetType().Name} filter={_filter} " +
                            $"knobs={knobs.Count} block_ms={BlockMs:F0} seed={PlanSeed + _roomSequence} room_seq={_roomSequence} spine_knob={_spineKnobAllowed} lean={_lean}");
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
        var collision = new Knob("gpu_collision_off", "collision");
        var cpuCollision = new Knob("cpu_particles_collision_off", "cpu_collision");
        var slots = new Knob("slot_nodes_hidden", "slots");
        var readers = new Knob("screen_readers_hidden", "screen_readers");
        var frozen = new Knob("spine_anim_frozen", "freeze");
        var processOff = new Knob("spine_process_off_all", "process_off");
        var childrenOff = new Knob("spine_children_process_off", "children_process");
        var markersOff = new Knob("spine_markers_process_off", "markers_process");
        var updateOff = new Knob("spine_update_mode_off", "update_off");
        var feelers = new Knob("bone_scale_off_particle_attach", "bone_scale");
        var perGroup = new Dictionary<string, Knob>(StringComparer.Ordinal);
        var perGroupManual = new Dictionary<string, Knob>(StringComparer.Ordinal);

        // Only the Spine ancestor of each anchor, never the anchor itself: the coarse "hide the body" knob has
        // to mean "hide the skeleton draws", not "hide every node the filter happened to name".
        var visualsRoots = new HashSet<Node>();
        foreach (Node anchor in FindAnchors())
        {
            Node root = VisualRootOf(anchor);
            if (root != null && IsSpineSprite(root))
                visualsRoots.Add(root);
        }

        // Per owning creature, only outside lean: hide the sprite, which blanks part of the monster for 6 s
        // and therefore stays behind the +spine opt-in. Lean does not need this axis any more - the unit
        // price per skeleton is already measured (F449) - so its time goes to the levers that cut the
        // per-frame update apart.
        if (_spineKnobAllowed && !_lean)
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
                    knob = new Knob($"spine_off_{group}", "visuals");
                    perGroup[group] = knob;
                }
                knob.Matches.Add(root);
            }
        }

        // One knob per lever over the whole creature set, so the levers are comparable against each other in
        // the SAME fight. update_mode only gets built once its non-updating option has been read off the
        // native enum, which happens before the plan is assembled.
        foreach (Node root in visualsRoots)
        {
            if (!_lean)
            {
                frozen.Matches.Add(root);
                continue;
            }
            // Round 7 already priced the subtree (-4 ms), the sprite (-4 ms), both (-5.1 ms) and the markers
            // (nothing), so lean spends its 74 seconds on what is still open instead of re-measuring it.
            feelers.Matches.Add(root);
            if (_updateModeOffValue >= 0)
                updateOff.Matches.Add(root);
            if (_full)
            {
                processOff.Matches.Add(root);
                childrenOff.Matches.Add(root);
                markersOff.Matches.Add(root);
            }
        }

        // The same lever on ONE creature at a time: if three sprites cost ~4 ms and one costs about a third of
        // it, the tax is per skeleton, and the only content-side lever left is how many of them are on screen.
        // Roots are sorted by node path, so the two knobs are the same two creatures in every block.
        if (_lean && _updateModeOffValue >= 0)
        {
            var sorted = new List<Node>(visualsRoots);
            sorted.Sort((a, b) => string.CompareOrdinal(a.GetPath().ToString(), b.GetPath().ToString()));
            foreach (Node root in sorted)
            {
                string group = root.GetParent()?.GetName().ToString() ?? root.GetName().ToString();
                if (perGroupManual.ContainsKey(group) || perGroupManual.Count >= MaxPerGroupManualKnobs)
                    continue;
                var manual = new Knob($"spine_update_off_{group}", "update_off");
                manual.Matches.Add(root);
                perGroupManual[group] = manual;
            }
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
        if (_lean)
        {
            knobs.Add(updateOff);
            knobs.Add(feelers);
            foreach (Knob manual in perGroupManual.Values)
                knobs.Add(manual);
            if (_full)
                knobs.AddRange(new[] { processOff, childrenOff, markersOff });
        }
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

    // The skeleton's per-frame bookkeeping clients: each marker copies one bone's transform every frame, and
    // none of them draws geometry (hiding 11 moved neither draws nor primitives).
    private static bool IsSpineMarker(Node node)
    {
        string nativeClass = node.GetClass();
        return nativeClass.IndexOf("SpineBoneNode", StringComparison.OrdinalIgnoreCase) >= 0
               || nativeClass.IndexOf("SpineSlotNode", StringComparison.OrdinalIgnoreCase) >= 0;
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
        var random = new Random(PlanSeed + _roomSequence);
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

        // Two procfs reads per block (here and at the end), never one per frame. The frame column saturates at
        // the 16.6 ms vsync floor now that every lever reaches it, so only a CPU-time ruler can still rank the
        // halves - and a per-frame file operation on the wrong thread is exactly what this project's original
        // combat spike turned out to be (the render thread fsync'ing the engine log).
        double allStart = ReadProcessCpuMillis();
        Dictionary<string, double> threadsStart = SnapshotThreadMillis();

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

        double allEnd = ReadProcessCpuMillis();
        Dictionary<string, double> threadsEnd = SnapshotThreadMillis();
        double allPerFrame = allStart >= 0.0 && allEnd >= allStart && frames > 0 ? (allEnd - allStart) / frames : -1.0;
        string cpuThreads = DescribeThreadDelta(threadsStart, threadsEnd, frames);
        double gpuAvg = samples > 0 ? sumGpu / samples : -1.0;
        double frameAvg = frames > 0 ? sumMs / frames : 0.0;
        PatchHelper.Log($"[VfxAblate] block \"{label}\" frames={frames} wall_ms={Time.GetTicksMsec() - start:F0} " +
                        $"matched={(knob == null ? 0 : targets.Count)} ablated={ablated} restored={Pending.Count} frozen_via={_freezeMethod} " +
                        $"frame_avg_ms={frameAvg:F2} frame_max_ms={maxMs:F1} " +
                        $"gpu_avg_ms={gpuAvg:F2} gpu_max_ms={maxGpu:F2} render_cpu_avg_ms={(samples > 0 ? sumCpuRender / samples : -1):F2} " +
                        $"all_cpu_ms_per_frame={allPerFrame:F3} cpu_threads={cpuThreads} " +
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
                    case "process_off":
                        if (DisableProcess(node))
                            touched++;
                        break;
                    case "children_process":
                        // The sprite itself keeps running: this is the lever that asks whether the bill is the
                        // skeleton update or the _process of everything parented under it.
                        foreach (Node child in Descendants(node))
                        {
                            if (DisableProcess(child))
                                touched++;
                        }
                        break;
                    case "markers_process":
                        // Bone/slot markers only - they draw nothing (hiding 11 of them moved no counter), so if
                        // THIS reaches the vsync floor the removable cost is scoped to something that cannot
                        // change the picture by itself. Children-off reaching the floor does not say that:
                        // the subtree also holds the particle systems and the creature's own driver nodes.
                        foreach (Node child in Descendants(node))
                        {
                            if (IsSpineMarker(child) && DisableProcess(child))
                                touched++;
                        }
                        break;
                    case "update_off":
                        if (SetUpdateMode(node, _updateModeOffValue))
                            touched++;
                        break;
                    case "bone_scale":
                        touched += CollapseFeelerBones(node);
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

    // process_mode=Disabled named for what it is, instead of only being the freeze knob's fallback. Same
    // write, but as its own measured block: it switches off the subtree too, and that overlap is exactly
    // what Round D and Round E disagreed about. Nodes that already chose their own mode are left alone, so
    // a hand-set Always inside the creature scene is not silently folded into the measurement.
    private static bool DisableProcess(Node node)
    {
        try
        {
            if (node.ProcessMode != Node.ProcessModeEnum.Inherit)
                return false;
            Pending.Add(new Restoration(node, "process_mode", (int)node.ProcessMode));
            node.ProcessMode = Node.ProcessModeEnum.Disabled;
            return true;
        }
        catch
        {
            return false;
        }
    }

    // update_mode is the sprite's own switch for how often it rebuilds the skeleton, the only lever here
    // that can drop that work while the node and its children keep processing. Written through the module's
    // setter, and the original is read back with get_update_mode so the restore table holds a real value.
    private static bool SetUpdateMode(Node node, int value)
    {
        if (value < 0 || !(node.HasMethod("get_update_mode") && node.HasMethod("set_update_mode")))
            return false;
        try
        {
            Variant original = node.Call("get_update_mode");
            Pending.Add(new Restoration(node, "set_update_mode", original, viaMethod: true));
            node.Call("set_update_mode", value);
            return true;
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[VfxAblate] set_update_mode failed on {node.GetName()}: " +
                            $"{exception.GetType().Name} {exception.Message}");
            return false;
        }
    }

    // "Make one bone stop showing" is a lever the game itself uses: MegaBone.Hide() is
    // set_scale_x(0)+set_scale_y(0), and NFakeMerchant.cs:308 hides a rug bone that way. So the feeler
    // question is addressable without hiding the body. It only runs when the bone object exposes
    // get_scale_x/get_scale_y - the safety contract needs the ORIGINAL, and restoring a guessed 1.0 would
    // leave the creature deformed for the rest of the fight if a bone is authored with a non-unit scale.
    private static int CollapseFeelerBones(Node sprite)
    {
        int touched = 0;
        GodotObject skeleton;
        try
        {
            skeleton = sprite.Call("get_skeleton").AsGodotObject();
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[VfxAblate] get_skeleton failed on {sprite.GetName()}: {exception.GetType().Name}");
            return 0;
        }
        if (skeleton == null || !skeleton.HasMethod("find_bone"))
            return 0;

        foreach (Node marker in Descendants(sprite))
        {
            if (touched >= MaxFeelerBones)
                break;
            string boneName = FeelerBoneName(marker);
            if (boneName == null)
                continue;
            GodotObject bone;
            try
            {
                bone = skeleton.Call("find_bone", boneName).AsGodotObject();
            }
            catch
            {
                bone = null;
            }
            if (bone == null)
            {
                PatchHelper.Log($"[VfxAblate] bone_not_in_skeleton sprite={sprite.GetName()} bone_name={boneName}");
                continue;
            }
            if (!(bone.HasMethod("get_scale_x") && bone.HasMethod("get_scale_y")
                  && bone.HasMethod("set_scale_x") && bone.HasMethod("set_scale_y")))
            {
                PatchHelper.Log($"[VfxAblate] bone_scale_lever_absent bone_name={boneName} " +
                                "(no getters, so the restore table cannot hold the original: skipped)");
                continue;
            }
            try
            {
                Variant x = bone.Call("get_scale_x");
                Variant y = bone.Call("get_scale_y");
                Pending.Add(new Restoration(bone, "set_scale_x", x, viaMethod: true));
                Pending.Add(new Restoration(bone, "set_scale_y", y, viaMethod: true));
                bone.Call("set_scale_x", 0f);
                bone.Call("set_scale_y", 0f);
                touched++;
            }
            catch (Exception exception)
            {
                PatchHelper.Log($"[VfxAblate] bone collapse failed bone_name={boneName}: " +
                                $"{exception.GetType().Name} {exception.Message}");
            }
        }
        return touched;
    }

    // The skeleton's bones are only reachable from the tree through their marker nodes: a SpineBoneNode
    // whose bone_name property says which bone it tracks. null for anything that is not a feeler marker.
    //
    // The match is on the BONE name, not the node name, on purpose. Last round the filter on bone_name found
    // 0 markers while a marker NAMED fxnode1 existed, and the honest response is not to start collapsing by
    // node name: if fxnode1 tracks the bone "root", collapsing it would blank the whole creature instead of
    // its feelers. So the naming is dumped (bone_marker_names) and only an empty bone_name falls back to the
    // node's own name.
    private static string FeelerBoneName(Node node)
    {
        if (node.GetClass().IndexOf("SpineBoneNode", StringComparison.OrdinalIgnoreCase) < 0)
            return null;
        string boneName = ReadProp(node, "bone_name");
        if (boneName == "n/a")
            boneName = "";
        if (boneName.Length == 0)
            return node.GetName().ToString().IndexOf(FeelerBonePrefix, StringComparison.OrdinalIgnoreCase) >= 0
                ? node.GetName().ToString()
                : null;
        return boneName.IndexOf(FeelerBonePrefix, StringComparison.OrdinalIgnoreCase) < 0 ? null : boneName;
    }

    // Reads the update_mode enum's OWN labels rather than assuming which number means "stop": the enum
    // belongs to the native module, and the wrong option would price something other than what the plan
    // names. No matching label, or the sprite already sitting in it, means no block at all rather than a
    // knob that changes nothing and reads like a clean negative.
    private static void ResolveUpdateModeLever(Node sprite)
    {
        _updateModeOffValue = -1;
        _updateModeOffLabel = "none";
        double current = ReadNumericProp(sprite, "update_mode");
        var options = new List<KeyValuePair<int, string>>();
        string[] tokens = HintString(sprite, "update_mode").Split(',');
        for (int i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i].Trim();
            if (token.Length == 0)
                continue;
            int index = i;
            string label = token;
            int colon = token.IndexOf(':');
            if (colon > 0 && int.TryParse(token.Substring(0, colon), out int explicitIndex))
            {
                index = explicitIndex;
                label = token.Substring(colon + 1).Trim();
            }
            options.Add(new KeyValuePair<int, string>(index, label));
        }

        var printed = new List<string>();
        foreach (KeyValuePair<int, string> option in options)
            printed.Add($"{option.Key}:{option.Value}");

        foreach (string needle in UpdateOffNeedles)
        {
            bool hit = false;
            foreach (KeyValuePair<int, string> option in options)
            {
                if (option.Value.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (option.Key == (int)current)
                {
                    _updateModeOffLabel = $"{option.Value}(already current, lever would be null)";
                }
                else
                {
                    _updateModeOffValue = option.Key;
                    _updateModeOffLabel = option.Value;
                }
                hit = true;
                break;
            }
            if (hit)
                break;
        }
        PatchHelper.Log($"[VfxAblate] update_mode_probe current={(int)current} options={string.Join("|", printed)} " +
                        $"lever_value={_updateModeOffValue} label={_updateModeOffLabel}");
    }

    // Answers "can we pin just the feelers" before any block runs: which feeler bones the tree exposes and
    // whether the bone object gives the scale accessors the restore table needs.
    private static void LogFeelerBones()
    {
        var sprites = new List<Node>();
        foreach (Node node in Descendants(_walkRoot))
        {
            if (IsSpineSprite(node))
                sprites.Add(node);
        }
        if (sprites.Count == 0)
        {
            PatchHelper.Log("[VfxAblate] feeler_bones sprites=0, the bone lever cannot run in this room.");
            return;
        }

        var names = new List<string>();
        var owners = new List<Node>();
        var boneNames = new List<string>();
        var markerSample = new List<string>();
        int feelers = 0, boneMarkers = 0;
        foreach (Node sprite in sprites)
        {
            foreach (Node node in Descendants(sprite))
            {
                if (node.GetClass().IndexOf("SpineBoneNode", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                boneMarkers++;
                // The node NAME and the bone it tracks are two different strings, and only the second one is
                // what find_bone wants - so print both, and let the next round name the feelers correctly.
                if (markerSample.Count < 20)
                    markerSample.Add($"{node.GetName()}={ReadProp(node, "bone_name")}");
                string boneName = FeelerBoneName(node);
                if (boneName == null)
                    continue;
                feelers++;
                if (names.Count >= MaxNamedMatches)
                    continue;
                names.Add($"{sprite.GetName()}/{node.GetName()}={boneName}");
                owners.Add(sprite);
                boneNames.Add(boneName);
            }
        }
        string probe = boneNames.Count == 0 ? "no feeler marker node found" : ProbeBoneAccessors(owners[0], boneNames[0]);
        PatchHelper.Log($"[VfxAblate] feeler_bones sprites={sprites.Count} bone_markers={boneMarkers} feelers={feelers} " +
                        $"feelers_sample={string.Join("|", names)} probe={probe}");
        PatchHelper.Log($"[VfxAblate] bone_marker_names {string.Join("|", markerSample)}");
    }

    private static string ProbeBoneAccessors(Node sprite, string boneName)
    {
        try
        {
            GodotObject skeleton = sprite.Call("get_skeleton").AsGodotObject();
            if (skeleton == null)
                return "skeleton=null";
            if (!skeleton.HasMethod("find_bone"))
                return "find_bone=absent";
            GodotObject bone = skeleton.Call("find_bone", boneName).AsGodotObject();
            if (bone == null)
                return $"find_bone({boneName})=null";
            return $"class={bone.GetClass()} get_scale_x={bone.HasMethod("get_scale_x")} " +
                   $"set_scale_x={bone.HasMethod("set_scale_x")} scale_methods={DescribeMethods(bone, "scale")}";
        }
        catch (Exception exception)
        {
            return $"failed:{exception.GetType().Name} {exception.Message}";
        }
    }

    private static string HintString(Node node, string property)
    {
        try
        {
            foreach (Godot.Collections.Dictionary entry in node.GetPropertyList())
            {
                if (entry.TryGetValue("name", out Variant name) && name.AsString() == property
                    && entry.TryGetValue("hint_string", out Variant hint))
                    return hint.AsString();
            }
        }
        catch (Exception exception)
        {
            return $"unavailable:{exception.GetType().Name}";
        }
        return "";
    }

    // Method names only, filtered to the interesting ones: the native bone class can expose a lot and the
    // line has to stay readable.
    private static string DescribeMethods(GodotObject obj, string needle)
    {
        try
        {
            var names = new List<string>();
            foreach (Godot.Collections.Dictionary entry in obj.GetMethodList())
            {
                if (!entry.TryGetValue("name", out Variant name))
                    continue;
                string method = name.AsString();
                if (method.IndexOf(needle, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                names.Add(method);
                if (names.Count >= 20)
                    break;
            }
            return string.Join(",", names);
        }
        catch (Exception exception)
        {
            return $"unavailable:{exception.GetType().Name}";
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
            break;
        }
        // Both new knobs must be read out of the live classes before the plan is built: which update_mode
        // value means "don't", and whether a bone exposes the scale accessors the restore table needs.
        ResolveUpdateModeLever(target);
        LogFeelerBones();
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
        Node cpuSample = null;
        foreach (Node node in Descendants(_walkRoot))
        {
            string nativeClass = node.GetClass();
            bool isGpu = nativeClass.StartsWith("GPUParticles", StringComparison.OrdinalIgnoreCase);
            if (nativeClass.IndexOf("ParticlesCollision", StringComparison.OrdinalIgnoreCase) >= 0
                || nativeClass.IndexOf("ParticlesAttractor", StringComparison.OrdinalIgnoreCase) >= 0)
                collisionNodes++;
            if (!IsParticles(node))
                continue;
            double modeValue;
            string mode;
            if (isGpu)
            {
                gpu++;
                mode = ReadMaterialProp(node, "collision_mode");
                modeValue = ParseNumeric(mode);
            }
            else
            {
                cpu++;
                if (cpuSample == null)
                    cpuSample = node;
                // 2D CPU particles have no collision at all in Godot 4: Object::get on an absent property
                // returns nil, which stringifies to EMPTY. Comparing that against "0" counted every one of
                // the 71 systems as colliding, so the verdict has to come from the parsed number, and the
                // cpu_props line below is the proof of absence rather than an inference from blanks.
                modeValue = ReadNumericProp(node, "collision_mode");
                mode = modeValue < 0.0 ? "absent" : modeValue.ToString("F0");
            }
            bool colliding = modeValue > 0.0;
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
        if (cpuSample != null)
            PatchHelper.Log($"[VfxAblate] cpu_props name={cpuSample.GetName()} class={cpuSample.GetClass()} props={DescribeProperties(cpuSample)}");
        PatchHelper.Log($"[VfxAblate] census particles_cpu={cpu} particles_gpu={gpu} gpu_with_collision={gpuColliding} " +
                        $"cpu_with_collision={cpuColliding} collision_or_attractor_nodes={collisionNodes} " +
                        $"rigid_valve_scope=NVfxParticleSystem._Ready");
    }

    private static double ParseNumeric(string value)
    {
        if (double.TryParse(value, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out double parsed))
            return parsed;
        return -1.0;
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

    // Process-wide CPU milliseconds (utime+stime for every thread). procfs, read TWICE per block - never per
    // frame: a per-frame file operation on the wrong thread is exactly what this project's original combat
    // spike turned out to be (the render thread fsync'ing the engine log).
    private static double ReadProcessCpuMillis()
    {
        try
        {
            return ParseCpuMillis(System.IO.File.ReadAllText("/proc/self/stat"));
        }
        catch
        {
            return -1.0;
        }
    }

    // Per-thread totals, keyed by the name the threads themselves report. Why this exists: the first version
    // read /proc/self/task/<pid>/stat as "the main thread" and returned 0.000 in 14/14 blocks, because on this
    // APK the thread whose tid equals the pid is the idle Java main thread while Godot's loop runs elsewhere.
    // Sweeping the task directory finds the real worker(s) by name instead of by assumption.
    // Threads that share a comm (Godot's loop thread keeps the app's own name, and the pid thread is idle but
    // present) are printed per THREAD, because lumping them by name is what forced round 8 to report the main
    // loop as "less than the third entry" instead of a number.
    private static Dictionary<string, double> SnapshotThreadMillis()
    {
        var snapshot = new Dictionary<string, double>(StringComparer.Ordinal);
        try
        {
            foreach (string directory in System.IO.Directory.GetDirectories("/proc/self/task"))
            {
                double millis = ParseCpuMillis(SafeReadText(directory + "/stat"));
                if (millis < 0.0)
                    continue;
                string tid = System.IO.Path.GetFileName(directory);
                snapshot[ThreadName(directory, tid)] = millis;
                if (tid == ProcessId())
                    _pidThreadName = ThreadName(directory, tid);
            }
        }
        catch
        {
            // An empty snapshot costs this block its cpu_threads column, not its frame or GPU numbers.
        }
        return snapshot;
    }

    private static string ProcessId()
    {
        if (_pid == null)
            _pid = System.Diagnostics.Process.GetCurrentProcess().Id.ToString();
        return _pid;
    }

    private static string ThreadName(string taskDirectory, string tid)
    {
        string name = SafeReadText(taskDirectory + "/comm").Trim();
        return name.Length > 0 ? $"{name}#{tid}" : tid;
    }

    // The column is per frame so it is comparable with the frame_ms column at the same scale. A thread that
    // appeared mid-block is skipped rather than counted: its baseline is unknown and an invented one would
    // show up as a fake cost step. Names are truncated by the kernel at 15 characters, so "*" marks the one
    // that IS the pid thread's own comm - the case the name alone cannot separate.
    private static string DescribeThreadDelta(Dictionary<string, double> start, Dictionary<string, double> end, int frames)
    {
        if (frames <= 0 || start.Count == 0 || end.Count == 0)
            return "unavailable";
        var deltas = new List<KeyValuePair<string, double>>();
        foreach (KeyValuePair<string, double> entry in end)
        {
            if (!start.TryGetValue(entry.Key, out double before))
                continue;
            double perFrame = (entry.Value - before) / frames;
            if (perFrame < MinThreadMillisPerFrame)
                continue;
            deltas.Add(new KeyValuePair<string, double>(entry.Key, perFrame));
        }
        deltas.Sort((a, b) => b.Value.CompareTo(a.Value));
        var printed = new List<string>();
        for (int i = 0; i < deltas.Count && i < MaxThreadEntries; i++)
        {
            string label = deltas[i].Key;
            if (_pidThreadName != null && label.StartsWith(_pidThreadName + "#", StringComparison.Ordinal))
                label += "*";
            printed.Add($"{label}={deltas[i].Value:F3}");
        }
        return printed.Count == 0 ? "none>=" + MinThreadMillisPerFrame.ToString("F1")
                                  : string.Join("|", printed);
    }

    private static string SafeReadText(string path)
    {
        try
        {
            return System.IO.File.ReadAllText(path);
        }
        catch
        {
            return "";
        }
    }

    // utime+stime, in clock ticks (USER_HZ=100 here, so one tick = 10 ms: a 6 s block loses at most one tick,
    // ~0.03 ms per frame - a resolution the frame column cannot offer at all, since it is pinned at 16.6).
    // The comm field is parenthesised and may itself contain spaces and parentheses, so the split starts
    // after the LAST ')'; from there state is field 0, utime is 11 and stime is 12.
    private static double ParseCpuMillis(string stat)
    {
        int close = stat.LastIndexOf(')');
        if (close < 0)
            return -1.0;
        string[] fields = stat.Substring(close + 1).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 13)
            return -1.0;
        if (!long.TryParse(fields[11], out long utime) || !long.TryParse(fields[12], out long stime))
            return -1.0;
        return (utime + stime) * 10.0;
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
