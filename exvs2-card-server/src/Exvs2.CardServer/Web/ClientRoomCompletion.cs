using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

public sealed partial class CurrentRoomWatch
{
    private sealed record CompletedRoom(long ResultId, uint RoomId, DateTimeOffset At, (string Url, string Secret)? Source);
    private readonly Dictionary<long, CompletedRoom> _completedRooms = new();
    private readonly Dictionary<(long Card, uint Room, (string Url, string Secret)? Source), DateTimeOffset> _retiredRooms = new();
    private static readonly TimeSpan SearchCheckFresh = TimeSpan.FromSeconds(15);

    private void NoteCompletedResult(long cardId, MatchNetStore.Row row)
    {
        lock (_relayGate)
        {
            if (!_completedRooms.TryGetValue(cardId, out var old) || old.ResultId != row.ResultId)
                _completedRooms[cardId] = new(row.ResultId, row.Report.RoomId, Now(), _p.PresenceTarget(cardId));
        }
    }

    // Called with _relayGate held. A result alone is not a leave: keep transport through the result screen.
    private bool RetireCompletedRoom(long cardId, uint pilot, ServerContext? ctx, (string Url, string Secret)? source, DateTimeOffset now,
        bool awaitPairLease = false, bool keepPairLease = false)
    {
        if (ctx is null || !_cards.TryGetValue(cardId, out var state)) return false;
        lock (state)
        {
            if (!state.Live || state.Room is not { } room) return false;
            if (!_completedRooms.ContainsKey(cardId) &&
                new MatchNetStore(ctx.Db).Latest(cardId, now.Add(-KeepFinished).ToUnixTimeSeconds()) is { } saved &&
                saved.Report.RoomId == room.RoomId && saved.Report.PilotId == pilot)
                NoteCompletedResult(cardId, saved);
            if (!_completedRooms.TryGetValue(cardId, out var result) || result.RoomId != room.RoomId || result.Source != source
                || !EmptySearchCheck(ctx, pilot, result.At, now)) return false;
            state.Room = room with { EndReason = room.EndReason ?? "played" };
            Apply(cardId, RoomAnswer.NotInRoom, null, now);
            long originalExpiry = 0;
            var pending = awaitPairLease && _pairCandidates.TryGetValue(cardId, out var pair) && pair.Original.RoomId == room.RoomId
                && GrantBinding(pair.Original.Grant, out originalExpiry, out _) && DateTimeOffset.FromUnixTimeSeconds(originalExpiry) > now
                && (_relay.ContainsKey(cardId) || _pairLeases.ContainsKey(cardId));
            if (pending)
                _pairRetirements.TryAdd(cardId, new(new[] { now.AddSeconds(3), DateTimeOffset.FromUnixTimeSeconds(originalExpiry) }.Min()));
            else if (!keepPairLease) ForgetRelay(cardId, "result saved followed by fresh empty communication check");
            _retiredRooms[(cardId, room.RoomId, source)] = now;
            RelayLog($"Room {room.RoomId} finished locally: result saved, then a new empty communication check; transport {(pending ? "awaits the bounded fresh pair reply" : keepPairLease ? "kept by fresh pair authorization" : "released")}");
            return true;
        }
    }

    private static bool EmptySearchCheck(ServerContext ctx, uint pilot, DateTimeOffset after, DateTimeOffset now) =>
        ctx.Game.PreBattle.Of(pilot, after) is { UdpHp: 1, FoundPlayer: false, Players.Count: 0 } check
        && check.At > after && check.At <= now && now - check.At <= SearchCheckFresh;

    internal bool LocallySearching(long cardId)
    {
        lock (_relayGate)
            return _rt.Server?.Context is { } ctx && ctx.Cards.FindById(cardId) is { PilotId: > 0 } card
                && _completedRooms.TryGetValue(cardId, out var result)
                && _retiredRooms.ContainsKey((cardId, result.RoomId, _p.PresenceTarget(cardId)))
                && EmptySearchCheck(ctx, card.PilotId, result.At, Now());
    }

    // Called with _relayGate held. A return match is played in the same room: once this pilot's newest communication check
    // (after the saved result) shows peers or a found player, the room is current again and is no longer suppressed.
    private bool ReturnedToRoom(long cardId, uint pilot, ServerContext? ctx, CompletedRoom result)
    {
        if (ctx?.Game.PreBattle.Of(pilot, result.At) is not { } check || check.At <= result.At) return false;
        if (!(check.Players.Count > 0 || check.FoundPlayer == true)) return false;
        foreach (var key in _retiredRooms.Keys.Where(k => k.Card == cardId && k.Room == result.RoomId).ToList()) _retiredRooms.Remove(key);
        RelayLog($"Room {result.RoomId} is current again: a later communication check found players (return match)");
        return true;
    }

    private bool RetiredRoom(long cardId, uint roomId, (string Url, string Secret)? source)
    {
        if (!_retiredRooms.ContainsKey((cardId, roomId, source))) return false;
        if (_rt.Server?.Context is { } ctx && ctx.Cards.FindById(cardId) is { PilotId: > 0 } card
            && _completedRooms.TryGetValue(cardId, out var result) && result.RoomId == roomId
            && ReturnedToRoom(cardId, card.PilotId, ctx, result)) return false;
        _retiredRooms[(cardId, roomId, source)] = Now();
        return true;
    }

    private void PruneCompletedRooms(DateTimeOffset now)
    {
        lock (_relayGate)
        {
            foreach (var id in _completedRooms.Where(p => now - p.Value.At > KeepFinished).Select(p => p.Key).ToList()) _completedRooms.Remove(id);
            foreach (var key in _retiredRooms.Where(p => now - p.Value > KeepFinished).Select(p => p.Key).ToList()) _retiredRooms.Remove(key);
            foreach (var id in _completedRooms.OrderByDescending(p => p.Value.At).Skip(256).Select(p => p.Key).ToList()) _completedRooms.Remove(id);
            foreach (var key in _retiredRooms.OrderByDescending(p => p.Value).Skip(256).Select(p => p.Key).ToList()) _retiredRooms.Remove(key);
        }
    }
}
