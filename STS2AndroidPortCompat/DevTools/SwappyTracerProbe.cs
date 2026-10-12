using System;
using System.Runtime.InteropServices;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// Asks Swappy's own pacing loop what it decided. Swappy is linked statically into
// libgodot_android.so and exports its whole C surface, and `SwappyVk_injectTracer` appends the five
// callbacks to vectors the frame loop fires every frame: preWait, postWait(cpu ns, gpu of the
// previous frame), preSwapBuffers, postSwapBuffers(desired presentation time) and
// startFrame(current frame, desired presentation time).
//
// Those fields are the one thing that separates the two remaining explanations of the post-attack
// plateau (frames at exactly 3 x refresh): the pacer aiming three intervals ahead on purpose
// (desired interval 50ms, GPU idle) versus the pacer aiming at the next vsync and being held there
// by an unfinished fence (desired interval 16.7ms, the extra 33ms accounted in wait/cpu/gpu).
//
// Nothing here is sent back to Swappy, and the callbacks only store integers: measurement only.
public static class SwappyTracerProbe
{
    private const ulong IntervalMs = 1000UL;
    private const ulong UrgentIntervalMs = 250UL;
    private const double UrgentFrameMs = 30.0;

    [DllImport("libgodot_android.so", EntryPoint = "SwappyVk_injectTracer")]
    private static extern void InjectTracer(IntPtr tracer);

    // Swappy's targets are CLOCK_MONOTONIC nanoseconds (NDK steady_clock), while Godot's
    // Time.GetTicksUsec() is not on that basis, so subtracting it produced the absolute target
    // instead of the lead. Read the same clock Swappy aims against.
    [DllImport("libc.so", EntryPoint = "clock_gettime")]
    private static extern int ClockGetTime(int clockId, long[] timespec);

    private const int ClockMonotonic = 1;
    private static readonly long[] MonoTimespec = new long[2];

    private static long MonoMs()
    {
        return ClockGetTime(ClockMonotonic, MonoTimespec) == 0
            ? MonoTimespec[0] * 1000L + MonoTimespec[1] / 1000000L
            : 0L;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeTracer
    {
        public IntPtr PreWait;
        public IntPtr PostWait;
        public IntPtr PreSwapBuffers;
        public IntPtr PostSwapBuffers;
        public IntPtr StartFrame;
        public IntPtr UserData;
        public IntPtr SwapIntervalChanged;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void UserDataCallback(IntPtr userData);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PostWaitCallback(IntPtr userData, long cpuTimeNs, long gpuTimeNs);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PostSwapBuffersCallback(IntPtr userData, long desiredPresentationMs);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StartFrameCallback(IntPtr userData, int currentFrame, long desiredPresentationMs);

    // Kept in statics for the life of the process: Swappy holds the raw function pointers, so a
    // collected delegate would turn the next frame into a call into freed memory.
    private static readonly UserDataCallback PreWaitHandler = OnPreWait;
    private static readonly UserDataCallback PreSwapBuffersHandler = OnPreSwapBuffers;
    private static readonly PostWaitCallback PostWaitHandler = OnPostWait;
    private static readonly PostSwapBuffersCallback PostSwapBuffersHandler = OnPostSwapBuffers;
    private static readonly StartFrameCallback StartFrameHandler = OnStartFrame;
    private static readonly UserDataCallback SwapIntervalChangedHandler = OnSwapIntervalChanged;

    private static NativeTracer _tracer;
    private static IntPtr _tracerBlock = IntPtr.Zero;

    private static ulong _preWaitUs;
    private static ulong _preSwapUs;
    private static long _waitUs;
    private static long _presentUs;
    private static long _cpuNs;
    private static long _gpuNs;
    private static int _currentFrame;
    private static int _intervalChanges;
    private static long _startTargetNs;
    private static long _startDeltaNs;
    private static long _swapTargetNs;
    private static long _swapDeltaNs;

    private static bool _armed;
    private static bool _enabled;
    private static bool _broken;
    private static bool _injected;
    private static ulong _lastLogMs;

    private const int RingSize = 24;
    private const ulong EdgeCooldownMs = 3000UL;
    private const int MaxEdgeDumps = 200;
    private const double PacedWaitMs = 25.0;
    private const double PacedTargetMs = 40.0;
    private const double NormalWaitMs = 20.0;
    private const double NormalTargetMs = 25.0;

    private static readonly double[] RingFrameMs = new double[RingSize];
    private static readonly double[] RingWait = new double[RingSize];
    private static readonly double[] RingCpu = new double[RingSize];
    private static readonly double[] RingGpu = new double[RingSize];
    private static readonly double[] RingTarget = new double[RingSize];
    private static readonly double[] RingAim = new double[RingSize];
    private static readonly int[] RingVCsync = new int[RingSize];
    private static readonly int[] RingFrame = new int[RingSize];
    private static int _ringWrite;
    private static int _ringFilled;
    private static int _previousFrameIndex;
    private static bool _paced;
    private static bool _edgeKnown;
    private static ulong _lastEdgeMs;
    private static int _edgeDumps;

    public static void Sample(int frame, double frameMs)
    {
        if (_broken)
            return;
        if (!_armed)
        {
            _armed = true;
            _enabled = AndroidSettingsBridge.GetBool("preload_diag_swappy_tracer", false);
            if (!_enabled)
            {
                PatchHelper.Log("[SwappyTrace] probe armed: swappy_tracer=off");
                return;
            }
            if (!Inject())
                return;
            PatchHelper.Log("[SwappyTrace] probe armed: swappy_tracer=on");
        }
        if (!_injected)
            return;

        ulong now = Time.GetTicksMsec();

        try
        {
            RecordFrame(frame, frameMs, now);
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[SwappyTrace] probe disabled: {exception.Message}");
            return;
        }

        ulong wanted = frameMs >= UrgentFrameMs ? UrgentIntervalMs : IntervalMs;
        if (_lastLogMs != 0UL && now - _lastLogMs < wanted)
            return;
        _lastLogMs = now;

        try
        {
            // Swappy's targets are handed out in nanoseconds even though the header calls the
            // parameter desiredPresentationTime*Millis*, so convert here and report them relative to
            // now: how far ahead the pacer aims is the number that separates "Swappy asked for a 50ms
            // frame" from "Swappy asked for the next vsync and a fence held us".
            long nowMs = MonoMs();
            PatchHelper.Log($"[SwappyTrace] frame={frame} ms={frameMs:F1} wait={_waitUs / 1000.0:F1}ms"
                + $" present={_presentUs / 1000.0:F1}ms sw_cpu={_cpuNs / 1000000.0:F1}ms"
                + $" sw_gpu={FormatNs(_gpuNs)} cur={_currentFrame}"
                + $" aim_start={_startTargetNs / 1000000L - nowMs}ms"
                + $" d_start={_startDeltaNs / 1000000.0:F2}ms"
                + $" aim_swap={_swapTargetNs / 1000000L - nowMs}ms"
                + $" d_swap={_swapDeltaNs / 1000000.0:F2}ms"
                + $" interval_changes={_intervalChanges}");
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[SwappyTrace] probe disabled: {exception.Message}");
        }
    }

    // What the pacer decided on the frame that just finished, for the pacing-reset trigger to read.
    public static bool Tracing => _injected && !_broken;
    public static double LastWaitMs => _waitUs / 1000.0;
    public static double LastCpuMs => _cpuNs / 1000000.0;
    public static double LastGpuMs => _gpuNs < 0L ? -1.0 : _gpuNs / 1000000.0;
    public static double LastTargetStepMs => _swapDeltaNs / 1000000.0;
    public static int IntervalChanges => _intervalChanges;

    // Records every frame so the plateau's onset and release can be dumped frame by frame: the 1s
    // sample line cannot say which field moves first, and that order is what separates "the pacer
    // keeps aiming 3 intervals out because its own latency estimate says the frame needs 45ms" from
    // "the frame simply slipped a vsync boundary and had to wait for the next one".
    private static void RecordFrame(int frame, double frameMs, ulong now)
    {
        double waitMs = _waitUs / 1000.0;
        double targetMs = _swapDeltaNs / 1000000.0;
        bool paced = waitMs >= PacedWaitMs || targetMs >= PacedTargetMs;
        bool released = waitMs < NormalWaitMs && targetMs < NormalTargetMs;

        int vsyncs = _previousFrameIndex == 0 ? 0 : _currentFrame - _previousFrameIndex;
        _previousFrameIndex = _currentFrame;
        long monoMs = MonoMs();

        int slot = _ringWrite;
        RingFrame[slot] = frame;
        RingFrameMs[slot] = frameMs;
        RingWait[slot] = waitMs;
        RingCpu[slot] = _cpuNs / 1000000.0;
        RingGpu[slot] = _gpuNs < 0L ? -1.0 : _gpuNs / 1000000.0;
        RingTarget[slot] = targetMs;
        RingAim[slot] = _swapTargetNs / 1000000L - monoMs;
        RingVCsync[slot] = vsyncs;
        _ringWrite = (_ringWrite + 1) % RingSize;
        if (_ringFilled < RingSize)
            _ringFilled++;

        // Hysteresis: the paced and normal tests do not overlap, so anything in between leaves the
        // current regime alone rather than firing an edge on every frame of a ragged transition.
        if (!_edgeKnown)
        {
            _edgeKnown = true;
            _paced = paced;
            return;
        }
        if (!_paced && paced)
        {
            _paced = true;
            DumpEdge("onset", now);
        }
        else if (_paced && released)
        {
            _paced = false;
            DumpEdge("release", now);
        }
    }

    private static void DumpEdge(string kind, ulong now)
    {
        if (_edgeDumps >= MaxEdgeDumps)
            return;
        if (_lastEdgeMs != 0UL && now - _lastEdgeMs < EdgeCooldownMs)
            return;
        _lastEdgeMs = now;
        _edgeDumps++;

        System.Text.StringBuilder builder = new System.Text.StringBuilder(1 + 24 * RingSize);
        builder.Append($"[SwappyEdge] {kind} paced={(_paced ? "yes" : "no")} dumps={_edgeDumps}"
            + $" n={_ringFilled} f,ms,wait,cpu,gpu,vsk,dsp,aim:");
        int start = (_ringWrite - _ringFilled + RingSize) % RingSize;
        for (int i = 0; i < _ringFilled; i++)
        {
            int slot = (start + i) % RingSize;
            builder.Append(i == 0 ? " " : ";");
            builder.Append(RingFrame[slot]).Append(',')
                .Append(RingFrameMs[slot].ToString("F1")).Append(',')
                .Append(RingWait[slot].ToString("F1")).Append(',')
                .Append(RingCpu[slot].ToString("F1")).Append(',')
                .Append(RingGpu[slot] < 0.0 ? "nd" : RingGpu[slot].ToString("F1")).Append(',')
                .Append(RingVCsync[slot]).Append(',')
                .Append(RingTarget[slot].ToString("F1")).Append(',')
                .Append(RingAim[slot].ToString("F0"));
        }
        PatchHelper.Log(builder.ToString());
    }

    private static string FormatNs(long nanoseconds)
    {
        // Swappy reports -1 when the previous frame's GPU work was not finished at the time it asked.
        return nanoseconds < 0L ? "not-done" : $"{nanoseconds / 1000000.0:F1}ms";
    }

    private static bool Inject()
    {
        try
        {
            _tracer = new NativeTracer
            {
                PreWait = Marshal.GetFunctionPointerForDelegate(PreWaitHandler),
                PostWait = Marshal.GetFunctionPointerForDelegate(PostWaitHandler),
                PreSwapBuffers = Marshal.GetFunctionPointerForDelegate(PreSwapBuffersHandler),
                PostSwapBuffers = Marshal.GetFunctionPointerForDelegate(PostSwapBuffersHandler),
                StartFrame = Marshal.GetFunctionPointerForDelegate(StartFrameHandler),
                UserData = IntPtr.Zero,
                SwapIntervalChanged = Marshal.GetFunctionPointerForDelegate(SwapIntervalChangedHandler),
            };
            _tracerBlock = Marshal.AllocHGlobal(Marshal.SizeOf<NativeTracer>());
            Marshal.StructureToPtr(_tracer, _tracerBlock, false);
            InjectTracer(_tracerBlock);
            _injected = true;
            return true;
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[SwappyTrace] inject failed: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
    }

    // Callback bodies run on the render/loop thread inside Swappy's own wait bookkeeping. They must
    // never throw, never allocate and never call back into the engine: any of those would turn a
    // measurement into a crash.
    private static void OnPreWait(IntPtr userData)
    {
        try
        {
            _preWaitUs = Time.GetTicksUsec();
        }
        catch
        {
        }
    }

    private static void OnPostWait(IntPtr userData, long cpuTimeNs, long gpuTimeNs)
    {
        try
        {
            _cpuNs = cpuTimeNs;
            _gpuNs = gpuTimeNs;
            _waitUs = (long)(Time.GetTicksUsec() - _preWaitUs);
        }
        catch
        {
        }
    }

    private static void OnPreSwapBuffers(IntPtr userData)
    {
        try
        {
            _preSwapUs = Time.GetTicksUsec();
        }
        catch
        {
        }
    }

    private static void OnPostSwapBuffers(IntPtr userData, long desiredPresentationNs)
    {
        try
        {
            long previous = _swapTargetNs;
            _swapTargetNs = desiredPresentationNs;
            if (previous != 0L)
                _swapDeltaNs = desiredPresentationNs - previous;
            _presentUs = (long)(Time.GetTicksUsec() - _preSwapUs);
        }
        catch
        {
        }
    }

    private static void OnStartFrame(IntPtr userData, int currentFrame, long desiredPresentationNs)
    {
        try
        {
            long previous = _startTargetNs;
            _startTargetNs = desiredPresentationNs;
            if (previous != 0L)
                _startDeltaNs = desiredPresentationNs - previous;
            _currentFrame = currentFrame;
        }
        catch
        {
        }
    }

    private static void OnSwapIntervalChanged(IntPtr userData)
    {
        try
        {
            _intervalChanges++;
        }
        catch
        {
        }
    }
}
