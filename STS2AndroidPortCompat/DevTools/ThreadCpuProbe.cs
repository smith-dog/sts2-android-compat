using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// Says which OS thread actually burns CPU while a frame is slow, per thread and per frame. The GPU
// timestamp pool measures the GPU timeline, so a long gap between two timestamps means either real GPU
// work or the GPU sitting idle waiting for submissions - and those two look identical in the pool.
// Thread CPU is what tells them apart: a thread burning ~34ms/fr is the stall, no thread burning it is
// the GPU. Reads /proc/self/task, gated by `preload_diag_thread_cpu`, and never changes behaviour.
public static class ThreadCpuProbe
{
    private const ulong IntervalMs = 1000UL;
    private const int TopThreads = 5;

    private static bool _armed;
    private static bool _enabled;
    private static bool _broken;
    private static ulong _lastSampleMs;
    private static readonly Dictionary<string, long> _previous = new();

    public static void Sample(int frame, double frameMs)
    {
        if (_broken)
            return;
        if (!_armed)
        {
            _armed = true;
            _enabled = AndroidSettingsBridge.GetBool("preload_diag_thread_cpu", false);
            if (_enabled)
                _lastSampleMs = Time.GetTicksMsec();
            return;
        }
        if (!_enabled)
            return;

        ulong now = Time.GetTicksMsec();
        if (now - _lastSampleMs < IntervalMs)
            return;
        double elapsedMs = now - _lastSampleMs;
        _lastSampleMs = now;

        try
        {
            PatchHelper.Log($"[ThreadCpu] frame={frame} ms={frameMs:F1} over={elapsedMs:F0}ms {Read(elapsedMs)}");
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[ThreadCpu] probe disabled: {exception.Message}");
        }
    }

    private static string Read(double elapsedMs)
    {
        // CLOCK_TICK_RATE on Linux is fixed at 100Hz for /proc accounting, independent of the CPU freq.
        const double MsPerTick = 10.0;
        List<(string Name, double Ms)> deltas = new();
        string[] tasks;
        try
        {
            tasks = Directory.GetDirectories("/proc/self/task");
        }
        catch
        {
            return "task-dir-unreadable";
        }

        foreach (string task in tasks)
        {
            string path = Path.Combine(task, "stat");
            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch
            {
                continue;
            }
            int close = text.LastIndexOf(')');
            if (close <= 0 || close + 2 >= text.Length)
                continue;
            string name = text.Substring(text.IndexOf('(') + 1, close - text.IndexOf('(') - 1);
            string[] fields = text.Substring(close + 2).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // After the comm field, fields[0] is state (field 3); utime/stime are fields 14/15.
            if (fields.Length < 13)
                continue;
            if (!long.TryParse(fields[11], out long utime) || !long.TryParse(fields[12], out long stime))
                continue;

            long previous;
            _previous.TryGetValue(name, out previous);
            long current = utime + stime;
            _previous[name] = current;
            // A thread that appeared or vanished this interval has no meaningful delta.
            if (previous == 0L)
                continue;
            double ms = (current - previous) * MsPerTick;
            if (ms < 0.0)
                ms = 0.0;
            deltas.Add((name, ms));
        }

        if (deltas.Count == 0)
            return "no-samples";
        deltas.Sort((a, b) => b.Ms.CompareTo(a.Ms));

        StringBuilder builder = new StringBuilder();
        int limit = Math.Min(TopThreads, deltas.Count);
        for (int i = 0; i < limit; i++)
        {
            if (i > 0)
                builder.Append(' ');
            builder.Append(deltas[i].Name).Append('=').Append(deltas[i].Ms / elapsedMs).Append("ms/fr");
        }
        builder.Append(" threads=").Append(deltas.Count);
        return builder.ToString();
    }
}
