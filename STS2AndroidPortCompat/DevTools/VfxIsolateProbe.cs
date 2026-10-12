using System;
using System.Collections.Generic;
using Godot;
using HarmonyLib;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// TASK-051, diagnostics-only (lives under DevTools/**, which the stable flavour does not compile).
//
// Extract a scene by name, mount exactly one instance of it on the main menu - where combat intensity is
// identically zero - and price it per block, so a heavy encounter can be attributed to a named resource
// instead of "the fight is heavy".
//
// It is not VFX-particle-only any more: the centipede round showed the candidate cost can sit in static or
// skeletal art - vfx_decimillipede_rocks came back nodes=40 particle_systems=0, which the first version of
// this ladder could not price at all. So the variant family is "one drawing component at a time": mount the
// scene, then hide every root child except one (solo). Component = a child of the scene root that has a
// CanvasItem in its subtree, which is how these scenes are authored (rocks / bodies / feelers / glow as
// siblings).
//
// What this unit must NOT be used for: creature scenes. See the refusal in ResolveScenes - mounting
// res://scenes/creature_visuals/* on the menu raced the skeleton's async load and aborted the process.
//
// Why the menu and why a per-system ladder: the slime round proved the dominant GPU cost is NOT
// throughput. One live copy of res://scenes/vfx/vfx_slime_impact.tscn moved the menu from 16.73 ms/frame
// to 40.80 ms/frame and four copies were no worse than one, while draws rose by only 3 and setup_cpu
// stayed at 0.05 ms - a fixed per-frame STEP that a GPU particle system with collision arms. The
// centipede encounter (DECIMILLIPEDE_ELITE) measured gpu=29.46-48.63 ms per frame against a menu floor
// of 11.65-11.93 ms with setup_cpu 0.09-0.49 ms: the same signature. Only mounting the candidate scenes
// alone, one property variant at a time, can say which system arms it - clearing every system at once
// (the V2 mistake) could never tell which of them pays.
//
// Gate: preload_diag_vfx_isolate = "" (off, default) | "<name filter>" (scans the scene roots below, e.g.
// "decimillipede") | a comma-separated list of res://....tscn paths. Control blocks (nothing mounted)
// are shuffled INTO the plan rather than run first, because the first block of a ladder is otherwise the
// block the GPU is still ramping through.
//
// Known limitation of solo variants: a node created by the scene's own _Ready (a generated leg, a spawned
// sprite) is not a root child at mount time, so it stays visible in every block. The anatomy lines list the
// components that ARE priced, and the diff between untouched and the sum of its solos exposes that case
// rather than hiding it.
public static class VfxIsolateProbe
{
    private const string IsolateKey = "preload_diag_vfx_isolate";
    // scenes/encounters and scenes/creature_visuals were searched here for one round and are refused again
    // on purpose: mounting a Spine creature scene on the menu raced its own async skeleton load and killed
    // the process (JVM fatal, see CombatAblationProbe's header). Creature attribution happens in-combat now.
    private static readonly string[] SceneSearchRoots =
    {
        "res://scenes/vfx",
    };
    private const double BlockMs = 9000.0;
    private const double RespawnMs = 2800.0;   // one-shot vfx scenes self-free, so keep re-firing them
    private const int ControlBlocks = 2;
    private const int BlocksPerVariant = 2;
    private const int PlanSeed = 20261012;
    private const int MaxScenes = 8;
    private const int MaxComponents = 6;
    private const int VariantUntouched = -2;
    private const int VariantCollisionOffAll = -3;

    private static readonly List<Node> Live = new List<Node>();

    private static bool _armed;
    private static SceneTree _tree;
    private static Node _layer;
    private static Rid _measureViewport;
    private static bool _measuring;

    private sealed class Step
    {
        public Step(string scene, int variant, string tag, string kind, string target)
        {
            Scene = scene;
            Variant = variant;
            Tag = tag;
            Kind = kind;
            Target = target;
        }

        public string Scene { get; }
        public int Variant { get; }
        public string Tag { get; }

        // "collision" rewrites one particle system's process material; "solo" hides every root component
        // but the named one; "untouched" mounts as-is.
        public string Kind { get; }
        public string Target { get; }
        public bool Respawn => Scene.StartsWith("res://scenes/vfx/", StringComparison.Ordinal);
    }

    private sealed class Block
    {
        public Block(Step step)
        {
            Step = step;
        }

        public Step Step { get; }
        public bool Control => Step == null;
    }

    public static void Apply(Harmony harmony)
    {
        string spec = AndroidSettingsBridge.GetString(IsolateKey, "");
        if (string.IsNullOrWhiteSpace(spec))
            return;
        var menuType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Screens.MainMenu.NMainMenu");
        if (menuType == null)
        {
            PatchHelper.Log($"{nameof(VfxIsolateProbe)}: NMainMenu not found, ladder not armed.");
            return;
        }
        PatchHelper.Patch(harmony, menuType, "_Ready", postfix: PatchHelper.Method(typeof(VfxIsolateProbe), nameof(MainMenuReadyPostfix)));
        PatchHelper.Log($"{nameof(VfxIsolateProbe)}: armed on NMainMenu._Ready, {IsolateKey}=\"{spec}\"");
    }

    private static void MainMenuReadyPostfix(Node __instance)
    {
        if (__instance == null || _armed)
            return;
        _armed = true;
        _ = RunLadder(__instance);
    }

    private static async System.Threading.Tasks.Task RunLadder(Node menu)
    {
        _tree = menu?.GetTree();
        if (_tree == null)
            return;

        List<Step> steps = BuildSteps(AndroidSettingsBridge.GetString(IsolateKey, ""));
        if (steps.Count == 0)
        {
            PatchHelper.Log("[VfxIso] nothing matched the filter, no ladder.");
            return;
        }

        List<Block> plan = BuildPlan(steps);
        EnableRenderTimeMeasurement();

        var sceneNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (Step step in steps)
            sceneNames.Add(step.Scene);
        PatchHelper.Log($"[VfxIso] start scenes={sceneNames.Count} steps={steps.Count} blocks={plan.Count} " +
                        $"controls={ControlBlocks} block_ms={BlockMs:F0} respawn_ms={RespawnMs:F0} seed={PlanSeed}");

        foreach (Block block in plan)
            await RunBlockAsync(block);

        Stop("completed");
    }

    private static List<Step> BuildSteps(string spec)
    {
        var steps = new List<Step>();
        foreach (string scene in ResolveScenes(spec))
        {
            SceneInfo info = DescribeScene(scene);
            if (!info.Ok)
                continue;
            steps.Add(new Step(scene, VariantUntouched, "untouched", "untouched", null));
            foreach (string component in info.Components)
                steps.Add(new Step(scene, 0, $"solo_{component}", "solo", component));
            for (int i = 0; i < info.ParticleSystems; i++)
                steps.Add(new Step(scene, i, $"collision_off_system_{i}", "collision", null));
            if (info.ParticleSystems > 1)
                steps.Add(new Step(scene, VariantCollisionOffAll, "collision_off_all", "collision", null));
        }
        return steps;
    }

    private static List<string> ResolveScenes(string spec)
    {
        var scenes = new List<string>();
        if (string.IsNullOrWhiteSpace(spec))
            return scenes;

        if (spec.Contains("res://", StringComparison.Ordinal))
        {
            foreach (string raw in spec.Split(','))
            {
                string path = raw.Trim();
                if (!path.EndsWith(".tscn", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (path.Contains("creature_visuals", StringComparison.OrdinalIgnoreCase)
                    || path.Contains("encounters", StringComparison.OrdinalIgnoreCase))
                {
                    PatchHelper.Log($"[VfxIso] {path} refused: mounting Spine creature scenes outside combat " +
                                    "aborts the process. Use preload_diag_combat_ablate instead.");
                    continue;
                }
                if (ResourceLoader.Exists(path, ""))
                    scenes.Add(path);
                else
                    PatchHelper.Log($"[VfxIso] csv {path} not in this pck, dropped.");
            }
            return scenes;
        }

        string nameFilter = spec.Trim();
        foreach (string root in SceneSearchRoots)
        {
            var perRoot = new List<string>();
            CollectScenesRecursive(root, nameFilter, perRoot, 0);
            perRoot.Sort(StringComparer.Ordinal);
            foreach (string found in perRoot)
            {
                if (scenes.Count >= MaxScenes)
                {
                    PatchHelper.Log($"[VfxIso] filter \"{nameFilter}\" hit the scene cap ({MaxScenes}), {found} and later ones not ladderred.");
                    return scenes;
                }
                scenes.Add(found);
            }
        }
        return scenes;
    }

    private static void CollectScenesRecursive(string path, string nameFilter, List<string> found, int depth)
    {
        if (depth > 4 || found.Count >= MaxScenes)
            return;
        DirAccess dir = DirAccess.Open(path);
        if (dir == null)
            return;
        dir.ListDirBegin();
        while (true)
        {
            string name = dir.GetNext();
            if (string.IsNullOrEmpty(name))
                break;
            if (dir.CurrentIsDir())
            {
                CollectScenesRecursive(path + "/" + name, nameFilter, found, depth + 1);
                continue;
            }
            if (!name.EndsWith(".tscn", StringComparison.OrdinalIgnoreCase))
                continue;
            if (name.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            found.Add(path + "/" + name);
        }
        dir.ListDirEnd();
        dir.Dispose();
    }

    private sealed class SceneInfo
    {
        public List<string> Components { get; } = new List<string>();
        public int ParticleSystems { get; set; }
        public bool Ok { get; set; }
    }

    // Loaded and walked but never added to the tree, so no _Ready runs and a combat-only script cannot
    // throw while we are only describing it. The order printed here is the order the variant names refer
    // to: components are matched by node name at mount time, particle systems by enumeration order, which
    // is what makes "solo_Feelers" and "collision_off_system_1" name something.
    private static SceneInfo DescribeScene(string scenePath)
    {
        var info = new SceneInfo();
        try
        {
            if (!ResourceLoader.Exists(scenePath, ""))
            {
                PatchHelper.Log($"[VfxIso] anatomy {scenePath}: not in this pck, skipped.");
                return info;
            }
            if (ResourceLoader.Load<Resource>(scenePath, null, ResourceLoader.CacheMode.Reuse) is not PackedScene packed)
            {
                PatchHelper.Log($"[VfxIso] anatomy {scenePath}: not a PackedScene, skipped.");
                return info;
            }
            Node probe = packed.Instantiate();
            if (probe == null)
            {
                PatchHelper.Log($"[VfxIso] anatomy {scenePath}: instantiate returned null, skipped.");
                return info;
            }
            foreach (Node child in WalkDescendants(probe))
            {
                if (!IsParticles(child))
                    continue;
                PatchHelper.Log($"[VfxIso] anatomy {scenePath} particles#{info.ParticleSystems} name={child.Name} class={child.GetClass()} " +
                                $"amount={ReadProp(child, "amount")} one_shot={ReadProp(child, "one_shot")} " +
                                $"lifetime={ReadProp(child, "lifetime")} preprocess={ReadProp(child, "preprocess")} " +
                                $"collision_mode={ReadMaterialProp(child, "collision_mode")} trail_life_max={ReadMaterialProp(child, "trail_life_max")} " +
                                $"visibility_rect={ReadProp(child, "visibility_rect")}");
                info.ParticleSystems++;
            }
            int skipped = 0;
            foreach (Node child in probe.GetChildren())
            {
                if (!SubtreeHasCanvasItem(child))
                    continue;
                if (info.Components.Count >= MaxComponents)
                {
                    skipped++;
                    continue;
                }
                PatchHelper.Log($"[VfxIso] anatomy {scenePath} component#{info.Components.Count} name={child.Name} class={child.GetClass()} " +
                                $"visible={ReadProp(child, "visible")} nodes={CountDescendants(child)} particles={CountParticles(child)} " +
                                $"tex={ReadProp(child, "texture")} region_rect={ReadProp(child, "region_rect")} " +
                                $"amount={ReadProp(child, "amount")} visibility_rect={ReadProp(child, "visibility_rect")}");
                info.Components.Add(child.Name.ToString());
            }
            PatchHelper.Log($"[VfxIso] anatomy {scenePath}: nodes={CountDescendants(probe)} particle_systems={info.ParticleSystems} " +
                            $"components={info.Components.Count} components_dropped={skipped}");
            info.Ok = true;
            probe.Free();
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[VfxIso] anatomy {scenePath} failed: {exception.GetType().Name} {exception.Message}");
        }
        return info;
    }

    private static List<Block> BuildPlan(List<Step> steps)
    {
        var indices = new List<int>();
        for (int i = 0; i < ControlBlocks; i++)
            indices.Add(-1);
        for (int s = 0; s < steps.Count; s++)
            for (int repeat = 0; repeat < BlocksPerVariant; repeat++)
                indices.Add(s);

        var random = new Random(PlanSeed);
        for (int i = indices.Count - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (indices[i], indices[j]) = (indices[j], indices[i]);
        }

        var plan = new List<Block>();
        foreach (int index in indices)
            plan.Add(new Block(index < 0 ? null : steps[index]));
        return plan;
    }

    private static async System.Threading.Tasks.Task RunBlockAsync(Block block)
    {
        ClearLive();
        double start = Time.GetTicksMsec();
        double previousTick = start;
        double nextSpawn = start;
        double sumMs = 0.0, maxMs = 0.0, sumGpu = 0.0, maxGpu = 0.0, sumCpuRender = 0.0;
        int frames = 0, samples = 0, spawns = 0, systemsPatched = 0, componentsHidden = 0;

        while (true)
        {
            await _tree.ToSignal(_tree, SceneTree.SignalName.ProcessFrame);
            double now = Time.GetTicksMsec();
            if (now - start >= BlockMs)
                break;

            // A one-shot vfx scene frees itself after its burst, so it must be re-fired; a creature scene is
            // a standing visual, and re-mounting it every 2.8 s would measure the mount, not the drawing.
            bool wantSpawn = !block.Control && (spawns == 0 || block.Step.Respawn);
            if (wantSpawn && now >= nextSpawn && Spawn(block.Step, ref systemsPatched, ref componentsHidden) != null)
            {
                spawns++;
                nextSpawn = now + RespawnMs;
            }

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

        string label = block.Control ? "CONTROL" : $"{System.IO.Path.GetFileNameWithoutExtension(block.Step.Scene)}:{block.Step.Tag}";
        PatchHelper.Log($"[VfxIso] block \"{label}\" frames={frames} wall_ms={Time.GetTicksMsec() - start:F0} spawns={spawns} " +
                        $"patched_systems={systemsPatched} components_hidden={componentsHidden} " +
                        $"frame_avg_ms={(frames > 0 ? sumMs / frames : 0):F2} frame_max_ms={maxMs:F1} " +
                        $"gpu_avg_ms={(samples > 0 ? sumGpu / samples : -1):F2} gpu_max_ms={maxGpu:F2} " +
                        $"render_cpu_avg_ms={(samples > 0 ? sumCpuRender / samples : -1):F2} " +
                        $"draws={Monitor(Performance.Monitor.RenderTotalDrawCallsInFrame)} prims={Monitor(Performance.Monitor.RenderTotalPrimitivesInFrame)}");
        ClearLive();
    }

    private static Node Spawn(Step step, ref int systemsPatched, ref int componentsHidden)
    {
        try
        {
            if (_layer == null || !GodotObject.IsInstanceValid(_layer))
                _layer = CreateLayer();
            if (_layer == null)
                return null;
            if (ResourceLoader.Load<Resource>(step.Scene, null, ResourceLoader.CacheMode.Reuse) is not PackedScene packed)
                return null;
            Node instance = packed.Instantiate();
            if (instance == null)
                return null;
            instance.Name = $"VfxIso_{step.Variant}";
            instance.ProcessMode = Node.ProcessModeEnum.Always;
            if (instance is CanvasItem canvasItem)
            {
                canvasItem.Visible = true;
                canvasItem.ZIndex = 200;
                canvasItem.ZAsRelative = false;
            }
            if (instance is Node2D node2D && _tree.Root != null)
                node2D.Position = new Vector2(_tree.Root.Size.X * 0.5f, _tree.Root.Size.Y * 0.5f);
            if (step.Kind == "collision")
                systemsPatched += ApplyCollisionOff(instance, step.Variant);
            else if (step.Kind == "solo")
                componentsHidden += ApplySolo(instance, step.Target);
            _layer.AddChild(instance);
            Live.Add(instance);
            return instance;
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[VfxIso] spawn failed for {step.Scene}: {exception.GetType().Name} {exception.Message}");
            return null;
        }
    }

    private static Node CreateLayer()
    {
        Node parent = _tree?.Root;
        if (parent == null || !GodotObject.IsInstanceValid(parent))
            return null;
        var layer = new Control
        {
            Name = "VfxIsoLayer",
            LayoutMode = 1,
            AnchorRight = 1f,
            AnchorBottom = 1f,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            ZIndex = 200,
            ZAsRelative = false,
        };
        layer.ProcessMode = Node.ProcessModeEnum.Always;
        parent.AddChild(layer);
        return layer;
    }

    // Solo variant: keep exactly one named root component drawing, switch the rest off. This is the
    // component-level counterpart of the per-system collision ladder - with a standing creature scene the
    // cost can live in a texture/mesh subtree that has no particle system at all, so "collision_off" alone
    // cannot name it.
    private static int ApplySolo(Node instance, string target)
    {
        int hidden = 0;
        bool kept = false;
        foreach (Node child in instance.GetChildren())
        {
            if (!SubtreeHasCanvasItem(child))
                continue;
            if (!kept && child.Name.ToString() == target)
            {
                kept = true;
                continue;
            }
            hidden += HideSubtree(child);
        }
        if (!kept)
            PatchHelper.Log($"[VfxIso] solo target \"{target}\" not found under {instance.Name} at mount time, block = whole scene.");
        return hidden;
    }

    private static int HideSubtree(Node node)
    {
        if (node is CanvasItem canvasItem)
        {
            if (!canvasItem.Visible)
                return 0;
            canvasItem.Visible = false;
            return 1;
        }
        int hidden = 0;
        foreach (Node child in node.GetChildren())
            hidden += HideSubtree(child);
        return hidden;
    }

    private static bool SubtreeHasCanvasItem(Node node)
    {
        if (node is CanvasItem)
            return true;
        foreach (Node child in node.GetChildren())
        {
            if (SubtreeHasCanvasItem(child))
                return true;
        }
        return false;
    }

    private static int CountParticles(Node root)
    {
        int count = 0;
        foreach (Node node in WalkDescendants(root))
        {
            if (IsParticles(node))
                count++;
        }
        return count;
    }

    private static int ApplyCollisionOff(Node instance, int variant)
    {
        int touched = 0;
        int index = 0;
        foreach (Node child in WalkDescendants(instance))
        {
            if (!IsParticles(child))
                continue;
            if ((variant == VariantCollisionOffAll || variant == index) && PatchProcessMaterial(child, "collision_mode", 0))
                touched++;
            index++;
        }
        return touched;
    }

    // Godot 4 gives Node no property-introspection accessor and the C# binding has no shared Particles2D
    // base class, so particle systems are recognised by native class name and read through Variant.
    private static bool IsParticles(Node node) => node.GetClass().EndsWith("Particles2D", StringComparison.Ordinal);

    // The process material is a shared sub-resource: clone before writing, or an "off" block would
    // disarm the scene for every later block in the same session and the ladder would read itself flat.
    private static bool PatchProcessMaterial(Node child, string property, Variant value)
    {
        if (!IsParticles(child))
            return false;
        Variant material = child.Get("process_material");
        if (material.VariantType != Variant.Type.Object)
            return false;
        GodotObject source = material.AsGodotObject();
        if (source == null || !source.HasMethod("duplicate"))
            return false;
        GodotObject copy = source.Call("duplicate").AsGodotObject();
        if (copy == null)
            return false;
        copy.Set(property, value);
        child.Set("process_material", copy);
        return true;
    }

    private static IEnumerable<Node> WalkDescendants(Node root)
    {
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

    private static int CountDescendants(Node root)
    {
        int count = 0;
        foreach (Node _ in WalkDescendants(root))
            count++;
        return count;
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
            PatchHelper.Log($"[VfxIso] render-time measurement enabled viewport={_measureViewport.Id} (absolute ms include the timestamp-query overhead; compare blocks within this run only)");
        }
        catch (Exception exception)
        {
            _measureViewport = default;
            PatchHelper.Log($"[VfxIso] measurement enable failed: {exception.GetType().Name} {exception.Message}");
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

    private static void ClearLive()
    {
        foreach (Node node in Live)
        {
            if (GodotObject.IsInstanceValid(node))
                node.QueueFree();
        }
        Live.Clear();
    }

    private static void Stop(string reason)
    {
        ClearLive();
        if (_layer != null && GodotObject.IsInstanceValid(_layer))
            _layer.QueueFree();
        _layer = null;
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
        PatchHelper.Log($"[VfxIso] done reason={reason} t={Time.GetTicksMsec()}");
    }
}
