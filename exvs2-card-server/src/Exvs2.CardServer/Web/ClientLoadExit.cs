using System.Collections.Concurrent;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

public sealed partial class CurrentRoomWatch
{
    /// <summary>Tests: called instead of POST /tag/room/load-exit (card id, room id, reporter key, kind).</summary>
    public Func<long, uint, string, string, Task<bool>>? LoadExitReportOverride { get; set; }

    private readonly ConcurrentDictionary<uint, ConcurrentDictionary<string, string>> _loadExits = new();
    private readonly ConcurrentDictionary<string, byte> _loadExitReported = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<uint, List<LoadHit>> _loadHits = new();

    private readonly record struct LoadHit(uint RoomId, string Kind, DateTimeOffset At);

    /// <summary>Quit and process-end counts for a local pilot in the last 6 hours, one per room.</summary>
    internal readonly record struct LoadRepeat(int Quit, int Killed)
    {
        public int Count => Quit + Killed;
    }

    /// <summary>
    /// [2026-12-16 load exit] A cab here closed during loading. Records it on that card's seat in the room the Client
    /// already has, counts quit and process-end for the repeat line, and tells the matchmaker. A room this Client
    /// does not have yet is not guessed at.
    /// </summary>
    public void NoteLocalLoadExit(IReadOnlyCollection<long> cardIds, string kind, DateTimeOffset now)
    {
        if (!LoadExit.IsKind(kind)) return;
        var ctx = _rt.Server?.Context;
        foreach (var id in cardIds.Distinct())
        {
            var card = ctx?.Cards.FindById(id);
            if (card is null || card.PilotId == 0 || !_cards.TryGetValue(id, out var st)) continue;
            uint roomId;
            lock (st)
            {
                if (st.Room is not { } room) continue;
                if (!st.Live && now - st.LastSeen > TimeSpan.FromMinutes(2)) continue;
                roomId = room.RoomId;
            }
            var pk = SeatKeys.Pilot(roomId, card.PilotId);
            _loadExits.GetOrAdd(roomId, _ => new(StringComparer.Ordinal))[pk] = kind;
            if (LoadExit.Counts(kind))
            {
                var hits = _loadHits.GetOrAdd(card.PilotId, _ => new List<LoadHit>());
                lock (hits)
                {
                    hits.RemoveAll(h => h.RoomId == roomId || now - h.At > LoadExit.RepeatWindow);
                    hits.Add(new LoadHit(roomId, kind, now));
                }
            }
            if (!_loadExitReported.TryAdd(roomId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + pk, 1)) continue;
            if (LoadExitReportOverride is { } over)
            {
                _ = LogOverrideAsync(over(id, roomId, pk, kind), roomId, kind);
                continue;
            }
            if (_p.PresenceTarget(id) is not { } t)
            {
                _rt.Log.Info("room", $"Quit-during-loading report for room {roomId} ({kind}) not sent: no matchmaking server for this card.");
                continue;
            }
            var server = LoadExitServerName(t.Url);
            _ = Task.Run(async () =>
            {
                try
                {
                    var (_, status, result) = await Client.ReportLoadExitStatusAsync(t.Url, t.Secret, roomId, pk, kind, _cts.Token);
                    _rt.Log.Info("room", $"Quit-during-loading report for room {roomId} ({kind}) to {server}: HTTP {(status is int c ? c.ToString(System.Globalization.CultureInfo.InvariantCulture) : "none")}, {result}.");
                }
                catch (Exception ex) { _rt.Log.Warn("room", $"Quit-during-loading report for room {roomId} ({kind}) to {server} failed: " + ex.GetType().Name); }
            });
        }
    }

    /// <summary>Tests: logs the test handler's answer to a load-exit report.</summary>
    private async Task LogOverrideAsync(Task<bool> report, uint roomId, string kind)
    {
        try
        {
            var ok = await report;
            _rt.Log.Info("room", $"Quit-during-loading report for room {roomId} ({kind}): test handler, {(ok ? "accepted" : "not accepted")}.");
        }
        catch (Exception ex) { _rt.Log.Warn("room", $"Quit-during-loading report for room {roomId} ({kind}): test handler failed: " + ex.GetType().Name); }
    }

    /// <summary>The server's name for the log (its label in the server list), never its address.</summary>
    private string LoadExitServerName(string url)
    {
        try { return _rt.Servers.FindByUrl(url) is { } row && !string.IsNullOrWhiteSpace(row.Label) ? row.Label : "the matchmaking server"; }
        catch (Exception) { return "the matchmaking server"; }
    }

    /// <summary>[2026-12-16] What the Client knows about the room of the cards in a cab that just closed, for the log and for
    /// counting a close while connecting. Never throws.</summary>
    internal readonly record struct LoadExitRoomState(bool InLiveRoom, bool BattleStarted, string Text)
    {
        /// <summary>In a formed live room whose battle has not started: a close while connecting counts as a quit during loading.</summary>
        public bool ConnectingInFormedRoom => InLiveRoom && !BattleStarted;
    }

    /// <summary>The cab-close handler runs after the crash lookup, which can take a few seconds, and this Client's own leave
    /// for the closed cab can end the room in that time. A room that ended no earlier than this long before the close still
    /// counts as the room the cab was in.</summary>
    internal static readonly TimeSpan LoadExitEndedGrace = TimeSpan.FromSeconds(3);

    internal LoadExitRoomState LocalLoadExitRoomState(IReadOnlyCollection<long> cardIds, string folder, DateTimeOffset now, DateTimeOffset? exitedAt = null)
    {
        try
        {
            var exit = exitedAt ?? now;
            RoomSnap? found = null;
            bool live = false, inRoom = false;
            DateTimeOffset? endedAt = null;
            foreach (var id in cardIds.Distinct())
            {
                if (!_cards.TryGetValue(id, out var st)) continue;
                lock (st)
                {
                    if (st.Room is not { } room) continue;
                    var endedRecently = !st.Live && st.EndedAt is { } e && e >= exit - LoadExitEndedGrace;
                    if (!st.Live && !endedRecently && now - st.LastSeen > TimeSpan.FromMinutes(2)) continue;
                    found = room; live = st.Live; endedAt = st.EndedAt;
                    inRoom = st.Live || endedRecently;
                }
                if (inRoom) break;
            }
            if (found is null) return new(false, false, "no room");
            var started = BattleStarted(found, folder);
            var state = live ? "live" : endedAt is { } ea && inRoom ? "ended just after the close" : "ended";
            var text = $"room {found.RoomId} {state}{(found.EndReason is { Length: > 0 } er ? ", end reason " + er : "")}, battle {(started ? "started" : "not started")}";
            return new(inRoom, started, text);
        }
        catch (Exception) { return new(false, false, "room state unknown"); }
    }

    /// <summary>The battle started when the room ended as played, or when a local cab in this room
    /// reports phase 4 or later (battle or result screen). The closed cab's own file counts
    /// too: a cab that reached the battle and then closed is not a quit while connecting.</summary>
    private bool BattleStarted(RoomSnap room, string folder)
    {
        if (room.EndReason == "played") return true;
        var keys = room.Seats.Select(x => x.Sk).Where(k => !string.IsNullOrEmpty(k)).ToHashSet(StringComparer.Ordinal);
        var folders = new List<string> { folder };
        try { folders.AddRange(_rt.Games.List().Select(g => g.Path)); } catch (Exception) { }
        foreach (var f in folders.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var ph = HookExitContext.ReadPhase(f);
                if (ph is not { } p || p.Phase < 4) continue;
                var serial = Local.GameFiles.HookLiveStats.FolderFullSerial(f);
                if (serial is null || !keys.Contains(SeatKeys.Serial(room.RoomId, serial))) continue;
                return true;
            }
            catch (Exception) { }
        }
        return false;
    }

    /// <summary>The kind to show for this seat in this room. A local observation wins. A played match shows none.</summary>
    internal string? ShownLoadExit(uint roomId, string pk, string? fromServer, bool played)
    {
        if (played) return null;
        if (_loadExits.TryGetValue(roomId, out var map) && map.TryGetValue(pk, out var local) && LoadExit.IsKind(local)) return local;
        return LoadExit.ParseKind(fromServer);
    }

    /// <summary>The repeat line: the server's count when it sent one, otherwise what this PC counted for a local pilot.</summary>
    internal (int Count, string Pill, string Tip)? ShownLoadRepeat(int? serverCount, uint? localPilot, DateTimeOffset now)
    {
        if (serverCount is >= 2 and <= 99 && ClientRoomIssues.ServerRepeat(serverCount.Value) is { } server)
            return (serverCount.Value, server.Pill!, server.Tip);
        if (localPilot is not uint pilot) return null;
        var tally = RepeatFor(pilot, now);
        if (ClientRoomIssues.LocalRepeat(tally.Quit, tally.Killed) is not { } local) return null;
        return (tally.Count, local.Pill!, local.Tip);
    }

    internal LoadRepeat RepeatFor(uint pilotId, DateTimeOffset now)
    {
        if (!_loadHits.TryGetValue(pilotId, out var hits)) return new(0, 0);
        lock (hits)
        {
            hits.RemoveAll(h => now - h.At > LoadExit.RepeatWindow);
            return new(hits.Count(h => h.Kind == LoadExit.Quit), hits.Count(h => h.Kind == LoadExit.Killed));
        }
    }
}
