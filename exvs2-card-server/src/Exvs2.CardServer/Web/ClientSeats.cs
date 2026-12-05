using System.Text.Json;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-19] LM seat map (Cabs page, and a read-only copy on Status): the 16 seats of the LM this PC uses (built-in
/// LM, or the hub LM in relay mode), taken or free, and which of this PC's cab folders and which card is on each.
///
/// What a page gets depends on who asks. The operator sees cab folder names, card names, other homes' relay names and
/// whether each seat can be picked for a seat change (the change itself is the existing <see cref="SeatRestart"/>, with
/// its seat protection). Anyone else sees only taken/free and, for a signed-in card owner, which seat their own card
/// is on. Cab IPs, chip ids, access codes and hub codes are never in the answer.
/// </summary>
public static class ClientSeats
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static readonly TimeSpan CardFresh = TimeSpan.FromMinutes(15);

    public sealed record SeatRow(int? Seat, string Label, string State, bool Taken, string? Cab, string? CabId, string? Card, bool Mine, string? Home, DateTime? SinceUtc, string? Server = null, bool ServerPending = false, string? ServerNext = null);
    public sealed record CabSeat(string Id, string Name, int? Seat);

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        app.MapGet("/api/lm/seats", async Task<IResult> (HttpContext h) => Results.Json(await BuildAsync(rt, ctx, rt.Security.Operator(h), rt.Security.Owner(h), h.RequestAborted), Json));
    }

    /// <summary>Seat rows for a page. Pure (tests): cab IPs go in, never out.</summary>
    public static List<SeatRow> Rows(IReadOnlyList<LmSeatSlot> seats, IReadOnlyList<(string Id, string Name, int? Seat, string? Ip)> folders,
        Func<string, (long CardId, DateTimeOffset At)?> cardAt, Func<long, string?> cardName, bool op, long? ownerCard, DateTimeOffset now)
    {
        var rows = new List<SeatRow>();
        foreach (var s in seats)
        {
            var label = s.Seat is int n ? LmModule.SeatLabel(n) : "Seat ? (non-standard port)";
            (string Id, string Name, int? Seat, string? Ip)? folder = null;
            string? card = null; bool mine = false;
            if (s.State == "here")
            {
                // [2026-11-20 item 8] several cabs on one PC share an IP: match the seat first (IP and seat, then seat), and
                // the IP alone only when one folder uses it, so a seat never shows another cab's (stale) name or card.
                var sameIp = folders.Count(f => f.Ip is { Length: > 0 } && f.Ip == s.CabIp);
                folder = folders.Where(f => f.Seat == s.Seat && f.Ip is { Length: > 0 } && f.Ip == s.CabIp).Select(f => ((string, string, int?, string?)?)f).FirstOrDefault()
                    ?? folders.Where(f => f.Seat == s.Seat).Select(f => ((string, string, int?, string?)?)f).FirstOrDefault()
                    ?? (sameIp == 1 ? folders.Where(f => f.Ip == s.CabIp).Select(f => ((string, string, int?, string?)?)f).FirstOrDefault() : null);
                if (sameIp <= 1 && s.CabIp is { } ip && cardAt(ip) is { } cc && now - cc.At < CardFresh)
                {
                    mine = ownerCard == cc.CardId;
                    if (op) card = cardName(cc.CardId);
                }
            }
            else if (s.State == "free" && s.Seat is int fs)
                folder = folders.Where(f => f.Seat == fs).Select(f => ((string, string, int?, string?)?)f).FirstOrDefault();   // configured for this seat, not connected
            rows.Add(new SeatRow(s.Seat, label, s.State, s.Blocks, op ? folder?.Name : null, op ? folder?.Id : null, card, mine,
                op && s.State is "hub" or "held" or "elsewhere" ? s.Relay : null, s.SinceUtc));
        }
        return rows;
    }

    public static async Task<object> BuildAsync(ClientRuntime rt, ServerContext ctx, bool op, long? ownerCard, CancellationToken ct)
    {
        // this PC's cab folders and their seats (TERMINAL No.) and cab IPs (matched in memory only)
        var folders = new List<(string Id, string Name, int? Seat, string? Ip)>();
        var closed = new List<(int Seat, string? Ip)>();
        foreach (var g in rt.Games.List())
        {
            try
            {
                var st = rt.Games.State(g.Name); folders.Add((st.Id is { Length: > 0 } id ? id : g.Name, g.Name, st.Terminal, st.PcbIp));
                if (st.Running is null && st.Terminal is int t) closed.Add((t, st.PcbIp));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { folders.Add((g.Name, g.Name, null, null)); }
        }
        // [2026-11-20 item 8] a seat still held for a cab folder here whose game isn't running (and is quiet) is stale: free it
        // before drawing, so the map never shows a closed cab as Taken. Cabs on folders running right now are never touched.
        var running = folders.Where(f => f.Seat is int).Select(f => f.Seat!.Value).Except(closed.Select(c => c.Seat)).ToHashSet();
        try { rt.Lm.SweepClosedSeats(closed.Where(c => !running.Contains(c.Seat))); } catch (Exception ex) when (ex is not OperationCanceledException) { }
        var map = await rt.Lm.SeatMapAsync(ct);
        var rows = Rows(map.Seats, folders, ip => rt.Parity.CabCards.TryGetValue(ip, out var cc) ? cc : null, id => ctx.Cards.FindById(id)?.Name,
            op, ownerCard, DateTimeOffset.UtcNow);
        if (op)
            rows = rows.Select(r =>
            {
                var v = rt.Parity.Match.ForFolderId(r.CabId);
                if (v is null) return r;
                // [2026-11-22] the tile shows the server on its own line, so drop a stale "(server)" from the folder name
                var cab = r.Cab is null ? null : ClientCardSwitch.CabLabel(r.Cab, v.LiveLabel, ClientCardSwitch.ServerWords(rt));
                return r with { Cab = cab, Server = v.LiveLabel, ServerPending = v.Pending, ServerNext = v.Pending ? v.Label : null };
            }).ToList();
        return new
        {
            mode = map.Mode.ToString().ToLowerInvariant(), state = map.State.ToString().ToLowerInvariant(),
            lm = map.LmName, lmId = op ? map.LmId : null, shared = map.Shared, maxCabs = map.MaxCabs,
            hub = map.Mode == LmMode.Relay ? new { ok = map.HubOk, message = map.HubMessage } : null,
            seats = rows,
            cabs = op ? folders.Select(f => new CabSeat(f.Id, f.Name, f.Seat)).ToList() : null,
            canChange = op,
            matchSplitWarning = op ? rt.Parity.Match.SplitWarning() : null,
            // relay mode only: every public LM the hub listed (seats via Rows so IPs/codes never leave).
            hubLms = map.Mode == LmMode.Relay && map.HubLms is { Count: > 0 } list
                ? list.Select(l => new
                {
                    id = op ? l.Id : null, name = l.Name, description = l.Description, used = l.Used, free = l.Free,
                    maxCabs = l.MaxCabs, shared = l.Shared, isDefault = l.IsDefault, joined = l.Joined,
                    seats = Rows(l.Seats, l.Joined ? folders : Array.Empty<(string, string, int?, string?)>(), ip => rt.Parity.CabCards.TryGetValue(ip, out var cc) ? cc : null, id => ctx.Cards.FindById(id)?.Name, op, ownerCard, DateTimeOffset.UtcNow),
                }).ToList()
                : null,
        };
    }
}
