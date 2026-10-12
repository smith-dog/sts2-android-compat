using System;
using System.Runtime.InteropServices;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// A/B for the plateau's 50ms ceiling. Measured on device (TASK-051 F130): during the plateau the
// fence thread's single wait per frame runs past 50.0ms, which is exactly the documented default
// fence timeout (swappyVk.h:248 "Its default value is 50,000,000"), so the completion report that
// the pacer paces against is being abandoned by timeout rather than by the fence actually signaling.
//
// SwappyVk_setFenceTimeoutNS is global, takes no swapchain handle, and is exported by the shipped
// engine library, so raising the ceiling is the cheapest way to find out whether that abandoned wait
// is part of what sustains the loop or only a symptom of it.
//
// Re-asserted every frame on purpose. Measured in scan20 (TASK-051 F131): one set after the first
// present did reach a live pacer - the very next window showed a 100ms timeout inside
// vkWaitForFences - but every window after that was back at 50ms while the swapchain handle had not
// changed, so the value does not stay put: either a same-address swapchain replacement registers a
// fresh pacer with the factory default, or Swappy itself rewrites the field. Asserting it per frame
// makes the A/B hold regardless of which, and the [SwappyFence] timeout histogram shows whether it
// holds.
public static class SwappyFenceTimeout
{
    private const ulong TimeoutNs = 100000000UL;
    private const ulong LogEveryMs = 5000UL;
    private const int MaxLogDumps = 40;

    [DllImport("libgodot_android.so", EntryPoint = "SwappyVk_setFenceTimeoutNS")]
    private static extern void SetFenceTimeoutNs(ulong timeoutNs);

    [DllImport("libgodot_android.so", EntryPoint = "SwappyVk_getFenceTimeoutNS")]
    private static extern ulong GetFenceTimeoutNs();

    private static bool _armed;
    private static bool _enabled;
    private static bool _broken;
    private static int _applies;
    private static ulong _lastLogMs;
    private static int _logDumps;

    public static void Sample(int frame, double frameMs)
    {
        if (_broken)
            return;
        if (!_armed)
        {
            _armed = true;
            _enabled = AndroidSettingsBridge.GetBool("preload_swappy_fence_timeout_ab", false);
            PatchHelper.Log($"[SwappyFenceAb] armed: enabled={(_enabled ? "on" : "off")}"
                + $" wanted_ns={TimeoutNs} get_ns={Read()}");
            if (!_enabled)
                return;
        }
        if (!_enabled || !SwappySwapchainCapture.HasSwapchain)
            return;

        try
        {
            SetFenceTimeoutNs(TimeoutNs);
            _applies++;

            ulong now = Time.GetTicksMsec();
            if (_lastLogMs != 0UL && now - _lastLogMs < LogEveryMs)
                return;
            if (_logDumps >= MaxLogDumps)
                return;
            _lastLogMs = now;
            _logDumps++;
            PatchHelper.Log($"[SwappyFenceAb] holds frame={frame} applies={_applies}"
                + $" swapchain={SwappySwapchainCapture.Swapchain:X16} captures={SwappySwapchainCapture.Captures}"
                + $" get_ns={Read()}");
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[SwappyFenceAb] disabled: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private static ulong Read()
    {
        try
        {
            return GetFenceTimeoutNs();
        }
        catch (Exception)
        {
            return 0UL;
        }
    }
}
