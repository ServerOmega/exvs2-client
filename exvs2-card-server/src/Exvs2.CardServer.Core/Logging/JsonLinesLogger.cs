using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core.Security;
using Microsoft.Extensions.Logging;

namespace Exvs2.CardServer.Core.Logging;

/// <summary>
/// One JSON object per line in {dataDir}/logs/cardserver-YYYYMMDD.jsonl, for the launcher's log view and the admin
/// API. Every message and every string argument passes through <see cref="Redact.Text"/> before it is written, as a
/// last line of defence: callers already log redacted tags, never raw serials, card values, tokens or addresses.
/// </summary>
public sealed class JsonLinesLoggerProvider : ILoggerProvider
{
    private readonly string _dir;
    private readonly LogLevel _min;
    private readonly int _retainDays;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, JsonLinesLogger> _loggers = new();
    private StreamWriter? _writer;
    private string _day = "";
    private readonly TimeZoneInfo _zone;

    /// <param name="zone">[2026-12-02 item 29] The daily file is named for this zone's date (default: this PC's own zone),
    /// so it rolls at the user's midnight, not at 00:00 UTC (4 PM in winter on the US west coast). Line stamps stay UTC.</param>
    public JsonLinesLoggerProvider(string dir, LogLevel min, int retainDays, TimeZoneInfo? zone = null)
    {
        _dir = dir;
        _min = min;
        _retainDays = retainDays;
        _zone = zone ?? TimeZoneInfo.Local;
        Directory.CreateDirectory(dir);
        Prune();
    }

    public string Directory_ => _dir;

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, n => new JsonLinesLogger(this, n));

    internal bool Enabled(LogLevel l) => l >= _min && l != LogLevel.None;

    internal void Write(DateTimeOffset at, LogLevel level, string category, EventId id, string message, IReadOnlyList<KeyValuePair<string, object?>>? state, Exception? ex)
    {
        var sb = new StringBuilder(256);
        using (var w = new Utf8JsonWriter(new StringBuilderStream(sb)))
        {
            w.WriteStartObject();
            w.WriteString("t", at.ToString("O"));
            w.WriteString("level", level.ToString().ToLowerInvariant());
            w.WriteString("cat", category);
            if (id.Id != 0) w.WriteNumber("event", id.Id);
            w.WriteString("msg", Redact.Text(message));
            if (state is not null)
                foreach (var kv in state)
                {
                    if (kv.Key == "{OriginalFormat}") continue;
                    var name = char.ToLowerInvariant(kv.Key[0]) + kv.Key[1..];
                    switch (kv.Value)
                    {
                        case null: w.WriteNull(name); break;
                        case int or long or uint or ulong or short or ushort or byte: w.WriteNumber(name, Convert.ToInt64(kv.Value)); break;
                        case double or float or decimal: w.WriteNumber(name, Convert.ToDouble(kv.Value)); break;
                        case bool b: w.WriteBoolean(name, b); break;
                        default: w.WriteString(name, Redact.Text(kv.Value.ToString())); break;
                    }
                }
            if (ex is not null) w.WriteString("error", Redact.Text(ex.GetType().Name + ": " + ex.Message));
            w.WriteEndObject();
        }
        lock (_gate)
        {
            var day = DayKey(at, _zone);
            if (_writer is null || day != _day)
            {
                // Open the new day's file first; if that fails, keep writing to the old one so no line is lost.
                StreamWriter? next = null;
                try { next = new StreamWriter(new FileStream(Path.Combine(_dir, $"cardserver-{day}.jsonl"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)) { AutoFlush = true }; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                if (next is not null)
                {
                    _writer?.Dispose();
                    _writer = next;
                    _day = day;
                    Prune();
                }
            }
            try { _writer?.WriteLine(sb.ToString()); }
            catch (IOException) { _writer?.Dispose(); _writer = null; _day = ""; }
            catch (ObjectDisposedException) { _writer = null; _day = ""; }
        }
    }

    /// <summary>The yyyyMMdd day key of <paramref name="at"/> in <paramref name="zone"/>.</summary>
    public static string DayKey(DateTimeOffset at, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(at, zone).ToString("yyyyMMdd");

    /// <summary>Most recent lines across log files, newest last. For the admin API's log view.</summary>
    public static IReadOnlyList<string> Tail(string dir, int lines)
    {
        lines = Math.Clamp(lines, 1, 2000);
        if (!Directory.Exists(dir)) return Array.Empty<string>();
        var result = new LinkedList<string>();
        foreach (var f in Directory.GetFiles(dir, "cardserver-*.jsonl").OrderByDescending(f => f))
        {
            string[] all;
            using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs)) all = sr.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (int i = all.Length - 1; i >= 0 && result.Count < lines; i--) result.AddFirst(all[i]);
            if (result.Count >= lines) break;
        }
        return result.ToList();
    }

    private void Prune()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-Math.Max(1, _retainDays));
            foreach (var f in Directory.GetFiles(_dir, "cardserver-*.jsonl"))
                if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public void Dispose() { lock (_gate) { _writer?.Dispose(); _writer = null; } }

    private sealed class StringBuilderStream(StringBuilder sb) : Stream
    {
        public override void Write(byte[] buffer, int offset, int count) => sb.Append(Encoding.UTF8.GetString(buffer, offset, count));
        public override void Flush() { }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => sb.Length;
        public override long Position { get => sb.Length; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

internal sealed class JsonLinesLogger(JsonLinesLoggerProvider owner, string category) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => owner.Enabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        owner.Write(DateTimeOffset.UtcNow, logLevel, category, eventId, formatter(state, exception), state as IReadOnlyList<KeyValuePair<string, object?>>, exception);
    }
}
