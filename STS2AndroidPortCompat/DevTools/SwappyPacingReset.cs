using System;
using System.Runtime.InteropServices;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// Breaks Swappy's fallback pacing lock. Measured on device (TASK-051 F124): after one late present
// the pacer's own frame-time estimate pins at ~43ms even though the GPU pass costs ~0.3ms, which
// makes it sleep 35-43ms every frame and hold the game at 2-3 vsyncs per frame until an unrelated
// CPU-heavy frame happens to skip the sleep. `SwappyVk_resetFramePacing` is the documented entry
// point that throws that history away; it is exported by the engine library already, and
// SwappySwapchainCapture supplies the VkSwapchainKHR argument it needs.
//
// The trigger is deliberately the shape of the lock rather than a slow frame: the pacer itself must
// be spending more than half the frame asleep while its own CPU work is small. A genuinely
// GPU-bound frame (measured: the slime card-draw burst, 50ms frames with 43-45ms of real GPU work)
// sleeps almost none of that, so it does not qualify.
public static class SwappyPacingReset
{
    private const double LockedFrameMs = 30.0;
    private const double SleepShare = 0.5;
    private const double CpuCeilingMs = 20.0;
    private const double AwakeWaitMs = 5.0;
    private const int LockedFrames = 6;
    private const int MaxResets = 40;
    private const ulong CooldownMs = 3000UL;

    [DllImport("libgodot_android.so", EntryPoint = "SwappyVk_resetFramePacing")]
    private static extern void ResetFramePacing(ulong swapchain);

    [DllImport("libgodot_android.so", EntryPoint = "SwappyVk_getSwapIntervalNS")]
    private static extern ulong GetSwapIntervalNs(ulong swapchain);

    private static int _streak;
    private static int _resets;
    private static bool _armed;
    private static bool _enabled;
    private static bool _broken;
    private static ulong _lastResetMs;
    private static ulong _lastIntervalNs;

    public static void Sample(int frame, double frameMs)
    {
        if (_broken)
            return;
        if (!_armed)
        {
            _armed = true;
            _enabled = AndroidSettingsBridge.GetBool("preload_swappy_reset_locked_pacing", false);
            PatchHelper.Log($"[SwappyReset] armed: enabled={(_enabled ? "on" : "off")}"
                + $" swapchain={SwapchainText()} interval_ns={QueryIntervalNs()}");
            if (!_enabled)
                return;
        }
        if (!_enabled || !SwappyTracerProbe.Tracing)
            return;

        try
        {
            double wait = SwappyTracerProbe.LastWaitMs;
            double cpu = SwappyTracerProbe.LastCpuMs;
            bool locked = frameMs >= LockedFrameMs && wait >= frameMs * SleepShare && cpu <= CpuCeilingMs;
            if (locked)
                _streak++;
            else if (wait <= AwakeWaitMs)
                _streak = 0;

            if (_streak < LockedFrames || _resets >= MaxResets)
                return;

            ulong swapchain = SwappySwapchainCapture.Swapchain;
            if (swapchain == 0UL)
                return;

            ulong now = Time.GetTicksMsec();
            if (_lastResetMs != 0UL && now - _lastResetMs < CooldownMs)
                return;

            ResetFramePacing(swapchain);
            _lastResetMs = now;
            _resets++;
            _streak = 0;
            PatchHelper.Log($"[SwappyReset] frame={frame} streak={LockedFrames} ms={frameMs:F1}"
                + $" wait={wait:F1}ms cpu={cpu:F1}ms estimate={SwappyTracerProbe.LastGpuMs:F1}ms"
                + $" step={SwappyTracerProbe.LastTargetStepMs:F2}ms swapchain={SwapchainText()}"
                + $" interval_ns={QueryIntervalNs()} total_resets={_resets}");
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[SwappyReset] disabled: {exception.Message}");
        }
    }

    private static string SwapchainText()
    {
        return $"0x{SwappySwapchainCapture.Swapchain:X16}";
    }

    // Swappy answers this only for swapchains it still tracks, so it is a read-only way to see whether
    // the handle we captured is still the live one: an unknown swapchain logs an error and yields 0.
    // Measured in the disassembly, SwappyVk::resetFramePacing walks its swapchain set and simply
    // returns when the handle is absent, so a stale handle after a recreation is a no-op either way.
    private static ulong QueryIntervalNs()
    {
        try
        {
            ulong swapchain = SwappySwapchainCapture.Swapchain;
            if (swapchain == 0UL)
                return 0UL;
            _lastIntervalNs = GetSwapIntervalNs(swapchain);
            return _lastIntervalNs;
        }
        catch (Exception)
        {
            return 0UL;
        }
    }
}
