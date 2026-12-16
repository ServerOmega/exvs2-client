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
            if (LoadExitReportOverride is { } over) { _ = over(id, roomId, pk, kind); continue; }
            if (_p.PresenceTarget(id) is not { } t) continue;
            _ = Task.Run(async () =>
            {
                try { await Client.ReportLoadExitAsync(t.Url, t.Secret, roomId, pk, kind, _cts.Token); }
                catch (Exception) { }
            });
        }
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
