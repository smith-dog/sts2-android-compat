using System;
using System.Text;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// The question changed from "what does the plateau look like" to "WHEN did it start and WHEN did it stop",
// because the user's observation is an event: the drop begins the instant a monster's attack lands on him
// and the frame rate only climbs back afterwards. Frame averages at 1 Hz (FpsBeat) cannot answer that -
// they smear the onset across a whole second, and a second is exactly the resolution the correlation needs.
//
// This unit therefore emits almost nothing, and precisely:
//   * one line when the last-few-frames mean crosses into the slow band (onset),
//   * one line when it crosses back out (release),
//   * a keep-alive line while it stays slow, so a plateau that never releases inside a round is visible.
// Each line carries a per-frame histogram of the previous frames, which is what makes the true first slow
// frame and the true last slow frame recoverable instead of "somewhere in this 1 s beat". Everything is
// stamped with both engine ticks and unix ms so it can be joined with logcat and with ftrace.
//
// Read-only, no rendering surface touched, zero allocation on the hot path (the histogram is built only on
// an edge). Gated by `preload_diag_plateau_edge`.
public static class PlateauEdge
{
    private const double SlowMeanMs = 28.0;   // between the measured fast band (16.7-19.9) and plateau (44-50)
    private const int OnsetWindow = 5;        // short: react to the collapse within ~3 frames
    private const int ReleaseWindow = 24;     // long: do not call a lull the end of an episode
    private const int HistFrames = 40;        // covers ~0.7 s of plateau or ~2.4 s of fast, both needed
    private const int RingSize = 64;
    private const int KeepAliveFrames = 240;

    private static readonly double[] Ring = new double[RingSize];
    private static readonly int[] RingFrame = new int[RingSize];
    private static int _cursor;
    private static int _filled;

    private static bool _armed;
    private static bool _enabled;
    private static bool _broken;
    private static bool _slow;
    private static int _episodes;
    private static double _slowMs;
    private static int _lastKeepAlive;

    public static void OnFrame(double frameMs, int frame, string phase)
    {
        if (_broken)
            return;
        if (!_armed)
        {
            _armed = true;
            _enabled = AndroidSettingsBridge.GetBool("preload_diag_plateau_edge", false);
            PatchHelper.Log($"[Edge] probe armed v1 slow_gt={SlowMeanMs} onset_window={OnsetWindow} " +
                            $"release_window={ReleaseWindow} hist={HistFrames} enabled={_enabled}");
            return;
        }
        if (!_enabled)
            return;

        try
        {
            Push(frameMs, frame);
            double onset = Mean(OnsetWindow);
            double release = Mean(ReleaseWindow);
            if (!_slow && onset > SlowMeanMs)
            {
                _slow = true;
                _episodes++;
                _lastKeepAlive = frame;
                Emit("onset", frame, frameMs, onset, release, phase);
            }
            else if (_slow && release < SlowMeanMs)
            {
                _slow = false;
                Emit("release", frame, frameMs, onset, release, phase);
            }
            else if (_slow && frame - _lastKeepAlive >= KeepAliveFrames)
            {
                _lastKeepAlive = frame;
                Emit("still_slow", frame, frameMs, onset, release, phase);
            }
            if (_slow)
                _slowMs += frameMs;
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[Edge] probe disabled: {exception.Message}");
        }
    }

    private static void Push(double frameMs, int frame)
    {
        Ring[_cursor] = frameMs;
        RingFrame[_cursor] = frame;
        _cursor = (_cursor + 1) % RingSize;
        if (_filled < RingSize)
            _filled++;
    }

    // Mean of the last n frames actually recorded (a fresh run has fewer than the window).
    private static double Mean(int n)
    {
        if (n > _filled)
            n = _filled;
        if (n == 0)
            return 0.0;
        double sum = 0.0;
        for (int i = 0; i < n; i++)
            sum += Ring[(_cursor - 1 - i + RingSize * 2) % RingSize];
        return sum / n;
    }

    private static void Emit(string edge, int frame, double frameMs, double onset, double release, string phase)
    {
        int count = Math.Min(HistFrames, _filled);
        StringBuilder hist = new(count * 6);
        int oldest = -1;
        // Walk the ring backwards and append in chronological order; the oldest frame number is printed so
        // the histogram can be tied to absolute frames instead of only to this line's timestamp.
        for (int i = count - 1; i >= 0; i--)
        {
            int slot = (_cursor - 1 - i + RingSize * 2) % RingSize;
            if (oldest < 0)
                oldest = RingFrame[slot];
            if (hist.Length > 0)
                hist.Append(',');
            hist.Append(Ring[slot].ToString("F1"));
        }
        PatchHelper.Log($"[Edge] event={edge} episode={_episodes} frame={frame} t={Time.GetTicksMsec()} " +
                        $"unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} ms={frameMs:F1} " +
                        $"mean{OnsetWindow}={onset:F2} mean{ReleaseWindow}={release:F2} slow_ms_total={_slowMs:F0} " +
                        $"phase={phase} hist_from_frame={oldest} hist={hist}");
    }
}
