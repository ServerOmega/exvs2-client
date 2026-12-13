using System.Globalization;
using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Core.Config;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-19] Custom match rooms on the Custom rooms page, the web side of the matchmaker's shared room registry (`/tag/rooms`):
/// make a room, join one by code, list today's rooms, leave, and (room owner) close. Making or joining also picks the
/// room for the cab (RegisterRoom), like the old web page; the LM's own room search still works.
///
/// Only the signed-in card owner. The operator gets 403: rooms belong to a card. The card server adds the card's wire
/// pilot id and the tag secret; the page never sees either. Room codes go to the room's own members only (to share
/// them) and are never logged (masked "AB****") or written to the console. Behind <see cref="ClientSettings.CustomRooms"/>.
/// </summary>
public static class ClientRooms
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const int MaxNameBytes = 36, MaxMembers = 64;

    public sealed class CreateBody
    {
        public string? Name { get; set; }
        /// <summary>"private" (LM list) or "public" (the LM's single public slot).</summary>
        public string? Kind { get; set; }
        /// <summary>"solo", "team" or "mix".</summary>
        public string? Mode { get; set; }
        public uint? MemberLimit { get; set; }
        /// <summary>"HH:mm" on this PC's clock, today. Empty: now / the registry's daily reset.</summary>
        public string? Opens { get; set; }
        public string? Closes { get; set; }
        public uint? ClassMin { get; set; }
        public uint? ClassMax { get; set; }
        public uint? FesRule { get; set; }
        public uint? Comment { get; set; }
        public uint? WinRateLower { get; set; }
        public uint? WinRateUpper { get; set; }
        /// <summary>Unit setting rule shown on the LM. 0 = off (default), 1–3 = on.</summary>
        public uint? RuleType { get; set; }
        public uint? Timer { get; set; }
        public bool? RevengeFlag { get; set; }
        public bool? RandomStageOnly { get; set; }
    }
    public sealed class CodeBody { public string? Code { get; set; } }
    public sealed class RoomBody { public uint RoomId { get; set; } }
    /// <summary>[2026-12-08 presence] A public room picked from a player list: its id and the saved server whose list showed it.</summary>
    public sealed class PublicJoinBody { public long RoomId { get; set; } public string? Server { get; set; } }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        void On() { if (!rt.Settings.CustomRooms) throw new ApiException(404, "rooms_off", "Custom rooms are turned off on this Client (Settings)."); }
        OwnerSession Owner(HttpContext h) => sec.OwnerSession(h) ?? (sec.Operator(h)
            ? throw new ApiException(403, "owner_only", "Rooms belong to a card. Sign in with the card on My card.")
            : throw new ApiException(401, "signed_out", "Sign in with your card first."));
        var rooms = new Rooms(ctx.Cards, (IRoomRegistry)ctx.Rooms, ctx.Rooms as IRoomManager, () => DateTimeOffset.Now);

        app.MapGet("/rooms", (HttpContext h) =>
        {
            if (!rt.Settings.SetupComplete && WebSecurity.Loopback(h)) return Results.Redirect("/setup");
            return Results.Bytes(ClientWeb.Asset("rooms.html")!, "text/html; charset=utf-8");
        });
        app.MapGet("/rooms.js", () => ClientWeb.Static(ClientWeb.Asset("rooms.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/cardedit.js", () => ClientWeb.Static(ClientWeb.Asset("cardedit.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/card-pics.js", () => ClientWeb.Static(ClientWeb.Asset("card-pics.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/social.js", () => ClientWeb.Static(ClientWeb.Asset("social.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/api/card/rooms", async Task<IResult> (HttpContext h) =>
        {
            if (!rt.Settings.CustomRooms) return Results.Json(new { enabled = false }, Json);
            return Results.Json(await rooms.List(Owner(h), h.RequestAborted), Json);
        });
        app.MapPost("/api/card/rooms/create", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); var who = Owner(h);
            return Results.Json(await rooms.Create(who, await Body<CreateBody>(h), h.RequestAborted), Json);
        });
        app.MapPost("/api/card/rooms/join", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); var who = Owner(h);
            return Results.Json(await rooms.Join(who, (await Body<CodeBody>(h)).Code, h.RequestAborted), Json);
        });
        app.MapPost("/api/card/rooms/leave", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); var who = Owner(h);
            return Results.Json(await rooms.Leave(who, (await Body<RoomBody>(h)).RoomId, close: false, h.RequestAborted), Json);
        });
        app.MapPost("/api/card/rooms/close", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); var who = Owner(h);
            return Results.Json(await rooms.Leave(who, (await Body<RoomBody>(h)).RoomId, close: true, h.RequestAborted), Json);
        });
        // [2026-12-08 presence] today's public rooms on every saved server (each server's own GET /players list; no codes)
        app.MapGet("/api/rooms/public", async Task<IResult> (HttpContext h) =>
        {
            if (!rt.Settings.CustomRooms) return Results.Json(new { enabled = false, rooms = Array.Empty<object>() }, Json);
            if (sec.OwnerSession(h) is null && !sec.Operator(h)) throw new ApiException(401, "signed_out", "Sign in with your card first.");
            return Results.Json(new { enabled = true, rooms = (await PublicRooms(rt, h.RequestAborted)).Select(x => x.View()) }, Json);
        });
        // [2026-12-13 custom room players] The Players tab on the Custom rooms page: each saved server's player list (the same public
        // presence rows the Players page shows, with each player's custom room) plus that server's public and redacted private rooms.
        // Signed-in card only, like the rest of this page. No codes, ids of cards or addresses travel.
        app.MapGet("/api/rooms/players", async Task<IResult> (HttpContext h) =>
        {
            if (!rt.Settings.CustomRooms) return Results.Json(new { enabled = false, servers = Array.Empty<object>() }, Json);
            if (sec.OwnerSession(h) is null) throw new ApiException(401, "signed_out", "Sign in with your card first.");
            return Results.Json(new { enabled = true, servers = await RoomPlayerLists(rt, h.RequestAborted) }, Json);
        });
        app.MapPost("/api/card/rooms/join-public", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); var who = Owner(h);
            var b = await Body<PublicJoinBody>(h);
            if (b.RoomId is <= 0 or > int.MaxValue) throw new ApiException(400, "room", "Pick a room from the list.");
            // the room as its server lists it (public, class range); joined through this Client's own server, which forwards it
            var list = await PublicRooms(rt, h.RequestAborted);
            var hit = list.FirstOrDefault(x => x.Room.Id == b.RoomId && (b.Server is null || x.ServerId == b.Server))
                ?? throw new ApiException(404, "not_found", "That room isn't open any more.");
            return Results.Json(await rooms.JoinPublic(who, hit.Room, hit.ServerLabel, hit.Active, h.RequestAborted), Json);
        });
        app.MapPost("/api/card/rooms/select", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); var who = Owner(h);
            return Results.Json(await rooms.Select(who, (await Body<RoomBody>(h)).RoomId, h.RequestAborted), Json);
        });
    }

    /// <summary>[2026-12-08 presence] One public room and the saved server that listed it.</summary>
    public sealed record ListedRoom(Exvs2.CardServer.Local.Parity.PlayerRoom Room, string ServerId, string ServerLabel, bool Active)
    {
        /// <summary>[2026-12-08 private rooms] kind is "public" or "private"; a private room is a locked row (its id is a handle for
        /// the code prompt, never the code).</summary>
        public object View() => new
        {
            roomId = Room.Id, kind = Room.Kind == Exvs2.CardServer.Local.Parity.PlayerRoom.Private ? "private" : "public",
            name = Room.Name, mode = Room.Mode, members = Room.Members, limit = Room.Limit, home = Room.Home,
            classMin = Room.ClassMin, classMax = Room.ClassMax, open = Room.Open, server = ServerId, serverLabel = ServerLabel, active = Active,
        };
    }

    /// <summary>[2026-12-13 custom room players] Every saved server's player list, in parallel (3 s each), with the saved server's
    /// own name. A server that doesn't answer is listed with its state and no players.</summary>
    public static async Task<List<object>> RoomPlayerLists(ClientRuntime rt, CancellationToken ct)
    {
        var activeId = rt.Servers.FindByUrl(rt.Config.Config.Matchmaking.MatchUrl)?.Id;
        var servers = rt.Servers.List().Take(20).ToList();
        // no saved servers: the matchmaking server in use, if one is set
        var solo = servers.Count == 0 && !string.IsNullOrWhiteSpace(rt.Config.Config.Matchmaking.MatchUrl)
            ? new ServerBook.Entry { Id = "", Label = rt.Config.Config.Matchmaking.Label ?? "", MatchUrl = rt.Config.Config.Matchmaking.MatchUrl! } : null;
        if (solo is not null) { servers.Add(solo); activeId = ""; }
        var lists = await Task.WhenAll(servers.Select(async e =>
        {
            try { return await rt.Parity.Remote.FetchAsync(e.MatchUrl, privateRooms: true, publicRead: e.AutoListed && e.Id != activeId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        }));
        var outp = new List<object>();
        for (var i = 0; i < servers.Count; i++)
        {
            var e = servers[i]; var r = lists[i];
            outp.Add(new
            {
                id = e.Id, label = e.Label, active = e.Id == activeId, state = r?.State ?? "unreachable",
                players = r?.Players ?? Array.Empty<Exvs2.CardServer.Local.Parity.PlayerRow>(),
                publicRooms = r?.PublicRooms ?? Array.Empty<Exvs2.CardServer.Local.Parity.PlayerRoom>(),
                privateRooms = r?.PrivateRooms ?? Array.Empty<Exvs2.CardServer.Local.Parity.PlayerRoom>(),
            });
        }
        return outp;
    }

    /// <summary>[2026-12-08 presence] Public rooms from every saved server's player list, in parallel (3 s each). A room shows once,
    /// under the server that keeps it; servers that don't answer or are older simply add none.</summary>
    public static async Task<List<ListedRoom>> PublicRooms(ClientRuntime rt, CancellationToken ct)
    {
        var activeId = rt.Servers.FindByUrl(rt.Config.Config.Matchmaking.MatchUrl)?.Id;
        var servers = rt.Servers.List().Take(20).ToList();
        var lists = await Task.WhenAll(servers.Select(async e =>
        {
            try { return (e, r: await rt.Parity.Remote.FetchAsync(e.MatchUrl, ct)); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return (e, r: (Exvs2.CardServer.Local.Parity.RemotePlayers?)null); }
        }));
        var seen = new HashSet<(string?, long?)>();
        var outp = new List<ListedRoom>();
        foreach (var (e, r) in lists)
            foreach (var room in r?.PublicRooms ?? Array.Empty<Exvs2.CardServer.Local.Parity.PlayerRoom>())
                if (seen.Add((room.Home ?? e.Id, room.Id))) outp.Add(new ListedRoom(room, e.Id, e.Label, e.Id == activeId));
        // [2026-12-08 private rooms] redacted private rooms after the public ones (older matchmakers send none)
        foreach (var (e, r) in lists)
            foreach (var room in r?.PrivateRooms ?? Array.Empty<Exvs2.CardServer.Local.Parity.PlayerRoom>())
                if (seen.Add((room.Home ?? e.Id, room.Id))) outp.Add(new ListedRoom(room, e.Id, e.Label, e.Id == activeId));
        return outp;
    }

    private static async Task<T> Body<T>(HttpContext h) where T : new()
    {
        try { return await JsonSerializer.DeserializeAsync<T>(h.Request.Body, Json, h.RequestAborted) ?? new T(); }
        catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
    }

    /// <summary>The logic, without HTTP (tests).</summary>
    public sealed class Rooms(CardStore cards, IRoomRegistry registry, IRoomManager? manager, Func<DateTimeOffset> now)
    {
        private CardRecord Card(OwnerSession s) => cards.FindById(s.CardId) ?? throw new ApiException(404, "card_gone", "This card is no longer on this server.");
        private ApiException RegistryDown(string msg) => HookReject.Remembered is { Length: > 0 } hook
            ? new ApiException(403, "hook_required", hook)
            : registry is LiveMatchmaking l && l.TagSecretRejected
            ? new ApiException(502, "tag_secret_rejected", l.RejectionMessage) : new ApiException(502, "registry_down", msg);
        private IRoomManager M => registry.Configured && manager is not null ? manager
            : throw new ApiException(503, "no_registry", MatchmakingCarryover.NoDefaultServer);

        public async Task<object> List(OwnerSession s, CancellationToken ct)
        {
            var c = Card(s);
            if (!registry.Configured) return new { enabled = true, configured = false, message = MatchmakingCarryover.NoDefaultServer, rooms = Array.Empty<object>(), selectedRoomId = c.SelectedRoomId };
            var list = await registry.RoomsFor(c.PilotId, ct);
            if (list is null)
            {
                var hook = HookReject.Remembered;
                var key = registry is LiveMatchmaking live && live.TagSecretRejected;
                return new { enabled = true, configured = true, down = true, rejected = hook is { Length: > 0 } || key, rejectedMessage = hook is { Length: > 0 } ? hook : key ? ((LiveMatchmaking)registry).RejectionMessage : null, rooms = Array.Empty<object>(), selectedRoomId = c.SelectedRoomId };
            }
            var t = now();
            return new
            {
                enabled = true, configured = true, down = false, selectedRoomId = c.SelectedRoomId,
                rooms = list.Select(r => View(r, c, t)).ToList(),
            };
        }

        public static object View(RoomInfo r, CardRecord c, DateTimeOffset t) => new
        {
            roomId = r.RoomId, code = r.Code, name = r.Name,
            kind = r.TagType == 4 ? "public" : "private", mode = r.MatchingType == 2 ? "team" : r.MatchingType == 3 ? "mix" : "solo",
            opensAt = r.Start, closesAt = r.End, open = t >= r.Start && t < r.End,
            members = r.MemberCount, memberLimit = r.MemberLimit, memberNames = r.MemberNames,
            owner = r.OwnerPilotId != 0 && r.OwnerPilotId == c.PilotId, ownerName = r.OwnerName,
            classMin = r.ClassIdMin, classMax = r.ClassIdMax, fesRule = r.FesRuleType, comment = r.Comment,
            ruleType = r.RuleType, timer = r.Timer, revengeFlag = r.RevengeFlag, randomStageOnly = r.RandomStageOnly,
            winRateMin = r.WinRateMin, winRateMax = r.WinRateMax,
            selected = c.SelectedRoomId == r.RoomId,
            home = r.HomeServer.Length > 0 ? r.HomeServer : null,   // [2026-11-23 room federation] the server that hosts its matches
        };

        public async Task<object> Create(OwnerSession s, CreateBody b, CancellationToken ct)
        {
            var c = Card(s);
            var name = (b.Name ?? "").Trim();
            if (name.Length == 0) name = (c.Name.Length > 0 ? c.Name : "Pilot") + "'s room";
            if (System.Text.Encoding.UTF8.GetByteCount(name) > MaxNameBytes) throw new ApiException(400, "name", $"Room names are up to {MaxNameBytes} bytes (about 12 Japanese or 36 English characters).");
            if (name.Any(char.IsControl)) throw new ApiException(400, "name", "Room names can't have control characters.");
            uint tag = (b.Kind ?? "private").ToLowerInvariant() switch { "private" => 2, "public" => 4, _ => throw new ApiException(400, "kind", "Kind is private or public.") };
            uint mode = (b.Mode ?? "solo").ToLowerInvariant() switch { "solo" => 1, "team" => 2, "mix" => 3, _ => throw new ApiException(400, "mode", "Mode is solo, team or mix.") };
            var limit = b.MemberLimit ?? 32;
            if (limit is < 2 or > MaxMembers) throw new ApiException(400, "limit", $"Max players is 2-{MaxMembers}.");
            uint cmin = b.ClassMin ?? 1, cmax = b.ClassMax ?? 4;
            if (cmin is < 1 or > 4 || cmax is < 1 or > 4 || cmin > cmax) throw new ApiException(400, "class", "Class range is 1 (Pilot) to 4 (Extreme), from ≤ to.");
            var fes = b.FesRule ?? 0; var comment = b.Comment ?? 0;
            if (!FesOk(fes) || comment > 11) throw new ApiException(400, "range", "Fes rule and comment must be one of the named presets.");
            uint wLow = b.WinRateLower ?? 0, wHigh = b.WinRateUpper ?? 100;
            if (wLow > 100 || wHigh > 100 || wLow > wHigh) throw new ApiException(400, "winrate", "Win rate is 0–100, from ≤ to.");
            uint rule = b.RuleType ?? 0; if (rule > 3) throw new ApiException(400, "rule", "Unit setting rule is 0 (off) to 3.");
            uint timer = b.Timer ?? 0; if (timer > 999) throw new ApiException(400, "timer", "Battle timer is 0–999 seconds.");
            var t = now();
            var start = Clock(b.Opens, t, "Opens");
            var end = Clock(b.Closes, t, "Closes");
            if (start is { } st && end is { } en && en <= st) throw new ApiException(400, "times", "Closes must be after opens.");
            if (end is { } e2 && e2 <= t) throw new ApiException(400, "times", "Closes is already past.");
            var r = await M.Create(c.PilotId, c.Name, new RoomCreate(name, tag, mode, limit, RuleType: rule, FesRuleType: fes, Comment: comment,
                ClassIdMin: cmin, ClassIdMax: cmax, WinRateLower: wLow, WinRateUpper: wHigh,
                StartUtc: start?.ToUniversalTime(), EndUtc: end?.ToUniversalTime(), Timer: timer,
                RevengeFlag: b.RevengeFlag ?? false, RandomStageOnly: b.RandomStageOnly ?? false), ct);
            Throw(r);
            if (r.Room is null)
                throw new ApiException(502, "room_unreadable", "The matchmaker accepted the room, but this Client couldn't read the reply. Refresh Today's rooms; the room may already be there.");
            cards.Audit("owner", "room.create", c.CardId, $"room {r.Room.RoomId} made");
            var picked = await TryPick(c, r.Room.RoomId, ct);
            return new { ok = true, room = View(r.Room, Card(s), now()), picked };
        }

        public async Task<object> Join(OwnerSession s, string? rawCode, CancellationToken ct)
        {
            var c = Card(s);
            var code = RoomCodes.Normalize(rawCode) ?? throw new ApiException(400, "code", "Type the room code (6 letters or digits; a dash is fine).");
            // class range: the game itself never checks it, the old card server did before joining
            var look = await M.Lookup(code, ct);
            if (look.Status == RoomStatus.NotFound)
                throw new ApiException(404, "not_found", code.Length == 6
                    ? "No open room with that code today."
                    : "Room codes are six letters or digits (a dash is fine). That doesn't look like a room code.");
            Throw(look);
            if (look.Room is { } lr)
            {
                var p = c.Profile;
                uint cls = lr.MatchingType == 2 ? p.ClassIdTeam : Math.Max(p.ClassIdSolo, lr.MatchingType == 3 ? p.ClassIdTeam : 0u);
                if (cls == 0) cls = 1;
                if (cls < lr.ClassIdMin || cls > lr.ClassIdMax) throw new ApiException(403, "class_range", $"This room is for class {lr.ClassIdMin}-{lr.ClassIdMax}; your card is class {cls}.");
            }
            var r = await M.Join(code, c.PilotId, c.Name, ct);
            Throw(r);
            cards.Audit("owner", "room.join", c.CardId, $"joined room {r.Room?.RoomId}");
            var id = r.Room?.RoomId ?? look.Room?.RoomId;
            var picked = id is { } rid && await TryPick(c, rid, ct);
            return new { ok = true, room = r.Room is null ? null : View(r.Room, Card(s), now()), picked };
        }

        /// <summary>[2026-12-08 presence] Join a public room from the player list, through this Client's own server (which forwards it
        /// to the room's home when the two are linked), then pick it for the cab like a code join.</summary>
        public async Task<object> JoinPublic(OwnerSession s, Exvs2.CardServer.Local.Parity.PlayerRoom room, string serverLabel, bool onActive, CancellationToken ct)
        {
            var c = Card(s);
            if (room.ClassMin is uint lo && room.ClassMax is uint hi)
            {
                var p = c.Profile;
                uint cls = room.Mode == "team" ? p.ClassIdTeam : Math.Max(p.ClassIdSolo, room.Mode == "mix" ? p.ClassIdTeam : 0u);
                if (cls == 0) cls = 1;
                if (cls < lo || cls > hi) throw new ApiException(403, "class_range", $"This room is for class {lo}-{hi}; your card is class {cls}.");
            }
            var r = await M.JoinPublic(room.Id!.Value, c.PilotId, c.Name, ct);
            if (r.Status == RoomStatus.Unsupported)
                throw new ApiException(409, "unsupported", onActive
                    ? "Your server is too old to join rooms from the list. Ask the room's owner for its code."
                    : $"Your server can't join that room from the list. Switch to {serverLabel} in Players › Server, or ask for the room's code.");
            if (r.Status == RoomStatus.NotFound && !onActive)
                throw new ApiException(404, "other_server", $"That room is on {serverLabel}, which your server isn't linked with. Switch to {serverLabel} to join it.");
            Throw(r);
            cards.Audit("owner", "room.join", c.CardId, $"joined public room {r.Room?.RoomId}");
            var id = r.Room?.RoomId ?? (uint)room.Id!.Value;
            var picked = await TryPick(c, id, ct);
            return new { ok = true, room = r.Room is null ? null : View(r.Room, Card(s), now()), picked };
        }

        /// <summary>Leave (or, owner, close) a room the card is in. The page sends the room id; the code comes from the
        /// registry's own list, so it never has to round-trip through the browser.</summary>
        public async Task<object> Leave(OwnerSession s, uint roomId, bool close, CancellationToken ct)
        {
            var c = Card(s);
            var mine = await registry.RoomsFor(c.PilotId, ct) ?? throw RegistryDown("The matchmaker's room registry did not answer.");
            var room = mine.FirstOrDefault(x => x.RoomId == roomId) ?? throw new ApiException(404, "not_member", "You're not in that room (it may have closed).");
            if (close && room.OwnerPilotId != 0 && room.OwnerPilotId != c.PilotId) throw new ApiException(403, "not_owner", "Only the room's owner can close it.");
            var r = close ? await M.Close(room.Code, c.PilotId, ct) : await M.Leave(room.Code, c.PilotId, ct);
            Throw(r);
            if (c.SelectedRoomId == roomId) cards.Update(c.CardId, x => { x.SelectedRoomId = null; x.SelectedRoomAt = null; return true; });
            cards.Audit("owner", close ? "room.close" : "room.leave", c.CardId, $"room {roomId} {(close ? "closed" : "left")}");
            return new { ok = true };
        }

        public async Task<object> Select(OwnerSession s, uint roomId, CancellationToken ct)
        {
            var c = Card(s);
            if (!registry.Configured) throw new ApiException(503, "no_registry", MatchmakingCarryover.NoDefaultServer);
            if (!await TryPick(c, roomId, ct)) throw new ApiException(409, "not_a_member", "That room isn't open for this card yet (join it first), or the registry is down.");
            return new { ok = true, selectedRoomId = roomId };
        }

        private async Task<bool> TryPick(CardRecord c, uint roomId, CancellationToken ct)
        {
            if (!await registry.Register(c.PilotId, roomId, ct)) return false;
            cards.Update(c.CardId, x => { x.SelectedRoomId = roomId; x.SelectedRoomAt = DateTimeOffset.UtcNow; return true; });
            return true;
        }

        private void Throw(RoomOutcome r)
        {
            if (r.Ok) return;
            throw r.Status switch
            {
                RoomStatus.Down => RegistryDown("The matchmaker's room registry did not answer (or the matchmaker is too old for custom rooms)."),
                RoomStatus.NotFound => new ApiException(404, "not_found", "No open room with that code today."),
                RoomStatus.Full => new ApiException(409, "full", "That room is full."),
                RoomStatus.NotMember => new ApiException(409, "not_member", "You're not in that room."),
                RoomStatus.TooManyRooms => new ApiException(409, "too_many", "You have made too many rooms today."),
                RoomStatus.NotOwner => new ApiException(403, "not_owner", "Only the room's owner can do that."),
                RoomStatus.NotAllowed => new ApiException(403, "not_allowed", "This card can't join that room."),
                RoomStatus.HomeUnreachable => new ApiException(503, "home_down", string.IsNullOrWhiteSpace(r.Error)
                    ? "The server that keeps this room did not answer. Try again in a minute." : r.Error),
                _ => new ApiException(400, "invalid", string.IsNullOrWhiteSpace(r.Error) ? "The registry refused those room settings." : r.Error),
            };
        }

        /// <summary>"HH:mm" today on this PC's clock; null when empty.</summary>
        static bool FesOk(uint n) => n is 0 or (>= 1 and <= 7) or (>= 10 and <= 14) or (>= 20 and <= 24);

        public static DateTimeOffset? Clock(string? hhmm, DateTimeOffset today, string what)
        {
            if (string.IsNullOrWhiteSpace(hhmm)) return null;
            if (!TimeOnly.TryParseExact(hhmm.Trim(), new[] { "H:mm", "HH:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                throw new ApiException(400, "times", $"{what}: use HH:mm (24-hour), for example 21:30.");
            var local = new DateTimeOffset(today.Date + t.ToTimeSpan(), today.Offset);
            return local;
        }
    }
}
