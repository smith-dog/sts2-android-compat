using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace STS2Mobile.DevTools;

// Reads the executing thread's /proc stat line to answer a question the engine cannot: during a long
// frame, was the thread *executing* or *blocked*? RenderingServer's setup/measured times exclude
// _process and every other engine subsystem, so a several-hundred-millisecond frame can read as
// "free" on every engine metric while the thread is computing (script, shader compile, Spine) or
// waiting (io, lock, swap-in).
//
// Two hard-won constraints:
//  * Times come from /proc in USER_HZ ticks and Android's USER_HZ is 100, so **one tick = 10 ms**.
//    The first version divided by 10 instead of multiplying; a direct on-device comparison (1524 ticks
//    of growth over 60 s wall = 15.2 s of cpu = 25 % of one core) caught it before any conclusion was
//    drawn from a cpu= number. On this device the time lands almost entirely in stime, because the
//    main thread is the Vulkan submit thread and kgsl ioctls are kernel time - so utime+stime must be
//    summed or the reading looks like zero work.
//  * The read itself costs real time. Opening the file every frame made the probe part of what it
//    measures, so sampling is rate-limited to an interval of frames and the unit is **off by default**
//    (`preload_diag_proc_stat`): enable it only for a dedicated attribution window.
public static class ProcMainThreadProbe
{
    private const double MsPerTick = 10.0;

    // Fields after the ')' of comm, 0-based (verified against a live /proc/self/stat on device,
    // 2026-10-10): state=0 ppid=1 pgrp=2 session=3 tty_nr=4 tpgid=5 flags=6 minflt=7 cminflt=8
    // majflt=9 cmajflt=10 utime=11 stime=12. The first revision used 6/8/10/11 against a field list
    // that had silently dropped pid and tpgid, so it read flags/cminflt/cmajflt/utime instead.
    private const int MinFltIndex = 7;
    private const int MajFltIndex = 9;
    private const int UtimeIndex = 11;
    private const int StimeIndex = 12;

    private const int BufferSize = 1024;
    private static readonly byte[] Buffer = new byte[BufferSize];

    private struct Sample
    {
        public double CpuMs;
        public long MinorFaults;
        public long MajorFaults;
        public char State;
        public bool Valid;
    }

    // One completed sampling interval. Rates are per frame; totals describe the whole span.
    public struct Delta
    {
        public bool Valid;
        public int Frames;
        public double WallMs;
        public double CpuMs;
        public double CpuMsPerFrame;
        public double BlockedMsPerFrame;
        public long MinorFaults;
        public long MajorFaults;
        public char State;
    }

    private static string _statPath;
    private static bool _tried;
    private static Sample _latest;
    private static Sample _intervalAnchor;
    private static int _framesInInterval;
    private static double _wallInInterval;

    public static bool Available => _statPath != null;
    public static string Target => _statPath ?? "unavailable";
    public static char LastState => _latest.Valid ? _latest.State : '?';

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
            // a thread-specific path lets "cpu rate ~= frame interval" mean this thread was executing,
            // while the process-wide fallback sums every thread.
            if (TryRead(out Sample sample))
            {
                _latest = sample;
                _intervalAnchor = sample;
                PatchHelper.Log($"[ProcStat] armed path={_statPath} scope={(_statPath.Contains("/task/") ? "thread" : "process")} state={sample.State} cpu_total={sample.CpuMs:F0}ms majflt={sample.MajorFaults:N0}");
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

    // Called once per frame; the file is only opened every `everyFrames` frames. Frames in between get
    // an invalid Delta and callers keep the last valid one - the interval rate is still the right thing
    // to compare against the frame interval, it is just averaged over the interval.
    public static Delta SampleFrame(double frameMs, int everyFrames)
    {
        if (_statPath == null)
            return default;
        if (everyFrames < 1)
            everyFrames = 1;

        _framesInInterval++;
        _wallInInterval += frameMs;
        if (_framesInInterval < everyFrames)
            return default;

        if (!TryRead(out Sample now))
            return default;
        Sample anchor = _intervalAnchor;
        _latest = now;

        Delta delta = new Delta
        {
            Valid = anchor.Valid,
            Frames = _framesInInterval,
            WallMs = _wallInInterval,
            State = now.State
        };
        if (anchor.Valid)
        {
            delta.CpuMs = Math.Max(0.0, now.CpuMs - anchor.CpuMs);
            delta.MinorFaults = now.MinorFaults - anchor.MinorFaults;
            delta.MajorFaults = now.MajorFaults - anchor.MajorFaults;
            delta.CpuMsPerFrame = delta.CpuMs / _framesInInterval;
            delta.BlockedMsPerFrame = Math.Max(0.0, _wallInInterval / _framesInInterval - delta.CpuMsPerFrame);
        }

        _intervalAnchor = now;
        _framesInInterval = 0;
        _wallInInterval = 0.0;
        return delta;
    }

    private static bool TryRead(out Sample sample)
    {
        sample = default;
        if (_statPath == null)
            return false;
        try
        {
            int length;
            using (FileStream stream = new FileStream(_statPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                length = stream.Read(Buffer, 0, BufferSize);
            }
            return length > 0 && Parse(Buffer, length, out sample);
        }
        catch
        {
            // A diagnostic read must never break the frame loop; callers see Valid=false.
            return false;
        }
    }

    // Parses out of the reused byte buffer: no string, no split, no per-token allocation.
    private static bool Parse(byte[] data, int length, out Sample sample)
    {
        sample = default;
        int position = 0;
        while (position < length && data[position] != (byte)')')
            position++;
        if (position >= length)
            return false;
        position++;

        long utime = -1L, stime = -1L, minflt = -1L, majflt = -1L;
        char state = '?';
        int index = -1;
        while (position < length)
        {
            while (position < length && data[position] == (byte)' ')
                position++;
            if (position >= length)
                break;
            index++;
            if (index == 0)
                state = (char)data[position];

            bool negative = data[position] == (byte)'-';
            if (negative)
                position++;
            long value = 0L;
            bool digits = false;
            while (position < length && data[position] >= (byte)'0' && data[position] <= (byte)'9')
            {
                value = value * 10L + (data[position] - (byte)'0');
                position++;
                digits = true;
            }
            if (!digits)
            {
                // The state field (index 0) is a letter, not a number; advancing here is mandatory —
                // a bare `continue` re-read the same byte forever and spun one core at 100% (the
                // 2026-10-10 startup hang, hit on the very first read because Start() runs before the
                // "recorder started" log line).
                position++;
                continue;
            }
            if (negative)
                value = -value;

            switch (index)
            {
                case MinFltIndex:
                    minflt = value;
                    break;
                case MajFltIndex:
                    majflt = value;
                    break;
                case UtimeIndex:
                    utime = value;
                    break;
                case StimeIndex:
                    stime = value;
                    if (utime < 0L || minflt < 0L || majflt < 0L)
                        return false;
                    sample = new Sample
                    {
                        CpuMs = (utime + stime) * MsPerTick,
                        MinorFaults = minflt,
                        MajorFaults = majflt,
                        State = state,
                        Valid = true
                    };
                    return true;
            }
            if (index > StimeIndex)
                break;
        }
        return false;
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
            // bionic exports gettid() from API 29; fall back to process-wide accounting above.
            PatchHelper.Log($"[ProcStat] gettid unavailable ({exception.GetType().Name}), using process-wide /proc/self/stat");
            return -1L;
        }
    }
}
