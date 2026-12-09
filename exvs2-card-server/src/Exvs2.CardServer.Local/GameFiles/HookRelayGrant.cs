using System.Text;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-09 relay fallback] The grant file the Client leaves in a cab's game folder for the hook's RelayFallback
/// (xinput-hook-relay.txt), and the hook's state file next to it (xinput-hook-relay-state.txt). The grant comes from the
/// player's own matchmaking server for the room the cab is in; the hook uses it only for a player it can't reach
/// directly. Written atomically (temp file + rename), removed when the room is over. Never throws.
/// </summary>
public static class HookRelayGrant
{
    public const string FileName = "xinput-hook-relay.txt", StateFileName = "xinput-hook-relay-state.txt";
    public const int MaxBytes = 2048;

    /// <summary>Whether this cab wants relay grants: the hook is on and RelayFallback isn't 0 (missing key = on, the default).</summary>
    public static bool Enabled(string folder)
    {
        try
        {
            var ini = Path.Combine(folder, HookDllSettings.IniName);
            if (!File.Exists(ini)) return true;
            var doc = IniText.Parse(File.ReadAllBytes(ini));
            if (doc.Get(HookDllSettings.Section, "Enabled") is { } en && !HookDllSettings.Truthy(en)) return false;
            return doc.Get(HookDllSettings.Section, "RelayFallback") is not { } v || HookDllSettings.Truthy(v);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { return true; }
    }

    /// <summary>A grant as the matchmaker sent it: printable ASCII lines, "v=1" first, bounded size. Anything else is refused.</summary>
    public static bool Valid(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > MaxBytes || !text.StartsWith("v=1\n", StringComparison.Ordinal)) return false;
        foreach (var c in text) if (c != '\n' && c is < ' ' or > '~') return false;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (line.IndexOf('=') <= 0) return false;
        return true;
    }

    /// <summary>Writes the grant when it differs from what is there. Returns true when the file changed.</summary>
    public static bool Write(string folder, string text)
    {
        try
        {
            if (!Valid(text)) return false;
            var path = Path.Combine(folder, FileName);
            var bytes = Encoding.ASCII.GetBytes(text);
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return false;
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Removes the grant (the room is over). Returns true when a file was removed.</summary>
    public static bool Remove(string folder)
    {
        try
        {
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The hook's state: relay ok / waiting / none and each seat's path (direct, relayed, pending); null when missing.</summary>
    public sealed record State(string Relay, IReadOnlyDictionary<int, string> Seats)
    {
        public int Relayed => Seats.Values.Count(v => v == "relayed");
    }

    public static State? ReadState(string folder)
    {
        try
        {
            var path = Path.Combine(folder, StateFileName);
            if (!File.Exists(path) || new FileInfo(path).Length > 4096) return null;
            string relay = "none";
            var seats = new Dictionary<int, string>();
            foreach (var raw in File.ReadAllLines(path))
            {
                var kv = raw.Trim().Split('=', 2);
                if (kv.Length != 2) continue;
                if (kv[0] == "relay") relay = kv[1];
                else if (kv[0].StartsWith("seat", StringComparison.Ordinal) && int.TryParse(kv[0].AsSpan(4), out var s) && s is >= 1 and <= 8)
                    seats[s] = kv[1];
            }
            return new State(relay, seats);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>
/// [2026-12-09 relay fallback] Puts each card's relay grant into the game folder of the cab that card sits in (matched by
/// the seat's per-room serial key, like the ping overlay) and clears grants whose room is over. Cabs with RelayFallback=0
/// get nothing. Log lines name the cab only, never addresses or keys.
/// </summary>
public sealed class HookRelayFeed
{
    private readonly Dictionary<string, (uint RoomId, int Relayed)> _have = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    /// <param name="folders">Game folders here (path, display name).</param>
    /// <param name="grants">Grants of the cards in live rooms here.</param>
    /// <returns>How many grant files were written or removed.</returns>
    public int Update(IEnumerable<(string Path, string Name)> folders, IReadOnlyCollection<Parity.RelayGrantInfo> grants, Action<string>? log)
    {
        var n = 0;
        lock (_gate)
        {
            foreach (var (path, name) in folders)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                Parity.RelayGrantInfo? mine = null;
                if (grants.Count > 0 && HookLiveStats.FolderFullSerial(path) is { } serial)
                    mine = grants.FirstOrDefault(g => string.Equals(Core.Play.SeatKeys.Serial(g.RoomId, serial), g.Sk, StringComparison.OrdinalIgnoreCase));
                if (mine is not null && HookRelayGrant.Enabled(path))
                {
                    if (HookRelayGrant.Write(path, mine.Grant))
                    {
                        n++;
                        log?.Invoke($"{name}: relay ready for this room (used only for a player this cab can't reach directly)");
                    }
                    var relayed = HookRelayGrant.ReadState(path)?.Relayed ?? 0;
                    var was = _have.TryGetValue(path, out var h) && h.RoomId == mine.RoomId ? h.Relayed : 0;
                    if (relayed > was) log?.Invoke($"{name}: {relayed} player(s) reached through the relay");
                    _have[path] = (mine.RoomId, Math.Max(was, relayed));
                    continue;
                }
                if (HookRelayGrant.Remove(path)) n++;
                _have.Remove(path);
            }
        }
        return n;
    }
}
