using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Godot;
using STS2Mobile.Android;

namespace STS2Mobile.DevTools;

// The drop is an EVENT, not a scene shape: it starts the instant an attack lands and stops again later, and
// with several monsters there are several such episodes with several end points. Every previous probe here
// answered only the static half - which shaders exist and how much area they cover when sampled - which is
// why eight reproductions produced "the same pixels cost 6x more" without ever naming what appeared.
//
// This unit records the lifecycle stream instead, with timestamps on both edges:
//   * SceneTree node_added / node_removed, filtered to effect-looking classes/names (or an effect-labelled
//     ancestor, because the game parents plain TextureRects under typed VFX nodes).
//   * Node visibility_changed. This one matters more than it looks: the port retains combat VFX in a
//     per-room reuse pool, so a spent effect is hidden and parked rather than freed - node_removed never
//     fires for it, and "hidden" IS the release point the user is asking for.
//   * A per-node appear timestamp, so each release line carries the exact lifetime and the appear time is
//     derivable (release_t - life) even though no line is written when a fresh effect is instantiated.
//   * Engine Performance monitors as deltas on the beat: the object/resource/node/VRAM counters are the only
//     side of "a resource arrived or was released" visible without hooking the loader.
//
// Cost discipline: nothing is logged per frame unless something actually ended, edges are batched (max
// MaxItemsPerLine per line), and the beat is one line per ~2 s. No rendering surface is touched.
// Gated by `preload_diag_vfx_lifecycle`.
public static class VfxLifecycleProbe
{
    private const int BeatEveryFrames = 120;
    private const int MaxTracked = 1500;
    private const int MaxItemsPerLine = 8;
    private const int MaxFamilies = 20;
    private const double MinLifeMs = 200.0;      // a 60 ms flash cannot be the carrier of an 8-10 s plateau
    private const double OldAgeMs = 1200.0;      // "still on screen" candidates listed by the beat
    private const int MonitorFallback = 48;

    // Effect vocabulary only. Names like "num", "anim", "card", "screen" were dropped on purpose: they match
    // AnimationPlayers and every card in hand, which floods the stream with nodes that cannot hold a frame.
    private static readonly string[] Markers =
    [
        "vfx", "effect", "spark", "glow", "slash", "smoke", "flash", "particle", "damage", "hit", "buff", "orb",
    ];

    private static bool _armed;
    private static bool _enabled;
    private static bool _broken;

    private static readonly Dictionary<ulong, Entry> Tracked = new();
    private static readonly Dictionary<string, FamilyStat> Families = new(StringComparer.Ordinal);
    private static readonly List<string> Pending = new();
    private static readonly List<string> Old = new();
    private static long[] _monitorValues = Array.Empty<long>();
    private static string[] _monitorNames = Array.Empty<string>();

    private static int _live;
    private static int _everTracked;
    private static int _overflow;
    private static int _allAdded;
    private static int _allRemoved;
    private static int _droppedItems;

    private class Entry
    {
        public string Name;
        public string Family;
        public string Chain;
        public double EnterMs;
        public bool Visible;
        public bool EverVisible;
    }

    private class FamilyStat
    {
        public int Total;
        public int VisibleNow;
        public int HiddenNow;
        public double SumLifeMs;
        public int Lifes;
        public double LongestMs;
    }

    public static void OnFrame(double frameMs, int frame, string phase)
    {
        if (_broken)
            return;
        if (!_armed)
        {
            _armed = true;
            _enabled = AndroidSettingsBridge.GetBool("preload_diag_vfx_lifecycle", false);
            if (_enabled)
                Arm();
            return;
        }
        if (!_enabled)
            return;

        try
        {
            if (Pending.Count > 0)
                Flush(frame, frameMs, phase);
            if (frame % BeatEveryFrames == 0)
                Beat(frame, frameMs, phase);
        }
        catch (Exception exception)
        {
            _broken = true;
            PatchHelper.Log($"[VfxLife] probe disabled: {exception.Message}");
        }
    }

    private static void Arm()
    {
        if (!(Engine.GetMainLoop() is SceneTree tree))
        {
            _broken = true;
            PatchHelper.Log("[VfxLife] no scene tree, probe disabled.");
            return;
        }
        tree.Connect("node_added", Callable.From<Node>(OnAdded));
        tree.Connect("node_removed", Callable.From<Node>(OnRemoved));
        ReadMonitorNames();
        _monitorValues = new long[_monitorNames.Length];
        for (int i = 0; i < _monitorNames.Length; i++)
            _monitorValues[i] = ReadMonitor(i);
        PatchHelper.Log($"[VfxLife] probe armed v2: markers={string.Join(",", Markers)} min_life={MinLifeMs:F0}ms " +
                        $"beat={BeatEveryFrames}fr still_alive_ge={OldAgeMs:F0}ms max_tracked={MaxTracked} " +
                        $"monitors={_monitorNames.Length} baseline={DumpBaseline()}");
    }

    private static void OnAdded(Node node)
    {
        _allAdded++;
        string marker = MarkerOf(node);
        if (marker == null)
            return;
        if (Tracked.Count >= MaxTracked)
        {
            _overflow++;
            return;
        }
        bool visible = Shown(node);
        Entry entry = new()
        {
            Name = Label(node),
            Family = marker,
            Chain = Chain(node),
            EnterMs = Time.GetTicksMsec(),
            Visible = visible,
            EverVisible = visible,
        };
        Tracked[node.GetInstanceId()] = entry;
        _everTracked++;
        _live++;
        Stat(marker, visible, 1);
        if (Families.TryGetValue(marker, out FamilyStat created))
            created.Total++;
        if (node.HasSignal("visibility_changed"))
            node.Connect("visibility_changed", Callable.From(() => OnVisibility(node)));
    }

    private static void OnRemoved(Node node)
    {
        _allRemoved++;
        if (!Tracked.Remove(node.GetInstanceId(), out Entry entry))
            return;
        _live--;
        Stat(entry.Family, entry.Visible, -1);
        if (!entry.EverVisible)
            return;
        double life = Time.GetTicksMsec() - entry.EnterMs;
        NoteLife(entry.Family, life);
        if (life >= MinLifeMs)
            Queue($"{entry.Name}[{entry.Family}]/{entry.Chain}:life={life:F0}:freed");
    }

    // Pooled combat VFX are hidden and kept, so this is the release edge that node_removed cannot see. The
    // node reference is captured on purpose: visibility_changed carries no arguments.
    private static void OnVisibility(Node node)
    {
        if (_broken || !GodotObject.IsInstanceValid(node))
            return;
        if (!Tracked.TryGetValue(node.GetInstanceId(), out Entry entry))
            return;
        bool visible = Shown(node);
        if (visible == entry.Visible)
            return;
        entry.Visible = visible;
        Stat(entry.Family, visible, 1);
        Stat(entry.Family, !visible, -1);
        double now = Time.GetTicksMsec();
        if (visible)
        {
            entry.EverVisible = true;
            entry.EnterMs = now;
            Queue($"{entry.Name}[{entry.Family}]/{entry.Chain}:shown");
            return;
        }
        double life = now - entry.EnterMs;
        NoteLife(entry.Family, life);
        if (life >= MinLifeMs)
            Queue($"{entry.Name}[{entry.Family}]/{entry.Chain}:life={life:F0}:hidden");
    }

    private static void Stat(string marker, bool visible, int delta)
    {
        if (!Families.TryGetValue(marker, out FamilyStat stat))
        {
            if (delta <= 0 || Families.Count >= MaxFamilies)
                return;
            stat = new FamilyStat();
            Families[marker] = stat;
        }
        if (visible)
            stat.VisibleNow += delta;
        else
            stat.HiddenNow += delta;
    }

    private static void NoteLife(string marker, double life)
    {
        if (!Families.TryGetValue(marker, out FamilyStat stat))
            return;
        stat.SumLifeMs += life;
        stat.Lifes++;
        if (life > stat.LongestMs)
            stat.LongestMs = life;
    }

    // node_added fires for every node the game creates, so the filter has to be cheap or it becomes the thing
    // it is measuring. Whether a "Class Name" string is an effect is a property of the label, not of the
    // instance, so it is memoised once per distinct label: after warm-up an event costs a few string
    // concatenations and dictionary hits, no lower-casing and no substring scans. The ancestor walk is
    // bounded to four levels so a deep UI tree cannot turn one event into forty comparisons.
    private static readonly Dictionary<string, string> LabelMarker = new(StringComparer.Ordinal);
    private const int LabelCacheMax = 1024;
    private const int AncestorDepth = 4;
    private const string NoMarker = "\0";

    private static string MarkerOf(Node node)
    {
        string own = OwnMarker(Text(node));
        if (own != null)
            return own;
        Node parent = node.GetParent();
        for (int i = 0; i < AncestorDepth && parent != null && parent is not Window; i++)
        {
            string marker = OwnMarker(Text(parent));
            if (marker != null)
                return marker;
            parent = parent.GetParent();
        }
        return null;
    }

    private static string OwnMarker(string text)
    {
        if (LabelMarker.TryGetValue(text, out string cached))
            return cached == NoMarker ? null : cached;
        string marker = null;
        foreach (string candidate in Markers)
        {
            if (text.Contains(candidate, StringComparison.OrdinalIgnoreCase))
            {
                marker = candidate;
                break;
            }
        }
        if (LabelMarker.Count < LabelCacheMax)
            LabelMarker[text] = marker ?? NoMarker;
        return marker;
    }

    private static string Text(Node node) => $"{node.GetClass()} {node.Name}";

    // The engine's own IsVisibleInTree() is not exposed in this binding, and what the reuse pool flips is the
    // node's own flag, so read that directly. Non-drawable matches (timers, effect controllers) count as shown
    // while they are in the tree.
    private static bool Shown(Node node) => node is not CanvasItem item || (item.Visible && node.IsInsideTree());

    private static string Label(Node node)
    {
        string name = node.Name.ToString();
        int bracket = name.IndexOf('[');
        return bracket > 0 ? name[..bracket] : name;
    }

    // Two ancestor levels: enough to tell CombatVfxContainer (impact effects) from a card frame or the
    // combat UI without printing a full path per node.
    private static string Chain(Node node)
    {
        StringBuilder sb = new(32);
        Node parent = node.GetParent();
        for (int i = 0; i < 2 && parent != null && parent is not Window; i++)
        {
            if (sb.Length > 0)
                sb.Insert(0, '/');
            sb.Insert(0, Label(parent));
            parent = parent.GetParent();
        }
        return sb.ToString();
    }

    private static void Queue(string item)
    {
        if (Pending.Count >= MaxItemsPerLine * 3)
        {
            _droppedItems++;
            return;
        }
        Pending.Add(item);
    }

    private static void Flush(int frame, double frameMs, string phase)
    {
        int take = Math.Min(Pending.Count, MaxItemsPerLine);
        string line = string.Join("|", Pending.GetRange(0, take));
        Pending.RemoveRange(0, take);
        PatchHelper.Log($"[VfxLife] rel frame={frame} t={Time.GetTicksMsec()} " +
                        $"unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} ms={frameMs:F1} phase={phase} " +
                        $"live={_live} n={take} queued={Pending.Count} dropped={_droppedItems} items={line}");
    }

    private static void Beat(int frame, double frameMs, string phase)
    {
        double now = Time.GetTicksMsec();
        List<string> stats = new(8);
        foreach (KeyValuePair<string, FamilyStat> pair in Families)
        {
            FamilyStat stat = pair.Value;
            stats.Add($"{pair.Key}:v{stat.VisibleNow}h{stat.HiddenNow}t{stat.Total}" +
                (stat.Lifes > 0 ? $"/avg{stat.SumLifeMs / stat.Lifes:F0}" : string.Empty) +
                $"/max{stat.LongestMs:F0}");
            if (stats.Count == 8)
                break;
        }
        Old.Clear();
        foreach (KeyValuePair<ulong, Entry> pair in Tracked)
        {
            Entry entry = pair.Value;
            if (!entry.Visible)
                continue;
            double age = now - entry.EnterMs;
            if (age < OldAgeMs)
                continue;
            Old.Add($"{entry.Name}[{entry.Family}]/{entry.Chain}:{age:F0}");
            if (Old.Count == 6)
                break;
        }
        PatchHelper.Log($"[VfxLife] beat frame={frame} t={Time.GetTicksMsec()} " +
                        $"unix_ms={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()} ms={frameMs:F1} phase={phase} " +
                        $"live={_live} tracked={Tracked.Count} ever={_everTracked} ovf={_overflow} " +
                        $"add={_allAdded} rem={_allRemoved} " +
                        $"families={(stats.Count == 0 ? "none" : string.Join(",", stats))} " +
                        $"still={(Old.Count == 0 ? "-" : string.Join("|", Old))} monitors={MonitorDelta()}");
    }

    // Reflection instead of enum names: the C# spelling of the VRAM/resource monitors is exactly the kind of
    // thing that has cost builds here, and the ids are only stable within one engine version.
    private static void ReadMonitorNames()
    {
        List<(string name, int id)> found = new();
        try
        {
            MethodInfo method = typeof(Performance).GetMethod("GetMonitorList", BindingFlags.Static | BindingFlags.Public);
            if (method != null && method.Invoke(null, null) is Godot.Collections.Array array)
            {
                foreach (Variant variant in array)
                {
                    Godot.Collections.Dictionary dict;
                    try
                    {
                        dict = variant.AsGodotDictionary();
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    if (!dict.TryGetValue("NAME", out Variant nameValue) || !dict.TryGetValue("ID", out Variant idValue))
                        continue;
                    found.Add((nameValue.As<StringName>().ToString(), (int)idValue));
                }
            }
        }
        catch (Exception exception)
        {
            PatchHelper.Log($"[VfxLife] monitor list unavailable: {exception.Message}");
        }
        if (found.Count == 0)
        {
            _monitorNames = new string[MonitorFallback];
            for (int i = 0; i < MonitorFallback; i++)
                _monitorNames[i] = $"m{i}#{i}";
            return;
        }
        found.Sort((a, b) => a.id.CompareTo(b.id));
        _monitorNames = new string[found.Count];
        for (int i = 0; i < found.Count; i++)
            _monitorNames[i] = $"{found[i].name}#{found[i].id}";
    }

    private static long ReadMonitor(int index)
    {
        string[] parts = _monitorNames[index].Split('#');
        if (!int.TryParse(parts[1], out int id))
            return -1L;
        try
        {
            return Convert.ToInt64(Performance.GetMonitor((Performance.Monitor)id));
        }
        catch (Exception)
        {
            return -1L;
        }
    }

    private static string DumpBaseline()
    {
        StringBuilder sb = new(256);
        for (int i = 0; i < _monitorNames.Length; i++)
        {
            long value = ReadMonitor(i);
            if (value == 0L)
                continue;
            if (sb.Length > 0)
                sb.Append(',');
            sb.Append($"{_monitorNames[i]}={value}");
            if (sb.Length > 900)
                break;
        }
        return sb.ToString();
    }

    private static string MonitorDelta()
    {
        if (_monitorValues.Length != _monitorNames.Length)
            _monitorValues = new long[_monitorNames.Length];
        StringBuilder sb = new(128);
        for (int i = 0; i < _monitorNames.Length; i++)
        {
            long value = ReadMonitor(i);
            long previous = _monitorValues[i];
            _monitorValues[i] = value;
            if (value == previous || value < 0L)
                continue;
            if (sb.Length > 0)
                sb.Append(',');
            sb.Append($"{_monitorNames[i]}:{previous}->{value}");
            if (sb.Length > 700)
                break;
        }
        return sb.Length == 0 ? "steady" : sb.ToString();
    }
}
