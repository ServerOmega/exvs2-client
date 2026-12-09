using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Protocol.Game;
using LcUser = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-19] Tag teams on My card, made the old launcher's way: one partner makes an invitation code, the other
/// types it in. The invitations live on the matchmaker (`/tag/invites`) when one is set, so partners on different
/// Clients can team up; otherwise in data/tag-invites.json on this PC. Opening the page syncs the card's
/// LoadCard tag_teams with the joined invitations (team id derived from the code, the same on both cards); the cab
/// reads them on the next insert. Teams imported from the old server (small ids) are kept as they are.
///
/// Only the signed-in card owner; the operator gets 403. Card writes go through <see cref="ClientCardEditor.CardEditor"/>
/// (refused while the card is in a cab, backup first). Invitation codes are only ever shown to the two partners and
/// never logged. The game (proto rev 141) has no team BGM / emblem / effect fields, so only the name is sent.
/// </summary>
public static class ClientTeams
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public const int MaxTeams = 20, MaxName = 24;

    public sealed class CodeBody { public string? Code { get; set; } public string? Name { get; set; } }
    /// <summary>[2026-11-19] The old editor's team look (BGM, name colour, background, effect, emblem). The IB game has no
    /// fields for these, so they are kept on this Client only (data/team-looks.json), per card and team.</summary>
    public sealed class Look { public uint Bgm { get; set; } public uint NameColor { get; set; } public uint Background { get; set; } public uint Effect { get; set; } public uint Emblem { get; set; } }
    public sealed class LookBody { public uint TeamId { get; set; } public Look? Look { get; set; } }
    private static readonly object LookLock = new();

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx, ClientCardEditor.CardEditor editor)
    {
        var sec = rt.Security;
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        void On() { if (!rt.Settings.Teams) throw new ApiException(404, "teams_off", "Teams are turned off on this Client (Settings)."); }
        OwnerSession Owner(HttpContext h) => sec.OwnerSession(h) ?? (sec.Operator(h)
            ? throw new ApiException(403, "owner_only", "Teams belong to a card. Sign in with the card on My card.")
            : throw new ApiException(401, "signed_out", "Sign in with your card first."));
        var local = new LocalTagInvites(Path.Combine(rt.Config.DataDir, "tag-invites.json"));
        var t = new Teams(ctx.Cards, editor, () => ctx.Rooms is LiveMatchmaking { Configured: true, Invites: { } i } ? (i, "matchmaker") : (local, "local"),
            pilot => { try { return FriendSnippets.ForPilot(rt, ctx, pilot); } catch (Exception) { return null; } });
        // [2026-12-09 auto team sync] one entry point for the game (card read), card-out / cab-closed and a friend accept
        rt.TeamSync = async (cardIds, ct) =>
        {
            if (!rt.Settings.Teams) return;
            foreach (var id in cardIds.Distinct().Take(8))
            {
                try { if (await t.AutoSync(id, ct)) rt.Log.Info("cards", "A card's online tag teams were updated for the game."); }
                catch (Exception ex) when (ex is not OperationCanceledException) { rt.Log.Warn("cards", "Couldn't update a card's online tag teams: " + ex.GetType().Name); }
            }
        };
        ctx.Game.TeamSync = (card, ct) => rt.TeamSync is { } sync ? sync(new[] { card.CardId }, ct) : Task.CompletedTask;

        app.MapGet("/api/card/teams", async Task<IResult> (HttpContext h) =>
        {
            if (!rt.Settings.Teams) return Results.Json(new { enabled = false }, Json);
            return Results.Json(await t.Sync(Owner(h), h.RequestAborted), Json);
        });
        app.MapPost("/api/card/teams/invite", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); return Results.Json(await t.Invite(Owner(h), h.RequestAborted), Json);
        });
        app.MapPost("/api/card/teams/join", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); var who = Owner(h); var b = await Body(h);
            return Results.Json(await t.Join(who, b.Code, h.RequestAborted), Json);
        });
        app.MapPost("/api/card/teams/rename", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); var who = Owner(h); var b = await Body(h);
            return Results.Json(await t.Rename(who, b.Code, b.Name, h.RequestAborted), Json);
        });
        var looksPath = Path.Combine(rt.Config.DataDir, "team-looks.json");
        Dictionary<string, Look> Looks()
        {
            try { return File.Exists(looksPath) ? JsonSerializer.Deserialize<Dictionary<string, Look>>(File.ReadAllText(looksPath), Json) ?? new() : new(); }
            catch (JsonException) { return new(); }
        }
        app.MapGet("/api/card/teams/looks", (HttpContext h) =>
        {
            On(); var who = Owner(h);
            lock (LookLock)
                return Results.Json(Looks().Where(kv => kv.Key.StartsWith(who.CardId + ":", StringComparison.Ordinal))
                    .ToDictionary(kv => kv.Key[(kv.Key.IndexOf(':') + 1)..], kv => kv.Value), Json);
        });
        app.MapPost("/api/card/teams/look", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); var who = Owner(h);
            LookBody b;
            try { b = await JsonSerializer.DeserializeAsync<LookBody>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
            catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
            var l = b.Look ?? throw new ApiException(400, "look", "Nothing to save.");
            if (new[] { l.Bgm, l.NameColor, l.Background, l.Effect, l.Emblem }.Any(v => v > ClientCardEditor.MaxId)) throw new ApiException(400, "range", "Unknown id.");
            var card = ctx.Cards.FindById(who.CardId) ?? throw new ApiException(404, "card_gone", "This card is no longer on this server.");
            if ((card.LoadCard.MobileUserGroup?.TagTeams ?? new Google.Protobuf.Collections.RepeatedField<TagTeamGroup>()).All(x => x.Id != b.TeamId))
                throw new ApiException(404, "team", "That team isn't on your card.");
            lock (LookLock)
            {
                var all = Looks();
                all[$"{who.CardId}:{b.TeamId}"] = l;
                var tmp = looksPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(all, Json));
                File.Move(tmp, looksPath, true);
            }
            return Results.Json(new { ok = true }, Json);
        });
        app.MapPost("/api/card/teams/delete", async Task<IResult> (HttpContext h) =>
        {
            Write(h); On(); var who = Owner(h); var b = await Body(h);
            return Results.Json(await t.Delete(who, b.Code, h.RequestAborted), Json);
        });
    }

    private static async Task<CodeBody> Body(HttpContext h)
    {
        try { return await JsonSerializer.DeserializeAsync<CodeBody>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
        catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
    }

    /// <summary>Removes every tag team whose partner is in <paramref name="partners"/> (friend removed or blocked with
    /// "also delete tag teams"). True when the card changed.</summary>
    public static bool DropPartners(CardRecord c, HashSet<uint> partners)
    {
        var lc = c.LoadCard.MobileUserGroup;
        if (lc is null || partners.Count == 0) return false;
        var gone = lc.TagTeams.Where(x => partners.Contains(x.PartnerId)).ToList();
        foreach (var g in gone) lc.TagTeams.Remove(g);
        return gone.Count > 0;
    }

    public static string DefaultName(string a, string b)
    {
        var n = $"{a} & {b}".Trim();
        return n.Length > MaxName ? n[..MaxName] : n;
    }

    /// <summary>Makes the card's invitation-made teams match <paramref name="joined"/>: adds or renames, and (when
    /// <paramref name="prune"/>) drops invitation teams (id ≥ <see cref="TagTeamIds.Base"/>) that are gone. Imported
    /// teams stay. True when changed.
    /// [2026-11-23] <paramref name="prune"/> is only for the card's OWN full invitation list. A partner's card on this PC
    /// is caught up from the signed-in owner's list, which only holds the teams the two share; pruning with it wiped
    /// the partner's other teams. The user's "server" card (teams with Kamille, Sayla and Amuro) was left with only the
    /// team of whoever synced last (Kamille, 11:54:56 PT), so pairing with Sayla at 12:09:40 PT showed the game's
    /// default team name on that side while Sayla's card still had the team.</summary>
    public static bool Apply(CardRecord c, IReadOnlyList<TagInvite> joined, bool prune = true)
    {
        var lc = c.LoadCard.MobileUserGroup ??= new LcUser();
        var changed = false;
        var want = new Dictionary<uint, TagInvite>();
        foreach (var i in joined.Where(i => i.Joined && i.CreatorPilotId != i.PartnerPilotId && (i.CreatorPilotId == c.PilotId || i.PartnerPilotId == c.PilotId)))
            want.TryAdd(TagTeamIds.For(i.Code), i);
        if (prune)
            foreach (var old in lc.TagTeams.Where(x => x.Id >= TagTeamIds.Base && !want.ContainsKey(x.Id)).ToList()) { lc.TagTeams.Remove(old); changed = true; }
        foreach (var (id, inv) in want)
        {
            var partner = inv.Other(c.PilotId);
            var name = inv.TeamName.Trim().Length > 0 ? inv.TeamName.Trim() : DefaultName(inv.CreatorName, inv.PartnerName);
            var team = lc.TagTeams.FirstOrDefault(x => x.Id == id);
            if (team is null)
            {
                if (lc.TagTeams.Count >= MaxTeams) continue;   // never push a card past the game's team limit
                team = new TagTeamGroup { Id = id, TagStatus = TagTeamIds.ListedStatus }; lc.TagTeams.Add(team); changed = true;
            }
            if (team.TagStatus == 0) { team.TagStatus = TagTeamIds.ListedStatus; changed = true; }   // older teams were made with 0
            if (team.Name != name) { team.Name = name; changed = true; }
            if (team.PartnerId != partner) { team.PartnerId = partner; changed = true; }
            var pn = inv.OtherName(c.PilotId);
            if (pn.Length > 0 && team.PartnerName != pn) { team.PartnerName = pn; changed = true; }
        }
        return changed;
    }

    public sealed class Teams(CardStore cards, ClientCardEditor.CardEditor editor, Func<(ITagInvites Store, string Source)> store, Func<uint, FriendSnippets.Public?>? publicOf = null)
    {
        private CardRecord Card(OwnerSession s) => cards.FindById(s.CardId) ?? throw new ApiException(404, "no_card", "That card isn't on this Client any more.");
        private static string Code(string? code)
        {
            var c = new string((code ?? "").ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
            if (c.Length is < 6 or > 16) throw new ApiException(400, "code", "Type the invitation code your partner gave you.");
            return c;
        }
        private static ApiException Down() => new(502, "invites_down", "The team invitation service didn't answer. Try again in a moment.");

        /// <summary>Invitation teams this card still holds but the matchmaker's list no longer has (a disbanded team).</summary>
        private static List<(uint Id, uint PartnerId)> GoneTeams(CardRecord c, IReadOnlyList<TagInvite> list)
        {
            var keep = list.Where(i => i.Joined).Select(i => TagTeamIds.For(i.Code)).ToHashSet();
            return (c.LoadCard.MobileUserGroup?.TagTeams ?? new Google.Protobuf.Collections.RepeatedField<TagTeamGroup>())
                .Where(x => x.Id >= TagTeamIds.Base && !keep.Contains(x.Id)).Select(x => (x.Id, x.PartnerId)).ToList();
        }

        /// <summary>Partner cards on this PC follow the same list (skipped while that card is in a cab).</summary>
        private void CatchUpPartners(CardRecord c, IReadOnlyList<TagInvite> list, List<(uint Id, uint PartnerId)> gone)
        {
            // a disbanded team leaves the partner's card on this PC too
            foreach (var (teamId, partner) in gone)
                if (cards.FindByPilot(partner) is { } p)
                    editor.ChangeOther(p.CardId, "teams.sync", x => x.LoadCard.MobileUserGroup?.TagTeams.Where(t => t.Id == teamId).ToList() is { Count: > 0 } l && l.All(t => x.LoadCard.MobileUserGroup.TagTeams.Remove(t)));
            // a partner's card on this PC catches up too (skipped while it's in a cab)
            foreach (var inv in list.Where(i => i.Joined))
                if (cards.FindByPilot(inv.Other(c.PilotId)) is { } p)
                    editor.ChangeOther(p.CardId, "teams.sync", x => Apply(x, new[] { inv }, prune: false));
        }

        /// <summary>
        /// [2026-12-09 auto team sync] Brings a card's online tag teams up to date without the owner opening the Teams tab:
        /// when the cab reads the card, and right after a card session ends. A friendship made while the card was in a
        /// cab (a results-screen friend request, or the partner accepting) makes the team on the matchmaker at once, but
        /// the card the game reads only changed when the owner opened this page with the card out of the cab, so those
        /// friends could never pick each other for Online Tag or a team room. Skipped while the card is in a cab and
        /// when the matchmaker doesn't answer (the card keeps what it has). True when the card's teams changed.
        /// </summary>
        public async Task<bool> AutoSync(long cardId, CancellationToken ct)
        {
            var c = cards.FindById(cardId);
            if (c is null || c.PilotId == 0 || cards.ActiveCabinet(cardId) is not null) return false;
            var (st, _) = store();
            if (!string.IsNullOrWhiteSpace(c.Name))
            {
                try { await st.UpdateName(c.PilotId, c.Name, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* best effort, like the page */ }
            }
            IReadOnlyList<TagInvite>? list;
            try { list = await st.InvitesFor(c.PilotId, ct); }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TagInviteException) { return false; }
            if (list is null) return false;
            var copy = list;
            var gone = GoneTeams(c, list);
            var changed = false;
            if (!editor.ChangeOther(cardId, "teams.auto-sync", x => changed = Apply(x, copy))) return false;
            CatchUpPartners(c, list, gone);
            return changed;
        }

        public async Task<object> Sync(OwnerSession s, CancellationToken ct)
        {
            var c = Card(s);
            var (st, source) = store();
            if (!string.IsNullOrWhiteSpace(c.Name))
            {
                try { await st.UpdateName(c.PilotId, c.Name, ct); }
                catch (Exception) { /* name report is best-effort; the team list should still load */ }
            }
            var list = await st.InvitesFor(c.PilotId, ct);
            var inCab = cards.ActiveCabinet(c.CardId) is not null;
            var synced = false;
            if (list is not null && !inCab)
            {
                var copy = list;
                var gone = GoneTeams(c, list);
                editor.Change(s, null, "teams.sync", x => Apply(x, copy));
                CatchUpPartners(c, list, gone);
                synced = true;
            }
            c = Card(s);
            var teams = c.LoadCard.MobileUserGroup?.TagTeams.ToList() ?? new();
            return new
            {
                enabled = true,
                source,
                reachable = list is not null,
                inCab,
                synced,
                friendId = c.PilotId,
                invites = (list ?? Array.Empty<TagInvite>()).Select(i => new
                {
                    code = i.Code,
                    joined = i.Joined,
                    mine = i.CreatorPilotId == c.PilotId,
                    teamId = TagTeamIds.For(i.Code),
                    partnerId = i.Other(c.PilotId),
                    partnerName = i.OtherName(c.PilotId),
                    name = i.TeamName,
                    created = i.Created,
                    partnerPublic = publicOf?.Invoke(i.Other(c.PilotId)),
                }),
                teams = teams.Select(x => new { id = x.Id, name = x.Name, partnerId = x.PartnerId, partnerName = x.PartnerName, imported = x.Id < TagTeamIds.Base, points = x.GroupTagPoint, partnerPublic = publicOf?.Invoke(x.PartnerId) }),
                meName = c.Name,
                mePublic = publicOf?.Invoke(c.PilotId),
            };
        }

        public async Task<object> Invite(OwnerSession s, CancellationToken ct)
        {
            var c = Card(s);
            try
            {
                var code = await store().Store.CreateInvite(c.PilotId, c.Name, ct);
                cards.Audit("owner", "team.invite", c.CardId, "invitation created");
                return new { ok = true, code };
            }
            catch (TagInviteException e) { throw new ApiException(400, "invite", e.Message); }
            catch (HttpRequestException) { throw Down(); }
        }

        public async Task<object> Join(OwnerSession s, string? code, CancellationToken ct)
        {
            var c = Card(s);
            var k = Code(code);
            if (cards.ActiveCabinet(c.CardId) is not null) throw new ApiException(409, "card_in_use", "The card is in a cab right now. Finish the session and try again.");
            TagInvite inv;
            try { inv = await store().Store.JoinInvite(k, c.PilotId, c.Name, ct); }
            catch (TagInviteException e) { throw new ApiException(400, "join", e.Message); }
            catch (HttpRequestException) { throw Down(); }
            cards.Audit("owner", "team.join", c.CardId, "joined a team invitation");
            return await Sync(s, ct);
        }

        public async Task<object> Rename(OwnerSession s, string? code, string? name, CancellationToken ct)
        {
            var c = Card(s);
            var k = Code(code);
            var n = (name ?? "").Trim();
            if (n.Length == 0 || n.Length > MaxName || n.Any(char.IsControl)) throw new ApiException(400, "name", $"Team name: 1-{MaxName} characters.");
            try { await store().Store.RenameTeam(k, c.PilotId, n, ct); }
            catch (TagInviteException e) { throw new ApiException(400, "rename", e.Message); }
            catch (HttpRequestException) { throw Down(); }
            cards.Audit("owner", "team.rename", c.CardId, "team renamed");
            return await Sync(s, ct);
        }

        /// <summary>Disbands a team (either partner) or cancels an unused invitation.</summary>
        public async Task<object> Delete(OwnerSession s, string? code, CancellationToken ct)
        {
            var c = Card(s);
            var k = Code(code);
            bool ok;
            try { ok = await store().Store.DeleteInvite(k, c.PilotId, ct); }
            catch (TagInviteException e) { throw new ApiException(400, "delete", e.Message); }
            catch (HttpRequestException) { throw Down(); }
            if (!ok) throw new ApiException(404, "not_found", "That team or invitation is already gone.");
            cards.Audit("owner", "team.delete", c.CardId, "team or invitation removed");
            return await Sync(s, ct);
        }
    }
}
