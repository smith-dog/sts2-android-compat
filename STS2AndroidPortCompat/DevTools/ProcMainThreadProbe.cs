using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace STS2Mobile.DevTools;

// Reads /proc/<pid>/task/<tid>/stat (or /proc/self/stat when the thread id is unavailable) to answer a
// question the engine cannot: during a long frame, was the process *executing* or *blocked*?
// RenderingServer's setup/measured times exclude _process and every other engine subsystem, so a
// several-hundred-millisecond frame can look "free" on every engine metric while the main thread is
// either running managed code or stalled on major faults (swap-in under this device's memory pressure).
// utime/stime come back in USER_HZ ticks (100/s on Android); minflt/majflt are counters, not times.
public static class ProcMainThreadProbe
{
    private const double TicksPerMillisecond = 10.0; // USER_HZ = 100

    // Fields after the ')' of comm: state ppid pgrp session tty_nr flags minflt cminflt majflt cmajflt utime stime
    private const int MinFltIndex = 6;
    private const int MajFltIndex = 8;
    private const int UtimeIndex = 10;
    private const int StimeIndex = 11;

    public struct Sample
    {
        public double CpuMs;
        public long MinorFaults;
        public long MajorFaults;
        public bool Valid;
    }

    private static string _statPath;
    private static bool _tried;
    private static Sample _last;

    public static bool Available => _statPath != null;
    public static string Target => _statPath ?? "unavailable";

    // Must be called from the thread whose cost we care about (the Godot main thread).
    public static void Start()
    {
        if (_tried)
            return;
        _tried = true;
        try
        {
            long tid = GetCurrentThreadId();
            _statPath = tid > 0L
                ? $"/proc/self/task/{tid.ToString(CultureInfo.InvariantCulture)}/stat"
                : "/proc/self/stat";
            if (!File.Exists(_statPath))
            {
                _statPath = "/proc/self/stat";
                if (!File.Exists(_statPath))
                {
                    _statPath = null;
                    return;
                }
            }

            // Prove the file parses before anyone trusts a number from it, and say which scope we got:
            // a thread-specific path makes "cpu≈frame length" mean the main thread was executing, while
            // the process-wide fallback sums every thread.
            if (TryRead(out Sample sample))
            {
                PatchHelper.Log($"[ProcStat] armed path={_statPath} scope={(_statPath.Contains("/task/") ? "thread" : "process")} first_reading={Format(sample)}");
            }
            else
            {
                PatchHelper.Log($"[ProcStat] unavailable: could not parse {_statPath}");
                _statPath = null;
            }
        }
        catch (Exception exception)
        {
            _statPath = null;
            PatchHelper.Log($"[ProcStat] unavailable: {exception.GetType().Name} {exception.Message}");
        }
    }

    public static bool TryRead(out Sample sample)
    {
        sample = default;
        if (_statPath == null)
            return false;
        try
        {
            string text = File.ReadAllText(_statPath);
            int close = text.LastIndexOf(')');
            if (close < 0 || close + 2 >= text.Length)
                return false;
            return ParseTail(text, close, out sample);
        }
        catch
        {
            // A diagnostic read must never break the frame loop; callers see Valid=false.
            return false;
        }
    }

    // Reads the wanted fields without splitting, so the per-frame call allocates nothing beyond the
    // file text itself.
    private static bool ParseTail(string text, int close, out Sample sample)
    {
        sample = default;
        long utime = -1L, stime = -1L, minflt = -1L, majflt = -1L;
        int index = -1;
        int position = close + 1;
        int length = text.Length;
        while (position < length)
        {
            while (position < length && text[position] == ' ')
                position++;
            if (position >= length)
                break;
            int start = position;
            while (position < length && text[position] != ' ')
                position++;
            index++;
            string token = text.Substring(start, position - start);
            switch (index)
            {
                case MinFltIndex:
                    if (!long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out minflt))
                        return false;
                    break;
                case MajFltIndex:
                    if (!long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out majflt))
                        return false;
                    break;
                case UtimeIndex:
                    if (!long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out utime))
                        return false;
                    break;
                case StimeIndex:
                    if (!long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out stime))
                        return false;
                    break;
            }
            if (index > StimeIndex)
                break;
        }

        if (utime < 0L || stime < 0L || minflt < 0L || majflt < 0L)
            return false;
        sample = new Sample
        {
            CpuMs = (utime + stime) / TicksPerMillisecond,
            MinorFaults = minflt,
            MajorFaults = majflt,
            Valid = true
        };
        return true;
    }

    // Frame-to-frame deltas. `blocked` is the wall-clock time the frame spent without burning cpu on
    // this thread - that is the page-fault/io/scheduler half of a hitch, which no engine metric shows.
    public struct Delta
    {
        public bool Valid;
        public double CpuMs;
        public double BlockedMs;
        public long MinorFaults;
        public long MajorFaults;
    }

    public static Delta NextFrameDelta(double frameMs)
    {
        if (!TryRead(out Sample now))
            return new Delta();
        Sample previous = _last;
        _last = now;
        if (!previous.Valid)
            return new Delta();

        double cpu = now.CpuMs - previous.CpuMs;
        if (cpu < 0.0)
            cpu = 0.0;
        double blocked = frameMs - cpu;
        return new Delta
        {
            Valid = true,
            CpuMs = cpu,
            BlockedMs = blocked > 0.0 ? blocked : 0.0,
            MinorFaults = now.MinorFaults - previous.MinorFaults,
            MajorFaults = now.MajorFaults - previous.MajorFaults
        };
    }

    public static string Format(Sample sample)
    {
        return $"cpu_total={sample.CpuMs:F0}ms minflt={sample.MinorFaults:N0} majflt={sample.MajorFaults:N0}";
    }

    [DllImport("libc", EntryPoint = "gettid")]
    private static extern int GetTid();

    private static long GetCurrentThreadId()
    {
        try
        {
            return GetTid();
        }
        catch (Exception exception)
        {
            // bionic exports gettid() from API 29; fall back to process-wide accounting below.
            PatchHelper.Log($"[ProcStat] gettid unavailable ({exception.GetType().Name}), using process-wide /proc/self/stat");
            return -1L;
        }
    }
}
