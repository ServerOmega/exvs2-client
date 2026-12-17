using System.Globalization;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Core.Play;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-11-21] The hook's adaptive input delay for one cab in one match, read from
/// <c>xinput-hook-trace.log</c> (Trace=1, hook 1.2.2+) or accumulated <c>xinput-hook-live.json</c>
/// samples (hook 1.2.3+). The game's own SaveVsmOnResult still reports DelaySrcFlag=0 ("fixed") even
/// when the hook has raised the delay, so the Client uses this instead of that flag.
/// </summary>
public sealed record HookDelay(
    int? Min, int? Max, double? Avg, int? Start, int? Last, int? Cap,
    int? Reported, int? Stalls, int? StallFrames, int? KeyDelay, bool Adaptive, int? WaitsRescued = null, int? WaitsUnrescued = null)
{
    /// <summary>A compact label for the post-match Delay column. Never "fixed" when the hook is adaptive.</summary>
    public string Label => HookDelayStats.Label(this);
}

/// <summary>Live delay samples taken while a match is in progress (Current room polls).</summary>
public sealed class HookDelaySampler
{
    private readonly Dictionary<string, Acc> _by = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    public void Sample(uint roomId, string folder, int delay, DateTimeOffset now)
    {
        if (roomId == 0 || delay is < 0 or > 32 || string.IsNullOrWhiteSpace(folder)) return;
        var key = roomId.ToString(CultureInfo.InvariantCulture) + "\n" + folder;
        lock (_gate)
        {
            if (!_by.TryGetValue(key, out var a)) _by[key] = a = new Acc(roomId, now);
            a.Add(delay, now);
        }
    }

    public HookDelay? ForFolder(uint roomId, string folder)
    {
        var key = roomId.ToString(CultureInfo.InvariantCulture) + "\n" + folder;
        lock (_gate) return _by.TryGetValue(key, out var a) && a.Count > 0 ? a.ToDelay() : null;
    }

    /// <summary>Drop rooms whose last sample is older than <paramref name="keep"/>.</summary>
    public void ForgetOlderThan(DateTimeOffset now, TimeSpan keep)
    {
        lock (_gate)
            foreach (var k in _by.Where(kv => now - kv.Value.LastAt > keep).Select(kv => kv.Key).ToList())
                _by.Remove(k);
    }

    private sealed class Acc
    {
        public Acc(uint roomId, DateTimeOffset at) { RoomId = roomId; LastAt = at; }
        public uint RoomId { get; }
        public DateTimeOffset LastAt { get; private set; }
        public int Count { get; private set; }
        public int Min { get; private set; } = int.MaxValue;
        public int Max { get; private set; }
        public long Sum { get; private set; }
        public void Add(int delay, DateTimeOffset now)
        {
            if (Count == 0) Min = Max = delay;
            else { if (delay < Min) Min = delay; if (delay > Max) Max = delay; }
            Sum += delay; Count++; LastAt = now;
        }
        public HookDelay ToDelay() => new(Min, Max, Count > 0 ? Sum / (double)Count : null, null, null, null, null, null, null, null, true);
    }
}

/// <summary>Parses hook traces / ini / live samples into a <see cref="HookDelay"/> and a display label.</summary>
public static class HookDelayStats
{
    public const string TraceFileName = "xinput-hook-trace.log";
    public const int DefaultCap = 12, DefaultStart = 4;

    private static readonly Regex Report = new(
        @"REPORT SaveResult=\S+ pad_input_delay=(?<d>-?\d+) delay_src_flag=(?<src>\d+) stalls=(?<st>-?\d+) stall_frames=(?<sf>-?\d+) \| controller start=(?<start>-?\d+) last=(?<last>-?\d+)(?: cap=(?<cap>-?\d+))?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Pad = new(
        @"^(?<t>\d{2}:\d{2}:\d{2}\.\d+)\s+PAD (?<op>\+1|-1)(?<ign> ignored)?.*?(?:delay\(before\)=(?<b>-?\d+)|delay stays (?<s>-?\d+))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Ping = new(
        @"^(?<t>\d{2}:\d{2}:\d{2}\.\d+)\s+PING start delay set to (?<want>-?\d+) \(was (?<was>-?\d+)\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Human-readable delay cell. "Adaptive (min–max frames, avg)" only when the hook's DynamicInputDelay was on
    /// for this cab; with it off the same numbers show without the word (the game's own netcode also raises the delay,
    /// so a changing delay alone does not mean the hook adapted it). No samples: keyDelay, labeled honestly.</summary>
    public static string Label(HookDelay d)
    {
        if (d.Min is int min && d.Max is int max)
        {
            string Wrap(string inner) => d.Adaptive ? "Adaptive (" + inner + ")" : inner;
            if (min == max)
            {
                if (d.Avg is double a && Math.Abs(a - min) >= 0.05)
                    return Wrap(min.ToString(CultureInfo.InvariantCulture) + "f, avg " + AvgWord(a));
                return d.Adaptive && d.Cap is int cap && cap > max
                    ? Wrap(min.ToString(CultureInfo.InvariantCulture) + "f, cap " + cap.ToString(CultureInfo.InvariantCulture))
                    : Wrap(min.ToString(CultureInfo.InvariantCulture) + "f");
            }
            var range = min.ToString(CultureInfo.InvariantCulture) + "\u2013" + max.ToString(CultureInfo.InvariantCulture) + "f";
            return Wrap(d.Avg is double avg ? range + ", avg " + AvgWord(avg) : range);
        }
        if (!d.Adaptive && d.KeyDelay is int k2) return "Fixed " + k2.ToString(CultureInfo.InvariantCulture) + "f (keyDelay)";
        return d.Reported is > 0 and <= 32 ? MatchNet.ReportedDelayLabel((uint)d.Reported.Value) : "Not reported";
    }

    public static string AvgWord(double avg)
    {
        var r = Math.Round(avg, 1, MidpointRounding.AwayFromZero);
        if (Math.Abs(r - Math.Round(r, 0, MidpointRounding.AwayFromZero)) < 0.05)
            return Math.Round(r, 0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
        return r.ToString("0.0", CultureInfo.InvariantCulture);
    }

    /// <summary>Combine a trace/report reading with live samples taken during the same match.</summary>
    public static HookDelay Merge(HookDelay? trace, HookDelay? live, int? keyDelay, bool adaptive, int? cap)
    {
        var a = adaptive;
        var k = keyDelay ?? trace?.KeyDelay ?? live?.KeyDelay;
        var c = cap ?? trace?.Cap ?? live?.Cap;
        if (trace is null && live is null) return new(null, null, null, null, null, c, null, null, null, k, a);
        var min = MinOf(trace?.Min, live?.Min, trace?.Start, trace?.Last, trace?.Reported, live?.Start);
        var max = MaxOf(trace?.Max, live?.Max, trace?.Start, trace?.Last, trace?.Reported, live?.Start);
        // Prefer the live poller's average (evenly spaced samples during the match) when it has one.
        double? avg = live?.Avg ?? trace?.Avg;
        if (min is int mn && max is int mx && avg is double av)
        {
            if (av < mn) avg = mn;
            if (av > mx) avg = mx;
        }
        return new(min, max, avg, trace?.Start ?? live?.Start, trace?.Last ?? live?.Last, c,
            trace?.Reported ?? live?.Reported, trace?.Stalls ?? live?.Stalls, trace?.StallFrames ?? live?.StallFrames, k, a);
    }

    // [2026-12-13 lag waits] xinput-hook.log (hook 1.3.11+): one REPORT-WAITS line per battle (frames that waited for another player's input,
    // split into rescued in time / not rescued); older hooks with ShortWaitRescue write REPORT-SWR (attempts / rescued / timed out) instead.
    private static readonly Regex WaitsLine = new(
        @"^(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})(?:\.\d+)? REPORT-WAITS battle \d+ \([^)]*\) peers=\d+ stalled_frames=\d+ rescued=(?<r>\d+) unrescued=(?<u>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SwrLine = new(
        @"^(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})(?:\.\d+)? REPORT-SWR battle \d+ .*?swr_rescued=(?<r>\d+) swr_timed_out=(?<u>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>How far from the match's save time a report line may be and still count as that match's (it is written when the results appear).</summary>
    public static readonly TimeSpan WaitsWindow = TimeSpan.FromMinutes(10);

    /// <summary>The (rescued, unrescued) wait counts of the battle that ended nearest <paramref name="playedAt"/> (local time in the log);
    /// the last battle in the log when <paramref name="playedAt"/> is null. Null when the log has none, or none within <see cref="WaitsWindow"/>.</summary>
    public static (int Rescued, int Unrescued)? ParseWaits(string text, DateTimeOffset? playedAt)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        foreach (var rx in new[] { WaitsLine, SwrLine })   // the newer line wins when both exist
        {
            (int R, int U)? best = null; var bestGap = TimeSpan.MaxValue; var any = false;
            foreach (var line in lines)
            {
                var m = rx.Match(line);
                if (!m.Success) continue;
                if (!int.TryParse(m.Groups["r"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var r)
                    || !int.TryParse(m.Groups["u"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var u)) continue;
                any = true;
                if (playedAt is null) { best = (r, u); continue; }   // last one wins
                if (!DateTime.TryParseExact(m.Groups["ts"].Value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) continue;
                var gap = (new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Local)) - playedAt.Value).Duration();
                if (gap <= WaitsWindow && gap <= bestGap) { best = (r, u); bestGap = gap; }
            }
            if (best is { } b) return (b.R, b.U);
            if (any && playedAt is not null) return null;   // this kind of line exists but none is near this match: do not fall back to an older kind
        }
        return null;
    }

    /// <summary>Read this cab folder's hook ini, optional live samples, and the SaveResult line in its trace that matches the game's report.</summary>
    public static HookDelay ForMatch(string folder, int? reportedDelay, int? stalls, int? stallFrames, HookDelay? live, int? keyDelay, DateTimeOffset? playedAt = null)
    {
        var (adaptive, cap) = ReadHookIni(folder);
        HookDelay? trace = null;
        try
        {
            var path = Path.Combine(folder, TraceFileName);
            if (File.Exists(path)) trace = ParseTrace(ReadTail(path), reportedDelay, stalls, stallFrames);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var merged = Merge(trace, live, keyDelay, adaptive, cap) with { Reported = reportedDelay ?? trace?.Reported };
        try
        {
            var log = Path.Combine(folder, "xinput-hook.log");
            if (File.Exists(log) && ParseWaits(ReadTail(log), playedAt) is { } w) merged = merged with { WaitsRescued = w.Rescued, WaitsUnrescued = w.Unrescued };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return merged;
    }

    /// <summary>DynamicInputDelay is on unless the ini says 0; MaxInputDelay defaults to 12 (hook 1.2.2+).</summary>
    public static (bool Adaptive, int? Cap) ReadHookIni(string folder)
    {
        var adaptive = true; int? cap = null;
        try
        {
            var ini = Path.Combine(folder, HookDllSettings.IniName);
            if (!File.Exists(ini)) return (true, DefaultCap);
            var doc = IniText.Parse(File.ReadAllBytes(ini));
            if (doc.Get(HookDllSettings.Section, "DynamicInputDelay") is { } v)
                adaptive = HookDllSettings.Truthy(v);
            if (doc.Get(HookDllSettings.Section, "MaxInputDelay") is { } m
                && int.TryParse(m.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                && n is >= 4 and <= 32)
                cap = n;
            else if (adaptive) cap = DefaultCap;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { }
        return (adaptive, cap);
    }

    public static HookDelay? ParseTrace(string text, int? reportedDelay, int? stalls, int? stallFrames)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var reports = new List<(int Index, Match M)>();
        for (var i = 0; i < lines.Length; i++)
        {
            var m = Report.Match(lines[i]);
            if (m.Success) reports.Add((i, m));
        }
        if (reports.Count == 0) return null;
        var pick = reports.Last();
        if (reportedDelay is int rd || stalls is int st || stallFrames is int sf)
        {
            var hit = reports.LastOrDefault(r =>
                (reportedDelay is null || Num(r.M, "d") == reportedDelay)
                && (stalls is null || Num(r.M, "st") == stalls)
                && (stallFrames is null || Num(r.M, "sf") == stallFrames));
            if (hit.M is { Success: true }) pick = hit;
        }
        var start = Num(pick.M, "start");
        var last = Num(pick.M, "last");
        var cap = Num(pick.M, "cap");
        var reported = Num(pick.M, "d");
        var prevReport = reports.LastOrDefault(r => r.Index < pick.Index);
        var from = prevReport.M is { Success: true } ? prevReport.Index : -1;
        var events = new List<(int Tick, int Delay)>();
        if (start is int s0 && s0 is >= 0 and <= 32) events.Add((0, s0));
        var prevTick = 0;
        for (var i = from + 1; i < pick.Index; i++)
        {
            var line = lines[i];
            var p = Pad.Match(line);
            if (p.Success && Tick(p.Groups["t"].Value) is int t)
            {
                var d = p.Groups["b"].Success ? NumGroup(p, "b") : NumGroup(p, "s");
                if (d is int dv && dv is >= 0 and <= 32)
                {
                    var tick = Monotone(prevTick, t); prevTick = tick;
                    events.Add((tick, dv));
                    if (!p.Groups["ign"].Success && p.Groups["op"].Value == "+1" && dv + 1 <= 32)
                        events.Add((tick + 1, dv + 1));
                }
                continue;
            }
            var g = Ping.Match(line);
            if (g.Success && Tick(g.Groups["t"].Value) is int t2)
            {
                var want = NumGroup(g, "want");
                if (want is int w && w is >= 0 and <= 32)
                {
                    var tick = Monotone(prevTick, t2); prevTick = tick;
                    events.Add((tick, w));
                }
            }
        }
        if (last is int lf && lf is >= 0 and <= 32) events.Add((prevTick + 1, lf));
        if (reported is int rf && rf is >= 0 and <= 32) events.Add((prevTick + 1, rf));

        int? min = null, max = null; double? avg = null;
        if (events.Count > 0)
        {
            min = events.Min(e => e.Delay);
            max = events.Max(e => e.Delay);
            avg = TimeWeightedAvg(events);
        }
        else if (start is int || last is int || reported is int)
        {
            min = MinOf(start, last, reported);
            max = MaxOf(start, last, reported);
        }
        return new HookDelay(min, max, avg, start, last, cap, reported, Num(pick.M, "st"), Num(pick.M, "sf"), null, true);
    }

    /// <summary>The post-match overlay for one local cab. Without usable samples, or when <paramref name="netActive"/>
    /// is false, prefer its saved game measurement without inferring the historical hook state.</summary>
    public static MatchNet.HookDelayOverlay Overlay(HookDelay d, bool? netActive = null)
    {
        // A current hook-state snapshot cannot establish the state during a saved historical match.
        if (netActive == false || (d.Adaptive && d.Min is null && d.Max is null))
            return new(null, null, null, d.Reported is > 0 ? MatchNet.ReportedDelayLabel((uint)d.Reported.Value) : "Not reported",
                "reported", d.Reported, d.WaitsRescued, d.WaitsUnrescued);
        return new(d.Min, d.Max, d.Avg, d.Label, d.Adaptive ? "adaptive" : "fixed", d.Reported ?? d.Max ?? d.Last ?? d.Min, d.WaitsRescued, d.WaitsUnrescued);
    }

    internal static string ReadTail(string path, int maxBytes = 3_000_000)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var len = fs.Length;
        if (len <= maxBytes)
        {
            using var r = new StreamReader(fs);
            return r.ReadToEnd();
        }
        fs.Seek(-maxBytes, SeekOrigin.End);
        using var sr = new StreamReader(fs);
        sr.ReadLine(); // drop a possible partial first line
        return sr.ReadToEnd();
    }

    private static double? TimeWeightedAvg(List<(int Tick, int Delay)> ev)
    {
        ev.Sort((a, b) => a.Tick.CompareTo(b.Tick));
        if (ev.Count == 1) return ev[0].Delay;
        long hold = 0; long mass = 0;
        for (var i = 0; i < ev.Count - 1; i++)
        {
            var dt = ev[i + 1].Tick - ev[i].Tick;
            if (dt <= 0) dt = 1;
            hold += ev[i].Delay * (long)dt;
            mass += dt;
        }
        hold += ev[^1].Delay; mass += 1;
        return mass > 0 ? hold / (double)mass : null;
    }

    private static int? Num(Match m, string name) =>
        m.Groups[name].Success && int.TryParse(m.Groups[name].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    private static int? NumGroup(Match m, string name) => Num(m, name);

    private static int? Tick(string hhmmssfff)
    {
        if (hhmmssfff.Length < 10) return null;
        if (!int.TryParse(hhmmssfff.AsSpan(0, 2), out var h)) return null;
        if (!int.TryParse(hhmmssfff.AsSpan(3, 2), out var m)) return null;
        if (!int.TryParse(hhmmssfff.AsSpan(6, 2), out var s)) return null;
        if (!int.TryParse(hhmmssfff.AsSpan(9), out var ms)) return null;
        return ((h * 60 + m) * 60 + s) * 1000 + ms;
    }
    private static int Monotone(int prev, int tick) => tick >= prev ? tick : tick + 24 * 60 * 60 * 1000;

    private static int? MinOf(params int?[] xs)
    {
        int? v = null;
        foreach (var x in xs) if (x is int n && n is >= 0 and <= 32) v = v is int c ? Math.Min(c, n) : n;
        return v;
    }
    private static int? MaxOf(params int?[] xs)
    {
        int? v = null;
        foreach (var x in xs) if (x is int n && n is >= 0 and <= 32) v = v is int c ? Math.Max(c, n) : n;
        return v;
    }
}
