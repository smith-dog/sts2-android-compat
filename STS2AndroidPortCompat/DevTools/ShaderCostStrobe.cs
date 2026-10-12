using System;
using System.Collections.Generic;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// Prices the game's OWN shaders in counts-per-fragment on this GPU.
//
// CalibStrobe (see its header) turned the KGSL countables into real instruments: g25_c17/c18 count
// 1.13 per shaded fragment and do not move when the ALU chain is multiplied, g10_c8 counts ~14-18 for a
// trivial full-screen canvas program and ~1 more per added instruction per fragment. Applying those to
// the round-12 combat data gave the split the whole task was after: in the plateau the shaded fill rises
// x1.34-1.36 while the shader-core work per fragment rises x5.5-5.9 (11.5 -> 67.5 counts per fragment).
// The remaining question is arithmetic, not observation: 67.5 counts per fragment is a program cost, so
// which shipped program is that expensive, and how much area would it have to cover to pull the combat
// average from 11.5 to 67.5?
//
// This probe answers the first half by itself. It fills the viewport with ONE quad carrying one shipped
// shader at a time, at the menu, and each phase is read with the calibrated counters:
//   counts per fragment = (g10_c8 rate in the slot - rate in A) / one screen of fragments
// A trivial program prices at 14-18, so anything coming back at 60+ is a plateau candidate without any
// further inference. L0 first and AL last bracket the list: they are the same program, so if they do not
// agree the baseline drifted and the middle of the list is not usable.
//
// Shader paths are resolved by walking res:// at runtime instead of being hardcoded: the pck index gives
// file *names*, the earlier static scans showed the same leaf under more than one directory, and a
// guessed path would silently price nothing. Gated by `preload_diag_shader_cost`, runs once, then removes
// its own nodes and goes inert.
public static class ShaderCostStrobe
{
    private const int FramesPerPhase = 240;
    // 60 smooth frames (1 s) was not enough to get past the VFX warmup: the first pricing run had the
    // warmup's 800-980ms stalls landing inside the hsv_compat/dark_blur slots, which is exactly the mixed
    // baseline the abort guard is for. A 15 s uninterrupted smooth streak is only reachable after the
    // warmup's burst has passed, so the slots start on a settled menu.
    private const int SmoothFramesToStart = 900;
    private const double SmoothFrameMs = 25.0;
    private const int MaxPhases = 26;

    // The leaves proven live in combat by rounds 9-13 (the top of the per-frame dumps), plus the compat
    // overlays this port ships and the screen-reading set named by ScreenTextureProbe.
    private static readonly string[] TargetLeafs =
    [
        "hsv_compat.gdshader",
        "flipbook_compat.gdshader",
        "row_flipbook_compat.gdshader",
        "dark_blur_compat.gdshader",
        "overlay_blend_compat.gdshader",
        "card_canvas_group_blur_compat.gdshader",
        "card_ripple.gdshader",
        "relic.gdshader",
        "dissolve.gdshader",
        "vfx_common_particle_shader.gdshader",
        "vfx_grayscale_particle_shader.gdshader",
        "vfx_ring_polar_shader.gdshader",
        "vfx_ui_low_hp_border_shader.gdshader",
        "vfx_potion_liquid_overlay_shader.gdshader",
        "vfx_card_trails.gdshader",
        "doom_bar.gdshader",
        "sand_fall_post_compat.gdshader",
        "water_reflection_post_compat.gdshader",
        "radial_blur_compat.gdshader",
        "screen_distortion_compat.gdshader",
    ];

    // Round 14's area-ranked dump (F301) put a single instance of an EMBEDDED sub-resource at the top of
    // the combat fill list: 1.50 screens, permanently visible in both states, on Game:ColorRect:GameTransitionRect.
    // The res:// walk above only enumerates *.gdshader files, so `.tres::Shader_xxx` sub-resources were
    // never priced - and the plateau's extra work measures ~168 counts per added fragment, i.e. heavier
    // than every program priced so far (max 35.6). These paths are priced first so a phase cap can never
    // cut them out.
    private static readonly string[] TargetPaths =
    [
        "res://materials/transitions/ironclad_transition_mat.tres::Shader_spnx5",
    ];

    private static bool _armed;
    private static bool _enabled;
    private static bool _broken;
    private static bool _done;
    private static bool _started;

    private static CanvasLayer _layer;
    private static ColorRect _quad;
    private static ShaderMaterial _material;
    private static Shader _trivial;
    private static double _quadFrags;
    private static int _cursor = -1;
    private static int _phaseFrames;
    private static int _smoothRun;
    private static int _waitFrames;
    private static double _phaseSumMs;
    private static double _phaseMaxMs;

    private readonly struct Slot
    {
        public Slot(string label, Shader shader, string path)
        {
            Label = label;
            Shader = shader;
            Path = path;
        }

        public string Label { get; }
        public Shader Shader { get; }
        public string Path { get; }
    }

    private static readonly List<Slot> Slots = new();
    private static readonly Dictionary<string, string> Found = new(StringComparer.Ordinal);
    private static readonly List<string> _firstEntries = new();
    private static int _entriesSeen;

    public static void OnFrame(double frameMs, int frame, string gamePhase)
    {
        if (_broken || _done)
            return;
        if (!_armed)
        {
            _armed = true;
            _enabled = AndroidSettingsBridge.GetBool("preload_diag_shader_cost", false);
            if (_enabled)
                PatchHelper.Log($"[ShaderCost] probe armed v1: {TargetLeafs.Length} target leaves, " +
                    $"{FramesPerPhase} frames per slot.");
            return;
        }
        if (!_enabled)
            return;
        try
        {
            if (!_started)
            {
                WaitForBaseline(frameMs, frame, gamePhase);
                return;
            }
            Step(frameMs, frame, gamePhase);
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[ShaderCost] disabled: {exception.Message}");
            TearDown();
        }
    }

    private static bool OutOfRun(string gamePhase) =>
        gamePhase is "no-run" or "no-room" or "no-run-manager";

    private static void WaitForBaseline(double frameMs, int frame, string gamePhase)
    {
        if (!OutOfRun(gamePhase))
            _smoothRun = 0;
        else if (frameMs < SmoothFrameMs)
            _smoothRun++;
        else
            _smoothRun = 0;
        _waitFrames++;
        if (_waitFrames % 600 == 0)
            PatchHelper.Log($"[ShaderCost] waiting phase={gamePhase} smooth={_smoothRun}/{SmoothFramesToStart}");
        if (_smoothRun >= SmoothFramesToStart)
            Start(frame, gamePhase);
    }

    private static void Start(int frame, string gamePhase)
    {
        SceneTree tree = Engine.GetMainLoop() as SceneTree;
        if (tree?.Root == null)
        {
            _done = true;
            PatchHelper.Log("[ShaderCost] no scene tree, probe disabled.");
            return;
        }
        Vector2 screen = tree.Root.GetVisibleRect().Size;
        _quadFrags = (double)screen.X * screen.Y;
        _trivial = BuildTrivial();
        BuildSlots();

        _layer = new CanvasLayer { Name = "T51ShaderCost", Layer = 200 };
        _quad = new ColorRect
        {
            Position = Vector2.Zero,
            Size = new Vector2(screen.X, screen.Y),
            Color = new Color(0.7f, 0.7f, 0.7f, 1f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false,
        };
        _material = new ShaderMaterial { Shader = _trivial };
        _quad.Material = _material;
        _layer.AddChild(_quad);
        tree.Root.AddChild(_layer);
        _started = true;
        _cursor = 0;

        PatchHelper.Log($"[ShaderCost] start screen={screen.X:F0}x{screen.Y:F0} quad_frags={_quadFrags:F0} " +
            $"slots={Slots.Count} phase={gamePhase} frame={frame} found={Found.Count} " +
            $"pck_entries={_entriesSeen} first={( _firstEntries.Count == 0 ? "none" : string.Join(",", _firstEntries))} " +
            $"missing={(Missing().Count == 0 ? "none" : string.Join(",", Missing()))} " +
            $"unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        Advance(frame);
    }

    // Walk the packed filesystem once (DirAccess reads the pck like a directory) and keep the full res://
    // path of every target leaf, so pricing attaches to the resource the game itself loads.
    // Godot's directory iteration is a begin/get-next/end cursor: without ListDirBegin() GetNext() returns
    // "" at once, which is how the first build of this probe came back with found=0 and priced nothing.
    private static void Walk(string path, int depth)
    {
        if (depth > 8)
            return;
        using DirAccess dir = DirAccess.Open(path);
        if (dir == null)
            return;
        dir.ListDirBegin();
        string entry = dir.GetNext();
        while (entry != string.Empty)
        {
            if (entry == "." || entry == "..")
            {
                entry = dir.GetNext();
                continue;
            }
            _entriesSeen++;
            if (_entriesSeen <= 12)
                _firstEntries.Add(path + "/" + entry);
            string full = path + "/" + entry;
            if (DirAccess.DirExistsAbsolute(full))
                Walk(full, depth + 1);
            else if (entry.EndsWith(".gdshader", StringComparison.Ordinal) &&
                (!Found.TryGetValue(entry, out string seen) || full.Length < seen.Length))
                Found[entry] = full;
            entry = dir.GetNext();
        }
        dir.ListDirEnd();
    }

    private static void BuildSlots()
    {
        Walk("res://", 0);
        Slots.Add(new Slot("L0", _trivial, "(built-in)"));
        Slots.Add(new Slot("A", null, null));
        foreach (string path in TargetPaths)
        {
            Shader embedded = GD.Load<Shader>(path);
            if (embedded == null)
            {
                PatchHelper.Log($"[ShaderCost] load failed {path}");
                continue;
            }
            Slots.Add(new Slot("EMBED:" + Short(path), embedded, path));
        }
        foreach (string leaf in TargetLeafs)
        {
            if (!Found.TryGetValue(leaf, out string path))
                continue;
            Shader shader = GD.Load<Shader>(path);
            if (shader == null)
            {
                PatchHelper.Log($"[ShaderCost] load failed {path}");
                continue;
            }
            Slots.Add(new Slot(leaf[..^".gdshader".Length], shader, path));
            if (Slots.Count >= MaxPhases)
                break;
        }
        Slots.Add(new Slot("AL", _trivial, "(built-in)"));
    }

    private static List<string> Missing()
    {
        List<string> missing = new();
        foreach (string leaf in TargetLeafs)
        {
            if (!Found.ContainsKey(leaf))
                missing.Add(leaf);
        }
        return missing;
    }

    private static void Step(double frameMs, int frame, string gamePhase)
    {
        if (!OutOfRun(gamePhase))
        {
            _done = true;
            PatchHelper.Log($"[ShaderCost] ABORTED mid-slot: phase={gamePhase} at slot={Current()} " +
                $"frame={frame} - mixed baseline, this sequence is not usable.");
            TearDown();
            return;
        }
        _phaseFrames++;
        _phaseSumMs += frameMs;
        if (frameMs > _phaseMaxMs)
            _phaseMaxMs = frameMs;
        if (_phaseFrames < FramesPerPhase)
            return;

        Slot slot = Slots[_cursor];
        PatchHelper.Log($"[ShaderCost] end slot={slot.Label} path={slot.Path} frames={_phaseFrames} " +
            $"avg_ms={_phaseSumMs / _phaseFrames:F2} max_ms={_phaseMaxMs:F1} " +
            $"draws={(int)Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame)} " +
            $"prims={(long)Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame)} " +
            $"unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        _cursor++;
        if (_cursor >= Slots.Count)
        {
            PatchHelper.Log($"[ShaderCost] done slots={Slots.Count} frame={frame} " +
                $"unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
            _done = true;
            TearDown();
            return;
        }
        Advance(frame);
    }

    private static void Advance(int frame)
    {
        Slot slot = Slots[_cursor];
        // A draws nothing (the game's own work only); every other slot shows the one full-screen quad.
        _quad.Visible = slot.Label != "A";
        if (slot.Shader != null)
            _material.Shader = slot.Shader;
        _phaseFrames = 0;
        _phaseSumMs = 0;
        _phaseMaxMs = 0;
        PatchHelper.Log($"[ShaderCost] begin slot={slot.Label} path={slot.Path} visible={_quad.Visible} " +
            $"program={Profile(slot.Shader)} frame={frame} unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
    }

    private static string Current() => _cursor >= 0 && _cursor < Slots.Count ? Slots[_cursor].Label : "pre";

    private static string Short(string path)
    {
        int slash = path.LastIndexOf('/');
        string leaf = slash < 0 ? path : path[(slash + 1)..];
        return leaf.Length > 44 ? leaf[..44] : leaf;
    }

    // The static shape of the program that the price is supposed to explain: loops and branches are the
    // only things that can make one fragment cost 5-6 times another fragment of the same shader, and
    // screen reads show up here as well as in the measured fill (CalibStrobe saw a screen-reading program
    // cost 2.2-2.6 screens for a one-screen quad).
    private static string Profile(Shader shader)
    {
        if (shader == null)
            return "none";
        try
        {
            string code = shader.GetCode() ?? string.Empty;
            return $"bytes={code.Length} loops={CountOf(code, "for(") + CountOf(code, "for (")} " +
                $"branch={CountOf(code, "if(") + CountOf(code, "if (")} taps={CountOf(code, "texture(")} " +
                $"discard={CountOf(code, "discard")} screen={CountOf(code, "screen_texture")}";
        }
        catch (Exception exception)
        {
            return $"profile_failed:{exception.Message}";
        }
    }

    private static int CountOf(string text, string needle)
    {
        int count = 0;
        int at = 0;
        while ((at = text.IndexOf(needle, at, StringComparison.Ordinal)) >= 0)
        {
            count++;
            at += needle.Length;
        }
        return count;
    }

    // Same program CalibStrobe measured at 14-18 counts per fragment, so the two probes share a reference.
    private static Shader BuildTrivial()
    {
        var shader = new Shader();
        shader.Code = "shader_type canvas_item;\nvoid fragment() {\n" +
            "\tCOLOR = vec4(vec3(fract(UV.x + UV.y * 0.5 + TIME * 0.001)), 1.0);\n}\n";
        return shader;
    }

    private static void TearDown()
    {
        if (_layer == null)
            return;
        _layer.QueueFree();
        _layer = null;
        _quad = null;
        _material = null;
    }
}
