using System;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.AutoSlay;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using STS2Mobile.Android;
using STS2Mobile.DevTools;

namespace STS2Mobile.Patches;

// Measures what a frame actually costs on device and prints the game's own memory snapshot on the
// same cadence, so a hitch can be read next to VRAM/static-memory/GC generation movement.
// Measurement only: no behaviour is changed and nothing is freed or preloaded differently.
public static class AndroidFrameTimeRecorderPatches
{
    private const int WindowFrames = 600;

    // Short first window so the log proves within a second that the callback really is running.
    private const int FirstWindowFrames = 60;
    private static bool _firstWindow = true;
    private const float SlowMilliseconds = 33f;
    private const float StallMilliseconds = 50f;

    // The spikes are what the player actually feels, so each big one gets a memory snapshot (which
    // carries Nodes/Orphans/CachedAssets/MissedCache/GC generations) - throttled so a storm of spikes
    // cannot turn into a log flood the way the arity bug did.
    private const float SnapshotMilliseconds = 150f;
    private const ulong SnapshotThrottleMs = 5000UL;

    private static ulong _lastSnapshotMs;

    // Bucket edges in milliseconds: <=8 <=12 <=16 <=20 <=25 <=33 <=50 <=100 and >100.
    private static readonly float[] BucketEdges = { 8f, 12f, 16f, 20f, 25f, 33f, 50f, 100f };

    private static readonly int[] Buckets = new int[BucketEdges.Length + 1];

    private static Callable _frameCallable;
    private static bool _started;
    private static bool _broken;

    // The frame timing itself is cheap; the game's own MemoryProfiler.LogSnapshot() walks the
    // whole scene, so it is the part that measurably inflates the very frames being measured
    // (2026-10-02: a >150ms stall triggered one traversal every 5s). Key off by default-on to
    // keep the historical behavior; read once at start, like every other recorder gate, so a
    // mid-session toggle cannot half-apply.
    private static bool _snapshotsEnabled;

    private static int _frames;
    private static int _windowFrames;
    private static double _windowSumMs;
    private static double _windowMaxMs;
    private static int _windowSlow;
    private static int _windowStall;
    private static double _worstMs;

    // RenderingServer's per-frame render timings are reported in **milliseconds** and describe the
    // frame that just completed, so each is sampled every frame and mean/maxed over the window; a
    // single read at flush time says nothing about the 600 frames it summarizes. `setup_cpu` needs no
    // setup, but the measured cpu/gpu render times require viewport render-time measurement, which
    // costs GPU timestamp queries - hence keyed (`preload_diag_gpu_time`, read once at start like
    // every other gate). A gpu_time round therefore carries that overhead in its absolute ms; the
    // act-vs-act comparison inside one round stays valid because the overhead is constant.
    private static bool _gpuTimeEnabled;
    private static bool _vfxScanEnabled;
    private static bool _measureRequested;
    private static SceneTree _tree;
    private static Rid _measureViewport;

    private static double _windowSetupSum;
    private static double _windowSetupMax;
    private static double _windowRenderCpuSum;
    private static double _windowRenderCpuMax;
    private static double _windowGpuSum;
    private static double _windowGpuMax;
    private static int _windowMetricSamples;

    // Kept for spike attribution: a stall needs the timing of the frame that stalled, not the window.
    private static double _lastSetupMs = -1.0;
    private static double _lastGpuMs = -1.0;

    // /proc deltas answer the half the engine cannot see: RenderingServer's times exclude _process and
    // every other subsystem, so a 0.7s frame can read as "free" on all of them. The read costs real
    // time, so it is rate-limited to one sample per interval AND off unless `preload_diag_proc_stat`
    // is set true - a dedicated attribution window, not a permanent tax on every round.
    private const int ProcSampleEveryFrames = 16;
    private static bool _procProbeEnabled;
    private static ProcMainThreadProbe.Delta _lastProcDelta;
    private static double _windowProcCpuMs;
    private static double _windowProcWallMs;
    private static int _windowProcFrames;
    private static double _windowProcCpuRateMax;
    private static double _windowProcBlockedRateMax;
    private static long _windowProcMinor;
    private static long _windowProcMajor;
    private static int _windowProcSamples;

    public static void Apply(Harmony harmony)
    {
        PatchHelper.Patch(harmony, typeof(NGame), "_Ready",
            postfix: PatchHelper.Method(typeof(AndroidFrameTimeRecorderPatches), nameof(GameReadyPostfix)));
    }

    public static void GameReadyPostfix(NGame __instance)
    {
        if (_started || _broken || __instance == null)
            return;
        if (!IsOsAndroid() || !IsDebugEnabled())
            return;
        try
        {
            SceneTree tree = __instance.GetTree();
            if (tree == null)
                return;
            // SceneTree.process_frame carries no arguments (physics_frame does); connecting a
            // Callable.From<float> to it throws "Invalid argument count for invoked method" once per
            // frame, i.e. a backtrace per frame in the log. Measure the interval ourselves.
            _frameCallable = Callable.From(SampleFrame);
            tree.Connect(SceneTree.SignalName.ProcessFrame, _frameCallable);
            _started = true;
            _tree = tree;
            // Default OFF (2026-10-10, TASK-051 F117): the full scene-tree walk fires every window and
            // on every >=150ms frame; with the diag keys stripped from settings.save by a pre-whitelist
            // DLL, the true fallback made the walk run uninvited (510ms stall coincided with it).
            // Diagnostics must never cost the player anything unless explicitly enabled.
            _snapshotsEnabled = AndroidSettingsBridge.GetBool("preload_diag_snapshots", false);
            // Default OFF (2026-10-10, TASK-051 F117): the every-frame GPU timestamp queries measurably
            // cost frame time (clean-DLL A/B: identical functional code without the recorder felt
            // smooth where DIAG rounds felt laggy), so measurement is opt-in via settings.
            _gpuTimeEnabled = AndroidSettingsBridge.GetBool("preload_diag_gpu_time", false);
            // Default OFF on purpose (same rule as the two above): the tree walk is our own lean scan,
            // but a stall over 35 ms of GPU time also saves the actual framebuffer, and a readback is
            // not free. Opt in per round with preload_diag_vfx_scan.
            _vfxScanEnabled = AndroidSettingsBridge.GetBool("preload_diag_vfx_scan", false);
            _procProbeEnabled = AndroidSettingsBridge.GetBool("preload_diag_proc_stat", false);
            if (_procProbeEnabled)
                ProcMainThreadProbe.Start();
            MemoryProfiler.SetBaseline();
            PatchHelper.Log($"[FrameDiag] recorder started: first window={FirstWindowFrames} frames then {WindowFrames} frames, slow>{SlowMilliseconds}ms, stall>{StallMilliseconds}ms, snapshots={(_snapshotsEnabled ? "on" : "off")}, gpu_time={(_gpuTimeEnabled ? "on" : "off")}, proc_stat={(_procProbeEnabled ? "on" : "off")}.");
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[FrameDiag] recorder failed to start: {exception.Message}");
        }
    }

    private static ulong _lastUsec;

    private static void SampleFrame()
    {
        if (_broken)
            return;
        try
        {
            ulong now = Time.GetTicksUsec();
            ulong previous = _lastUsec;
            _lastUsec = now;
            if (previous == 0UL)
                return;

            double ms = (now - previous) / 1000.0;
            // Tab switches and load screens can park the loop for seconds; those are not frame times.
            if (ms <= 0.0 || ms > 1000.0)
                return;

            _frames++;
            _windowFrames++;
            _windowSumMs += ms;
            if (ms > _windowMaxMs)
                _windowMaxMs = ms;
            if (ms > _worstMs)
                _worstMs = ms;
            int bucket = 0;
            while (bucket < BucketEdges.Length && ms > BucketEdges[bucket])
                bucket++;
            Buckets[bucket]++;
            SampleRenderMetrics();
            SampleProcTime(ms);

            if (ms > SlowMilliseconds)
                _windowSlow++;
            if (ms > StallMilliseconds)
            {
                _windowStall++;
                ulong nowMs = Time.GetTicksMsec();
                // Spike attribution: setup_cpu/render_cpu close to the frame interval = CPU scene prep
                // (Spine/nodes); a long frame with small cpu times and a large gpu = fill/submit wait.
                // draws vs prims separate geometry-heavy from fill-heavy frames.
                int drawCalls = -1;
                long primitives = -1;
                try
                {
                    drawCalls = Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame).ToString().Length > 0
                        ? (int)Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame)
                        : -1;
                    primitives = (long)Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame);
                }
                catch
                {
                    // Metric unavailability must not break the recorder; keep raw timing only.
                }
                PatchHelper.Log($"[FrameDiag] stall t={nowMs} ms={ms:F1} frame={_frames:N0} phase={CurrentPhase()} setup_cpu={FormatMs(_lastSetupMs)} gpu={FormatMs(_lastGpuMs)} {FormatProcDelta(_lastProcDelta)} draws={drawCalls:N0} prims={primitives:N0} gc0={System.GC.CollectionCount(0)} gc1={System.GC.CollectionCount(1)} gc2={System.GC.CollectionCount(2)}.");
                // Composition of the frame that actually cost the time: which shaders/effects/lights are
                // alive AND visible right now. The timing row says how long, this says what was on screen.
                if (_vfxScanEnabled)
                    STS2Mobile.DevTools.VfxTreeScanProbe.ScanAndLog("stall", _frames, ms, _lastGpuMs, CurrentPhase(), _tree);
                if (_snapshotsEnabled && ms > SnapshotMilliseconds && (_lastSnapshotMs == 0UL || nowMs - _lastSnapshotMs >= SnapshotThrottleMs))
                {
                    _lastSnapshotMs = nowMs;
                    MemoryProfiler.LogSnapshot($"slow-frame:{ms:F0}ms");
                }
            }
            int window = _firstWindow ? FirstWindowFrames : WindowFrames;
            if (_windowFrames >= window)
            {
                _firstWindow = false;
                FlushWindow();
            }
        }
        catch (Exception exception)
        {
            // One bad sample must not spam a log line every frame for the rest of the session.
            _broken = true;
            PatchHelper.Log($"[FrameDiag] recorder disabled: {exception.Message}");
        }
    }

    private static void FlushWindow()
    {
        double average = _windowSumMs / Math.Max(1, _windowFrames);
        PatchHelper.Log($"[FrameDiag] window t={Time.GetTicksMsec()} frames={_windowFrames:N0} avg={average:F2}ms max={_windowMaxMs:F1}ms " +
            $">slow={_windowSlow:N0} >stall={_windowStall:N0} session_worst={_worstMs:F1}ms phase={CurrentPhase()} " +
            $"gc0={System.GC.CollectionCount(0)} gc1={System.GC.CollectionCount(1)} gc2={System.GC.CollectionCount(2)} " +
            $"setup_cpu={MsOrNA(_windowSetupSum, _windowMetricSamples)}ms/{FormatMs(_windowSetupMax)} " +
            $"render_cpu={MsOrNA(_windowRenderCpuSum, _windowMetricSamples)}ms/{FormatMs(_windowRenderCpuMax)} " +
            $"gpu={MsOrNA(_windowGpuSum, _windowMetricSamples)}ms/{FormatMs(_windowGpuMax)} " +
            $"metrics={_windowMetricSamples:N0}/{_windowFrames:N0} " +
            $"draws={Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame):N0} prims={Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame):N0} " +
            $"proc_cpu={(_windowProcFrames > 0 ? $"{_windowProcCpuMs / _windowProcFrames:F2}ms/fr" : "n/a")} proc_cpu_max={_windowProcCpuRateMax:F2}ms/fr proc_blocked_max={_windowProcBlockedRateMax:F2}ms/fr " +
            $"proc_flt=+{_windowProcMinor:N0}/+{_windowProcMajor:N0} proc_state={ProcMainThreadProbe.LastState} proc_covered={_windowProcFrames:N0}/{_windowFrames:N0} " +
            $"buckets[<=8]={Buckets[0]:N0}[<=12]={Buckets[1]:N0}[<=16]={Buckets[2]:N0}[<=20]={Buckets[3]:N0}" +
            $"[<=25]={Buckets[4]:N0}[<=33]={Buckets[5]:N0}[<=50]={Buckets[6]:N0}[<=100]={Buckets[7]:N0}[>100]={Buckets[8]:N0}.");
        // Steady-state attribution: a centipede fight sits at ~30 fps, i.e. 33 ms frames - under the
        // >50 ms stall threshold, so stall-only scanning would never see the cost the player is reporting.
        // The scan throttles itself (3 s), so once per window is cheap and stays opt-in.
        if (_vfxScanEnabled)
            STS2Mobile.DevTools.VfxTreeScanProbe.ScanAndLog("window", _frames, average, _windowMetricSamples > 0 ? _windowGpuSum / _windowMetricSamples : -1.0, CurrentPhase(), _tree);
        // The game's profiler prints StaticMem/VRAM/objects/nodes/orphans/cached assets/GC generations
        // against the startup baseline and against the previous snapshot.
        if (_snapshotsEnabled)
            MemoryProfiler.LogSnapshot($"android-frame-window:{_windowFrames}f");
        _windowFrames = 0;
        _windowSumMs = 0.0;
        _windowMaxMs = 0.0;
        _windowSlow = 0;
        _windowStall = 0;
        _windowSetupSum = 0.0;
        _windowSetupMax = 0.0;
        _windowRenderCpuSum = 0.0;
        _windowRenderCpuMax = 0.0;
        _windowGpuSum = 0.0;
        _windowGpuMax = 0.0;
        _windowMetricSamples = 0;
        _windowProcCpuMs = 0.0;
        _windowProcWallMs = 0.0;
        _windowProcFrames = 0;
        _windowProcCpuRateMax = 0.0;
        _windowProcBlockedRateMax = 0.0;
        _windowProcMinor = 0L;
        _windowProcMajor = 0L;
        _windowProcSamples = 0;
        Array.Clear(Buckets, 0, Buckets.Length);
    }

    // One native call set per frame, no allocation: a per-frame lambda around each read would allocate
    // a closure every frame and pollute the allocation behaviour this recorder is meant to observe.
    private static void SampleRenderMetrics()
    {
        EnsureMeasurement();

        double setupMs = -1.0;
        double renderCpuMs = -1.0;
        double gpuMs = -1.0;
        try
        {
            setupMs = RenderingServer.Singleton.GetFrameSetupTimeCpu();
            if (_measureViewport.Id != 0UL)
            {
                renderCpuMs = RenderingServer.Singleton.ViewportGetMeasuredRenderTimeCpu(_measureViewport);
                gpuMs = RenderingServer.Singleton.ViewportGetMeasuredRenderTimeGpu(_measureViewport);
            }
        }
        catch
        {
            // A missing metric must degrade to n/a, never break the recorder.
        }

        _lastSetupMs = setupMs;
        _lastGpuMs = gpuMs;
        if (setupMs < 0.0)
            return;

        _windowMetricSamples++;
        _windowSetupSum += setupMs;
        if (setupMs > _windowSetupMax)
            _windowSetupMax = setupMs;
        if (renderCpuMs >= 0.0)
        {
            _windowRenderCpuSum += renderCpuMs;
            if (renderCpuMs > _windowRenderCpuMax)
                _windowRenderCpuMax = renderCpuMs;
        }
        if (gpuMs >= 0.0)
        {
            _windowGpuSum += gpuMs;
            if (gpuMs > _windowGpuMax)
                _windowGpuMax = gpuMs;
        }
    }

    // One /proc read per frame. It costs a small file read (~10-30us) and allocates only the text of
    // the stat line, which is why it is keyed and why the numbers are aggregated instead of trusted
    // from a single sample.
    private static void SampleProcTime(double frameMs)
    {
        if (!_procProbeEnabled)
            return;
        ProcMainThreadProbe.Delta delta = ProcMainThreadProbe.SampleFrame(frameMs, ProcSampleEveryFrames);
        if (!delta.Valid)
            return;
        _lastProcDelta = delta;
        _windowProcSamples++;
        _windowProcCpuMs += delta.CpuMs;
        _windowProcWallMs += delta.WallMs;
        _windowProcFrames += delta.Frames;
        _windowProcMinor += delta.MinorFaults;
        _windowProcMajor += delta.MajorFaults;
        if (delta.CpuMsPerFrame > _windowProcCpuRateMax)
            _windowProcCpuRateMax = delta.CpuMsPerFrame;
        if (delta.BlockedMsPerFrame > _windowProcBlockedRateMax)
            _windowProcBlockedRateMax = delta.BlockedMsPerFrame;
    }

    // Rates are per frame over the sampling interval, which is what belongs next to the frame's own ms.
    // `state` is the thread's proc state at the sample instant: R running, S sleeping (waiting on a
    // scheduler/condition), D in uninterruptible io - that last one is the page-fault/io signature.
    private static string FormatProcDelta(ProcMainThreadProbe.Delta delta)
    {
        if (!delta.Valid)
            return "cpu=n/a blocked=n/a flt=n/a";
        return $"cpu={delta.CpuMsPerFrame:F2}ms/fr blocked={delta.BlockedMsPerFrame:F2}ms/fr state={delta.State} flt=+{delta.MinorFaults}/{delta.MajorFaults} over {delta.Frames}fr";
    }

    // GPU timestamp queries cost frame time, so measurement is opt-in and enabled once, on the first
    // sampled frame, from a context that is guaranteed to be inside the loop. The log line is the
    // proof the arm is armed - without it a n/a gpu column could be read as "no GPU".
    private static void EnsureMeasurement()
    {
        if (_measureRequested || !_gpuTimeEnabled)
            return;
        _measureRequested = true;
        try
        {
            Window window = _tree?.Root;
            if (window == null)
            {
                PatchHelper.Log("[FrameDiag] gpu_time unavailable: no root window yet.");
                return;
            }
            _measureViewport = window.GetViewportRid();
            RenderingServer.Singleton.ViewportSetMeasureRenderTime(_measureViewport, true);
            PatchHelper.Log($"[FrameDiag] gpu_time enabled viewport={_measureViewport.Id} (absolute ms now include GPU timestamp-query overhead; compare within a round, not across builds)");
        }
        catch (Exception exception)
        {
            _measureViewport = default;
            PatchHelper.Log($"[FrameDiag] gpu_time enable failed: {exception.GetType().Name} {exception.Message}");
        }
    }

    // "n/a" has to stay distinguishable from a real 0.00ms: a silent zero would read as "no cost"
    // rather than "no data".
    private static string FormatMs(double ms)
    {
        return ms < 0.0 ? "n/a" : $"{ms:F2}ms";
    }

    private static string MsOrNA(double sum, int samples)
    {
        return samples <= 0 ? "n/a" : $"{sum / samples:F2}";
    }

    // One read per window (never per frame): which room the run is sitting in, so a slow window can be
    // attributed to combat vs map vs event instead of averaged across all of them. RunManager.State is
    // private, and this is a measurement unit, so reflection with cached PropertyInfo is the cheap route.
    private static System.Reflection.PropertyInfo _stateProperty;
    private static System.Reflection.PropertyInfo _currentRoomProperty;

    private static string CurrentPhase()
    {
        try
        {
            RunManager manager = RunManager.Instance;
            if (manager == null)
                return "no-run-manager";
            _stateProperty ??= AccessTools.Property(typeof(RunManager), "State");
            object state = _stateProperty == null ? null : _stateProperty.GetValue(manager);
            if (state == null)
                return "no-run";
            _currentRoomProperty ??= AccessTools.Property(state.GetType(), "CurrentRoom");
            object room = _currentRoomProperty == null ? null : _currentRoomProperty.GetValue(state);
            return room == null ? "no-room" : room.GetType().Name;
        }
        catch (Exception exception)
        {
            return "phase_unavailable=" + exception.GetType().Name;
        }
    }

    private static bool IsOsAndroid()
    {
        try
        {
            return OS.GetName().Equals("Android", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDebugEnabled()
    {
        return AndroidSettingsBridge.GetBool("preload_enabled", true)
            && AndroidSettingsBridge.GetBool("preload_debug_enabled", false);
    }
}
