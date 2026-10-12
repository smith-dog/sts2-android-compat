using System;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// Says, once per second, what frame rate the render loop actually delivered: beat window, frames in
// it, derived fps, mean and worst frame time, and how many frames missed 33.3ms. Kernel-side traces
// show submissions and waits but not the delivered rate, so the counter had to come from inside.
// One line per second on purpose (a per-frame line was measured at ~180 fs ops/s from the render
// thread and is exactly the cost this probe must not reintroduce). Gated by `preload_fps_beat`.
public static class FpsBeatProbe
{
    private const ulong IntervalMs = 1000UL;
    private const double SlowMs = 33.3;

    private static bool _armed;
    private static bool _enabled;
    private static bool _broken;
    private static ulong _lastBeatMs;
    private static int _frames;
    private static double _sumMs;
    private static double _worstMs;
    private static int _slow;

    public static void OnFrame(double frameMs, int frame, string phase)
    {
        if (_broken)
            return;
        if (!_armed)
        {
            _armed = true;
            _enabled = AndroidSettingsBridge.GetBool("preload_fps_beat", false);
            if (_enabled)
                _lastBeatMs = Time.GetTicksMsec();
            return;
        }
        if (!_enabled)
            return;

        _frames++;
        _sumMs += frameMs;
        if (frameMs > _worstMs)
            _worstMs = frameMs;
        if (frameMs > SlowMs)
            _slow++;

        ulong now = Time.GetTicksMsec();
        double elapsed = now - _lastBeatMs;
        if (elapsed < IntervalMs || _frames == 0)
            return;

        try
        {
            PatchHelper.Log($"[FpsBeat] frame={frame} beat={elapsed:F0}ms fps={_frames * 1000.0 / elapsed:F1} " +
                            $"avg_ms={_sumMs / _frames:F2} worst_ms={_worstMs:F1} slow33={_slow} phase={phase}");
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[FpsBeat] probe disabled: {exception.Message}");
        }

        _lastBeatMs = now;
        _frames = 0;
        _sumMs = 0;
        _worstMs = 0;
        _slow = 0;
    }
}
