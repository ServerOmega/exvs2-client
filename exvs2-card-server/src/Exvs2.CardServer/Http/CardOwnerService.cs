using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Matchmaking;

namespace Exvs2.CardServer.Http;

/// <summary>
/// The only place that changes card-owned data outside the game protocol. Every method takes the signed-in
/// <see cref="OwnerSession"/>, and acts on that session's card only. The operator API has no reference to this class.
/// </summary>
public sealed class CardOwnerService(CardStore cards, IRoomRegistry rooms, TimeProvider time)
{
    public sealed record OwnerCardDto(long CardId, uint PilotId, string Name, DateTimeOffset? LastPlayedAt, long Revision, StatsDto Stats, uint? SelectedRoomId);
    public sealed record StatsDto(uint TotalWin, uint TotalLose, uint FreeWin, uint FreeLose, uint FesWin, uint FesLose, uint ShuffleWin, uint ShuffleLose,
        uint ClassSoloWin, uint ClassSoloLose, uint ClassTeamWin, uint ClassTeamLose, uint ClassIdSolo, uint ClassIdTeam, float RateSolo, float RateTeam,
        uint GradeSolo, uint GradeTeam, uint PlayerLevelId);

    public static StatsDto Stats(CardRecord c)
    {
        var p = c.Profile;
        return new StatsDto(p.TotalWin, p.TotalLose, p.FreeWin, p.FreeLose, p.FesWin, p.FesLose, p.ShuffleWin, p.ShuffleLose,
            p.ClassSoloWin, p.ClassSoloLose, p.ClassTeamWin, p.ClassTeamLose, p.ClassIdSolo, p.ClassIdTeam, p.RateSolo, p.RateTeam,
            p.GradeSolo, p.GradeTeam, p.PlayerLevelId);
    }

    private CardRecord Card(OwnerSession s) => cards.FindById(s.CardId) ?? throw new ApiException(404, "card_gone", "This card is no longer on this server.");

    public OwnerCardDto Get(OwnerSession s)
    {
        var c = Card(s);
        return new OwnerCardDto(c.CardId, c.PilotId, c.Name, c.LastPlayedAt, c.Revision, Stats(c), c.SelectedRoomId);
    }

    public IReadOnlyList<CardStore.ResultRow> Results(OwnerSession s, int limit) => cards.Results(Card(s).CardId, limit);

    /// <summary>Renames the pilot. Takes effect on the next card insert. Refused while the card is in a cab session.</summary>
    public OwnerCardDto Rename(OwnerSession s, string? name, long? expectedRevision)
    {
        var clean = NewCardFactory.Sanitize(name);
        if (string.IsNullOrWhiteSpace(name) || clean != name.Trim())
            throw new ApiException(400, "invalid_name", "Names are 1 to 12 printable characters.");
        if (cards.ActiveCabinet(s.CardId) is not null)
            throw new ApiException(409, "card_in_use", "The card is in a cab right now. Finish the session (or wait for it to time out) and try again.");
        var updated = cards.Update(s.CardId, c =>
        {
            if (expectedRevision is { } rev && rev != c.Revision) throw new ApiException(409, "stale_revision", "The card changed since you read it. Reload and try again.");
            if (c.User.PlayerName == clean) return false;
            c.User.PlayerName = clean;
            return true;
        });
        cards.Audit("owner", "card.rename", s.CardId, "player name changed");
        return Get(s);
    }

    public async Task<IReadOnlyList<RoomInfo>> Rooms(OwnerSession s, CancellationToken ct)
    {
        if (!rooms.Configured) throw new ApiException(503, "no_registry", "This card server has no matchmaker room registry configured.");
        return await rooms.RoomsFor(Card(s).PilotId, ct) ?? throw new ApiException(502, "registry_down", "The matchmaker's room registry did not answer.");
    }

    /// <summary>Picks a custom room for the cab (the launcher's equivalent of the old web page auto-select). Last pick wins.</summary>
    public async Task<OwnerCardDto> SelectRoom(OwnerSession s, uint roomId, CancellationToken ct)
    {
        var c = Card(s);
        if (!rooms.Configured) throw new ApiException(503, "no_registry", "This card server has no matchmaker room registry configured.");
        if (!await rooms.Register(c.PilotId, roomId, ct)) throw new ApiException(409, "not_a_member", "That room isn't open for this card (join it first), or the registry is down.");
        cards.Update(c.CardId, x => { x.SelectedRoomId = roomId; x.SelectedRoomAt = time.GetUtcNow(); return true; });
        cards.Audit("owner", "room.select", c.CardId, $"room {roomId} selected");
        return Get(s);
    }

    public OwnerCardDto ClearRoom(OwnerSession s)
    {
        cards.Update(s.CardId, x => { if (x.SelectedRoomId is null) return false; x.SelectedRoomId = null; x.SelectedRoomAt = null; return true; });
        return Get(s);
    }
}
