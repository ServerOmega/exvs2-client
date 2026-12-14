using System.Globalization;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-11 room issues] What a cab's hook said, in xinput-hook.log, about the room it is in: which seats it could not hear
/// ("FastRoomFail: can't hear seat 2,3 (it went silent) ...") and whether this PC has usable IPv6 ("Ipv6Direct: this PC has IPv6 ..."
/// / "... no usable IPv6 on this PC right now ..."). Only the tail of the file is read, only the words after the time stamp are
/// looked at, and nothing else (no addresses) leaves this class. Read-only; never throws.
/// </summary>
public static class HookRoomLog
{
    /// <summary>Read back in chunks of this size.</summary>
    public const int TailBytes = 64 * 1024;
    /// <summary>[2026-12-13 ping limit] Never read back more than this (a long session writes a few MB an hour).</summary>
    public const int MaxBackBytes = 8 * 1024 * 1024;

    /// <summary>The seats (relay slot + 1, as in the hook's relay state file) a FastRoomFail line named, and how.
    /// [2026-12-13 ping limit] <paramref name="Unmapped"/>: the hook named the seat only by its peer address number on the direct path
    /// ("can't hear seat peer address 3 (... the matchmaker is not told)", no relay grant), which can't be matched to a room seat;
    /// <paramref name="Seats"/> is then empty and the room only gets "a player's game couldn't connect".</summary>
    public sealed record Fail(DateTime At, IReadOnlyList<int> Seats, string Kind, bool Unmapped = false);

    public sealed record Facts(IReadOnlyList<Fail> Fails, bool? HasIpv6, DateTime? Ipv6At);

    private static readonly Facts Empty = new(Array.Empty<Fail>(), null, null);

    /// <summary>The facts in the end of the hook log. [2026-12-13 ping limit] Reads back from the end in <see cref="TailBytes"/> chunks until
    /// the text reaches back before <paramref name="since"/> (local time, as the hook writes it), at most <see cref="MaxBackBytes"/>. Without
    /// <paramref name="since"/> only the last chunk is read.</summary>
    public static Facts Read(string folder, DateTime? since = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folder)) return Empty;
            var path = Path.Combine(folder, "xinput-hook.log");
            if (!File.Exists(path)) return Empty;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var len = fs.Length;
            long start = len;
            var parts = new List<byte[]>();
            while (start > 0 && len - start < MaxBackBytes)
            {
                var take = (int)Math.Min(start, Math.Min(TailBytes, MaxBackBytes - (len - start)));
                start -= take;
                fs.Seek(start, SeekOrigin.Begin);
                var buf = new byte[take];
                var got = 0;
                while (got < take) { var n = fs.Read(buf, got, take - got); if (n <= 0) break; got += n; }
                parts.Insert(0, got == take ? buf : buf[..got]);
                if (since is not { } s0 || FirstStamp(buf.AsSpan(0, got)) is not { } first || first < s0) break;
            }
            var all = new byte[parts.Sum(x => x.Length)];
            var o = 0;
            foreach (var x in parts) { x.CopyTo(all, o); o += x.Length; }
            return Parse(System.Text.Encoding.UTF8.GetString(all));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return Empty; }
    }

    /// <summary>The first time stamp at the start of a whole line in a chunk (null when none).</summary>
    internal static DateTime? FirstStamp(ReadOnlySpan<byte> chunk)
    {
        var text = System.Text.Encoding.UTF8.GetString(chunk[..Math.Min(chunk.Length, 4096)]);
        foreach (var raw in text.Split('\n'))
            if (raw.Length >= 23 && DateTime.TryParseExact(raw.AsSpan(0, 23), "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
                return at;
        return null;
    }

    /// <summary>The facts in a log text. A first partial line (the tail started mid-line) fails the time stamp check and is skipped.</summary>
    public static Facts Parse(string text)
    {
        var fails = new List<Fail>();
        bool? v6 = null; DateTime? v6At = null;
        const string FailStart = "FastRoomFail: can't hear seat ";
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length < 24 || !DateTime.TryParseExact(line.AsSpan(0, 23), "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) continue;
            var msg = line[24..];
            if (msg.StartsWith(FailStart, StringComparison.Ordinal))
            {
                var rest = msg[FailStart.Length..];
                var open = rest.IndexOf('(');
                var close = open < 0 ? -1 : rest.IndexOf(')', open);
                if (open < 0 || close < 0) continue;
                // [2026-12-13 ping limit] no relay grant: the hook names the peer by its address number on the direct path, not by seat
                if (rest.StartsWith("peer address ", StringComparison.Ordinal))
                {
                    if (!int.TryParse(rest["peer address ".Length..open].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var pa) || pa is < 1 or > 8) continue;
                    fails.Add(new Fail(at, Array.Empty<int>(), KindOf(rest[(open + 1)..close]), Unmapped: true));
                    continue;
                }
                var seats = rest[..open].Trim().Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(x => int.TryParse(x.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i is >= 1 and <= 8 ? i : 0)
                    .Where(i => i != 0).Distinct().ToList();
                if (seats.Count == 0) continue;
                fails.Add(new Fail(at, seats, KindOf(rest[(open + 1)..close])));
            }
            else if (msg.StartsWith("Ipv6Direct: this PC has IPv6", StringComparison.Ordinal)) { v6 = true; v6At = at; }
            else if (msg.StartsWith("Ipv6Direct: no usable IPv6", StringComparison.Ordinal)) { v6 = false; v6At = at; }
        }
        return new Facts(fails, v6, v6At);
    }

    /// <summary>The hook's reason text as a word: "unreachable" (nothing came through), "never" (never heard, never on the relay),
    /// "left" (it left the relay), "peer" (another cab said so: second-hand), else "silent" (went silent).</summary>
    public static string KindOf(string reason)
    {
        if (reason.Contains("nothing came through", StringComparison.Ordinal)) return "unreachable";
        if (reason.Contains("never came", StringComparison.Ordinal)) return "never";
        if (reason.Contains("left the relay", StringComparison.Ordinal)) return "left";                 // [2026-12-13]
        if (reason.Contains("another cab can't hear it", StringComparison.Ordinal)) return "peer";      // [2026-12-13] second-hand
        return "silent";
    }
}
