using System.Globalization;
using System.Text.Json;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-17 failed matches] Match history also lists the online rooms a card was put in that never became a saved match:
/// "DIDN'T START" (the matchmaker said the room failed or a player never joined) and "CANCELLED" (a player dropped out or
/// quit while loading, and no result was saved). The source is the Client's own room memory (room-snapshots.json, the last
/// 300 rooms / 60 days) plus the matchmaker's end reason; a room with a saved online result for the card was played and is
/// never listed. Names only (hidden players stay hidden), never ids, serials or addresses. Read-only.
/// </summary>
public static class ClientFailedMatches
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public const string NotStarted = "notstarted", Cancelled = "cancelled";

    public sealed record Failed(long At, string Kind, string Reason, string Mode, string? Server, IReadOnlyList<string> Team, IReadOnlyList<string> Opponents);

    /// <summary>The same plain mode words the Current room page uses.</summary>
    public static string ModeWord(string? m) => (m ?? "").ToLowerInvariant() switch
    {
        "class" or "ranked" => "Ranked",
        "free" or "casual" => "Casual",
        "fes" => "Fes",
        "shuffle" => "Shuffle",
        "private" => "Private",
        "team" => "Team",
        _ => "Online",
    };

    private static string SeatName(RoomSeat s) => s.Cpu ? "CPU" : s.Hidden ? "Hidden player" : (PlayerListClient.CleanName(s.Name) ?? "Player");

    /// <summary>One remembered room as a failed match for the seat <paramref name="ownPk"/>, or null when it was played, is still
    /// going, or there's no clear sign it failed. <paramref name="fallbackReason"/> is what the presence reply said about this room.</summary>
    public static Failed? Classify(RoomSnapshotStore.Entry e, string ownPk, string ownName, bool hasResult, string? fallbackReason, long nowUnix)
    {
        if (hasResult) return null;
        // a room seen in the last 2 minutes may still be loading or in battle
        if (nowUnix - e.LastSeen < 120) return null;
        var reason = RoomOutcomeWire.Reasons.Contains(e.EndReason ?? "") ? e.EndReason : RoomOutcomeWire.Reasons.Contains(fallbackReason ?? "") ? fallbackReason : null;
        if (reason == "played") return null;
        var own = e.Seats.FirstOrDefault(s => s.Pk == ownPk);
        if (own is null) return null;
        var others = e.Seats.Where(s => s.Pk != ownPk).ToList();
        var dropped = others.Where(s => !s.Cpu && (s.Dropped || s.LoadExit is not null)).ToList();
        var first = others.FirstOrDefault(s => s.FirstDrop && !s.Cpu) ?? (dropped.Count == 1 ? dropped[0] : null);
        string kind, line;
        if (e.Ended == "drop" || reason == "drop" || dropped.Count > 0)
        {
            kind = Cancelled;
            if (first is null) line = "Match cancelled: a player dropped out.";
            else if (first.LoadExit is not null) line = "Match cancelled: " + SeatName(first) + " quit while loading.";
            else line = "Match cancelled: " + SeatName(first) + " disconnected.";
        }
        else if (reason == "noshow") { kind = NotStarted; line = "Match didn't start: a player never joined."; }
        else if (reason == "failed")
        {
            kind = NotStarted;
            line = e.Seats.Any(s => s.Issues is { Count: > 0 }) ? "Match didn't start: the players couldn't connect to each other." : "Match didn't start: no battle was played.";
        }
        else return null;   // no end reason and nobody dropped: can't tell, so it isn't listed
        var team = e.Seats.Where(s => s.Side == own.Side).OrderBy(s => s.Pk == ownPk ? 0 : 1).Select(s => s.Pk == ownPk ? ownName : SeatName(s)).ToList();
        var foes = e.Seats.Where(s => s.Side != own.Side).Select(SeatName).ToList();
        return new Failed(e.FirstSeen, kind, line, ModeWord(e.Mode), e.CrossServer ? e.HostServer : (e.HostServer ?? own.Server), team, foes);
    }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        var store = new MatchNetStore(ctx.Db);
        app.MapGet("/api/card/history/failed", (HttpContext h, long? cardId, string? from, string? to) =>
        {
            var local = WebSecurity.Loopback(h);
            var me = sec.OwnerSession(h);
            if (!local && me is null) throw new ApiException(401, "signed_out", "Sign in with your card first (or open this page on the Client PC).");
            long id;
            if (cardId is { } asked && asked != 0)
            {
                if (!(local || me?.CardId == asked)) throw new ApiException(403, "not_yours", "That's another card's history.");
                id = asked;
            }
            else if (me is not null) id = me.CardId;
            else throw new ApiException(400, "pick_card", "Pick a card first.");
            var card = ctx.Cards.FindById(id) ?? throw new ApiException(404, "not_found", "That card isn't on this Client.");
            var list = new List<Failed>();
            if (card.PilotId != 0)
            {
                var name = PlayerListClient.CleanName(card.Name) ?? "Card";
                var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var rooms = rt.Parity.Room.Snapshots.ForPilot(card.PilotId);
                var played = rooms.Count == 0 ? new HashSet<uint>() : store.RoomIds(id, rooms.Min(x => x.FirstSeen) - 6 * 3600);
                string? last = null; uint lastRoom = 0;
                if (rt.Parity.ConnStatus.TryGetValue(id, out var cs) && cs.LastRoom is { } lr) { lastRoom = lr.RoomId; last = lr.Reason; }
                long? fromU = Day(from), toU = Day(to) is { } t ? t + 86400 : null;
                foreach (var e in rooms)
                {
                    if (fromU is { } f && e.FirstSeen < f) continue;
                    if (toU is { } u && e.FirstSeen >= u) continue;
                    var pk = SeatKeys.Pilot(e.RoomId, card.PilotId);
                    var hit = Classify(e, pk, name, played.Contains(e.RoomId), e.RoomId == lastRoom ? last : null, now);
                    if (hit is not null) list.Add(hit);
                }
            }
            return Results.Json(new
            {
                cardId = id,
                failed = list.Select(x => new { playedAt = DateTimeOffset.FromUnixTimeSeconds(x.At), kind = x.Kind, reason = x.Reason, mode = x.Mode, server = x.Server, team = x.Team, opponents = x.Opponents }),
            }, Json);
        });
    }

    /// <summary>A yyyy-MM-dd day (the page's date filter) as the Unix second it starts, in this PC's time zone. Null = none or bad.</summary>
    internal static long? Day(string? d)
    {
        if (string.IsNullOrWhiteSpace(d) || !DateTime.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) return null;
        return new DateTimeOffset(DateTime.SpecifyKind(day, DateTimeKind.Local)).ToUnixTimeSeconds();
    }
}
