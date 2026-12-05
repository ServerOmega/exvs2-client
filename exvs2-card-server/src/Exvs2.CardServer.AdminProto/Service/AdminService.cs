using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.AdminProto.Audit;
using Exvs2.CardServer.AdminProto.Json;
using Exvs2.CardServer.AdminProto.Model;
using Exvs2.CardServer.AdminProto.Store;
using Exvs2.CardServer.AdminProto.Validation;

namespace Exvs2.CardServer.AdminProto.Service;

/// <summary>
/// All admin reads and the preview-then-apply flow (docs/ADMIN-API.md §3). One lock guards the store, the pending
/// previews and the revision numbers, so a preview and its apply see a consistent picture.
/// </summary>
public sealed class AdminService
{
    public const string NextInsert = "nextInsert";
    public const string Now = "now";
    public static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(5);

    private readonly AdminStore _store;
    private readonly AuditLog _audit;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.Ordinal);

    public AdminService(AdminStore store, AuditLog audit, TimeProvider? time = null)
    { _store = store; _audit = audit; _time = time ?? TimeProvider.System; }

    public AuditLog Audit => _audit;
    private DateTimeOffset UtcNow => _time.GetUtcNow();

    // ---------------------------------------------------------------- plans

    private sealed class Plan
    {
        public required string Kind { get; init; }
        public required string Action { get; init; }
        public required List<int> CardIds { get; init; }
        public required string Summary { get; init; }
        public required string AppliesAt { get; init; }
        public List<FieldChange> Changes { get; init; } = new();
        public List<TargetOutcome> Outcomes { get; init; } = new();
        public List<string> Warnings { get; init; } = new();
        /// <summary>Cards whose next-insert data this plan writes: they must not be in a session at apply time.</summary>
        public List<int> MustBeIdle { get; init; } = new();
        public required Action Commit { get; init; }
    }

    private sealed record Pending(string Id, int OwnerCardId, Func<Plan> Replan, Dictionary<int, long> Revisions, DateTimeOffset ExpiresAt, string Client, string Action);

    private PreviewDto StorePreview(int ownerCardId, Func<Plan> planner, string client)
    {
        var plan = planner();
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var revs = plan.CardIds.Distinct().ToDictionary(c => c, c => _store.Cards[c].Revision);
        var expires = UtcNow + PreviewLifetime;
        PurgeExpired();
        _pending[id] = new Pending(id, ownerCardId, planner, revs, expires, client, plan.Action);
        string? blocked = plan.MustBeIdle.Any(c => _store.Cards[c].InUse) ? "cardInUse" : null;
        return new PreviewDto(id, expires, plan.Kind, plan.CardIds, plan.Summary, plan.AppliesAt, blocked, plan.Changes, plan.Outcomes, plan.Warnings);
    }

    private void PurgeExpired()
    {
        var now = UtcNow;
        foreach (var k in _pending.Where(p => p.Value.ExpiresAt <= now).Select(p => p.Key).ToList()) _pending.Remove(k);
    }

    /// <summary>Applies a preview. Only the card that made the preview can apply it.</summary>
    public ApplyResultDto Apply(string previewId, string client, int ownerCardId)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(previewId, out var p))
                throw new AdminException(404, "preview_not_found", "That preview does not exist or was already used.");
            if (p.OwnerCardId != ownerCardId) throw NotYours();
            _pending.Remove(previewId);
            if (p.ExpiresAt <= UtcNow) throw Refuse(p, client, 410, "preview_expired", "The preview expired. Preview the change again.");
            foreach (var (card, rev) in p.Revisions)
                if (!_store.Cards.TryGetValue(card, out var c) || c.Revision != rev)
                    throw Refuse(p, client, 409, "stale_preview", "The card changed after this preview. Preview the change again.");

            Plan plan;
            try { plan = p.Replan(); }
            catch (AdminException ex) { throw Refuse(p, client, ex.Status, ex.Code, ex.Message); }

            var busy = plan.MustBeIdle.Where(c => _store.Cards[c].InUse).ToList();
            if (busy.Count > 0)
                throw Refuse(p, client, 423, "card_in_use", "A card in this change is in a cab right now. Finish the session (remove the card) and try again.", p.Revisions.Keys.ToList());

            plan.Commit();
            var revisions = new Dictionary<string, long>();
            foreach (var cardId in plan.CardIds.Distinct())
            {
                var card = _store.Cards[cardId];
                card.Revision++;
                revisions[cardId.ToString()] = card.Revision;
            }
            var entry = _audit.Append(new AuditEntry(NewAuditId(), UtcNow, "owner", client, plan.Action, plan.CardIds, plan.Summary,
                plan.Changes, plan.Outcomes.Cast<object>().ToList(), "applied"));
            return new ApplyResultDto(true, entry.Id, revisions, plan.Outcomes);
        }
    }

    public void Discard(string previewId, int ownerCardId)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(previewId, out var p))
                throw new AdminException(404, "preview_not_found", "That preview does not exist or was already used.");
            if (p.OwnerCardId != ownerCardId) throw NotYours();
            _pending.Remove(previewId);
        }
    }

    public static AdminException NotYours() => new(403, "not_your_card", "You can only change your own card.");

    /// <summary>The card whose owner lookup id matches, with its owner key (docs/ADMIN-API.md §2). Null when none.</summary>
    public (int CardId, byte[] Key)? OwnerKeyFor(string lookup)
    {
        lock (_gate)
            foreach (var c in _store.Cards.Values)
            {
                var k = Http.OwnerCrypto.CardKey(c.AccessCode, c.ChipId);
                if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Http.OwnerCrypto.Lookup(k)), Encoding.ASCII.GetBytes(lookup)))
                    return (c.CardId, k);
            }
        return null;
    }

    /// <summary>Operator: clear a card session left open (for example by a crashed cab). Changes no player data; audited, and the owner sees it.</summary>
    public void UnlockCard(int cardId, string client)
    {
        lock (_gate)
        {
            var c = Card(cardId);
            bool was = c.InUse;
            c.InUse = false;
            _audit.Append(new AuditEntry(NewAuditId(), UtcNow, "operator", client, "operator.unlock", new[] { cardId },
                was ? "The server operator cleared a stuck card session." : "The server operator asked to clear the card session (it was not locked).",
                was ? new[] { new FieldChange("session.inUse", "true", "false") } : Array.Empty<FieldChange>(), Array.Empty<object>(), "applied"));
        }
    }

    private AdminException Refuse(Pending p, string client, int status, string code, string message, List<int>? cards = null)
    {
        _audit.Append(new AuditEntry(NewAuditId(), UtcNow, "owner", client, p.Action, cards ?? p.Revisions.Keys.ToList(), message,
            Array.Empty<FieldChange>(), Array.Empty<object>(), "refused:" + code));
        return new AdminException(status, code, message);
    }

    private static string NewAuditId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    private CardRecord Card(int cardId) =>
        _store.Cards.TryGetValue(cardId, out var c) ? c : throw new AdminException(404, "card_not_found", "No card with that id on this server.");

    // ---------------------------------------------------------------- cards

    private static CardSummaryDto Summary(CardRecord c) =>
        new(c.CardId, c.Settings.Profile.PlayerName, c.ChipHint, c.PilotId, c.InUse, c.LastPlayed);

    public CardListDto ListCards(string? search, int page, int pageSize)
    {
        lock (_gate)
        {
            page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 200);
            var q = _store.Cards.Values.AsEnumerable();
            if (!string.IsNullOrWhiteSpace(search))
            {
                var s = search.Trim();
                q = q.Where(c => c.Settings.Profile.PlayerName.Contains(s, StringComparison.OrdinalIgnoreCase) || c.PilotId.ToString().Contains(s));
            }
            var all = q.OrderBy(c => c.CardId).ToList();
            return new CardListDto(all.Skip((page - 1) * pageSize).Take(pageSize).Select(Summary).ToList(), all.Count);
        }
    }

    public CardSummaryDto GetCard(int cardId) { lock (_gate) return Summary(Card(cardId)); }

    /// <summary>Prototype stand-in for the game protocol's session open / close.</summary>
    public void SetInUse(int cardId, bool inUse) { lock (_gate) Card(cardId).InUse = inUse; }

    // ---------------------------------------------------------------- settings

    public SettingsDto GetSettings(int cardId)
    {
        lock (_gate)
        {
            var c = Card(cardId);
            // Return a copy so callers can't mutate the store.
            var copy = JsonSerializer.Deserialize<CardSettings>(JsonSerializer.Serialize(c.Settings, AdminJson.Options), AdminJson.Options)!;
            return new SettingsDto(c.Revision, NextInsert, copy);
        }
    }

    public PreviewDto PreviewSettings(int cardId, JsonNode? patch, string client)
    {
        if (patch is not JsonObject) throw new AdminException(400, "bad_request", "\"patch\" must be a JSON object.");
        var frozen = patch.DeepClone();
        lock (_gate) return StorePreview(cardId, () => PlanSettings(cardId, frozen), client);
    }

    private Plan PlanSettings(int cardId, JsonNode patch)
    {
        var card = Card(cardId);
        var before = AdminJson.ToNode(card.Settings);
        var merged = MergePatch.Apply(before, patch);
        CardSettings next;
        try { next = merged.Deserialize<CardSettings>(AdminJson.Options) ?? new CardSettings(); }
        catch (JsonException ex)
        {
            var path = string.IsNullOrEmpty(ex.Path) ? "patch" : ex.Path.TrimStart('$', '.');
            throw new AdminException(422, "validation_failed", "The patch does not match the settings layout.",
                new[] { new ValidationError(path, UnknownOrType(ex)) });
        }
        var errors = SettingsValidator.Validate(next);
        if (errors.Count > 0) throw new AdminException(422, "validation_failed", "Some values are not allowed.", errors);
        var changes = JsonDiff.Diff(before, AdminJson.ToNode(next));
        var warnings = new List<string>();
        if (changes.Count == 0) warnings.Add("Nothing would change.");
        if (next.Bgm.CommentaryMode && changes.Any(c => c.Path.StartsWith("bgm.", StringComparison.Ordinal) && c.Path != "bgm.commentaryMode"))
            warnings.Add("Game commentary mode is on, so the cab ignores the BGM play settings.");
        if (next.Messages.AutoCommand && changes.Any(c => c.Path.StartsWith("messages.", StringComparison.Ordinal) && c.Path.EndsWith(".text", StringComparison.Ordinal)))
            warnings.Add("Auto command is on, so the cab ignores the four directional custom texts.");
        return new Plan
        {
            Kind = "settings", Action = "settings.update", CardIds = new() { cardId },
            Summary = changes.Count == 1 ? "Change 1 card setting" : $"Change {changes.Count} card settings",
            AppliesAt = NextInsert, Changes = changes, Warnings = warnings, MustBeIdle = new() { cardId },
            Commit = () => card.Settings = next,
        };
    }

    private static string UnknownOrType(JsonException ex) =>
        ex.Message.Contains("could not be mapped", StringComparison.OrdinalIgnoreCase) ? "unknown setting" : "wrong value type";

    // ---------------------------------------------------------------- teams

    public TeamsDto GetTeams(int cardId)
    {
        lock (_gate)
        {
            var c = Card(cardId);
            var teams = _store.Teams.Where(t => t.Has(c.PilotId)).OrderBy(t => t.TeamId).Select(t => TeamView(t, c.PilotId)).ToList();
            return new TeamsDto(new TeamSelfDto(c.TeamUserId, c.OnlineTagId), teams.Count(t => t.Online), _store.MaxOnlineTeams, teams);
        }
    }

    private TeamDto TeamView(TagTeam t, long self)
    {
        var other = t.Other(self);
        var local = _store.ByPilot(other);
        return new TeamDto(t.TeamId, t.DisplayName, t.Name, t.Online, t.BgmId, t.NameColorId, t.BackgroundId, t.EffectId, t.EmblemId,
            new TeamPartnerDto(_store.NameOf(other), other, local?.Level, local is null), t.CreatedAt);
    }

    public InvitationDto GetInvitation(int cardId) { lock (_gate) return new InvitationDto(Card(cardId).InvitationCode); }

    public PreviewDto PreviewTeam(int cardId, TeamChangeRequest req, string client)
    {
        var frozen = JsonSerializer.Deserialize<TeamChangeRequest>(JsonSerializer.Serialize(req, AdminJson.Options), AdminJson.Options)!;
        lock (_gate)
            return StorePreview(cardId, frozen.Op switch
            {
                "create" => () => PlanTeamCreate(cardId, frozen),
                "update" => () => PlanTeamUpdate(cardId, frozen),
                "delete" => () => PlanTeamDelete(cardId, frozen),
                _ => throw new AdminException(400, "bad_request", "\"op\" must be create, update or delete."),
            }, client);
    }

    private static AdminException Invalid(string code, string message) =>
        new(422, code, message, new[] { new ValidationError(code, message) });

    private int OnlineCount(long pilot, int? exceptTeam = null) =>
        _store.Teams.Count(t => t.Online && t.Has(pilot) && t.TeamId != exceptTeam);

    private List<int> LocalCards(params long[] pilots) =>
        pilots.Select(p => _store.ByPilot(p)).Where(c => c is not null).Select(c => c!.CardId).Distinct().ToList();

    private Plan PlanTeamCreate(int cardId, TeamChangeRequest req)
    {
        var me = Card(cardId);
        if (req.PartnerUserId is null or 0) throw Invalid("partner_required", "Enter your partner's user ID.");
        if (req.PartnerUserId == me.TeamUserId) throw Invalid("partner_is_self", "That is your own user ID.");
        if (string.IsNullOrWhiteSpace(req.InvitationCode)) throw Invalid("invitation_required", "Enter your partner's invitation code.");
        var partner = _store.ByTeamUser(req.PartnerUserId.Value);
        // One shared error for "no such player" and "wrong code", so this can't be used to probe codes.
        if (partner is null || !FixedEquals(partner.InvitationCode, req.InvitationCode.Trim()))
            throw Invalid("partner_not_found_or_wrong_code", "No player matches that user ID and invitation code.");
        if (_store.Teams.Any(t => t.Has(me.PilotId) && t.Has(partner.PilotId)))
            throw Invalid("already_teamed", "You already have a team with this player.");

        bool online = OnlineCount(me.PilotId) < _store.MaxOnlineTeams && OnlineCount(partner.PilotId) < _store.MaxOnlineTeams;
        var warnings = new List<string>();
        if (!online) warnings.Add($"One of you already has {_store.MaxOnlineTeams} online teams, so this team starts as local only.");
        var newId = _store.NextTeamId;
        var team = new TagTeam { TeamId = newId, PilotA = me.PilotId, PilotB = partner.PilotId, Online = online, CreatedAt = UtcNow };
        return new Plan
        {
            Kind = "team", Action = "team.create", CardIds = new() { me.CardId, partner.CardId },
            Summary = $"Create a tag team with {partner.Settings.Profile.PlayerName}", AppliesAt = NextInsert,
            Changes = new()
            {
                new FieldChange($"teams[{newId}].partner", null, $"\"{partner.Settings.Profile.PlayerName}\" ({partner.PilotId})"),
                new FieldChange($"teams[{newId}].online", null, online ? "true" : "false"),
                new FieldChange($"teams[{newId}].invitationCode", null, "(redacted)"),
            },
            Warnings = warnings, MustBeIdle = new() { me.CardId, partner.CardId },
            Commit = () => { _store.Teams.Add(team); _store.NextTeamId = newId + 1; },
        };
    }

    private TagTeam OwnTeam(CardRecord me, int? teamId) =>
        _store.Teams.FirstOrDefault(t => t.TeamId == teamId && t.Has(me.PilotId))
        ?? throw new AdminException(404, "team_not_found", "That team could not be found. It may have been removed.");

    private Plan PlanTeamUpdate(int cardId, TeamChangeRequest req)
    {
        var me = Card(cardId);
        var team = OwnTeam(me, req.TeamId);
        var p = req.Patch ?? throw new AdminException(400, "bad_request", "\"patch\" is required for update.");
        var next = team.Clone();
        if (p.Name is not null)
        {
            var r = TextRules.Check(p.Name, 0, TextRules.TeamNameMax);
            if (r is not null) throw new AdminException(422, "validation_failed", "Some values are not allowed.", new[] { new ValidationError("name", r) });
            next.Name = p.Name;
        }
        if (p.Online is { } on) next.Online = on;
        if (p.BgmId is { } b) next.BgmId = b;
        if (p.NameColorId is { } nc) next.NameColorId = nc;
        if (p.BackgroundId is { } bg) next.BackgroundId = bg;
        if (p.EffectId is { } ef) next.EffectId = ef;
        if (p.EmblemId is { } em) next.EmblemId = em;
        if (next.Online && !team.Online)
            foreach (var pilot in new[] { team.PilotA, team.PilotB })
                if (OnlineCount(pilot, team.TeamId) >= _store.MaxOnlineTeams)
                    throw Invalid("online_limit", $"A pilot can have at most {_store.MaxOnlineTeams} online teams.");

        var changes = JsonDiff.Diff(TeamNode(team), TeamNode(next)).Select(c => c with { Path = $"teams[{team.TeamId}].{c.Path}" }).ToList();
        var cards = LocalCards(team.PilotA, team.PilotB);
        return new Plan
        {
            Kind = "team", Action = "team.update", CardIds = cards, Summary = $"Edit {team.DisplayName}", AppliesAt = NextInsert,
            Changes = changes, Warnings = changes.Count == 0 ? new() { "Nothing would change." } : new(), MustBeIdle = cards,
            Commit = () =>
            {
                team.Name = next.Name; team.Online = next.Online; team.BgmId = next.BgmId; team.NameColorId = next.NameColorId;
                team.BackgroundId = next.BackgroundId; team.EffectId = next.EffectId; team.EmblemId = next.EmblemId;
            },
        };
    }

    private static JsonNode TeamNode(TagTeam t) => new JsonObject
    {
        ["name"] = t.Name, ["online"] = t.Online, ["bgmId"] = t.BgmId, ["nameColorId"] = t.NameColorId,
        ["backgroundId"] = t.BackgroundId, ["effectId"] = t.EffectId, ["emblemId"] = t.EmblemId,
    };

    private Plan PlanTeamDelete(int cardId, TeamChangeRequest req)
    {
        var me = Card(cardId);
        var team = OwnTeam(me, req.TeamId);
        var cards = LocalCards(team.PilotA, team.PilotB);
        return new Plan
        {
            Kind = "team", Action = "team.delete", CardIds = cards, Summary = $"Delete {team.DisplayName} (can't be undone)", AppliesAt = NextInsert,
            Changes = new() { new FieldChange($"teams[{team.TeamId}]", $"\"{team.DisplayName}\" with {_store.NameOf(team.Other(me.PilotId)) ?? team.Other(me.PilotId).ToString()}", null) },
            MustBeIdle = cards,
            Commit = () => _store.Teams.RemoveAll(t => t.TeamId == team.TeamId),
        };
    }

    private static bool FixedEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));

    // ---------------------------------------------------------------- friends

    public FriendListDto GetFriends(int cardId, FriendQuery q)
    {
        lock (_gate)
        {
            var me = Card(cardId);
            var a = me.PilotId;
            var g = _store.Graph;
            IEnumerable<FriendItemDto> items = q.List switch
            {
                "friends" => g.Friends.Where(f => f.Key.Low == a || f.Key.High == a).Select(f =>
                {
                    var o = f.Key.Low == a ? f.Key.High : f.Key.Low;
                    return Item(o, f.Value, null, a);
                }),
                "requests" => g.Requests.Where(r => (r.Key.To == a && q.Direction != "outgoing") || (r.Key.From == a && q.Direction != "incoming"))
                    .Select(r => r.Key.To == a ? Item(r.Key.From, r.Value, "incoming", a) : Item(r.Key.To, r.Value, "outgoing", a)),
                "blocked" => g.Blocks.Where(b => b.Key.Blocker == a).Select(b => Item(b.Key.Blocked, b.Value, null, a)),
                _ => throw new AdminException(400, "bad_request", "\"list\" must be friends, requests or blocked."),
            };
            if (!string.IsNullOrWhiteSpace(q.Search))
            {
                var s = q.Search.Trim();
                items = items.Where(i => (i.Name?.Contains(s, StringComparison.OrdinalIgnoreCase) ?? false) || i.PilotId.ToString().Contains(s));
            }
            bool desc = !string.Equals(q.Order, "asc", StringComparison.OrdinalIgnoreCase);
            var list = (q.Sort switch
            {
                "name" => desc ? items.OrderByDescending(i => i.Name ?? "", StringComparer.OrdinalIgnoreCase) : items.OrderBy(i => i.Name ?? "\uffff", StringComparer.OrdinalIgnoreCase),
                "lastPlayed" => desc ? items.OrderByDescending(i => i.LastPlayed ?? DateTimeOffset.MinValue) : items.OrderBy(i => i.LastPlayed ?? DateTimeOffset.MaxValue),
                _ => desc ? items.OrderByDescending(i => i.Since) : items.OrderBy(i => i.Since),
            }).ThenBy(i => i.PilotId).ToList();
            int page = Math.Max(1, q.Page), size = Math.Clamp(q.PageSize, 1, 100);
            return new FriendListDto(new FriendSelfDto(a), list.Skip((page - 1) * size).Take(size).ToList(), list.Count, page, size);
        }
    }

    private FriendItemDto Item(long other, DateTimeOffset since, string? direction, long self)
    {
        _store.LastPlayedTogether.TryGetValue(FriendGraph.Pair(self, other), out var lp);
        var teams = _store.Teams.Where(t => t.Has(self) && t.Has(other)).Select(t => t.TeamId).ToList();
        return new FriendItemDto(other, _store.NameOf(other), since, lp == default ? null : lp, direction, teams);
    }

    public PreviewDto PreviewFriends(int cardId, FriendChangeRequest req, string client)
    {
        var ids = req.PilotIds.Distinct().ToList();
        if (ids.Count is 0 or > 50) throw new AdminException(400, "bad_request", "Give 1 to 50 pilot IDs.");
        var frozen = new FriendChangeRequest { Op = req.Op, PilotIds = ids, DeleteTagTeams = req.DeleteTagTeams };
        lock (_gate) return StorePreview(cardId, () => PlanFriends(cardId, frozen), client);
    }

    private static string Relation(FriendGraph g, long a, long b) =>
        g.Blocks.ContainsKey((a, b)) ? "blocked"
        : g.Blocks.ContainsKey((b, a)) ? "blockedYou"
        : g.AreFriends(a, b) ? "friends"
        : g.Requests.ContainsKey((a, b)) ? "requestSent"
        : g.Requests.ContainsKey((b, a)) ? "requestReceived"
        : "none";

    private Plan PlanFriends(int cardId, FriendChangeRequest req)
    {
        var me = Card(cardId);
        long a = me.PilotId;
        var g = _store.Graph.Clone();
        var teams = _store.Teams.Select(t => t.Clone()).ToList();
        int nextTeam = _store.NextTeamId;
        var now = UtcNow;
        var outcomes = new List<TargetOutcome>();
        var changes = new List<FieldChange>();
        var teamCards = new HashSet<int>();
        var touched = new HashSet<int> { me.CardId };

        int RemoveTeams(long other)
        {
            var gone = teams.Where(t => t.Has(a) && t.Has(other)).ToList();
            foreach (var t in gone) { teams.Remove(t); changes.Add(new FieldChange($"teams[{t.TeamId}]", $"\"{t.DisplayName}\"", null)); }
            if (gone.Count > 0) foreach (var c in LocalCards(a, other)) teamCards.Add(c);
            return gone.Count;
        }

        bool AutoTeam(long other)
        {
            if (_store.ByPilot(other) is null || teams.Any(t => t.Has(a) && t.Has(other))) return false;
            bool online = teams.Count(t => t.Online && t.Has(a)) < _store.MaxOnlineTeams && teams.Count(t => t.Online && t.Has(other)) < _store.MaxOnlineTeams;
            var t = new TagTeam { TeamId = nextTeam++, PilotA = a, PilotB = other, Online = online, CreatedAt = now };
            teams.Add(t);
            changes.Add(new FieldChange($"teams[{t.TeamId}]", null, $"\"{t.DisplayName}\" (created because you became friends)"));
            foreach (var c in LocalCards(a, other)) teamCards.Add(c);
            return true;
        }

        int FriendCount(long p) => g.Friends.Keys.Count(k => k.Low == p || k.High == p);

        foreach (var t in req.PilotIds)
        {
            var before = Relation(g, a, t);
            bool created = false; int deleted = 0;
            FriendOutcome o;
            if (!_store.FriendsEnabled) o = FriendOutcome.Disabled;
            else if (t == a) o = FriendOutcome.RefusedSelf;
            else if (!AdminStore.IsValidPilotId(t)) o = FriendOutcome.RefusedInvalid;
            else switch (req.Op)
            {
                case FriendOp.Request:
                    if (g.Blocks.ContainsKey((a, t))) o = FriendOutcome.RefusedYouBlocked;
                    else if (g.Blocks.ContainsKey((t, a))) o = FriendOutcome.RefusedBlocked;
                    else if (g.AreFriends(a, t)) o = FriendOutcome.AlreadyFriends;
                    else if (g.Requests.ContainsKey((a, t))) o = FriendOutcome.AlreadyPending;
                    else if (g.Requests.ContainsKey((t, a)))
                    {
                        if (FriendCount(a) >= _store.MaxFriends || FriendCount(t) >= _store.MaxFriends) { o = FriendOutcome.RefusedLimit; break; }
                        g.Requests.Remove((t, a)); g.Friends[FriendGraph.Pair(a, t)] = now; created = AutoTeam(t); o = FriendOutcome.BecameFriends;
                    }
                    else if (FriendCount(a) >= _store.MaxFriends || g.Requests.Keys.Count(k => k.From == a) >= _store.MaxPendingRequests) o = FriendOutcome.RefusedLimit;
                    else { g.Requests[(a, t)] = now; o = FriendOutcome.Sent; }
                    break;
                case FriendOp.Accept:
                    if (!g.Requests.ContainsKey((t, a))) o = FriendOutcome.NotFound;
                    else if (FriendCount(a) >= _store.MaxFriends || FriendCount(t) >= _store.MaxFriends) o = FriendOutcome.RefusedLimit;
                    else { g.Requests.Remove((t, a)); g.Friends[FriendGraph.Pair(a, t)] = now; created = AutoTeam(t); o = FriendOutcome.Accepted; }
                    break;
                case FriendOp.Decline:
                    o = g.Requests.Remove((t, a)) | g.Requests.Remove((a, t)) ? FriendOutcome.Removed : FriendOutcome.NotFound;
                    break;
                case FriendOp.Remove:
                    if (g.Friends.Remove(FriendGraph.Pair(a, t)))
                    { if (req.DeleteTagTeams) deleted = RemoveTeams(t); o = FriendOutcome.Removed; }
                    else o = FriendOutcome.NotFound;
                    break;
                case FriendOp.Block:
                    if (g.Blocks.ContainsKey((a, t))) o = FriendOutcome.AlreadyBlocked;
                    else if (g.Blocks.Keys.Count(k => k.Blocker == a) >= _store.MaxBlocks) o = FriendOutcome.RefusedLimit;
                    else
                    {
                        g.Blocks[(a, t)] = now;
                        g.Friends.Remove(FriendGraph.Pair(a, t)); g.Requests.Remove((a, t)); g.Requests.Remove((t, a));
                        if (req.DeleteTagTeams) deleted = RemoveTeams(t);
                        o = FriendOutcome.Blocked;
                    }
                    break;
                case FriendOp.Unblock:
                    o = g.Blocks.Remove((a, t)) ? FriendOutcome.Unblocked : FriendOutcome.NotFound;
                    break;
                default:
                    throw new AdminException(400, "bad_request", "Unknown friends action.");
            }
            var after = Relation(g, a, t);
            if (before != after)
            {
                changes.Add(new FieldChange($"friends[{t}]", $"\"{before}\"", $"\"{after}\""));
                if (_store.ByPilot(t) is { } other) touched.Add(other.CardId);
            }
            outcomes.Add(new TargetOutcome(t, o, created, deleted));
        }

        foreach (var c in teamCards) touched.Add(c);
        var warnings = new List<string>();
        if (teamCards.Count > 0) warnings.Add("Tag team changes show up in the game at the next card insert.");
        int done = outcomes.Count(x => x.Outcome is FriendOutcome.Sent or FriendOutcome.BecameFriends or FriendOutcome.Accepted
            or FriendOutcome.Removed or FriendOutcome.Blocked or FriendOutcome.Unblocked);
        var verb = req.Op.ToString().ToLowerInvariant();
        return new Plan
        {
            Kind = "friends", Action = "friends." + verb, CardIds = touched.OrderBy(x => x).ToList(),
            Summary = $"Friends: {verb}, done for {done} of {outcomes.Count}", AppliesAt = Now,
            Changes = changes, Outcomes = outcomes, Warnings = warnings, MustBeIdle = teamCards.ToList(),
            Commit = () => { _store.Graph = g; _store.Teams = teams; _store.NextTeamId = nextTeam; },
        };
    }
}
