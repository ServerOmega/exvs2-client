using System.Globalization;
using System.Text;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>One row of <see cref="HookOverlayFeed"/>: who a peer is to this cab and the matchmaker's last round trip for that seat.</summary>
/// <param name="Role">"mate" or "opp".</param>
/// <param name="Label">ASCII only ("Mate", "Opp 1", "Opp 2"): older hooks draw this label with an ASCII font.</param>
/// <param name="Serial">The peer's PCB serial as the hook itself reported it in xinput-hook-live.json, so the hook can pair the row
/// with its own live ping; null when no local hook measures that seat (the hook can then only show the matchmaker number).</param>
/// <param name="ServerRttMs">The matchmaker's probe round trip for that seat (a fallback, shown marked as such), or null.</param>
/// <param name="Name">The peer's card or player name from the room roster, already sanitized, or empty when unknown or hidden.</param>
public sealed record HookOverlayRow(string Role, string Label, string? Serial, int? ServerRttMs, string Name = "");

/// <summary>
/// [2026-11-27 ping overlay] The small file the Client leaves next to a cab's exe for the hook's in-game PingOverlay:
/// <c>xinput-hook-overlay.ini</c>. The hook measures ping itself (LivePing), so the overlay works without this file; the
/// file only adds what the hook can't know: which peers are this cab's teammate or opponents, the matchmaker's
/// round trip as a fallback before the hook has live numbers, and each human peer's display name. Written only for
/// cabs whose xinput-hook.ini has PingOverlay=1, only while this Client sees that cab in a live room, atomically
/// (temp file + rename). The hook ignores it once <c>at</c> is older than <see cref="StaleSeconds"/>. No card ids,
/// addresses or seat keys; the serials are the ones the hook already wrote into xinput-hook-live.json in the same
/// folder. Never logged.
/// Row format stays <c>peerN=role,label,serial,serverRttMs</c> so older hooks still parse it. Names go on separate
/// <c>nameN=</c> lines (the Client's own overlay comments never described extra comma fields as ignored).
/// </summary>
public static class HookOverlayFeed
{
    public const string FileName = "xinput-hook-overlay.ini", Section = "overlay";
    public const int Version = 1, StaleSeconds = 20, MaxRows = 7, MaxNameChars = 24;

    /// <summary>The rows for one cab in one room, or null when the cab's own seat isn't in that room.</summary>
    /// <param name="ownSerial">This cab's full serial (<see cref="HookLiveStats.FolderFullSerial"/>).</param>
    /// <param name="hookPeerSerials">Peer serials from this cab's own xinput-hook-live.json (may be empty).</param>
    public static IReadOnlyList<HookOverlayRow>? Rows(uint roomId, IReadOnlyList<RoomSeat> seats, string? ownSerial, IEnumerable<string> hookPeerSerials)
    {
        if (roomId == 0 || string.IsNullOrEmpty(ownSerial) || seats.Count == 0) return null;
        var ownSk = SeatKeys.Serial(roomId, ownSerial);
        var own = seats.FirstOrDefault(s => s.Sk == ownSk);
        if (own is null) return null;
        var bySk = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in hookPeerSerials)
        {
            var clean = HookLiveStats.CleanSerial(p);
            if (clean is null || clean == ownSerial) continue;
            bySk.TryAdd(SeatKeys.Serial(roomId, clean), clean);
        }
        var rows = new List<HookOverlayRow>();
        var others = seats.Where(s => !ReferenceEquals(s, own) && !s.Cpu && s.Sk != ownSk).ToList();
        int mates = others.Count(s => s.Side == own.Side), m = 0, o = 0;
        foreach (var s in others.OrderBy(s => s.Side == own.Side ? 0 : 1))
        {
            var mate = s.Side == own.Side;
            var label = mate ? (mates > 1 ? $"Mate {++m}" : "Mate") : $"Opp {++o}";
            var serial = s.Sk is not null && bySk.TryGetValue(s.Sk, out var ser) ? ser : null;
            var rtt = s.ServerRttMs is int r && r is > 0 and < 10_000 ? r : (int?)null;
            rows.Add(new HookOverlayRow(mate ? "mate" : "opp", label, serial, rtt, FeedName(s)));
            if (rows.Count == MaxRows) break;
        }
        return rows;
    }

    /// <summary>The file text (UTF-8, CRLF). Row format: <c>peerN=role,label,serial,serverRttMs</c> (blank fields allowed),
    /// then <c>nameN=</c> with that peer's display name (empty when unknown).</summary>
    public static string Text(IReadOnlyList<HookOverlayRow> rows, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        sb.Append("; Written by the EXVS2 Client for the hook's PingOverlay: who each peer is, their display name, and the matchmaker's ping. Safe to delete.\r\n");
        sb.Append($"[{Section}]\r\n");
        sb.Append($"v={Version}\r\n");
        sb.Append("at=").Append(now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("peers=").Append(rows.Count.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        for (var i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            sb.Append("peer").Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append('=')
              .Append(r.Role).Append(',').Append(Ascii(r.Label)).Append(',').Append(r.Serial ?? "").Append(',')
              .Append(r.ServerRttMs?.ToString(CultureInfo.InvariantCulture) ?? "").Append("\r\n");
        }
        for (var i = 0; i < rows.Count; i++)
        {
            sb.Append("name").Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append('=')
              .Append(SanitizeName(rows[i].Name)).Append("\r\n");
        }
        return sb.ToString();
    }

    /// <summary>Whether this folder's xinput-hook.ini has PingOverlay on (missing ini or key = off).</summary>
    public static bool Enabled(string folder)
    {
        try
        {
            var ini = Path.Combine(folder, HookDllSettings.IniName);
            if (!File.Exists(ini)) return false;
            var doc = IniText.Parse(File.ReadAllBytes(ini));
            if (doc.Get(HookDllSettings.Section, "Enabled") is { } en && !HookDllSettings.Truthy(en)) return false;
            return doc.Get(HookDllSettings.Section, "PingOverlay") is { } v && HookDllSettings.Truthy(v);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { return false; }
    }

    /// <summary>Writes the feed for one cab if its PingOverlay is on and it sits in one of <paramref name="rooms"/>,
    /// otherwise clears the old room feed. Never throws. Returns true when a file changed.</summary>
    public static bool Update(string folder, IEnumerable<RoomSnap> rooms, DateTimeOffset now)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || !Enabled(folder)) return false;
            var own = HookLiveStats.FolderFullSerial(folder);
            var live = HookLiveStats.Read(folder, now);
            var peers = live?.Peers.Select(p => p.Serial).ToList() ?? new List<string>();
            foreach (var room in rooms)
            {
                if (Rows(room.RoomId, room.Seats, own, peers) is not { } rows) continue;
                Write(folder, Text(rows, now));
                return true;
            }
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Temp file + rename, so the hook never reads half a file. UTF-8 without BOM so Japanese names stay intact.</summary>
    public static void Write(string folder, string text)
    {
        var path = Path.Combine(folder, FileName);
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text));
        File.Move(tmp, path, true);
    }

    /// <summary>The roster name the Players and Current room pages show for a human seat, or empty when hidden or unknown.
    /// CPU seats are not written as peers; the hook labels those CPU.</summary>
    public static string FeedName(RoomSeat s)
    {
        if (s.Cpu || s.Hidden) return "";
        return SanitizeName(s.Name);
    }

    /// <summary>Strip newlines, '=', and control characters; trim; cap at <see cref="MaxNameChars"/> without splitting a surrogate pair.</summary>
    public static string SanitizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (c is '=' or '\r' or '\n' || char.IsControl(c)) continue;
            sb.Append(c);
        }
        var t = sb.ToString().Trim();
        if (t.Length == 0) return "";
        if (t.Length <= MaxNameChars) return t;
        var n = MaxNameChars;
        if (char.IsHighSurrogate(t[n - 1])) n--;
        return t[..n];
    }

    private static string Ascii(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) sb.Append(c is >= ' ' and <= '~' && c != ',' ? c : '?');
        return sb.Length > 16 ? sb.ToString(0, 16) : sb.ToString();
    }
}
