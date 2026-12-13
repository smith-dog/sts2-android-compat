using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

/// <summary>
/// Session-level performance auditor. Read-only: it samples frames, CPU/render timings, node churn and
/// garbage collections, collects scene/asset markers pushed by PerfAuditPatches, and writes a JSON
/// report per window. It never changes game behaviour, and every cost is opt-in through settings keys:
///   perf_audit_enabled        master switch (default off)
///   perf_audit_window_frames  frames per report window (default 3600 ~ 60 s)
///   perf_audit_spike_ms       frame time that is recorded as a spike with context (default 33)
///   perf_audit_heavy_nodes    node adds/removes in one frame that mark a scene-load frame (default 50)
///   perf_audit_gpu_time       enable viewport render-time measurement (GPU timestamp queries cost ms)
///   perf_audit_node_types     histogram of added node types (default on)
/// Diagnostics-only: DevTools/** is excluded from normal builds, so a production DLL cannot carry it.
/// </summary>
public static class PerfAuditRecorder
{
    public const int KindSceneSwap = 0;
    public const int KindCombatRoomCreate = 1;
    public const int KindCombatRoomReady = 2;
    public const int KindSyncAssetLoad = 3;
    public const int KindUnloadAssets = 4;
    public const int KindUnloadMissed = 5;
    public const int KindSessionProcess = 6;
    public const int KindSceneHelperLoad = 7;
    public const int KindSessionStart = 8;
    public const int KindSessionEnd = 9;
    public const int KindAddCreature = 10;
    public const int KindEncounterScene = 11;
    public const int KindGcCollect = 12;
    public const int KindSwapAdd = 13;
    public const int KindSwapRemove = 14;
    public const int KindSwapFree = 15;
    public const int KindResourceLoad = 16;
    public const int KindCount = 17;

    private static readonly string[] KindNames =
    {
        "scene_swap", "combat_room_create", "combat_room_ready", "sync_asset_load",
        "unload_assets", "unload_missed", "session_process", "scene_helper_load",
        "session_start", "session_end", "add_creature", "encounter_scene", "gc_collect",
        "swap_add", "swap_remove", "swap_free", "resource_load",
    };

    private const int Capacity = 16384;
    private const int SpikeCapacity = 96;
    private const int MarkerCapacity = 256;
    private const int MaxNodeTypes = 64;

    private static readonly float[] FrameMs = new float[Capacity];
    private static readonly float[] FrameGcMs = new float[Capacity];
    private static readonly float[] FrameProcMs = new float[Capacity];
    private static readonly float[] FrameSetupMs = new float[Capacity];
    private static readonly float[] FrameRenderCpuMs = new float[Capacity];
    private static readonly float[] FrameGpuMs = new float[Capacity];
    private static readonly float[] FrameJitMs = new float[Capacity];
    private static readonly float[] FrameWorkMs = new float[Capacity];
    private static readonly float[] FrameProcessMs = new float[Capacity];
    private static readonly float[] FrameDrawMs = new float[Capacity];
    private static readonly float[] FrameWaitMs = new float[Capacity];
    private static readonly int[] FrameJitMethods = new int[Capacity];
    private static readonly int[] FrameAdds = new int[Capacity];
    private static readonly int[] FrameRemoves = new int[Capacity];
    private static readonly int[] FrameGc0 = new int[Capacity];
    private static readonly int[] FrameGc2 = new int[Capacity];
    private static int _count;

    private static readonly Dictionary<string, int> NodeTypeAdds = new Dictionary<string, int>(MaxNodeTypes);

    private static readonly float[] SpikeMs = new float[SpikeCapacity];
    private static readonly float[] SpikeGcMs = new float[SpikeCapacity];
    private static readonly float[] SpikeProcMs = new float[SpikeCapacity];
    private static readonly int[] SpikeAdds = new int[SpikeCapacity];
    private static readonly int[] SpikeRemoves = new int[SpikeCapacity];
    private static readonly long[] SpikeDraws = new long[SpikeCapacity];
    private static readonly long[] SpikePrims = new long[SpikeCapacity];
    private static readonly int[] SpikeGc2 = new int[SpikeCapacity];
    private static readonly float[] SpikeJitMs = new float[SpikeCapacity];
    private static readonly int[] SpikeJitMethods = new int[SpikeCapacity];
    private static int _spikeCount;

    private static readonly int[] MarkerKind = new int[MarkerCapacity];
    private static readonly float[] MarkerMs = new float[MarkerCapacity];
    private static readonly int[] MarkerFrame = new int[MarkerCapacity];
    private static readonly long[] MarkerTick = new long[MarkerCapacity];
    private static int _markerCount;

    private static readonly int[] KindCalls = new int[KindCount];
    private static readonly double[] KindMs = new double[KindCount];
    private static readonly float[] KindMaxMs = new float[KindCount];

    private static bool _enabled;
    private static bool _broken;
    private static bool _started;
    private static bool _nodeTypes;
    private static int _windowFrames = 3600;
    private static double _spikeMs = 33.0;
    private static int _heavyNodes = 50;
    private static int _windowIndex;
    private static int _totalFrames;

    private static ulong _lastUsec;
    private static ulong _processStartUsec;
    private static ulong _lastPostDrawUsec;
    private static ulong _preDrawUsec;
    private static ulong _postDrawUsec;
    private static TimeSpan _lastGcPause;
    private static TimeSpan _lastJitTime;
    private static long _lastJitMethods;
    private static bool _jitPrimed;
    private static int _pendingAdds;
    private static int _pendingRemoves;
    private static int _lastGc0;
    private static int _lastGc2;
    private static int _gc0AtStart;
    private static int _gc1AtStart;
    private static int _gc2AtStart;
    private static Rid _measureViewport;

    public static void Start()
    {
        if (_started)
            return;
        _started = true;
        try
        {
            Callable.From(InstallWhenReady).CallDeferred();
        }
        catch (Exception exception)
        {
            _started = false;
            PatchHelper.Log($"[PerfAudit] schedule failed: {exception.Message}");
        }
    }

    private static void InstallWhenReady()
    {
        if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
        {
            try
            {
                Callable.From(InstallWhenReady).CallDeferred();
            }
            catch (Exception exception)
            {
                _started = false;
                PatchHelper.Log($"[PerfAudit] ready retry failed: {exception.Message}");
            }
            return;
        }

        try
        {
            _enabled = AndroidSettingsBridge.GetBool("perf_audit_enabled", false);
            _windowFrames = Math.Clamp(AndroidSettingsBridge.GetInt("perf_audit_window_frames", 3600), 120, Capacity);
            _spikeMs = AndroidSettingsBridge.GetFloat("perf_audit_spike_ms", 33f);
            _heavyNodes = AndroidSettingsBridge.GetInt("perf_audit_heavy_nodes", 50);
            _nodeTypes = AndroidSettingsBridge.GetBool("perf_audit_node_types", true);
            _lastGc0 = GC.CollectionCount(0);
            _lastGc2 = GC.CollectionCount(2);
            _gc0AtStart = _lastGc0;
            _gc1AtStart = GC.CollectionCount(1);
            _gc2AtStart = _lastGc2;
            _lastGcPause = GC.GetTotalPauseDuration();
            if (!_enabled)
            {
                PatchHelper.Log("[PerfAudit] armed but disabled (perf_audit_enabled=false): zero cost.");
                return;
            }
            tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(OnProcessFrame));
            // The frame is work (process + draw) plus whatever the loop waits for afterwards. The GPU ruler
            // only sees the viewport, so the ~6 ms between its 11 ms and a 17.5 ms frame has to be split
            // before it can be attributed.
            RenderingServer.Singleton.Connect(RenderingServer.SignalName.FramePreDraw, Callable.From(OnFramePreDraw));
            RenderingServer.Singleton.Connect(RenderingServer.SignalName.FramePostDraw, Callable.From(OnFramePostDraw));
            tree.Connect(SceneTree.SignalName.NodeAdded, Callable.From<Node>(OnNodeAdded));
            tree.Connect(SceneTree.SignalName.NodeRemoved, Callable.From<Node>(OnNodeRemoved));
            if (AndroidSettingsBridge.GetBool("perf_audit_gpu_time", false))
            {
                try
                {
                    _measureViewport = tree.Root.GetViewportRid();
                    RenderingServer.Singleton.ViewportSetMeasureRenderTime(_measureViewport, true);
                    PatchHelper.Log("[PerfAudit] viewport render-time measurement on (absolute ms carry timestamp-query overhead).");
                }
                catch (Exception exception)
                {
                    _measureViewport = default;
                    PatchHelper.Log($"[PerfAudit] render-time measurement unavailable: {exception.Message}");
                }
            }
            PatchHelper.Log($"[PerfAudit] recording: window={_windowFrames} frames spike>{_spikeMs:F0}ms heavy_nodes>={_heavyNodes} node_types={_nodeTypes}");
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[PerfAudit] install failed: {exception}");
        }
    }

    private static void OnFramePreDraw()
    {
        if (_broken || !_enabled)
            return;
        _preDrawUsec = Time.GetTicksUsec();
        if (_processStartUsec != 0UL && _count < Capacity)
            FrameProcessMs[_count] = (float)((_preDrawUsec - _processStartUsec) / 1000.0);
    }

    private static void OnFramePostDraw()
    {
        if (_broken || !_enabled)
            return;
        _postDrawUsec = Time.GetTicksUsec();
        if (_processStartUsec != 0UL && _count < Capacity)
        {
            FrameWorkMs[_count] = (float)((_postDrawUsec - _processStartUsec) / 1000.0);
            if (_preDrawUsec != 0UL)
                FrameDrawMs[_count] = (float)((_postDrawUsec - _preDrawUsec) / 1000.0);
            if (_lastUsec != 0UL)
                FrameWaitMs[_count] = (float)((_processStartUsec - _lastPostDrawUsec) / 1000.0);
        }
        _lastPostDrawUsec = _postDrawUsec;
    }

    private static void OnNodeAdded(Node node)
    {
        _pendingAdds++;
        if (!_nodeTypes || node == null || NodeTypeAdds.Count >= MaxNodeTypes)
            return;
        string name = node.GetType().Name;
        if (NodeTypeAdds.TryGetValue(name, out int current))
            NodeTypeAdds[name] = current + 1;
        else if (NodeTypeAdds.Count < MaxNodeTypes)
            NodeTypeAdds[name] = 1;
    }

    private static void OnNodeRemoved(Node node) => _pendingRemoves++;

    private static void OnProcessFrame()
    {
        if (_broken || !_enabled)
            return;
        try
        {
            ulong now = Time.GetTicksUsec();
            ulong previous = _lastUsec;
            _lastUsec = now;
            _processStartUsec = now;
            if (previous == 0UL)
                return;

            double ms = (now - previous) / 1000.0;
            // A parked loop (tab switch, loading screen) is not a frame time, so it stays out of the window
            // statistics - but a >1 s frame inside a run is exactly the stall this recorder exists to see,
            // and dropping it hid the 1.7 s cold room swap completely. Oversize frames are kept as spikes.
            if (ms <= 0.0 || ms > 1000.0)
            {
                if (ms > 1000.0 && ms < 30000.0 && _spikeCount < SpikeCapacity)
                {
                    SpikeMs[_spikeCount] = (float)ms;
                    SpikeGcMs[_spikeCount] = 0f;
                    SpikeProcMs[_spikeCount] = -1f;
                    SpikeJitMs[_spikeCount] = -1f;
                    SpikeJitMethods[_spikeCount] = 0;
                    SpikeAdds[_spikeCount] = _pendingAdds;
                    SpikeRemoves[_spikeCount] = _pendingRemoves;
                    SpikeGc2[_spikeCount] = GC.CollectionCount(2);
                    try
                    {
                        SpikeDraws[_spikeCount] = (long)Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame);
                        SpikePrims[_spikeCount] = (long)Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame);
                    }
                    catch
                    {
                        SpikeDraws[_spikeCount] = -1;
                        SpikePrims[_spikeCount] = -1;
                    }
                    _spikeCount++;
                }
                _pendingAdds = 0;
                _pendingRemoves = 0;
                _totalFrames++;
                return;
            }

            TimeSpan pause = GC.GetTotalPauseDuration();
            float gcMs = (float)(pause - _lastGcPause).TotalMilliseconds;
            _lastGcPause = pause;
            int gc0 = GC.CollectionCount(0);
            int gc2 = GC.CollectionCount(2);

            // JIT cost of this frame: the cold-start frames that carry neither a collection nor node churn
            // are the only thing left that can hold the process step for hundreds of ms.
            float jitMs = -1f;
            int jitMethods = 0;
            try
            {
                TimeSpan jit = System.Runtime.JitInfo.GetCompilationTime();
                long methods = System.Runtime.JitInfo.GetCompiledMethodCount();
                if (_jitPrimed)
                {
                    jitMs = (float)(jit - _lastJitTime).TotalMilliseconds;
                    jitMethods = (int)Math.Max(0L, methods - _lastJitMethods);
                }
                _lastJitTime = jit;
                _lastJitMethods = methods;
                _jitPrimed = true;
            }
            catch
            {
                // A runtime without JitInfo only costs the JIT columns.
            }

            float procMs = -1f;
            float setupMs = -1f;
            float renderCpuMs = -1f;
            float gpuMs = -1f;
            try
            {
                procMs = (float)(Performance.GetMonitor(Performance.Monitor.TimeProcess) * 1000.0);
                setupMs = (float)RenderingServer.Singleton.GetFrameSetupTimeCpu();
                if (_measureViewport.Id != 0UL)
                {
                    renderCpuMs = (float)RenderingServer.Singleton.ViewportGetMeasuredRenderTimeCpu(_measureViewport);
                    gpuMs = (float)RenderingServer.Singleton.ViewportGetMeasuredRenderTimeGpu(_measureViewport);
                }
            }
            catch
            {
                // A missing metric must degrade to n/a, never break the recorder.
            }

            int adds = _pendingAdds;
            int removes = _pendingRemoves;
            _pendingAdds = 0;
            _pendingRemoves = 0;

            if (_count < Capacity)
            {
                FrameMs[_count] = (float)ms;
                FrameGcMs[_count] = gcMs;
                FrameProcMs[_count] = procMs;
                FrameSetupMs[_count] = setupMs;
                FrameRenderCpuMs[_count] = renderCpuMs;
                FrameGpuMs[_count] = gpuMs;
                FrameJitMs[_count] = jitMs;
                FrameJitMethods[_count] = jitMethods;
                FrameAdds[_count] = adds;
                FrameRemoves[_count] = removes;
                FrameGc0[_count] = gc0 - _lastGc0;
                FrameGc2[_count] = gc2 - _lastGc2;
                _count++;
            }
            _lastGc0 = gc0;
            _lastGc2 = gc2;
            _totalFrames++;
            // Which OS thread actually burns CPU per frame: the GPU ruler cannot tell real GPU work from a
            // GPU waiting for submissions, and the frame is ~6 ms longer than the GPU time it reports.
            ThreadCpuProbe.Sample(_totalFrames, ms);

            if (ms > _spikeMs && _spikeCount < SpikeCapacity)
            {
                SpikeMs[_spikeCount] = (float)ms;
                SpikeGcMs[_spikeCount] = gcMs;
                SpikeProcMs[_spikeCount] = procMs;
                SpikeAdds[_spikeCount] = adds;
                SpikeRemoves[_spikeCount] = removes;
                SpikeGc2[_spikeCount] = gc2;
                SpikeJitMs[_spikeCount] = jitMs;
                SpikeJitMethods[_spikeCount] = jitMethods;
                try
                {
                    SpikeDraws[_spikeCount] = (long)Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame);
                    SpikePrims[_spikeCount] = (long)Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame);
                }
                catch
                {
                    SpikeDraws[_spikeCount] = -1;
                    SpikePrims[_spikeCount] = -1;
                }
                _spikeCount++;
            }

            if (_count >= _windowFrames)
                Flush();
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[PerfAudit] disabled: {exception.Message}");
        }
    }

    /// <summary>Called by PerfAuditPatches; cheap and allocation free.</summary>
    public static void Record(int kind, double ms)
    {
        if (!_enabled || _broken || kind < 0 || kind >= KindCount)
            return;
        KindCalls[kind]++;
        KindMs[kind] += ms;
        if (ms > KindMaxMs[kind])
            KindMaxMs[kind] = (float)ms;
    }

    public static void Mark(int kind, double ms)
    {
        if (!_enabled || _broken || kind < 0 || kind >= KindCount || _markerCount >= MarkerCapacity)
            return;
        MarkerKind[_markerCount] = kind;
        MarkerMs[_markerCount] = (float)ms;
        MarkerFrame[_markerCount] = _totalFrames;
        MarkerTick[_markerCount] = (long)Time.GetTicksMsec();
        _markerCount++;
    }

    private static void Flush()
    {
        int n = _count;
        if (n <= 0)
            return;

        double sum = 0.0;
        float max = 0f;
        int over16 = 0, over33 = 0, over50 = 0;
        double gcSum = 0.0;
        long addsTotal = 0, removesTotal = 0;
        int addsMax = 0, removesMax = 0;
        int heavyFrames = 0;
        double heavySum = 0.0;
        float heavyMax = 0f;
        int gcFrames = 0;
        double gcFrameSum = 0.0;
        float gcFrameMax = 0f;
        int gc2Frames = 0;
        double gc2FrameSum = 0.0;
        float gc2FrameMax = 0f;
        double procSum = 0.0;
        int procSamples = 0;
        float procMax = 0f;
        double setupSum = 0.0;
        int setupSamples = 0;
        double renderCpuSum = 0.0;
        int renderCpuSamples = 0;
        double gpuSum = 0.0;
        int gpuSamples = 0;
        double processSum = 0.0, drawSum = 0.0;
        int processSamples = 0, drawSamples = 0;
        double workSum = 0.0;
        double waitSum = 0.0;
        int workSamples = 0, waitSamples = 0;
        float workMax = 0f, waitMax = 0f;
        double jitSum = 0.0;
        int jitFrames = 0;
        float jitMax = 0f;
        long jitMethodsTotal = 0;
        for (int i = 0; i < n; i++)
        {
            float ms = FrameMs[i];
            sum += ms;
            if (ms > max) max = ms;
            if (ms > 16.67f) over16++;
            if (ms > 33.0f) over33++;
            if (ms > 50.0f) over50++;
            gcSum += FrameGcMs[i];
            int adds = FrameAdds[i];
            int removes = FrameRemoves[i];
            addsTotal += adds;
            removesTotal += removes;
            if (adds > addsMax) addsMax = adds;
            if (removes > removesMax) removesMax = removes;
            if (adds >= _heavyNodes || removes >= _heavyNodes)
            {
                heavyFrames++;
                heavySum += ms;
                if (ms > heavyMax) heavyMax = ms;
            }
            if (FrameGc0[i] > 0)
            {
                gcFrames++;
                gcFrameSum += ms;
                if (ms > gcFrameMax) gcFrameMax = ms;
            }
            if (FrameGc2[i] > 0)
            {
                gc2Frames++;
                gc2FrameSum += ms;
                if (ms > gc2FrameMax) gc2FrameMax = ms;
            }
            if (FrameProcMs[i] >= 0f)
            {
                procSum += FrameProcMs[i];
                procSamples++;
                if (FrameProcMs[i] > procMax) procMax = FrameProcMs[i];
            }
            if (FrameSetupMs[i] >= 0f)
            {
                setupSum += FrameSetupMs[i];
                setupSamples++;
            }
            if (FrameRenderCpuMs[i] >= 0f)
            {
                renderCpuSum += FrameRenderCpuMs[i];
                renderCpuSamples++;
            }
            if (FrameGpuMs[i] >= 0f)
            {
                gpuSum += FrameGpuMs[i];
                gpuSamples++;
            }
            if (FrameProcessMs[i] > 0f)
            {
                processSum += FrameProcessMs[i];
                processSamples++;
            }
            if (FrameDrawMs[i] > 0f)
            {
                drawSum += FrameDrawMs[i];
                drawSamples++;
            }
            if (FrameWorkMs[i] > 0f)
            {
                workSum += FrameWorkMs[i];
                workSamples++;
                if (FrameWorkMs[i] > workMax)
                    workMax = FrameWorkMs[i];
            }
            if (FrameWaitMs[i] > 0f)
            {
                waitSum += FrameWaitMs[i];
                waitSamples++;
                if (FrameWaitMs[i] > waitMax)
                    waitMax = FrameWaitMs[i];
            }
            if (FrameJitMs[i] >= 0f)
            {
                jitSum += FrameJitMs[i];
                jitMethodsTotal += FrameJitMethods[i];
                if (FrameJitMs[i] > 1f)
                {
                    jitFrames++;
                    if (FrameJitMs[i] > jitMax)
                        jitMax = FrameJitMs[i];
                }
            }
        }

        double avg = sum / n;
        float[] sorted = new float[n];
        Array.Copy(FrameMs, sorted, n);
        Array.Sort(sorted);
        float p50 = sorted[Math.Clamp((int)Math.Ceiling(0.50 * n) - 1, 0, n - 1)];
        float p95 = sorted[Math.Clamp((int)Math.Ceiling(0.95 * n) - 1, 0, n - 1)];
        float p99 = sorted[Math.Clamp((int)Math.Ceiling(0.99 * n) - 1, 0, n - 1)];
        int worstCount = Math.Max(1, (int)Math.Ceiling(0.01 * n));
        double worstSum = 0.0;
        for (int i = n - worstCount; i < n; i++)
            worstSum += sorted[i];
        double worstMean = worstSum / worstCount;

        int gc0 = GC.CollectionCount(0);
        int gc1 = GC.CollectionCount(1);
        int gc2 = GC.CollectionCount(2);

        var counters = new StringBuilder(512);
        counters.Append('{');
        for (int k = 0; k < KindCount; k++)
        {
            if (k > 0) counters.Append(',');
            counters.Append('"').Append(KindNames[k]).Append("\":{");
            counters.Append("\"calls\":").Append(KindCalls[k].ToString(CultureInfo.InvariantCulture));
            counters.Append(",\"total_ms\":").Append(F(KindMs[k]));
            counters.Append(",\"max_ms\":").Append(F(KindMaxMs[k]));
            counters.Append('}');
        }
        counters.Append('}');

        var markers = new StringBuilder(1024);
        markers.Append('[');
        for (int i = 0; i < _markerCount; i++)
        {
            if (i > 0) markers.Append(',');
            markers.Append("{\"kind\":\"").Append(KindNames[MarkerKind[i]]).Append('"');
            markers.Append(",\"ms\":").Append(F(MarkerMs[i]));
            markers.Append(",\"frame\":").Append(MarkerFrame[i].ToString(CultureInfo.InvariantCulture));
            markers.Append(",\"ticks_ms\":").Append(MarkerTick[i].ToString(CultureInfo.InvariantCulture));
            markers.Append('}');
        }
        markers.Append(']');

        var spikes = new StringBuilder(2048);
        spikes.Append('[');
        for (int i = 0; i < _spikeCount; i++)
        {
            if (i > 0) spikes.Append(',');
            spikes.Append("{\"ms\":").Append(F(SpikeMs[i]));
            spikes.Append(",\"proc_ms\":").Append(F(SpikeProcMs[i]));
            spikes.Append(",\"gc_ms\":").Append(F(SpikeGcMs[i]));
            spikes.Append(",\"adds\":").Append(SpikeAdds[i].ToString(CultureInfo.InvariantCulture));
            spikes.Append(",\"removes\":").Append(SpikeRemoves[i].ToString(CultureInfo.InvariantCulture));
            spikes.Append(",\"draws\":").Append(SpikeDraws[i].ToString(CultureInfo.InvariantCulture));
            spikes.Append(",\"prims\":").Append(SpikePrims[i].ToString(CultureInfo.InvariantCulture));
            spikes.Append(",\"gc2\":").Append(SpikeGc2[i].ToString(CultureInfo.InvariantCulture));
            spikes.Append(",\"jit_ms\":").Append(F(SpikeJitMs[i]));
            spikes.Append(",\"jit_methods\":").Append(SpikeJitMethods[i].ToString(CultureInfo.InvariantCulture));
            spikes.Append('}');
        }
        spikes.Append(']');

        var types = new StringBuilder(1024);
        types.Append('[');
        bool firstType = true;
        foreach (KeyValuePair<string, int> pair in NodeTypeAdds)
        {
            if (!firstType) types.Append(',');
            firstType = false;
            types.Append("{\"type\":\"").Append(pair.Key).Append("\",\"adds\":").Append(pair.Value.ToString(CultureInfo.InvariantCulture)).Append('}');
        }
        types.Append(']');

        var sb = new StringBuilder(4096);
        sb.Append('{');
        Field(sb, "window", I(_windowIndex));
        Field(sb, "ticks_ms", I((long)Time.GetTicksMsec()));
        Field(sb, "frames", I(n));
        Field(sb, "avg_ms", F(avg));
        Field(sb, "avg_fps", F(1000.0 / avg));
        Field(sb, "one_percent_low_fps", F(1000.0 / worstMean));
        Field(sb, "p50_ms", F(p50));
        Field(sb, "p95_ms", F(p95));
        Field(sb, "p99_ms", F(p99));
        Field(sb, "max_ms", F(max));
        Field(sb, "over_16_67", I(over16));
        Field(sb, "over_33", I(over33));
        Field(sb, "over_50", I(over50));
        Field(sb, "proc_avg_ms", F(procSamples > 0 ? procSum / procSamples : -1.0));
        Field(sb, "proc_max_ms", F(procMax));
        Field(sb, "proc_samples", I(procSamples));
        Field(sb, "setup_cpu_avg_ms", F(setupSamples > 0 ? setupSum / setupSamples : -1.0));
        Field(sb, "render_cpu_avg_ms", F(renderCpuSamples > 0 ? renderCpuSum / renderCpuSamples : -1.0));
        Field(sb, "gpu_avg_ms", F(gpuSamples > 0 ? gpuSum / gpuSamples : -1.0));
        Field(sb, "gc_pause_total_ms", F(gcSum));
        Field(sb, "jit_total_ms", F(jitSum));
        Field(sb, "process_avg_ms", F(processSamples > 0 ? processSum / processSamples : -1.0));
        Field(sb, "draw_avg_ms", F(drawSamples > 0 ? drawSum / drawSamples : -1.0));
        Field(sb, "work_avg_ms", F(workSamples > 0 ? workSum / workSamples : -1.0));
        Field(sb, "work_max_ms", F(workMax));
        Field(sb, "wait_avg_ms", F(waitSamples > 0 ? waitSum / waitSamples : -1.0));
        Field(sb, "wait_max_ms", F(waitMax));
        Field(sb, "jit_frames", I(jitFrames));
        Field(sb, "jit_frames_max_ms", F(jitMax));
        Field(sb, "jit_methods_total", I(jitMethodsTotal));
        Field(sb, "gc0_delta", I(gc0 - _gc0AtStart));
        Field(sb, "gc1_delta", I(gc1 - _gc1AtStart));
        Field(sb, "gc2_delta", I(gc2 - _gc2AtStart));
        Field(sb, "gc_frames", I(gcFrames));
        Field(sb, "gc_frames_avg_ms", F(gcFrames > 0 ? gcFrameSum / gcFrames : 0.0));
        Field(sb, "gc_frames_max_ms", F(gcFrameMax));
        Field(sb, "gc2_frames", I(gc2Frames));
        Field(sb, "gc2_frames_avg_ms", F(gc2Frames > 0 ? gc2FrameSum / gc2Frames : 0.0));
        Field(sb, "gc2_frames_max_ms", F(gc2FrameMax));
        Field(sb, "node_adds_total", I(addsTotal));
        Field(sb, "node_removes_total", I(removesTotal));
        Field(sb, "node_adds_max_frame", I(addsMax));
        Field(sb, "node_removes_max_frame", I(removesMax));
        Field(sb, "heavy_frames", I(heavyFrames));
        Field(sb, "heavy_frames_avg_ms", F(heavyFrames > 0 ? heavySum / heavyFrames : 0.0));
        Field(sb, "heavy_frames_max_ms", F(heavyMax));
        Field(sb, "mem_static_mb", F(Performance.GetMonitor(Performance.Monitor.MemoryStatic) / 1048576.0));
        Field(sb, "objects", F(Performance.GetMonitor(Performance.Monitor.ObjectCount)));
        Field(sb, "nodes", F(Performance.GetMonitor(Performance.Monitor.ObjectNodeCount)));
        Field(sb, "orphan_nodes", F(Performance.GetMonitor(Performance.Monitor.ObjectOrphanNodeCount)));
        Field(sb, "resources", F(Performance.GetMonitor(Performance.Monitor.ObjectResourceCount)));
        Field(sb, "draw_calls", F(Performance.GetMonitor(Performance.Monitor.RenderTotalDrawCallsInFrame)));
        Field(sb, "primitives", F(Performance.GetMonitor(Performance.Monitor.RenderTotalPrimitivesInFrame)));
        Field(sb, "counters", counters.ToString());
        Field(sb, "markers", markers.ToString());
        Field(sb, "spikes", spikes.ToString());
        Field(sb, "node_types", types.ToString(), false);
        sb.Append('}');

        string json = sb.ToString();
        string path = $"user://perf-audit-w{_windowIndex:D3}.json";
        try
        {
            File.WriteAllText(ProjectSettings.GlobalizePath(path), json);
            File.WriteAllText(ProjectSettings.GlobalizePath("user://perf-audit-latest.json"), json);
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[PerfAudit] report write failed: {exception.Message}");
        }

        PatchHelper.Log($"[PerfAudit] window={_windowIndex} frames={n} avg={avg:F2}ms ({1000.0 / avg:F1}fps) 1%low={1000.0 / worstMean:F1}fps " +
                        $"p50={p50:F1} p95={p95:F1} p99={p99:F1} max={max:F1} >16.7={over16} >33={over33} >50={over50} " +
                        $"proc={procSum / Math.Max(1, procSamples):F2}ms(max {procMax:F1}) setup_cpu={setupSum / Math.Max(1, setupSamples):F2}ms " +
                        $"render_cpu={(renderCpuSamples > 0 ? renderCpuSum / renderCpuSamples : -1):F2}ms gpu={(gpuSamples > 0 ? gpuSum / gpuSamples : -1):F2}ms " +
                        $"gc_frames={gcFrames}(avg {gcFrameSum / Math.Max(1, gcFrames):F1}ms max {gcFrameMax:F1}ms) gc2_frames={gc2Frames} " +
                        $"nodes=+{addsTotal}/-{removesTotal} (max +{addsMax}/-{removesMax}) heavy_frames={heavyFrames} avg={heavySum / Math.Max(1, heavyFrames):F1}ms max={heavyMax:F1}ms " +
                        $"proc={(processSamples > 0 ? processSum / processSamples : -1):F2}ms draw={(drawSamples > 0 ? drawSum / drawSamples : -1):F2}ms " +
                        $"work={(workSamples > 0 ? workSum / workSamples : -1):F2}ms(max {workMax:F1}) wait={(waitSamples > 0 ? waitSum / waitSamples : -1):F2}ms(max {waitMax:F1}) " +
                        $"jit={jitSum:F1}ms(frames {jitFrames} max {jitMax:F1} methods {jitMethodsTotal}) " +
                        $"markers={_markerCount} spikes={_spikeCount} report={path}");

        _windowIndex++;
        _count = 0;
        _spikeCount = 0;
        _markerCount = 0;
        NodeTypeAdds.Clear();
        Array.Clear(FrameWorkMs, 0, _count);
        Array.Clear(FrameProcessMs, 0, _count);
        Array.Clear(FrameDrawMs, 0, _count);
        Array.Clear(FrameWaitMs, 0, _count);
        Array.Clear(KindCalls, 0, KindCalls.Length);
        Array.Clear(KindMs, 0, KindMs.Length);
        Array.Clear(KindMaxMs, 0, KindMaxMs.Length);
        _gc0AtStart = gc0;
        _gc1AtStart = gc1;
        _gc2AtStart = gc2;
    }

    private static void Field(StringBuilder sb, string key, string value, bool comma = true)
    {
        sb.Append('"').Append(key).Append("\":").Append(value);
        if (comma)
            sb.Append(',');
    }

    private static string I(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string F(double value) => value.ToString("F3", CultureInfo.InvariantCulture);
}
