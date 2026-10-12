using System;
using System.Text;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// Dumps every GPU timestamp the engine captured for the frame that just finished, with the time each
// stage held the GPU. The engine's own --profile-gpu printer skips stage brackets (names starting with
// '<' or '>'), which hides exactly the segments where the post-attack plateau turns out to sit, so the
// raw pool is read here instead. Gated by `preload_diag_gpu_log` because it costs a render-thread
// round trip per printed frame; measurement only, nothing here changes how anything renders.
public static class GpuStageLogProbe
{
    private const ulong IntervalMs = 1000UL;
    private const ulong UrgentIntervalMs = 250UL;
    private const double UrgentFrameMs = 30.0;
    private const int MaxStages = 48;

    private static bool _armed;
    private static bool _enabled;
    private static bool _broken;
    private static bool _deferredOnly;
    private static ulong _lastLogMs;
    private static string _deferredResult = "";
    private static int _emptyReads;

    public static void Sample(int frame, double frameMs)
    {
        if (_broken)
            return;
        if (!_armed)
        {
            _armed = true;
            _enabled = AndroidSettingsBridge.GetBool("preload_diag_gpu_log", false);
            PatchHelper.Log($"[GpuStages] probe armed: gpu_log={(_enabled ? "on" : "off")}");
            if (!_enabled)
                return;
        }
        if (!_enabled)
            return;

        ulong now = Time.GetTicksMsec();
        ulong wanted = frameMs >= UrgentFrameMs ? UrgentIntervalMs : IntervalMs;
        if (_lastLogMs != 0UL && now - _lastLogMs < wanted)
            return;
        _lastLogMs = now;

        try
        {
            // The pacer question is now: whose unit is 16.67ms. Swappy's swap interval is
            // MAX(refresh_duration, 1e9/Engine.max_fps), so report the panel rate the app sees, the
            // engine's own fps cap, and the fps actually achieved, next to the GPU stage breakdown.
            string pacing = "";
            try
            {
                pacing = $"panel_hz={DisplayServer.ScreenGetRefreshRate(0):F1} max_fps={Engine.Singleton.MaxFps} godot_fps={Engine.Singleton.GetFramesPerSecond():F1}";
            }
            catch
            {
                // Metric availability must never cost the stage dump.
            }
            string body = Read();
            PatchHelper.Log($"[GpuStages] frame={frame} ms={frameMs:F1} {pacing} {body}");
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[GpuStages] probe disabled: {exception.Message}");
        }
    }

    private static string Read()
    {
        if (!_deferredOnly)
        {
            RenderingDevice direct = RenderingServer.Singleton.GetRenderingDevice();
            if (direct != null)
                return Format(direct);
            // Null here means a separate render thread is in use; asking the game thread again every
            // printed frame would only add one engine error per frame.
            _deferredOnly = true;
        }

        _deferredResult = "";
        RenderingServer.Singleton.CallOnRenderThread(Callable.From(DeferredRead));
        return _deferredResult == "" ? "deferred-read-empty" : _deferredResult;
    }

    private static void DeferredRead()
    {
        RenderingDevice rd = RenderingServer.Singleton.GetRenderingDevice();
        _deferredResult = rd == null ? "no-rendering-device-on-render-thread" : Format(rd);
    }

    private static string Format(RenderingDevice rd)
    {
        uint count = rd.GetCapturedTimestampsCount();
        if (count == 0)
        {
            _emptyReads++;
            // Capturing timestamps has to be switched on by the engine (print_gpu_profile); without it
            // the pool is legitimately empty and there is nothing to say every frame.
            return _emptyReads == 20
                ? "count=0 (engine timestamp capture appears off; needs debug/settings/stdout/print_gpu_profile)"
                : "count=0";
        }

        int limit = (int)Math.Min(count, (uint)MaxStages);
        ulong[] gpu = new ulong[limit];
        string[] names = new string[limit];
        for (int i = 0; i < limit; i++)
        {
            names[i] = Clean(rd.GetCapturedTimestampName((uint)i));
            gpu[i] = rd.GetCapturedTimestampGpuTime((uint)i);
        }

        StringBuilder builder = new StringBuilder();
        builder.Append("engine_frame=").Append(rd.GetCapturedTimestampsFrame()).Append(" n=").Append(count);
        if (limit > 1)
            builder.Append(" span=").Append((gpu[limit - 1] - gpu[0]) / 1000000.0).Append("ms");
        for (int i = 0; i < limit; i++)
        {
            builder.Append(' ').Append(names[i]);
            builder.Append(i + 1 < limit ? $"+{(gpu[i + 1] - gpu[i]) / 1000000.0:F2}ms" : "=end");
        }
        if (count > (uint)limit)
            builder.Append(" ...truncated");
        return builder.ToString();
    }

    // Stage names carry spaces and angle brackets; keep the line one token per stage so it survives
    // logcat and stays greppable.
    private static string Clean(string name)
    {
        if (string.IsNullOrEmpty(name))
            return "(unnamed)";
        return name.Replace(' ', '_').Replace(">", "Gt").Replace("<", "Lt");
    }
}
