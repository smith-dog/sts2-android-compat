using System;
using System.Collections.Generic;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// Round 17 proved the carrier causally at the menu: injecting one live copy of
// res://scenes/vfx/vfx_slime_impact.tscn moves 16.73 ms/frame to 40.80 ms/frame, and four copies are no worse
// than one (40.97-41.00). Draws rise by 3 per instance, primitives by ~200, and the main thread stays at
// setup_cpu=0.05 ms - so the ~24 ms is a per-frame STEP that appears as soon as any GPU particle system is
// active, not a throughput cost. That is why eight rounds of fill/shader pricing never found it: they were
// measuring the other axis.
//
// This version turns the injection into a variant ladder: the dose stays at one instance and ONE property
// changes per block, so the step can be attributed to a property of the scene rather than to "particles".
//   V0 none                                  control
//   V1 untouched scene                       positive control, must reproduce the +24 ms
//   V2 collision_mode=NONE on BOTH systems   the round-18 cut that isolated the flag
//   V8 collision_mode=NONE on `clumps` only  the dark blob flipbook (collision_base_size 0.0)
//   V9 collision_mode=NONE on `droplets` only the green spray (collision_base_size 0.7)
// V2 cleared both flagged systems at once, so it could never say WHICH of them pays - the user's eye says the
// green one. V8/V9 hold everything else constant (both systems still emit, both still draw) and flip the flag
// on one system only. Pre-registered readings:
//   V9 ~ 16.7 and V8 ~ 40.8  -> droplets (the green spray) alone carries the cost.
//   V8 ~ 16.7 and V9 ~ 40.8  -> clumps carries it, i.e. the observation is inverted.
//   both ~ 40.8, only V2 low -> EITHER rigid system arms the whole fixed pass; then "green vs black" is not a
//                              cost split and must not be reported as one.
// Everything stays at the menu where combat intensity is identically zero, blocks are randomized with a fixed
// seed, and the ladder is one self-terminating run. Gated by `preload_diag_slime_strobe`.
public static class SlimeImpactStrobe
{
    private const string ScenePath = "res://scenes/vfx/vfx_slime_impact.tscn";
    private const double BlockMs = 9000.0;
    private const double RespawnMs = 2800.0;   // the scene self-frees at _lifetime=3.0, so keep it re-firing
    private const int SmoothFramesToStart = 600;
    private const double SmoothFrameMs = 25.0;
    private const int ControlBlocks = 4;
    private const int BlocksPerVariant = 2;
    // V3..V7 are deliberately dropped: round 18 already priced them (all +24, i.e. not the cause).
    private static readonly int[] Ladder = { 1, 2, 8, 9 };

    private static bool _armed;
    private static bool _enabled;
    private static bool _broken;
    private static int _stable;
    private static int _phaseIndex = -1;
    private static int[] _plan = Array.Empty<int>();

    private static PackedScene _scene;
    private static CanvasLayer _layer;
    private static SceneTree _tree;
    private static readonly List<Node> Live = new();

    private static double _blockStartMs;
    private static double _blockNextSpawn;
    private static double _blockFrames;
    private static double _blockSumMs;
    private static double _blockMaxMs;
    private static int _blockSpawns;
    private static string _blockApplied = "none";

    public static void OnFrame(double frameMs, int frame, string phase)
    {
        if (_broken)
            return;
        if (!_armed)
        {
            _armed = true;
            _enabled = AndroidSettingsBridge.GetBool("preload_diag_slime_strobe", false);
            return;
        }
        if (!_enabled)
            return;

        try
        {
            if (_plan.Length == 0)
            {
                // Only ever start from a settled menu: a run in progress would make this paint over play.
                if (phase != "no-run" || frameMs > SmoothFrameMs)
                    _stable = 0;
                else
                    _stable++;
                if (_stable >= SmoothFramesToStart)
                {
                    Start();
                    if (!_broken)
                        OpenBlock(Time.GetTicksMsec());
                }
                return;
            }

            if (phase != "no-run")
            {
                PatchHelper.Log($"[SlimeStrobe] ABORTED at block={_phaseIndex} variant=V{CurrentVariant()} " +
                                $"phase={phase} t={Time.GetTicksMsec()} - leaving the menu stops the injection.");
                Stop(true);
                return;
            }

            double now = Time.GetTicksMsec();
            if (CurrentVariant() > 0 && now >= _blockNextSpawn)
            {
                ClearLive();
                Spawn();
                _blockNextSpawn = now + RespawnMs;
            }
            _blockFrames++;
            _blockSumMs += frameMs;
            if (frameMs > _blockMaxMs)
                _blockMaxMs = frameMs;

            if (now - _blockStartMs >= BlockMs)
            {
                CloseBlock(now, phase);
                _phaseIndex++;
                if (_phaseIndex >= _plan.Length)
                {
                    Stop(false);
                    return;
                }
                OpenBlock(now);
            }
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[SlimeStrobe] probe disabled: {exception.Message}");
            Stop(true);
        }
    }

    private static int CurrentVariant() =>
        _phaseIndex >= 0 && _phaseIndex < _plan.Length ? _plan[_phaseIndex] : 0;

    private static void Start()
    {
        _scene = GD.Load<PackedScene>(ScenePath);
        if (_scene == null)
        {
            _broken = true;
            PatchHelper.Log($"[SlimeStrobe] cannot load {ScenePath}, probe disabled.");
            return;
        }
        if (!(Engine.GetMainLoop() is SceneTree tree))
        {
            _broken = true;
            PatchHelper.Log("[SlimeStrobe] no scene tree, probe disabled.");
            return;
        }
        _tree = tree;
        _layer = new CanvasLayer { Layer = 200, Name = "AndroidSlimeStrobeLayer" };
        _tree.Root.AddChild(_layer);
        _plan = BuildPlan();
        _phaseIndex = 0;
        PatchHelper.Log($"[SlimeStrobe] armed v3 scene={ScenePath} block_ms={BlockMs:F0} dose=1 " +
                        $"respawn_ms={RespawnMs:F0} controls={ControlBlocks} ladder={LadderText()} " +
                        $"x{BlocksPerVariant} blocks={_plan.Length} plan={string.Join(",", _plan)} " +
                        $"t={Time.GetTicksMsec()} unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
    }

    private static string LadderText()
    {
        string text = "";
        foreach (int variant in Ladder)
        {
            text += (text.Length == 0 ? "" : ",") + "V" + variant;
        }
        return text;
    }

    // Randomized block order, fixed seed: reproducible, and known before the run starts.
    private static int[] BuildPlan()
    {
        List<int> indices = new();
        for (int i = 0; i < ControlBlocks; i++)
        {
            indices.Add(0);
        }
        foreach (int variant in Ladder)
        {
            for (int repeat = 0; repeat < BlocksPerVariant; repeat++)
            {
                indices.Add(variant);
            }
        }
        Random random = new(20261012);
        for (int i = indices.Count - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (indices[i], indices[j]) = (indices[j], indices[i]);
        }
        return indices.ToArray();
    }

    private static void Spawn()
    {
        if (_scene == null || _layer == null)
            return;
        int variant = CurrentVariant();
        Node instance = _scene.Instantiate();
        if (instance is Node2D node2D)
        {
            Vector2 center = new(_tree.Root.Size.X * 0.5f, _tree.Root.Size.Y * 0.5f);
            node2D.Position = center;
        }
        _blockApplied = ApplyVariant(instance, variant);
        _layer.AddChild(instance);
        Live.Add(instance);
        _blockSpawns++;
    }

    // Property paths and native accessors rather than the C# binding types: Godot 4 has no shared Particles2D
    // base class and the generator renames GPUParticles2D, so a typed cast here would be a casing risk.
    // Sub-resources of an instantiated scene are shared with every later instance, so anything mutated is
    // duplicated first - otherwise a variant would silently rewrite the positive control that runs after it.
    private static string ApplyVariant(Node instance, int variant)
    {
        if (variant == 1)
            return "untouched";

        List<Node> children = new();
        foreach (Node child in instance.GetChildren())
        {
            children.Add(child);
        }

        int touched = 0;
        foreach (Node child in children)
        {
            switch (variant)
            {
                case 2:
                    if (PatchProcessMaterial(child, "collision_mode", 0))
                        touched++;
                    break;
                case 8:
                    if (child.Name == "clumps" && PatchProcessMaterial(child, "collision_mode", 0))
                        touched++;
                    break;
                case 9:
                    if (child.Name == "droplets" && PatchProcessMaterial(child, "collision_mode", 0))
                        touched++;
                    break;
            }
        }
        return variant switch
        {
            2 => $"collision_mode_none_both:{touched}",
            8 => $"collision_off_clumps_only:{touched}",
            9 => $"collision_off_droplets_only:{touched}",
            _ => $"unhandled_v{variant}",
        };
    }

    // Godot 4 gives Node no property-introspection accessor and has no shared Particles2D base class
    // in the C# binding, so the systems in this scene are recognised by their native class name.
    private static bool IsParticles(Node node) =>
        node.GetClass().EndsWith("Particles2D", StringComparison.Ordinal);

    // Clone the process material before writing, so the change is local to this instance.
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

    private static void ClearLive()
    {
        foreach (Node node in Live)
        {
            if (GodotObject.IsInstanceValid(node))
            {
                node.QueueFree();
            }
        }
        Live.Clear();
    }

    private static void OpenBlock(double now)
    {
        ClearLive();
        int variant = CurrentVariant();
        _blockStartMs = now;
        _blockMaxMs = 0;
        _blockFrames = 0;
        _blockSumMs = 0;
        _blockSpawns = 0;
        _blockApplied = "none";
        _blockNextSpawn = now;
        if (variant > 0)
        {
            Spawn();
            _blockNextSpawn = now + RespawnMs;
        }
        PatchHelper.Log($"[SlimeStrobe] begin block={_phaseIndex} variant=V{variant} applied={_blockApplied} " +
                        $"t={now:F0} unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
    }

    private static void CloseBlock(double now, string phase)
    {
        double mean = _blockFrames > 0 ? _blockSumMs / _blockFrames : 0.0;
        PatchHelper.Log($"[SlimeStrobe] end block={_phaseIndex} variant=V{CurrentVariant()} " +
                        $"applied={_blockApplied} t={now:F0} " +
                        $"unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} frames={_blockFrames:F0} " +
                        $"avg_ms={mean:F2} fps={_blockFrames * 1000.0 / Math.Max(1.0, now - _blockStartMs):F1} " +
                        $"max_ms={_blockMaxMs:F1} spawns={_blockSpawns} phase={phase} " +
                        $"draws={Monitor(Performance.Monitor.RenderTotalDrawCallsInFrame)} " +
                        $"prims={Monitor(Performance.Monitor.RenderTotalPrimitivesInFrame)} " +
                        $"objs={Monitor(Performance.Monitor.RenderTotalObjectsInFrame)}");
        ClearLive();
    }

    private static string Monitor(Performance.Monitor id)
    {
        try
        {
            return Performance.GetMonitor(id).ToString("F0");
        }
        catch (Exception)
        {
            return "n/a";
        }
    }

    private static void Stop(bool aborted)
    {
        ClearLive();
        if (_layer != null && GodotObject.IsInstanceValid(_layer))
        {
            _layer.QueueFree();
        }
        _layer = null;
        _enabled = false;
        PatchHelper.Log($"[SlimeStrobe] done blocks={_plan.Length} aborted={aborted} " +
                        $"t={Time.GetTicksMsec()} unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
    }
}
