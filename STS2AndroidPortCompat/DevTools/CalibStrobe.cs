using System;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// What the KGSL countables actually COUNT - second edition, because the first one left an axis out.
//
// The first calibration run proved: g25_c17/c18 = 1.13 counts per shaded fragment and does NOT move when
// the ALU chain is multiplied (H vs L), while g10_c8 counts 14-18 for a trivial full-screen canvas
// program and ~1 more per added instruction per fragment. Applying that to combat gave fill x1.34-1.50
// and shader-core work per fragment x5.5-6.1 - which then does not add up: 15.8 screens of the most
// expensive shipped program I have priced (33 counts/fragment) produce only 0.83G counts per frame, but
// the plateau measures 1.78G. Layering cannot raise an average (numerator and denominator both grow),
// so at least one of the two meters is state-dependent, and I had to find out which.
//
// Every fill phase in edition 1 wrote alpha 1.0, i.e. it was OPAQUE, and every sampling phase used a
// texture-free program. Two mechanisms were therefore never exercised, and they are exactly the two that
// change cost without changing either the fragment count or the instruction count:
//
//   blend   - a destination read. Same fragments, but the render target has to be fetched and merged,
//             and on this architecture it also defeats any early rejection of covered pixels.
//   fetch   - texel locality. The port runs canvas items with FILTER_LINEAR (no mipmaps) while scaling
//             the whole viewport down (serverScale=0.652), which is the worst case for cache locality:
//             four source texels per fragment from far apart. The same instruction, filtered three ways,
//             costs very different amounts of memory time.
//
// So edition 2 prices a constant fragment load (one viewport, one program with one texture tap) under
// each of those variables:
//   A   nothing
//   Q1  1 opaque quad, no texture                  reference fill
//   B1  1 blended quad (alpha 0.5), no texture     same fragments, + destination read
//   Q4  4 stacked opaque quads                     4x fragments, no destination read
//   B4  4 stacked blended quads                    4x fragments, 4x destination reads
//   TN  noise texture, FILTER_NEAREST              1 scattered fetch per fragment
//   TL  noise texture, FILTER_LINEAR               4 scattered fetches, no mip chain (the port's config)
//   TM  noise texture, FILTER_LINEAR_MIP           4 fetches from adjacent mip levels
// If g10_c8 separates B1 from Q1, or TL from TN/TM, at identical measured fragments, then it is an
// occupancy/latency meter rather than an instruction meter - and the plateau's x6 is stalls, not work.
// That is a different diagnosis with a different remedy, so this run decides the direction of the whole
// task; nothing in it changes what the game draws.
//
// Same discipline as edition 1: self-gated until the game is out of a run AND has delivered 15 s of
// smooth frames (a VFX warmup burst through the sequence would poison the baseline - that is how run 1
// was lost), self-aborting if a run starts mid-sequence, self-terminating and freeing its own nodes.
// Gated by `preload_diag_calib_strobe`.
public static class CalibStrobe
{
    private const int FramesPerPhase = 240;
    private const int Cycles = 3;
    private const int SmoothFramesToStart = 900;
    private const double SmoothFrameMs = 25.0;
    private const int TextureSize = 1024;

    private static readonly string[] Sequence =
    [
        "A", "Q1", "B1", "Q4", "B4", "TN", "TL", "TM",
    ];

    // CanvasItem texture filter values, as ints: the generated enum names have already bitten me once.
    private const int FilterNearest = 1;
    private const int FilterLinear = 2;
    private const int FilterLinearMip = 4;

    private static bool _armed;
    private static bool _enabled;
    private static bool _broken;
    private static bool _done;
    private static bool _started;

    private static CanvasLayer _layer;
    private static ColorRect[] _quads;
    private static TextureRect _texQuad;
    private static ShaderMaterial _opaqueMat;
    private static ShaderMaterial _blendMat;
    private static ImageTexture _noise;

    private static string _phase = "A";
    private static int _phaseFrames;
    private static int _smoothRun;
    private static int _waitFrames;
    private static double _phaseSumMs;
    private static double _phaseMaxMs;
    private static int _cycleIndex;
    private static int _seqCursor;
    private static double _quadFrags;

    public static void OnFrame(double frameMs, int frame, string gamePhase)
    {
        if (_broken || _done)
            return;
        if (!_armed)
        {
            _armed = true;
            _enabled = AndroidSettingsBridge.GetBool("preload_diag_calib_strobe", false);
            if (_enabled)
                PatchHelper.Log($"[CalibStrobe] probe armed v2: seq={string.Join(",", Sequence)} x{Cycles} " +
                    $"at {FramesPerPhase} frames, waits for 15s of smooth out-of-run frames.");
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
            PatchHelper.Log($"[CalibStrobe] disabled: {exception.Message}");
            TearDown();
        }
    }

    // "no-run"/"no-room"/"no-run-manager" is what the recorder's phase readout says outside a run.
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
            PatchHelper.Log($"[CalibStrobe] waiting phase={gamePhase} smooth={_smoothRun}/{SmoothFramesToStart}");
        if (_smoothRun >= SmoothFramesToStart)
            Start(frame, gamePhase);
    }

    private static void Start(int frame, string gamePhase)
    {
        SceneTree tree = Engine.GetMainLoop() as SceneTree;
        if (tree?.Root == null)
        {
            _done = true;
            PatchHelper.Log("[CalibStrobe] no scene tree, probe disabled.");
            return;
        }
        Vector2 screen = tree.Root.GetVisibleRect().Size;
        _quadFrags = (double)screen.X * screen.Y;
        _opaqueMat = new ShaderMaterial { Shader = BuildShader("1.0") };
        _blendMat = new ShaderMaterial { Shader = BuildShader("0.5") };
        _noise = BuildNoise();

        _layer = new CanvasLayer { Name = "T51CalibStrobe", Layer = 200 };
        _quads = new ColorRect[4];
        for (int i = 0; i < _quads.Length; i++)
        {
            var quad = new ColorRect
            {
                Position = Vector2.Zero,
                Size = new Vector2(screen.X, screen.Y),
                Color = new Color(0.7f, 0.7f, 0.7f, 1f),
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Visible = false,
                Material = _opaqueMat,
            };
            _quads[i] = quad;
            _layer.AddChild(quad);
        }
        _texQuad = new TextureRect
        {
            Position = Vector2.Zero,
            Size = new Vector2(screen.X, screen.Y),
            MouseFilter = Control.MouseFilterEnum.Ignore,
            Visible = false,
            Texture = _noise,
        };
        _texQuad.Set("stretch_mode", 1);
        _layer.AddChild(_texQuad);
        tree.Root.AddChild(_layer);
        _started = true;

        PatchHelper.Log($"[CalibStrobe] start screen={screen.X:F0}x{screen.Y:F0} quad_frags={_quadFrags:F0} " +
            $"tex={TextureSize}x{TextureSize} frames_per_phase={FramesPerPhase} cycles={Cycles} " +
            $"phase={gamePhase} frame={frame} stretch={(int)_texQuad.Get("stretch_mode")} " +
            $"unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
        _phase = Sequence[0];
        ApplyPhase(frame);
    }

    private static void Step(double frameMs, int frame, string gamePhase)
    {
        if (!OutOfRun(gamePhase))
        {
            _done = true;
            PatchHelper.Log($"[CalibStrobe] ABORTED mid-phase: phase={gamePhase} was {_phase} at frame={frame} " +
                $"frame_ms={frameMs:F1} - mixed baseline, this sequence is not usable.");
            TearDown();
            return;
        }
        _phaseFrames++;
        _phaseSumMs += frameMs;
        if (frameMs > _phaseMaxMs)
            _phaseMaxMs = frameMs;
        if (_phaseFrames < FramesPerPhase)
            return;

        PatchHelper.Log($"[CalibStrobe] end slot={_phase} path={Meaning(_phase)} frames={_phaseFrames} " +
            $"avg_ms={_phaseSumMs / _phaseFrames:F2} max_ms={_phaseMaxMs:F1} " +
            $"draws={(int)Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame)} " +
            $"prims={(long)Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame)} " +
            $"unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");

        _seqCursor++;
        if (_seqCursor == Sequence.Length)
        {
            _seqCursor = 0;
            _cycleIndex++;
        }
        if (_cycleIndex >= Cycles)
        {
            PatchHelper.Log($"[CalibStrobe] done cycles={Cycles} frame={frame} " +
                $"unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
            _done = true;
            TearDown();
            return;
        }
        _phase = Sequence[_seqCursor];
        _phaseFrames = 0;
        _phaseSumMs = 0;
        _phaseMaxMs = 0;
        ApplyPhase(frame);
    }

    private static void ApplyPhase(int frame)
    {
        if (_quads == null)
            return;
        int opaque = _phase is "Q1" ? 1 : _phase is "Q4" ? _quads.Length : 0;
        int blended = _phase is "B1" ? 1 : _phase is "B4" ? _quads.Length : 0;
        for (int i = 0; i < _quads.Length; i++)
        {
            bool showQuad = i < opaque || i < blended;
            _quads[i].Visible = showQuad;
            if (showQuad)
                _quads[i].Material = i < blended ? _blendMat : _opaqueMat;
        }
        int filter = _phase switch
        {
            "TN" => FilterNearest,
            "TL" => FilterLinear,
            "TM" => FilterLinearMip,
            _ => 0,
        };
        _texQuad.Visible = filter != 0;
        if (filter != 0)
            _texQuad.Set("texture_filter", filter);

        PatchHelper.Log($"[CalibStrobe] begin slot={_phase} path={Meaning(_phase)} " +
            $"visible={opaque + blended + (_texQuad.Visible ? 1 : 0)} program={Meaning(_phase)} " +
            $"frame={frame} unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
    }

    private static string Meaning(string phase) => phase switch
    {
        "A" => "nothing",
        "Q1" => "1 opaque alpha=1.0",
        "B1" => "1 blended alpha=0.5 dest_read",
        "Q4" => "4 opaque alpha=1.0 stacked",
        "B4" => "4 blended alpha=0.5 dest_read x4",
        "TN" => "1 noise tex filter=NEAREST",
        "TL" => "1 noise tex filter=LINEAR no-mip",
        "TM" => "1 noise tex filter=LINEAR_WITH_MIPS",
        _ => phase,
    };

    private static void TearDown()
    {
        if (_layer == null)
            return;
        _layer.QueueFree();
        _layer = null;
        _quads = null;
        _texQuad = null;
    }

    // One program, alpha as the only variable: render_mode stays the engine default (blend_mix), so the
    // presence of a destination read is decided purely by the alpha the fragment writes. The alpha goes in
    // as a literal string, not a formatted float: a culture that prints "1,00" would produce invalid GLSL.
    private static Shader BuildShader(string alpha)
    {
        var shader = new Shader();
        shader.Code = "shader_type canvas_item;\nvoid fragment() {\n" +
            $"\tCOLOR = vec4(vec3(fract(UV.x + UV.y * 0.5 + TIME * 0.001)), {alpha});\n}}\n";
        return shader;
    }

    // Random noise has no spatial locality at all, which is what makes the filter mode the whole story:
    // NEAREST pulls 1 distant texel, LINEAR pulls 4 distant texels, and WITH_MIPS pulls from two adjacent
    // mip levels where the same area is already condensed.
    private static ImageTexture BuildNoise()
    {
        byte[] data = new byte[TextureSize * TextureSize * 4];
        Random random = new(20261012);
        for (int i = 0; i < data.Length; i++)
            data[i] = (byte)random.Next(256);
        using Image image = Image.CreateFromData(TextureSize, TextureSize, false, Image.Format.Rgba8, data);
        image.GenerateMipmaps();
        return ImageTexture.CreateFromImage(image);
    }
}
