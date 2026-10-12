using System;
using System.Runtime.InteropServices;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// A/B for the plateau using Swappy's own documented escape hatch.
//
// Where the loop lives, as measured (TASK-051 F128-F134): the pacer sleeps 35-43ms every frame
// because its fence-derived frame-time estimate says a frame costs ~43ms, while SurfaceFlinger's own
// history shows the canvas pass costs 0.32ms and the display never left 60Hz. Clearing the pacing
// history did nothing (F128) and so did raising the fence timeout (F133).
//
// swappyVk.h:244 offers the one remaining built-in relief: "If SwappyVk is operating in
// Auto-Swap-Interval and the frame duration is longer than the provided duration, SwappyVk will not
// do any pacing and just submit the frame as soon as possible." That is the official form of what
// was observed to unlock the plateau by accident - a genuinely CPU-heavy frame makes the pacer give
// up sleeping and the estimate collapses (F124 step 4).
//
// The gate is verified in the vendored binary, not just the doc: SwappyCommon::waitForNextFrame
// loads mCanChangeSwapInterval (this+344), and only when it is set compares mMaxAutoSwapDuration
// (this+368) against mSwapInterval * refresh_period (this+40 * this+360); when the product exceeds
// the ceiling it skips its waits for that frame. SwappyVk::SetAutoSwapInterval and
// SetMaxAutoSwapDuration both just walk the instances registered at call time and store no global
// default (same shape as SetFenceTimeout, and the reason the fence A/B had to be re-asserted per
// frame - F131/F132), so both are re-asserted here as well.
//
// The ceiling is one refresh interval on purpose: pacing that aims at 1 frame per vsync stays fully
// enabled (16666666 >= 1 * 16666666), and the pacer loses the right to sleep the moment it wants to
// hold a frame for 2 or more intervals - which is the plateau's exact shape.
//
// The proof this reaches a live pacer is independent of our own counters: with auto swap interval on,
// SwappyCommon::updateSwapInterval stops returning early on the [344] gate, so it starts calling
// setPreferredRefreshPeriod and the tracer's swapIntervalChanged callback fires. interval_changes was
// pinned at 0 through every previous scan (F119 step 4, F122 step 4); the moment it climbs, auto mode
// is provably active.
public static class SwappyAutoSwapCeiling
{
    private const ulong MaxPacedDurationNs = 16666666UL;
    private const int LogEveryMs = 5000;
    private const int MaxLogDumps = 600;

    [DllImport("libgodot_android.so", EntryPoint = "SwappyVk_setAutoSwapInterval")]
    private static extern void SetAutoSwapInterval([MarshalAs(UnmanagedType.I1)] bool enabled);

    [DllImport("libgodot_android.so", EntryPoint = "SwappyVk_setMaxAutoSwapIntervalNS")]
    private static extern void SetMaxAutoSwapDurationNs(ulong maxDurationNs);

    [DllImport("libgodot_android.so", EntryPoint = "SwappyVk_getSwapIntervalNS")]
    private static extern ulong GetSwapIntervalNs(ulong swapchain);

    private static bool _armed;
    private static bool _enabled;
    private static bool _broken;
    private static int _applies;
    private static int _logDumps;
    private static ulong _lastLogMs;
    private static int _changesAtArm;

    public static void Sample(int frame, double frameMs)
    {
        if (_broken)
            return;
        if (!_armed)
        {
            _armed = true;
            _enabled = AndroidSettingsBridge.GetBool("preload_swappy_auto_swap_ceiling", false);
            PatchHelper.Log($"[SwappyAuto] armed: enabled={(_enabled ? "on" : "off")}"
                + $" max_paced_duration_ns={MaxPacedDurationNs}");
            if (!_enabled)
                return;
        }
        if (!_enabled || !SwappySwapchainCapture.HasSwapchain)
            return;

        try
        {
            SetAutoSwapInterval(true);
            SetMaxAutoSwapDurationNs(MaxPacedDurationNs);
            _applies++;

            if (_changesAtArm == 0)
                _changesAtArm = SwappyTracerProbe.IntervalChanges;

            ulong now = Time.GetTicksMsec();
            if (_lastLogMs != 0UL && now - _lastLogMs < LogEveryMs)
                return;
            if (_logDumps >= MaxLogDumps)
                return;
            _lastLogMs = now;
            _logDumps++;
            ulong handle = SwappySwapchainCapture.Swapchain;
            PatchHelper.Log($"[SwappyAuto] holds frame={frame} ms={frameMs:F1} applies={_applies}"
                + $" swapchain={handle:X16} captures={SwappySwapchainCapture.Captures}"
                + $" interval_ns={GetSwapIntervalNs(handle)}"
                + $" interval_changes={SwappyTracerProbe.IntervalChanges}(+{SwappyTracerProbe.IntervalChanges - _changesAtArm})");
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[SwappyAuto] disabled: {exception.GetType().Name}: {exception.Message}");
        }
    }
}
