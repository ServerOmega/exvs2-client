using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Exvs2.CardServer.Local.Arrange;

/// <summary>
/// [2026-11-28 Linux tiler] KDE Plasma (Wayland or X11): KWin only lets its own scripts move windows, so each read or move
/// loads a tiny generated script over D-Bus (<c>org.kde.KWin /Scripting loadScript</c>, then <c>run</c>, then
/// <c>unloadScript</c>). The script prints one line, tagged with a fresh nonce, which is read back from the user journal.
/// A read lists the screens (geometry and work area) and the normal windows (pid, frame and client geometry); a move sets
/// one window's <c>frameGeometry</c> (and <c>noBorder</c> when borderless is on). Windows are matched by pid: the cab
/// process, or the gamescope it runs in. Coordinates are KWin's logical pixels. Nothing else is touched.
/// </summary>
public sealed class KWinCabWindows : ICabWindowSystem
{
    private static readonly Regex Uuid = new(@"^\{[0-9a-fA-F-]{36}\}$", RegexOptions.Compiled);
    private readonly IArrangeShell _sh;
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<int, IReadOnlyList<int>> _owners;
    private readonly string _dir;
    private readonly ConcurrentDictionary<string, nint> _ids = new();
    private readonly ConcurrentDictionary<nint, string> _uuids = new();
    private readonly Dictionary<nint, Insets> _unframed = new();   // window → its frame before we hid it
    private long _next = 1, _seq;
    private Snapshot? _snap;

    public sealed record KScreen(string Name, PxRect Bounds, PxRect Work, double Scale);
    public sealed record KWindow(string Id, int Pid, PxRect Frame, PxRect Client, bool Minimized, bool FullScreen, bool NoBorder, bool SkipTaskbar);
    public sealed record Snapshot(DateTimeOffset At, IReadOnlyList<KScreen> Screens, IReadOnlyList<KWindow> Windows);

    public KWinCabWindows(IArrangeShell shell, LinuxDesktopInfo? info = null, Func<DateTimeOffset>? now = null, Func<int, IReadOnlyList<int>>? owners = null, string? scriptDir = null)
    {
        _sh = shell;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _owners = owners ?? (pid => LinuxProcTree.WindowOwners(pid));
        var run = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        _dir = scriptDir ?? Path.Combine(string.IsNullOrEmpty(run) ? Path.GetTempPath() : run, "exvs2-arrange");
        Note = LinuxArrangeText.KWinNote;
    }

    public string? Unsupported => null;
    public string? Note { get; }
    /// <summary>The last read (tests, logs).</summary>
    public Snapshot? Last => _snap;

    public IReadOnlyList<CabMonitor> Monitors()
    {
        var s = Read();
        if (s is null) return Array.Empty<CabMonitor>();
        return s.Screens.Select((x, i) => new CabMonitor(x.Name, i + 1, x.Bounds, x.Work, x.Scale, i == 0)).ToList();
    }

    public IReadOnlyList<CabWindow> WindowsOf(int pid)
    {
        var s = Read();
        if (s is null) return Array.Empty<CabWindow>();
        var owners = _owners(pid);
        return s.Windows.Where(w => owners.Contains(w.Pid)).Select(w => ToCab(w, pid)).ToList();
    }

    private CabWindow ToCab(KWindow w, int pid)
    {
        var h = _ids.GetOrAdd(w.Id, _ => { var n = (nint)Interlocked.Increment(ref _next); _uuids[n] = w.Id; return n; });
        var f = new Insets(Math.Max(0, w.Client.X - w.Frame.X), Math.Max(0, w.Client.Y - w.Frame.Y), Math.Max(0, w.Frame.Right - w.Client.Right), Math.Max(0, w.Frame.Bottom - w.Client.Bottom));
        var caption = !w.NoBorder && !w.FullScreen && f.Top > 0;
        return new CabWindow(h, pid, w.Frame, caption ? f : Insets.Zero, Visible: true, Owned: false, Tool: false, Cloaked: false,
            Minimized: w.Minimized, Maximized: false, HasCaption: caption);
    }

    public Insets FrameAfter(CabWindow w, bool borderless) { if (borderless) return Insets.Zero; lock (_gate) return _unframed.TryGetValue(w.Handle, out var f) && f.Vertical + f.Horizontal > 0 ? f : w.Frame; }

    public bool FrameRemovedByUs(CabWindow w) { lock (_gate) return _unframed.ContainsKey(w.Handle); }

    public PlaceOutcome Place(CabWindow w, PxRect visible, bool borderless)
    {
        if (!_uuids.TryGetValue(w.Handle, out var id) || !Uuid.IsMatch(id)) return PlaceOutcome.Gone;
        int border;
        lock (_gate) border = borderless ? (w.HasCaption ? 1 : -1) : (_unframed.ContainsKey(w.Handle) ? 0 : -1);
        var js = PlaceScript(id, visible, border, "NONCE");
        var (ran, answer) = RunScript(js);
        if (!ran) return PlaceOutcome.Failed;
        _snap = null;   // the next read sees the move
        var outcome = answer?.Trim() switch { "gone" => PlaceOutcome.Gone, "failed" => PlaceOutcome.Failed, _ => PlaceOutcome.Moved };
        if (outcome == PlaceOutcome.Moved)
            lock (_gate) { if (border == 1) _unframed[w.Handle] = w.Frame; else if (border == 0) _unframed.Remove(w.Handle); }
        return outcome;
    }

    /// <summary>Reads screens and windows, at most once per second (the Cabs page refreshes every 5 s).</summary>
    public Snapshot? Read()
    {
        var cached = _snap;
        if (cached is not null && _now() - cached.At < TimeSpan.FromSeconds(1)) return cached;
        var (ran, answer) = RunScript(ListScript("NONCE"));
        if (!ran || answer is null) return null;
        var s = ParseList(answer, _now());
        if (s is not null) _snap = s;
        return s;
    }

    private static string I(double v) => Math.Round(v).ToString(CultureInfo.InvariantCulture);

    /// <summary>The read script (the nonce placeholder is replaced per run).</summary>
    public static string ListScript(string nonce) => """
(function () {
  var o = { s: [], w: [] };
  function r(g) { return [g.x, g.y, g.width, g.height]; }
  try {
    var ss = workspace.screens;
    if (ss) {
      for (var i = 0; i < ss.length; i++) {
        var a = workspace.clientArea(KWin.MaximizeArea, ss[i], workspace.currentDesktop);
        o.s.push({ n: String(ss[i].name), g: r(ss[i].geometry), a: r(a), d: ss[i].devicePixelRatio || 1 });
      }
    } else {
      for (var k = 0; k < workspace.numScreens; k++) {
        o.s.push({ n: "screen" + k, g: r(workspace.clientArea(KWin.ScreenArea, k, workspace.currentDesktop)), a: r(workspace.clientArea(KWin.MaximizeArea, k, workspace.currentDesktop)), d: 1 });
      }
    }
    var ws = workspace.windowList ? workspace.windowList() : workspace.clientList();
    for (var j = 0; j < ws.length; j++) {
      var w = ws[j];
      if (!w.normalWindow) continue;
      o.w.push({ i: String(w.internalId), p: w.pid, f: r(w.frameGeometry), c: r(w.clientGeometry), m: !!w.minimized, fs: !!w.fullScreen, nb: !!w.noBorder, sk: !!w.skipTaskbar });
    }
  } catch (e) { o.e = String(e); }
  print("EXVS2ARR __NONCE__ " + JSON.stringify(o));
})();
""".Replace("__NONCE__", nonce);

    /// <summary>The move script for one window. <paramref name="border"/>: 1 = hide the frame, 0 = put it back, -1 = leave it.</summary>
    public static string PlaceScript(string uuid, PxRect r, int border, string nonce)
    {
        if (!Uuid.IsMatch(uuid)) throw new ArgumentException("bad window id", nameof(uuid));
        var sb = new StringBuilder();
        sb.Append("(function () {\n  var res = \"gone\";\n  try {\n");
        sb.Append("    var ws = workspace.windowList ? workspace.windowList() : workspace.clientList();\n");
        sb.Append("    for (var j = 0; j < ws.length; j++) {\n      var w = ws[j];\n");
        sb.Append("      if (String(w.internalId) !== \"").Append(uuid).Append("\") continue;\n");
        if (border == 1) sb.Append("      w.noBorder = true;\n");
        if (border == 0) sb.Append("      w.noBorder = false;\n");
        sb.Append("      w.frameGeometry = { x: ").Append(I(r.X)).Append(", y: ").Append(I(r.Y)).Append(", width: ").Append(I(r.W)).Append(", height: ").Append(I(r.H)).Append(" };\n");
        sb.Append("      res = \"moved\";\n    }\n  } catch (e) { res = \"failed\"; }\n");
        sb.Append("  print(\"EXVS2ARR ").Append(nonce).Append(" \" + res);\n})();\n");
        return sb.ToString();
    }

    public static Snapshot? ParseList(string json, DateTimeOffset at)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            var root = d.RootElement;
            PxRect R(JsonElement a) => a.GetArrayLength() >= 4 ? new PxRect((int)Math.Round(a[0].GetDouble()), (int)Math.Round(a[1].GetDouble()), (int)Math.Round(a[2].GetDouble()), (int)Math.Round(a[3].GetDouble())) : default;
            var screens = new List<KScreen>();
            if (root.TryGetProperty("s", out var ss))
                foreach (var s in ss.EnumerateArray())
                    screens.Add(new KScreen(s.GetProperty("n").GetString() ?? "", R(s.GetProperty("g")), R(s.GetProperty("a")), s.TryGetProperty("d", out var dd) && dd.ValueKind == JsonValueKind.Number ? dd.GetDouble() : 1.0));
            var wins = new List<KWindow>();
            if (root.TryGetProperty("w", out var ws))
                foreach (var w in ws.EnumerateArray())
                {
                    bool B(string k) => w.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
                    wins.Add(new KWindow(w.GetProperty("i").GetString() ?? "", w.TryGetProperty("p", out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : 0,
                        R(w.GetProperty("f")), R(w.GetProperty("c")), B("m"), B("fs"), B("nb"), B("sk")));
                }
            return new Snapshot(at, screens, wins);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { return null; }
    }

    /// <summary>Load, run and unload one script; the answer is the text after "EXVS2ARR &lt;nonce&gt; " in the journal.</summary>
    private (bool Ran, string? Answer) RunScript(string scriptWithPlaceholder)
    {
        lock (_gate)
        {
            var nonce = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
            var js = scriptWithPlaceholder.Replace("EXVS2ARR NONCE ", "EXVS2ARR " + nonce + " ");
            var name = $"exvs2-arrange-{Environment.ProcessId}-{Interlocked.Increment(ref _seq)}";
            string file;
            try
            {
                Directory.CreateDirectory(_dir);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                file = Path.Combine(_dir, Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".js");   // one file, overwritten each time
                File.WriteAllText(file, js);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (false, null); }
            var since = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1;
            var load = _sh.Run("dbus-send", new[] { "--session", "--print-reply", "--dest=org.kde.KWin", "/Scripting", "org.kde.kwin.Scripting.loadScript", "string:" + file, "string:" + name });
            var id = ParseInt32Reply(load);
            if (id is null or < 0) return (false, null);
            var ran = _sh.Run("dbus-send", new[] { "--session", "--print-reply", "--dest=org.kde.KWin", $"/Scripting/Script{id}", "org.kde.kwin.Script.run" }) is not null
                || _sh.Run("dbus-send", new[] { "--session", "--print-reply", "--dest=org.kde.KWin", $"/{id}", "org.kde.kwin.Script.run" }) is not null;   // KWin 5
            string? answer = null;
            if (ran)
                for (var i = 0; i < 8 && answer is null; i++)
                {
                    if (i > 0) Thread.Sleep(120);
                    answer = FindAnswer(_sh.Run("journalctl", new[] { "--user", "--no-pager", "-o", "cat", "--since", "@" + since.ToString(CultureInfo.InvariantCulture) }, 4000), nonce);
                }
            _sh.Run("dbus-send", new[] { "--session", "--print-reply", "--dest=org.kde.KWin", "/Scripting", "org.kde.kwin.Scripting.unloadScript", "string:" + name });
            return (ran, answer);
        }
    }

    public static int? ParseInt32Reply(string? reply)
    {
        if (reply is null) return null;
        var m = Regex.Match(reply, @"int32\s+(-?\d+)");
        return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : null;
    }

    public static string? FindAnswer(string? journal, string nonce)
    {
        if (journal is null) return null;
        var tag = "EXVS2ARR " + nonce + " ";
        foreach (var line in journal.Split('\n'))
        {
            var i = line.IndexOf(tag, StringComparison.Ordinal);
            if (i >= 0) return line[(i + tag.Length)..].TrimEnd('\r');
        }
        return null;
    }
}
