using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-19] Friends on My card: friends, requests (received / sent) and blocked players, by Friend ID (the card's
/// wire pilot id, the same id the game sends in a results-screen friend request). The list lives on the matchmaker
/// (`/tag/friends`) so it works across Clients; the game keeps no friend list on the card. Blocking also writes the
/// card's own NG list (LoadCard partner_recruit_am_id_nglist), which the cab uses on the next insert.
///
/// Only the signed-in card owner; the operator gets 403. Behind <see cref="ClientSettings.Friends"/>.
/// </summary>
public static class ClientFriends
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed class RequestBody { public string? FriendId { get; set; } }
    public const string PartnerLocalOnlyMessage = "Play together can only be started or stopped on the PC running the Client.";
    public sealed class PartnerBody { public uint Partner { get; set; } }
    public sealed class ActBody { public string? Op { get; set; } public List<uint>? PilotIds { get; set; } public bool DeleteTagTeams { get; set; } }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        void On() { if (!rt.Settings.Friends) throw new ApiException(404, "friends_off", "Friends are turned off on this Client (Settings)."); }
        OwnerSession Owner(HttpContext h) => sec.OwnerSession(h) ?? (sec.Operator(h)
            ? throw new ApiException(403, "owner_only", "Friends belong to a card. Sign in with the card on My card.")
            : throw new ApiException(401, "signed_out", "Sign in with your card first."));
        var f = new Friends(ctx.Cards, ctx.Rooms, ctx.Rooms as IFriendsRegistry, pilot => rt.Parity.Room.Snapshots.KeyByPilot(pilot));
        f.TeamsSync = async (cardId, ct) =>
        {
            if (rt.TeamSync is not { } sync) return;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(3000);
            try { await sync(new[] { cardId }, cts.Token); } catch (OperationCanceledException) { }
        };
        f.Snippets = items => FriendSnippets.Collect(rt, ctx, items.Select(e => e.PilotId));
        f.SnippetsAsync = (items, ct) => FriendSnippets.CollectAsync(rt, ctx, items, ct);

        app.MapGet("/friends", (HttpContext h) =>
        {
            if (!rt.Settings.SetupComplete && WebSecurity.Loopback(h)) return Results.Redirect("/setup");
            return Results.Bytes(ClientWeb.Asset("friends.html")!, "text/html; charset=utf-8");
        });
        app.MapGet("/friends.css", () => ClientWeb.Static(ClientWeb.Asset("friends.css"), "text/css; charset=utf-8"));
        app.MapGet("/partner.js", () => ClientWeb.Static(ClientWeb.Asset("partner.js"), "text/javascript; charset=utf-8"));

        app.MapGet("/api/card/friends", async Task<IResult> (HttpContext h, string? tab, string? q, int? page) =>
        {
            h.Response.Headers.CacheControl = "private, no-store";
            if (!rt.Settings.Friends) return Results.Json(new { enabled = false }, Json);
            var who = Owner(h);
            var generation = (ctx.Rooms as LiveMatchmaking)?.Generation;
            var result = await f.List(who, tab, q, page ?? 1, h.RequestAborted);
            if (sec.OwnerSession(h)?.CardId != who.CardId) throw new ApiException(401, "signed_out", "Sign in with your card first.");
            if ((ctx.Rooms as LiveMatchmaking)?.Generation != generation)
                throw new ApiException(409, "friends-registry-changed", "The active friends server changed. Refresh the list.");
            return result is CachedList cached
                ? Results.Json(cached.Body, Json, statusCode: cached.Status)
                : Results.Json(result, Json);
        });
        app.MapPost("/api/card/friends/request", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); var who = Owner(h);
            return Results.Json(await f.Request(who, (await Body<RequestBody>(h)).FriendId, h.RequestAborted), Json);
        });
        // [2026-12-14] cross-server friends: "Move my friends list to this server"
        app.MapPost("/api/card/friends/home", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); var who = Owner(h);
            return Results.Json(await f.MoveHome(who, h.RequestAborted), Json);
        });
        // [2026-12-16 partner store] Play together (Route Battle) with a friend at another home, or Find a Partner (partner 0).
        // Reconfigures this PC's built-in LM and may restart its cab on another seat, so only the operator on this PC may use it.
        void LocalOperator(HttpContext h)
        {
            if (!WebSecurity.Loopback(h)) throw new ApiException(403, "local_only", PartnerLocalOnlyMessage);
            if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password.");
        }
        app.MapGet("/api/card/partner", (HttpContext h) => { LocalOperator(h); Owner(h); h.Response.Headers.CacheControl = "private, no-store"; return Results.Json(rt.Partner.Status(), Json); });
        app.MapPost("/api/card/partner/start", async Task<IResult> (HttpContext h) =>
        {
            LocalOperator(h); Write(h); var who = Owner(h);
            var c = ctx.Cards.FindById(who.CardId) ?? throw new ApiException(401, "signed_out", "Sign in with your card first.");
            if (c.PilotId == 0) throw new ApiException(400, "no_pilot", "Play one game with this card first.");
            var b = await Body<PartnerBody>(h);
            if (b.Partner == c.PilotId) throw new ApiException(400, "self", "That's your own Friend ID.");
            return Results.Json(rt.Partner.Start(c.CardId, c.PilotId, b.Partner), Json);
        });
        app.MapPost("/api/card/partner/stop", async Task<IResult> (HttpContext h) =>
        {
            LocalOperator(h); Write(h); Owner(h);
            return Results.Json(await rt.Partner.StopAsync(), Json);
        });
        app.MapPost("/api/card/friends/act", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); var who = Owner(h);
            var b = await Body<ActBody>(h);
            return Results.Json(await f.Act(who, b.Op, b.PilotIds, b.DeleteTagTeams, h.RequestAborted), Json);
        });
    }

    private static async Task<T> Body<T>(HttpContext h) where T : new()
    {
        try { return await JsonSerializer.DeserializeAsync<T>(h.Request.Body, Json, h.RequestAborted) ?? new T(); }
        catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
    }

    public static string Say(FriendResult r) => r switch
    {
        FriendResult.Sent => "Request sent. You become friends when they accept (or send you one).",
        FriendResult.AlreadyPending => "You already sent them a request.",
        FriendResult.BecameFriends => "You're friends now (they had asked you too).",
        FriendResult.AlreadyFriends => "You're already friends.",
        FriendResult.Accepted => "Accepted.",
        FriendResult.Removed => "Removed.",
        FriendResult.NotFound => "Nothing to change for that player.",
        FriendResult.Blocked => "Blocked. You won't be matched with them.",
        FriendResult.AlreadyBlocked => "Already blocked.",
        FriendResult.Unblocked => "Unblocked.",
        FriendResult.RefusedBlocked => "That player has blocked you.",
        FriendResult.RefusedYouBlocked => "You blocked that player. Unblock them first.",
        FriendResult.RefusedSelf => "That's your own Friend ID.",
        FriendResult.RefusedLimit => "The friend or request limit is reached.",
        FriendResult.Disabled => "Friends are turned off on the matchmaker.",
        FriendResult.Down => "The matchmaker didn't answer. Try again in a moment.",
        FriendResult.PilotClaimed => "This card is already claimed on the matchmaker. If it is held by an older shared key, ask the operator to release it, or sign in again if they have turned takeover on. If it is held by another Client, this cab may be using a shared card.ini — this Client gives each cab its own card without changing the folder file; local stats can be copied and the public board row stays with the existing claim.",
        _ => "The matchmaker refused that.",
    };

    /// <summary>The logic, without HTTP (tests).</summary>
    /// <param name="keyOfPilot">[2026-11-23] Profile key of a pilot that isn't a card here (the remembered room views); null = none.</param>
    public sealed class Friends(CardStore cards, IRoomRegistry registry, IFriendsRegistry? reg, Func<uint, string?>? keyOfPilot = null)
    {
        /// <summary>[2026-11-24] Optional public flair (favorite suit, class, rates) for each friend; tests leave this null.</summary>
        public Func<IReadOnlyList<FriendEntry>, IReadOnlyDictionary<uint, FriendSnippets.Public>>? Snippets { get; set; }
        /// <summary>[2026-12-04] Async enrichment (player list and shared profiles). Used in the web host; tests may leave this null.</summary>
        public Func<IReadOnlyList<FriendEntry>, CancellationToken, Task<IReadOnlyDictionary<uint, FriendSnippets.Public>>>? SnippetsAsync { get; set; }
        private Core.Stats.PlayerProfiles Index => Core.Stats.PlayerProfiles.For(cards.Database);
        /// <summary>[2026-11-23] The friend's profile key: their card here, else what the matchmaker sent, else a remembered room.</summary>
        private string? KeyOf(FriendEntry e)
        {
            if (Index.CardOfPilot(e.PilotId) is { } local && Index.KeyOfCard(local.CardId) is { } k) return k;
            return e.ProfileKey ?? keyOfPilot?.Invoke(e.PilotId);
        }
        /// <summary>[2026-12-09 auto team sync] Called after a friend became a friend while this card is out of a cab: the new online
        /// tag team goes onto the card at once. (A card that is in a cab gets it when the session ends or at the next card read.)</summary>
        public Func<long, CancellationToken, Task>? TeamsSync { get; set; }
        private CardRecord Card(OwnerSession s) => cards.FindById(s.CardId) ?? throw new ApiException(404, "card_gone", "This card is no longer on this server.");
        // [2026-11-22] 401/403 from /tag = wrong or missing tag secret, not "didn't answer"
        private bool HookRefused => HookReject.Remembered is { Length: > 0 };
        private bool Rejected => HookRefused || registry is LiveMatchmaking l && l.TagSecretRejected;
        private string RejectedText => HookReject.Remembered is { Length: > 0 } hook ? hook
            : registry is LiveMatchmaking l ? l.RejectionMessage : TagAuthWatch.Message;
        private ApiException Down() => HookRefused ? new ApiException(403, "hook_required", RejectedText)
            : Rejected ? new ApiException(502, "tag_secret_rejected", RejectedText) : new ApiException(502, "registry_down", Say(FriendResult.Down));
        private IFriendsRegistry R => registry.Configured && reg is not null ? reg
            : throw new ApiException(503, "no_registry", "Friends need a matchmaker (Servers). This Client has none.");

        private static async Task<T> FromRegistry<T>(Task<T> call)
        {
            try { return await call; }
            catch (FriendRegistryException ex) { throw new ApiException(ex.Status, ex.Code, ex.Message); }
        }

        public async Task<object> List(OwnerSession s, string? tab, string? q, int page, CancellationToken ct)
        {
            var c = Card(s);
            tab = (tab ?? "friends").ToLowerInvariant();
            if (!FriendOps.Tabs.Contains(tab)) throw new ApiException(400, "tab", "Tab is friends, incoming, outgoing, requests or blocked.");
            var mine = new { friendId = c.PilotId, name = c.Name, ngCount = CardNgList.Get(c).Count, inCab = cards.ActiveCabinet(c.CardId) is not null };
            if (!registry.Configured || reg is null) return new { enabled = true, configured = false, me = mine };
            var capabilities = await reg.Capabilities(ct);
            var shared = capabilities?.SharedAuthority == true;
            if (!shared) await ReportLocalNames(reg, ct);
            FriendPage? p;
            try { p = await reg.Friends(c.PilotId, tab, q, Math.Max(1, page), 25, ct); }
            catch (FriendRegistryException ex) when (shared && ex.CachedRead is { })
            {
                var cached = ex.CachedRead;
                return new CachedList(ex.Status, new
                {
                    ok = false, enabled = true, configured = true, down = true,
                    error = ex.Code, message = ex.Message, stale = true, readOnly = true,
                    cachedAtUtc = cached.CachedAtUtc, cacheAgeSeconds = cached.AgeSeconds, cacheMaxAgeSeconds = cached.MaxAgeSeconds,
                    cachedFor = new { pilotId = c.PilotId, tab, page = Math.Max(1, page), pageSize = 25, q = (q ?? "").Trim(), sort = "", dir = "" },
                    me = mine, cachedPage = Page(cached.Page, null),
                });
            }
            catch (FriendRegistryException ex) { throw new ApiException(ex.Status, ex.Code, ex.Message); }
            if (p is null) return new { enabled = true, configured = true, down = true, rejected = Rejected, rejectedMessage = Rejected ? RejectedText : null, me = mine };
            if (shared) await ReportLocalNames(reg, ct);
            // keep the card's NG list in step with the registry's block list (what the cab reads on the next insert)
            if (cards.ActiveCabinet(c.CardId) is null && await FromRegistry(reg.BlockedIds(c.PilotId, CardNgList.Max, ct)) is { } ng) cards.Update(c.CardId, x => CardNgList.Set(x, ng));
            p = p with { Items = p.Items.Select(e => e with { Name = ResolveName(e), ProfileKey = KeyOf(e) }).ToList() };
            IReadOnlyDictionary<uint, FriendSnippets.Public>? extras = null;
            try { extras = SnippetsAsync is not null ? await SnippetsAsync(p.Items, ct) : Snippets?.Invoke(p.Items); }
            catch (Exception) { /* a missed snippet must not fail the friends list */ }
            return new { enabled = true, configured = true, down = false, capabilities, me = new { friendId = c.PilotId, name = c.Name, ngCount = CardNgList.Get(Card(s)).Count, inCab = cards.ActiveCabinet(c.CardId) is not null }, page = Page(p, extras) };
        }

        public async Task<object> Request(OwnerSession s, string? friendId, CancellationToken ct)
        {
            var c = Card(s);
            var id = ParseId(friendId);
            if (id == c.PilotId) throw new ApiException(400, "self", "That's your own Friend ID.");
            var r = await FromRegistry(R.Request(c.PilotId, c.Name, id, "web", ct));
            if (r.Result == FriendResult.Down) throw Down();
            if (r.Ok)
            {
                cards.Audit("owner", "friend.request", c.CardId, "friend request sent");
                await ReportName(R, id, ct);
                if (r.Result == FriendResult.BecameFriends && TeamsSync is { } ts && cards.ActiveCabinet(c.CardId) is null) await ts(c.CardId, ct);
            }
            return new { ok = r.Ok, result = r.Result.ToString(), message = Say(r.Result) };
        }

        /// <summary>[2026-12-14] Make the active matchmaker this card's friends server (its old server hands the list over).</summary>
        public async Task<object> MoveHome(OwnerSession s, CancellationToken ct)
        {
            var c = Card(s);
            var caps = await R.Capabilities(ct);
            if (caps is not { CrossServer: true, ServerId: { } serverId })
                throw new ApiException(400, "friends-cross-server-off", "This server doesn't share friends with other servers.");
            var r = await FromRegistry(R.SetHome(c.PilotId, serverId, ct));
            if (r is null) throw Down();
            cards.Audit("owner", "friend.home", c.CardId, r.Moved ? "friends list moved" : "friends list already here");
            return new { ok = r.Ok, moved = r.Moved, merged = r.Merged, server = r.ServerName ?? caps.ServerName, message = r.Message };
        }

        public async Task<object> Act(OwnerSession s, string? op, List<uint>? ids, bool deleteTagTeams, CancellationToken ct)
        {
            var c = Card(s);
            op = (op ?? "").ToLowerInvariant();
            if (!FriendOps.Bulk.Contains(op)) throw new ApiException(400, "op", "Action is accept, decline, remove, block or unblock.");
            var list = (ids ?? new()).Where(x => x != 0 && x != c.PilotId).Distinct().ToList();
            if (list.Count == 0) throw new ApiException(400, "ids", "Pick at least one player.");
            if (list.Count > FriendOps.MaxBulk) throw new ApiException(400, "ids", $"Up to {FriendOps.MaxBulk} players at a time.");
            var results = await FromRegistry(R.Act(op, c.PilotId, c.Name, list, deleteTagTeams, "web", ct));
            if (results.Count > 0 && results.All(r => r.Result == FriendResult.Down)) throw Down();
            // the card's own NG list follows at once (the cab reads it on the next insert); while the card is in a cab
            // it's left alone and the next friends-page visit brings it in step with the registry
            var free = cards.ActiveCabinet(c.CardId) is null;
            if (!free) { }
            else if (op == "block") cards.Update(c.CardId, x => results.Where(r => r.Ok).Aggregate(false, (ch, r) => CardNgList.Add(x, r.PilotId) | ch));
            else if (op == "unblock") cards.Update(c.CardId, x => results.Where(r => r.Ok).Aggregate(false, (ch, r) => CardNgList.Remove(x, r.PilotId) | ch));
            if (free && deleteTagTeams && op is "remove" or "block")
                cards.Update(c.CardId, x => ClientTeams.DropPartners(x, results.Where(r => r.Ok).Select(r => r.PilotId).ToHashSet()));
            cards.Audit("owner", "friend." + op, c.CardId, $"{results.Count(r => r.Ok)} player(s)");
            if (free && op == "accept" && results.Any(r => r.Ok) && TeamsSync is { } teamsSync) await teamsSync(c.CardId, ct);
            return new { ok = results.All(r => r.Ok), results = results.Select(r => new { friendId = r.PilotId, ok = r.Ok, result = r.Result.ToString(), message = Say(r.Result) }) };
        }

        private string ResolveName(FriendEntry e)
        {
            if (Index.CardOfPilot(e.PilotId) is { } local && !string.IsNullOrWhiteSpace(local.Name)) return local.Name.Trim();
            return FriendOps.DisplayName(e.PilotId, e.Name);
        }

        /// <summary>
        /// Reuse the matchmaker's name store (POST /tag/names, the 2026-11-15 friends fix): report every local
        /// card's current name so the Friends page can show partners who also live on this Client.
        /// </summary>
        private async Task ReportLocalNames(IFriendsRegistry r, CancellationToken ct)
        {
            try
            {
                foreach (var x in cards.List(null, 1, 200).Items)
                    if (x.PilotId != 0 && !string.IsNullOrWhiteSpace(x.Name))
                        await r.UpdateName(x.PilotId, x.Name, ct);
            }
            catch (Exception) { /* a missed name report must not fail the page */ }
        }

        private async Task ReportName(IFriendsRegistry r, uint pilotId, CancellationToken ct)
        {
            try
            {
                if (cards.FindByPilot(pilotId) is { } local && !string.IsNullOrWhiteSpace(local.Name))
                    await r.UpdateName(pilotId, local.Name, ct);
            }
            catch (Exception) { }
        }

        private static object Page(FriendPage p, IReadOnlyDictionary<uint, FriendSnippets.Public>? extras) => new
        {
            tab = p.Tab, page = p.Page, pageSize = p.PageSize, total = p.Total, totalPages = p.TotalPages,
            items = p.Items.Select(e => Row(e, extras)).ToList(),
            counts = p.Counts,
        };

        private static object Row(FriendEntry e, IReadOnlyDictionary<uint, FriendSnippets.Public>? extras)
        {
            FriendSnippets.Public? s = null;
            extras?.TryGetValue(e.PilotId, out s);
            return new
            {
                pilotId = e.PilotId, name = e.Name, kind = e.Kind, added = e.Added, lastPlayed = e.LastPlayed,
                hasTagTeam = e.HasTagTeam, profileKey = e.ProfileKey,
                favMsId = s?.FavMsId is > 0 ? s.FavMsId : e.FavMsId,
                favName = s?.FavMsId is > 0 ? s.FavName : (string.IsNullOrWhiteSpace(e.FavName) ? s?.FavName : e.FavName),
                classId = s?.ClassId is > 0 ? s.ClassId : e.ClassId,
                grade = s?.ClassId is > 0 ? s.Grade : e.Grade,
                level = s?.Level, prestige = s?.Prestige, winRate = s?.WinRate, wins = s?.Wins, losses = s?.Losses,
                matches = s?.Matches, badgeId = s?.BadgeId ?? 0, title = s?.Title, profileSource = s?.Source,
                home = e.Home, presence = e.Presence, delivery = e.Delivery,
            };
        }

        public static uint ParseId(string? s)
        {
            var t = new string((s ?? "").Where(char.IsAsciiDigit).ToArray());
            if (t.Length is 0 or > 10 || !uint.TryParse(t, out var id) || id == 0) throw new ApiException(400, "friend_id", "Type their Friend ID (the number on their My card).");
            return id;
        }

    }

    internal sealed record CachedList(int Status, object Body);
}
