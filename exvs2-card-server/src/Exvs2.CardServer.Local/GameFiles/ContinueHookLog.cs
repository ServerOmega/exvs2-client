using System.Globalization;
using System.Text;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>Reads only new hook log bytes; exports labels and timestamps, never a raw diagnostic line.</summary>
public static class ContinueHookLog
{
    public const int MaxReadBytes = 64 * 1024;
    public sealed record Observation(DateTimeOffset At, string Transition);
    public sealed record ReadResult(long Offset, IReadOnlyList<Observation> Observations, bool Reset, bool Truncated);

    // The hook writes two lines per mediator shutdown/close ("... ran on a node of ..." and "...: called from ...") and
    // two or three "committed to the battle" lines (diag form, "(Ns after step N started)" form, and a
    // "the practice wait rule stays off" form), sometimes a millisecond apart. Match exactly one line shape per event.
    public static string? Transition(string line)
    {
        if (line.Contains("FastRoomFail diag: mediator shutdown (", StringComparison.Ordinal) && line.Contains(") ran on a node of ", StringComparison.Ordinal)) return "mediator-shutdown";
        if (line.Contains("FastRoomFail diag: mediator close (", StringComparison.Ordinal) && line.Contains(") ran on a node of ", StringComparison.Ordinal)) return "mediator-close";
        if (line.Contains("FastRoomFail: the game is redoing the entry:", StringComparison.Ordinal)) return "entry-redo";
        if (line.Contains("FastRoomFail: the game committed to the battle (", StringComparison.Ordinal)) return "entry-commit";
        if (line.Contains("FastRoomFail: step ", StringComparison.Ordinal) && line.Contains("fired during the practice wait", StringComparison.Ordinal)) return "practice-error-callback";
        return null;
    }

    public static ReadResult Read(string path, long offset, TimeZoneInfo zone, DateTimeOffset resultAt)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var reset = offset > stream.Length;
        if (reset) offset = 0;
        var truncated = stream.Length - offset > MaxReadBytes;
        // Only a read that starts in the middle of the file can begin with a partial line. After a reset the new file is
        // read from its first byte, so its first line is real.
        var skipFirst = truncated;
        if (truncated) offset = stream.Length - MaxReadBytes;
        stream.Position = Math.Max(0, offset);
        var bytes = new byte[Math.Min(MaxReadBytes, (int)(stream.Length - stream.Position))];
        var count = stream.Read(bytes, 0, bytes.Length);
        if (count == 0) return new(offset, Array.Empty<Observation>(), reset, truncated);
        var lastNewline = Array.LastIndexOf(bytes, (byte)'\n', count - 1, count);
        if (lastNewline < 0) return new(offset, Array.Empty<Observation>(), reset, truncated);
        var text = Encoding.UTF8.GetString(bytes, 0, lastNewline + 1);
        var observations = new List<Observation>();
        foreach (var line in text.Split('\n'))
        {
            if (skipFirst) { skipFirst = false; continue; }
            if (Transition(line) is not { } transition || line.Length < 23 ||
                !DateTime.TryParseExact(line[..23], "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local)) continue;
            local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local)) continue;
            var at = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local, zone));
            if (at < resultAt || at - resultAt > TimeSpan.FromMinutes(3)) continue;
            // Defense in depth: the same label logged again within 2 ms is the same event.
            if (observations.Count > 0 && observations[^1] is var prev && prev.Transition == transition && at - prev.At <= TimeSpan.FromMilliseconds(2)) continue;
            observations.Add(new(at, transition));
        }
        return new(offset + lastNewline + 1, observations.Take(32).ToArray(), reset, truncated);
    }
}
