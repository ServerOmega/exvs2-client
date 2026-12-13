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
    public static bool Write(string folder, string text) => Write(folder, text, out _);

    /// <param name="error">Why the file could not be written (exception name and Windows error), or null.</param>
    public static bool Write(string folder, string text, out string? error)
    {
        error = null;
        try
        {
            if (!Valid(text)) return false;
            var path = Path.Combine(folder, FileName);
            var bytes = Encoding.ASCII.GetBytes(text);
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) return false;
            var tmp = path + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, path, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // the replace failed (a damaged directory entry, a locked file): write the file in place instead
                try { File.Delete(tmp); } catch (Exception) { }
                File.WriteAllBytes(path, bytes);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = Describe(ex); return false; }
    }

    /// <summary>Exception name plus the Windows error number (no paths), for the log.</summary>
    public static string Describe(Exception ex) => ex.GetType().Name + (ex.HResult != 0 ? $" 0x{(uint)ex.HResult:X8}" : "");

    /// <summary>Removes the grant (the room is over). Returns true when a file was removed.</summary>
    public static bool Remove(string folder) => Remove(folder, out _);

    /// <param name="error">Why the file could not be removed, or null.</param>
    public static bool Remove(string folder, out string? error)
    {
        error = null;
        try
        {
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = Describe(ex); return false; }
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

/// <summary>[2026-12-09 relay fallback] A relay grant fetched for one card (the card the matchmaker answered for).</summary>
public sealed record CardGrant(long CardId, Parity.RelayGrantInfo Grant);

/// <summary>
/// [2026-12-09 relay fallback] Puts each card's relay grant into the game folder of the cab that card sits in and clears
/// grants whose room is over. The cab is the one this Client already knows the card is in (the card-to-cab sessions), so
/// a freshly started cab, whose hook has not seen a battle yet and so has no full serial, still gets its grant. The seat
/// serial key is only a tie-breaker when more than one card maps to a folder; it never blocks delivery. Cabs with
/// RelayFallback=0 get nothing. Log lines name the cab and the room only, never addresses or keys.
/// </summary>
public sealed class HookRelayFeed
{
    private readonly Dictionary<string, (uint RoomId, int Relayed)> _have = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _failedOnce = new(StringComparer.Ordinal);
    private readonly HashSet<uint> _unplaced = new();
    private readonly object _gate = new();

    /// <param name="folders">Game folders here (path, display name).</param>
    /// <param name="grants">Grants of the cards in live rooms here, each with the card it was fetched for.</param>
    /// <param name="cardsIn">The cards this Client last saw in that game folder's cab (most likely first).</param>
    /// <returns>How many grant files were written or removed.</returns>
    public int Update(IEnumerable<(string Path, string Name)> folders, IReadOnlyCollection<CardGrant> grants,
        Func<string, IReadOnlyCollection<long>> cardsIn, Action<string>? log)
    {
        var n = 0;
        lock (_gate)
        {
            var taken = new HashSet<long>();
            foreach (var (path, name) in folders)
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                try { n += UpdateOne(path, name, grants, cardsIn, taken, log); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // one folder going wrong must never stop the others (or the cleanup of old grants)
                    if (_failedOnce.Add(path + "|" + ex.GetType().Name)) log?.Invoke($"{name}: relay grant hand-off failed ({ex.GetType().Name})");
                }
            }
            foreach (var g in grants)
                if (!taken.Contains(g.CardId) && _unplaced.Add(g.Grant.RoomId))
                    log?.Invoke($"Relay grant fetched for room {g.Grant.RoomId}, but no cab here has relay fallback on for that card, so none was written");
            if (_unplaced.Count > 64) _unplaced.Clear();
        }
        return n;
    }

    private int UpdateOne(string path, string name, IReadOnlyCollection<CardGrant> grants, Func<string, IReadOnlyCollection<long>> cardsIn,
        HashSet<long> taken, Action<string>? log)
    {
        var n = 0;
        CardGrant? mine = null;
        if (grants.Count > 0)
        {
            IReadOnlyCollection<long> cards = Array.Empty<long>();
            try { cards = cardsIn(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidOperationException) { }
            var candidates = cards.SelectMany(c => grants.Where(g => g.CardId == c)).Where(g => !taken.Contains(g.CardId)).ToList();
            if (candidates.Count > 1 && HookLiveStats.FolderFullSerial(path) is { } serial)
                mine = candidates.FirstOrDefault(g => string.Equals(Core.Play.SeatKeys.Serial(g.Grant.RoomId, serial), g.Grant.Sk, StringComparison.OrdinalIgnoreCase));
            mine ??= candidates.FirstOrDefault();
            // nothing known about which card is here: fall back to the seat serial key (never the only way, only an extra)
            if (mine is null && cards.Count == 0 && HookLiveStats.FolderFullSerial(path) is { } s2)
                mine = grants.FirstOrDefault(g => !taken.Contains(g.CardId) && string.Equals(Core.Play.SeatKeys.Serial(g.Grant.RoomId, s2), g.Grant.Sk, StringComparison.OrdinalIgnoreCase));
        }
        if (mine is not null && HookRelayGrant.Enabled(path))
        {
            taken.Add(mine.CardId);
            var was = _have.TryGetValue(path, out var h) && h.RoomId == mine.Grant.RoomId ? h.Relayed : 0;
            if (!_have.TryGetValue(path, out var prev) || prev.RoomId != mine.Grant.RoomId)
                log?.Invoke($"{name}: relay grant fetched for room {mine.Grant.RoomId}");
            if (HookRelayGrant.Write(path, mine.Grant.Grant, out var werr))
            {
                n++;
                log?.Invoke($"{name}: relay ready for room {mine.Grant.RoomId} (written for this cab; used only for a player this cab can't reach directly)");
            }
            else if (werr is not null && _failedOnce.Add(path + "|w|" + werr))
                log?.Invoke($"{name}: couldn't write the relay file for room {mine.Grant.RoomId} ({werr}). If Windows reports the file as damaged, close the game and run chkdsk on that drive");
            var relayed = HookRelayGrant.ReadState(path)?.Relayed ?? 0;
            if (relayed > was) log?.Invoke($"{name}: {relayed} player(s) reached through the relay");
            _have[path] = (mine.Grant.RoomId, Math.Max(was, relayed));
            return n;
        }
        var hadRoom = _have.TryGetValue(path, out var old);
        if (HookRelayGrant.Remove(path, out var rerr))
        {
            n++;
            log?.Invoke(hadRoom ? $"{name}: relay grant for room {old.RoomId} removed (the room is over)" : $"{name}: removed an old relay grant left in the game folder");
        }
        else if (rerr is not null && _failedOnce.Add(path + "|r|" + rerr))
            log?.Invoke($"{name}: couldn't remove the old relay file ({rerr}). If Windows reports the file as damaged, close the game and run chkdsk on that drive");
        _have.Remove(path);
        return n;
    }
}

/// <summary>
/// [2026-12-09 relay indicator] Which seats of a room are on the relay as far as the cabs here can tell. Each cab's hook says,
/// per peer, whether this cab's game data to that peer goes through the relay ("seatN=relayed", N = the peer's relay slot + 1).
/// That puts both the cab's own seat and that peer on the relay. Seats are matched by the room view's <c>relaySlot</c>; a
/// matchmaker that doesn't send it still lets the cab's own seat be marked, never a guessed peer.
/// </summary>
public static class RelaySeatMarks
{
    /// <summary>Seat keys (the room view's per-room serial key) that are on the relay.</summary>
    /// <param name="seats">The room's seats.</param>
    /// <param name="cabs">Each cab here that is in this room: its own seat key and its hook's relay state (null = none).</param>
    public static HashSet<string> Marked(IReadOnlyList<Parity.RoomSeat> seats, IEnumerable<(string OwnSk, HookRelayGrant.State? State)> cabs)
    {
        var marked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (own, state) in cabs)
        {
            if (state is null || state.Relay == "none") continue;
            var any = false;
            foreach (var (n, how) in state.Seats)
            {
                if (how != "relayed") continue;
                any = true;
                foreach (var s in seats)
                    if (!s.Cpu && s.RelaySlot == n - 1 && s.Sk is { } sk && sk != own) marked.Add(sk);
            }
            if (any) marked.Add(own);
        }
        return marked;
    }

    /// <summary>
    /// What to tell the matchmakers: for each cab here that has a relay grant (its state isn't "none"), its own seat key and the
    /// relay slots of the peers it reaches through the relay (empty = all direct, which clears an earlier report). Seat numbers
    /// become slots (N - 1). Cabs with no state or no grant are left out. Never addresses, only numbers.
    /// </summary>
    public static List<(string Sk, IReadOnlyList<int> Slots)> Reports(IEnumerable<(string OwnSk, HookRelayGrant.State? State)> cabs)
    {
        var list = new List<(string, IReadOnlyList<int>)>();
        foreach (var (own, state) in cabs)
        {
            if (state is null || state.Relay == "none") continue;
            var slots = state.Seats.Where(kv => kv.Value == "relayed" && kv.Key is >= 1 and <= 8).Select(kv => kv.Key - 1).OrderBy(x => x).ToList();
            list.Add((own, slots));
        }
        return list;
    }

    /// <summary>The cabs here whose live hook says it is in this room (a seat key of the room is its own), with their relay state.
    /// A hook that isn't running (no fresh live file) or a cab in another room gives nothing. Read-only; never throws.</summary>
    public static List<(string OwnSk, HookRelayGrant.State? State)> LocalCabs(uint roomId, IEnumerable<GameFolderEntry> folders,
        IEnumerable<string?> seatSerialKeys, DateTimeOffset now) =>
        LocalCabFolders(roomId, folders, seatSerialKeys, now).Select(x => (x.OwnSk, x.State)).ToList();

    /// <summary>[2026-12-11 room issues] <see cref="LocalCabs"/> plus the cab's game folder, so a caller can read the cab's other
    /// hook files (the log) the same way. The folder never leaves this machine.</summary>
    public static List<(string OwnSk, string Folder, HookRelayGrant.State? State)> LocalCabFolders(uint roomId, IEnumerable<GameFolderEntry> folders,
        IEnumerable<string?> seatSerialKeys, DateTimeOffset now)
    {
        var list = new List<(string, string, HookRelayGrant.State?)>();
        if (roomId == 0) return list;
        var keys = seatSerialKeys.Where(k => !string.IsNullOrEmpty(k)).ToHashSet(StringComparer.Ordinal);
        if (keys.Count == 0) return list;
        foreach (var f in folders)
        {
            if (string.IsNullOrEmpty(f.Path)) continue;
            try
            {
                if (HookLiveStats.Read(f.Path, now) is null) continue;
                var serial = HookLiveStats.FolderFullSerial(f.Path);
                if (serial is null) continue;
                var sk = Core.Play.SeatKeys.Serial(roomId, serial);
                if (keys.Contains(sk)) list.Add((sk, f.Path, HookRelayGrant.ReadState(f.Path)));
            }
            catch (Exception) { }
        }
        return list;
    }
}
