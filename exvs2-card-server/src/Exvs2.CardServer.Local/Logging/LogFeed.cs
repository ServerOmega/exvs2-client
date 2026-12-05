using Microsoft.Extensions.Logging;

namespace Exvs2.CardServer.Local.Logging;

public sealed record LogLine(long Seq, DateTimeOffset At, string Level, string Source, string Text);

/// <summary>
/// One in-process log stream for the window and the web UI's log page: the card server's loggers and the LM module
/// write here. Keeps the last <see cref="Capacity"/> lines. Lines are already redacted by their writers.
/// </summary>
public sealed class LogFeed
{
    public const int Capacity = 2000;
    private readonly LinkedList<LogLine> _lines = new();
    private long _seq;

    public event Action<LogLine>? Line;

    /// <summary>[2026-11-28] A debug line that repeats unchanged (the LM's "discovery reply to ..." every few seconds) is
    /// shown once per window; the next one after the window carries how many repeats were left out. Info, warnings and
    /// errors are never collapsed.</summary>
    public static TimeSpan RepeatWindow { get; set; } = TimeSpan.FromSeconds(60);
    private readonly Dictionary<string, (DateTimeOffset At, int Skipped)> _repeats = new();

    /// <summary>The stored line, or null when it was a debug repeat inside the window (counted, not stored).</summary>
    public LogLine? Add(string level, string source, string text)
    {
        LogLine l;
        lock (_lines)
        {
            text = MaskPublicIps(text);
            if (level == "debug")
            {
                var now = DateTimeOffset.Now; var key = source + "\0" + text;
                if (_repeats.TryGetValue(key, out var r) && now - r.At < RepeatWindow) { _repeats[key] = (r.At, r.Skipped + 1); return null; }
                if (_repeats.Count > 256) _repeats.Clear();
                if (r.Skipped > 0) text += $" (repeated {r.Skipped} more time{(r.Skipped == 1 ? "" : "s")} in the last {(int)Math.Max(1, (now - r.At).TotalSeconds)} s)";
                _repeats[key] = (now, 0);
            }
            l = new LogLine(++_seq, DateTimeOffset.Now, level, source, text.Length > 2000 ? text[..2000] + "…" : text);
            _lines.AddLast(l);
            while (_lines.Count > Capacity) _lines.RemoveFirst();
        }
        try { Line?.Invoke(l); } catch { /* a broken listener must not break logging */ }
        return l;
    }

    private static readonly System.Text.RegularExpressions.Regex Ipv4 = new(@"(?<![\w.@])(?<!://)(?<!(?:[Vv]ersion|[Bb]uild|[Vv]er)[ :=])(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})(?![\w.])", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex Ipv6 = new(@"(?<![\w:@])(?<!://\[)([0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7})(?![\w:])", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// [2026-11-27 plan §9.7, user decision t2425u] Logs mask other players' IPs: a public IPv4 address becomes
    /// "a.b.x.x" and a public IPv6 address keeps only its first two groups. This PC's LAN addresses (10/8, 172.16/12,
    /// 192.168/16, link-local, loopback) stay readable for troubleshooting, and so do server addresses written as a URL
    /// ("http://host…") or after '@'. Nothing else about logging changes.
    /// </summary>
    public static string MaskPublicIps(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOfAny(new[] { '.', ':' }) < 0) return text;
        text = Ipv4.Replace(text, m =>
        {
            var o = new int[4];
            for (var i = 0; i < 4; i++) if (!int.TryParse(m.Groups[i + 1].Value, out o[i]) || o[i] > 255) return m.Value;
            var keep = o[0] is 10 or 127 or 0 || (o[0] == 172 && o[1] is >= 16 and <= 31) || (o[0] == 192 && o[1] == 168) || (o[0] == 169 && o[1] == 254) || o[0] >= 224;
            return keep ? m.Value : $"{o[0]}.{o[1]}.x.x";
        });
        text = Ipv6.Replace(text, m =>
        {
            if (!System.Net.IPAddress.TryParse(m.Value, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return m.Value;
            if (System.Net.IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || (ip.GetAddressBytes()[0] & 0xFE) == 0xFC) return m.Value;
            var b = ip.GetAddressBytes();
            return $"{(b[0] << 8) | b[1]:x}:{(b[2] << 8) | b[3]:x}:x::x";
        });
        return text;
    }

    public void Info(string source, string text) => Add("info", source, text);
    public void Warn(string source, string text) => Add("warn", source, text);
    public void Error(string source, string text) => Add("error", source, text);
    public void Debug(string source, string text) => Add("debug", source, text);

    /// <summary>Lines after <paramref name="afterSeq"/> (0 = all kept), at most <paramref name="max"/>.</summary>
    public IReadOnlyList<LogLine> Since(long afterSeq, int max = 500)
    {
        lock (_lines) return _lines.Where(l => l.Seq > afterSeq).TakeLast(max).ToList();
    }

    public static string LevelName(LogLevel l) => l switch
    {
        LogLevel.Trace or LogLevel.Debug => "debug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warn",
        _ => "error",
    };
}

/// <summary>ILoggerProvider that copies card server log lines (information and up by default) into a <see cref="LogFeed"/>.</summary>
public sealed class LogFeedProvider(LogFeed feed, LogLevel min = LogLevel.Information) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new L(feed, categoryName, min);
    public void Dispose() { }

    private sealed class L(LogFeed feed, string cat, LogLevel min) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= min && logLevel != LogLevel.None;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var text = formatter(state, exception);
            if (exception is not null)
            {
                var detail = exception.GetType().Name;
                if (!string.IsNullOrWhiteSpace(exception.Message))
                {
                    var msg = exception.Message.Length > 300 ? exception.Message[..300] + "…" : exception.Message;
                    detail += ": " + msg;
                }
                text += " (" + detail + ")";
            }
            var src = cat.StartsWith("Microsoft", StringComparison.Ordinal) ? "host" : cat;
            // Hosting chatter that means nothing in the Client window.
            if (src == "host" && logLevel < LogLevel.Warning && (text.StartsWith("Application started", StringComparison.Ordinal) || text.StartsWith("Hosting environment", StringComparison.Ordinal) || text.StartsWith("Content root", StringComparison.Ordinal))) return;
            feed.Add(LogFeed.LevelName(logLevel), src, text);
        }
    }
}
