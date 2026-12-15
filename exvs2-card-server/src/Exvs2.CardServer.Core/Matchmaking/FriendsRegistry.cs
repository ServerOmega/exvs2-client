using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Security;
using Microsoft.Extensions.Logging;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>[2026-11-19] Friend outcomes, in the order the matchmaker's friend store numbers them (or by name).</summary>
public enum FriendResult
{
    Sent, AlreadyPending, BecameFriends, AlreadyFriends, Accepted, Removed, NotFound, Blocked, AlreadyBlocked, Unblocked,
    RefusedBlocked, RefusedYouBlocked, RefusedSelf, RefusedInvalid, RefusedLimit, Disabled, Down = 100, PilotClaimed = 101,
}

/// <param name="ProfileKey">[2026-11-23] The player's opaque profile key when known (a card here, a remembered room, or a
/// matchmaker that sends one); opens the right profile even with a duplicate or missing name. Never a card or chip id.</param>
/// <param name="FavMsId">[2026-12-04] Optional favorite suit / class the matchmaker may send on the friends row.</param>
/// <param name="Home">[2026-12-14 cross-server friends] Name of the friend's friends server when it isn't this one. Optional.</param>
/// <param name="Presence">[2026-12-14] Mutual friends only: online | offline | unknown. Optional.</param>
/// <param name="Delivery">[2026-12-14] Cross-server progress: queued | sent | confirming | failed. Optional.</param>
public sealed record FriendEntry(uint PilotId, string Name, string Kind, DateTimeOffset? Added, DateTimeOffset? LastPlayed, bool HasTagTeam, string? ProfileKey = null, uint FavMsId = 0, string? FavName = null, uint ClassId = 0, uint Grade = 0,
    string? Home = null, string? Presence = null, string? Delivery = null);
public sealed record FriendCounts(int Friends, int Incoming, int Outgoing, int Blocked);
/// <param name="CrossServer">[2026-12-14] The matchmaker shares friends with other servers peer to peer (each player has one
/// friends server, picked by their card). Older matchmakers leave the optional fields out.</param>
public sealed record FriendCapabilities(bool SharedAuthority, bool AutoCreateTagTeam, bool DeleteTagTeams, bool CardProofRequired,
    bool CrossServer = false, bool Presence = false, string? ServerId = null, string? ServerName = null);
/// <summary>[2026-12-14] Result of "Move my friends list to this server".</summary>
public sealed record FriendHomeResult(bool Ok, bool Moved, int Merged, string? ServerName, string Message);
public sealed class FriendRegistryException(string code, string message, HttpStatusCode status) : HttpRequestException(message, null, status)
{
    public string Code { get; } = code;
    public int Status { get; } = (int)status;
    public CachedFriendRead? CachedRead { get; init; }
}
public sealed record CachedFriendRead(FriendPage Page, DateTimeOffset CachedAtUtc, int AgeSeconds, int MaxAgeSeconds);
public sealed record FriendPage(string Tab, int Page, int PageSize, int Total, int TotalPages, IReadOnlyList<FriendEntry> Items, FriendCounts Counts);
public sealed record FriendOutcome(uint PilotId, FriendResult Result)
{
    public bool Ok => Result is FriendResult.Sent or FriendResult.AlreadyPending or FriendResult.BecameFriends or FriendResult.AlreadyFriends
        or FriendResult.Accepted or FriendResult.Removed or FriendResult.Blocked or FriendResult.AlreadyBlocked or FriendResult.Unblocked;
}

/// <summary>
/// [2026-11-19] Friends and block lists live on the matchmaker (`/tag/friends`, licensed exvs2-matchmaking
/// ONLINE_MATCHMAKING.md "Friends and block lists"), keyed by wire pilot id, so they work across card servers. The game
/// itself keeps no friend list on the card; it only sends results-screen requests (RegisterOption) and reads a block
/// list (LoadCard partner_recruit_am_id_nglist). Null / Down results = the registry did not answer.
/// </summary>
public interface IFriendsRegistry
{
    /// <summary>Optional sharing metadata; null is unknown, not confirmation of sharing or service health.</summary>
    Task<FriendCapabilities?> Capabilities(CancellationToken ct) => Task.FromResult<FriendCapabilities?>(null);
    Task<FriendPage?> Friends(uint pilotId, string tab, string? q, int page, int pageSize, CancellationToken ct);
    Task<FriendOutcome> Request(uint fromPilotId, string fromName, uint toPilotId, string source, CancellationToken ct);
    /// <summary>op: accept | decline | remove | block | unblock.</summary>
    Task<IReadOnlyList<FriendOutcome>> Act(string op, uint pilotId, string name, IReadOnlyList<uint> others, bool deleteTagTeams, string source, CancellationToken ct);
    Task<IReadOnlyList<uint>?> BlockedIds(uint pilotId, int max, CancellationToken ct);
    /// <summary>
    /// Report a pilot's current name to the matchmaker (POST /tag/names). The Friends page and tag-team
    /// store both keep that name. Returns false when the registry did not answer or the name was empty.
    /// </summary>
    Task<bool> UpdateName(uint pilotId, string name, CancellationToken ct);
    /// <summary>[2026-12-14] Make this matchmaker the player's friends server (card-signed POST /tag/friends/home). Null = not supported.</summary>
    Task<FriendHomeResult?> SetHome(uint pilotId, string serverId, CancellationToken ct) => Task.FromResult<FriendHomeResult?>(null);
}

public static class FriendOps
{
    public static readonly string[] Bulk = { "accept", "decline", "remove", "block", "unblock" };
    public static readonly string[] Tabs = { "friends", "incoming", "outgoing", "requests", "blocked" };
    public const int MaxBulk = 100, MaxNg = 100;
    /// <summary>Name to show when the registry has none: a known name, otherwise "Pilot {id}".</summary>
    public static string DisplayName(uint pilotId, string? name) => string.IsNullOrWhiteSpace(name) ? "Pilot " + pilotId : name.Trim();

    internal static FriendResult Result(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return Enum.IsDefined(typeof(FriendResult), i) ? (FriendResult)i : FriendResult.RefusedInvalid;
            if (v.TryGetValue<string>(out var s) && Enum.TryParse<FriendResult>(s, true, out var e)) return e;
        }
        return FriendResult.RefusedInvalid;
    }

    internal static FriendPage? Page(JsonNode? n, string tab)
    {
        if (n is not JsonObject o) return null;
        int I(JsonNode? x, int d = 0) => x is JsonValue v && v.TryGetValue<int>(out var i) ? i : d;
        DateTimeOffset? D(JsonNode? x) => x is JsonValue v && v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;
        static uint Un(JsonNode? n) => n is JsonValue uv && uv.TryGetValue<long>(out var n2) && n2 > 0 && n2 <= uint.MaxValue ? (uint)n2 : 0;
        static string? St(JsonNode? n) => n is JsonValue sv && sv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
        var items = new List<FriendEntry>();
        if (o["items"] is JsonArray arr)
            foreach (var x in arr.OfType<JsonObject>())
            {
                uint id = x["pilotId"] is JsonValue pv && pv.TryGetValue<long>(out var l) && l > 0 && l <= uint.MaxValue ? (uint)l : 0;
                if (id == 0) continue;
                items.Add(new FriendEntry(id, x["name"] is JsonValue nv && nv.TryGetValue<string>(out var nm) ? nm : "",
                    x["kind"] is JsonValue kv && kv.TryGetValue<string>(out var k) ? k : tab, D(x["addedUtc"]), D(x["lastPlayedUtc"]),
                    x["hasTagTeam"] is JsonValue tv && tv.TryGetValue<bool>(out var t) && t,
                    Stats.PlayerProfiles.CleanKey(x["profileKey"] is JsonValue pk && pk.TryGetValue<string>(out var pks) ? pks : null),
                    Un(x["favMsId"]), St(x["favName"]), Un(x["classId"]), Un(x["grade"]),
                    Home: St(x["home"]) is { Length: <= 64 } h ? h : null,
                    Presence: St(x["presence"]) is "online" or "offline" or "unknown" ? St(x["presence"]) : null,
                    Delivery: St(x["delivery"]) is "queued" or "sent" or "confirming" or "failed" ? St(x["delivery"]) : null));
            }
        var c = o["counts"] as JsonObject;
        return new FriendPage(o["tab"] is JsonValue tb && tb.TryGetValue<string>(out var ts) ? ts : tab, I(o["page"], 1), I(o["pageSize"], 25), I(o["total"], items.Count),
            I(o["totalPages"], 1), items, new FriendCounts(I(c?["friends"]), I(c?["incoming"]), I(c?["outgoing"]), I(c?["blocked"])));
    }
}

public sealed partial class RoomRegistryClient : IFriendsRegistry
{
    public async Task<FriendCapabilities?> Capabilities(CancellationToken ct)
    {
        JsonNode? node;
        try { node = await Get("/friends/capabilities", ct); }
        catch (FriendRegistryException ex)
        {
            _log.LogWarning("friend capabilities unavailable: {Code}", ex.Code);
            return null;
        }
        if (node is null) return null;
        if (node is not JsonObject o
            || o["sharedAuthority"] is not JsonValue shared || !shared.TryGetValue<bool>(out var s)
            || o["autoCreateTagTeam"] is not JsonValue autoTeam || !autoTeam.TryGetValue<bool>(out var a)
            || o["deleteTagTeams"] is not JsonValue delete || !delete.TryGetValue<bool>(out var d)
            || o["cardProofRequired"] is not JsonValue proof || !proof.TryGetValue<bool>(out var p))
        {
            _log.LogWarning("friend capabilities malformed or incomplete");
            return null;
        }
        static bool Flag(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        static string? Text(JsonNode? n, int max) => n is JsonValue v && v.TryGetValue<string>(out var t) && !string.IsNullOrWhiteSpace(t) && t.Length <= max ? t.Trim() : null;
        return new FriendCapabilities(s, a, d, p, Flag(o["crossServer"]), Flag(o["presence"]), Text(o["serverId"], 128), Text(o["serverName"], 64));
    }

    public async Task<FriendPage?> Friends(uint pilotId, string tab, string? q, int page, int pageSize, CancellationToken ct)
    {
        var url = $"/friends/{pilotId}?tab={Uri.EscapeDataString(tab)}&page={page}&pageSize={pageSize}" + (string.IsNullOrWhiteSpace(q) ? "" : "&q=" + Uri.EscapeDataString(q.Trim()));
        var node = await Get(url, ct);
        if (node is JsonObject o && (o.ContainsKey("cachedPage") || o.ContainsKey("cachedFor")
            || o["stale"] is JsonValue stale && stale.TryGetValue<bool>(out var s) && s
            || o["readOnly"] is JsonValue readOnly && readOnly.TryGetValue<bool>(out var r) && r))
            throw new FriendRegistryException("friends-authority-unavailable",
                "The friends service could not confirm the outcome. It may have changed. Refresh the list before sending another action.",
                HttpStatusCode.BadGateway);
        return node is null ? null : FriendOps.Page(node, tab);
    }

    public async Task<FriendOutcome> Request(uint fromPilotId, string fromName, uint toPilotId, string source, CancellationToken ct)
    {
        var (node, fail) = await PostTag("/friends/request", new { fromPilotId, fromName, toPilotId, source }, "request", ct);
        if (fail is { } f) return new FriendOutcome(toPilotId, f);
        return new FriendOutcome(toPilotId, FriendOps.Result(node?["result"]));
    }

    public async Task<IReadOnlyList<FriendOutcome>> Act(string op, uint pilotId, string name, IReadOnlyList<uint> others, bool deleteTagTeams, string source, CancellationToken ct)
    {
        if (!FriendOps.Bulk.Contains(op)) throw new ArgumentException("unknown friend action", nameof(op));
        var (node, fail) = await PostTag("/friends/" + op, new { pilotId, name, others, deleteTagTeams, source }, op, ct);
        if (fail is { } f) return others.Select(o => new FriendOutcome(o, f)).ToList();
        if (node?["results"] is not JsonArray arr) return others.Select(o => new FriendOutcome(o, FriendResult.Down)).ToList();
        return arr.OfType<JsonObject>().Select(x => new FriendOutcome(
            x["pilotId"] is JsonValue v && v.TryGetValue<uint>(out var p) ? p : 0, FriendOps.Result(x["result"]))).ToList();
    }

    public async Task<bool> UpdateName(uint pilotId, string name, CancellationToken ct)
    {
        if (pilotId == 0 || string.IsNullOrWhiteSpace(name)) return false;
        var (node, fail) = await PostTag("/names", new { pilotId, name = name.Trim() }, "name", ct);
        return fail is null && node is not null;
    }

    public async Task<FriendHomeResult?> SetHome(uint pilotId, string serverId, CancellationToken ct)
    {
        if (pilotId == 0 || string.IsNullOrWhiteSpace(serverId)) return null;
        var (node, fail) = await PostTag("/friends/home", new { pilotId, serverId }, "home", ct);
        if (fail is not null || node is not JsonObject o) return null;
        var moved = o["moved"] is JsonValue mv && mv.TryGetValue<bool>(out var m) && m;
        var merged = o["merged"] is JsonValue gv && gv.TryGetValue<int>(out var g) ? g : 0;
        var name = o["name"] is JsonValue nv && nv.TryGetValue<string>(out var n) ? n : null;
        return new FriendHomeResult(true, moved, merged, name, moved
            ? "Your friends list now lives on this server."
            : "Your friends list already lives on this server.");
    }

    public async Task<IReadOnlyList<uint>?> BlockedIds(uint pilotId, int max, CancellationToken ct)
    {
        var node = await Get($"/friends/{pilotId}/blocked?max={Math.Clamp(max, 0, 1000)}", ct);
        if (node is null) return null;
        var arr = node as JsonArray ?? node["ids"] as JsonArray ?? node["items"] as JsonArray;
        return arr?.Select(x => x is JsonValue v && v.TryGetValue<long>(out var l) && l > 0 && l <= uint.MaxValue ? (uint)l : 0u).Where(x => x != 0).ToList() ?? new List<uint>();
    }

    /// <summary>403 with X-Tag-Key: pilot-claimed means this Client's key does not own that pilot (another Client does).</summary>
    internal static bool IsPilotClaimed(HttpResponseMessage resp)
        => resp.StatusCode == HttpStatusCode.Forbidden
           && resp.Headers.TryGetValues("X-Tag-Key", out var tk)
           && tk.Any(v => string.Equals(v, "pilot-claimed", StringComparison.OrdinalIgnoreCase));

    private async Task<(JsonNode? Node, FriendResult? Fail)> PostTag(string path, object body, string what, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.PostAsJsonAsync(_base + path, body, ct);
            if (IsPilotClaimed(resp))
            {
                _log.LogWarning("tag {What}: HTTP 403 (this player is already claimed on the matchmaker)", what);
                return (null, FriendResult.PilotClaimed);
            }
            await ThrowFriendFailure(resp, ct);
            if (!resp.IsSuccessStatusCode) { _log.LogWarning("tag {What}: HTTP {Status}", what, (int)resp.StatusCode); return (null, FriendResult.Down); }
            var text = await resp.Content.ReadAsStringAsync(ct);
            return (string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text), null);
        }
        catch (Exception ex) when (ex is (HttpRequestException or TaskCanceledException or JsonException) and not FriendRegistryException)
        {
            _log.LogWarning("tag registry unreachable: {Error}", Redact.Text(ex.Message));
            return (null, FriendResult.Down);
        }
    }

    private async Task ThrowFriendFailure(HttpResponseMessage response, CancellationToken ct, string? requestedPath = null)
    {
        if (response.IsSuccessStatusCode) return;
        string? code;
        JsonNode? node = null;
        if (IsPilotClaimed(response)) code = "pilot-claimed";
        else
        {
            try { node = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)); }
            catch (JsonException) { return; }
            code = node is JsonObject o && o["error"] is JsonValue v && v.TryGetValue<string>(out var error) ? error : null;
        }
        var message = code switch
        {
            "pilot-claimed" =>
                "This Friend ID belongs to another card. Ask the server operator to check it. Don't create a new card.",
            "friends-identity-conflict" or "friends-identity-diverged" =>
                "This card and Friend ID don't match. Ask the server operator to check them. Don't create a new card.",
            "friends-identity-unseeded" =>
                "One of these cards or Friend IDs isn't ready for shared friends yet. Ask the server operator for help. Don't create a new card.",
            "friends-proof-required" or "pilot-proof-mismatch" =>
                "We couldn't confirm this card's Friend ID. Sign in with the correct card, or ask the server operator for help.",
            "friends-restricted-key-required" or "friends-authority-auth" =>
                "The shared friends connection needs the operator's attention. Do not replace this Client's key.",
            "friends-tags-local" =>
                "Shared friends do not delete regional tag teams. Remove the friendship without deleting teams, then manage teams separately.",
            "friends-proof-replayed" =>
                "This friends action was already submitted. Refresh the list before choosing another action.",
            "friends-identity-limit" or "friends-proof-limit" or "friends-authority-busy" =>
                "The friends service is at its limit. Refresh the list before another action; ask the operator if this continues.",
            "friends-card-proof-limit" =>
                "This card has sent too many friend changes for now. Wait a few minutes, then refresh the list before making another change.",
            "friends-storage-unavailable" or "friends-authority-unavailable" or "friends-authority-timeout" =>
                "The friends service could not confirm the outcome. It may have changed. Refresh the list before sending another action.",
            "friends-forwarding-loop" =>
                "The shared friends connection has a routing error. Ask the operator to check its authority configuration.",
            // [2026-12-14] cross-server friends (one plain line each)
            "friends-home-unreachable" =>
                "Your friends server didn't answer, so nothing changed. Try again in a few minutes.",
            "friends-home-refused" or "friends-home-moved" =>
                "Your friends list couldn't be moved right now. Try again in a few minutes.",
            "friends-card-mismatch" or "friends-proof" =>
                "This card doesn't match that Friend ID, so nothing changed.",
            "friends-cross-server-off" or "friends-home-other-server" or "friends-home-not-eligible" =>
                "This server can't hold your friends list. Nothing changed.",
            "friends-authority-required" =>
                "Shared friends are not set up on this server, so nothing was changed. Ask the operator to check its friends configuration.",
            _ => null,
        };
        if (message is null || code is null) return;
        _log.LogWarning("friend registry refused request: {Code} (HTTP {Status})", code, (int)response.StatusCode);
        // The matchmaker answers 503 when its routing is missing. Report it as a bad upstream (502), not as this Client being unavailable.
        var status = code == "friends-authority-required" && response.StatusCode == HttpStatusCode.ServiceUnavailable
            ? HttpStatusCode.BadGateway : response.StatusCode;
        throw new FriendRegistryException(code, message, status)
        {
            CachedRead = ParseCachedRead(node, code, status, requestedPath),
        };
    }

    private static CachedFriendRead? ParseCachedRead(JsonNode? node, string code, HttpStatusCode status, string? path)
    {
        static bool True(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        static int Number(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : -1;
        if (path is null || !((status == HttpStatusCode.BadGateway && code == "friends-authority-unavailable")
            || (status == HttpStatusCode.GatewayTimeout && code == "friends-authority-timeout"))
            || node is not JsonObject o || o["ok"] is not JsonValue ok || !ok.TryGetValue<bool>(out var success) || success
            || !True(o["stale"]) || !True(o["readOnly"])
            || o["cachedFor"] is not JsonObject who || o["cachedPage"] is not JsonObject cached) return null;
        var uri = new Uri("http://registry.invalid" + path);
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2 || segments[0] != "friends" || !uint.TryParse(segments[1], out var pilot)
            || who["pilotId"] is not JsonValue pv || !pv.TryGetValue<uint>(out var cachedPilot) || pilot != cachedPilot) return null;
        var args = System.Web.HttpUtility.ParseQueryString(uri.Query);
        var tab = args["tab"] ?? "friends";
        if (Text(who["tab"]) != tab || !FriendOps.Tabs.Contains(tab)
            || Text(who["q"]) != (args["q"] ?? "") || Text(who["sort"]) != (args["sort"] ?? "")
            || Text(who["dir"]) != (args["dir"] ?? "")
            || Number(who["page"]) != (int.TryParse(args["page"], out var page) ? page : 1)
            || Number(who["pageSize"]) != (int.TryParse(args["pageSize"], out var size) ? size : 25)) return null;
        var age = Number(o["cacheAgeSeconds"]);
        var max = Number(o["cacheMaxAgeSeconds"]);
        var savedAt = Text(o["cachedAtUtc"]);
        if (max is < 1 or > 300 || age < 0 || age > max
            || savedAt is null || !savedAt.Contains('T') || !(savedAt.EndsWith('Z') || savedAt.EndsWith("+00:00", StringComparison.Ordinal))
            || !DateTimeOffset.TryParse(savedAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var at) || at.Offset != TimeSpan.Zero
            || Text(cached["tab"]) != tab || Number(cached["page"]) < 1 || Number(cached["pageSize"]) < 1
            || Number(cached["total"]) < 0 || Number(cached["totalPages"]) < 1
            || cached["items"] is not JsonArray items || items.Count > 100
            || cached["counts"] is not JsonObject counts
            || new[] { "friends", "incoming", "outgoing", "blocked" }.Any(k => Number(counts[k]) < 0)
            || items.Any(x => x is not JsonObject row || row["pilotId"] is not JsonValue id
                || !id.TryGetValue<uint>(out var value) || value == 0)) return null;
        var parsed = FriendOps.Page(cached, tab);
        return parsed is null ? null : new CachedFriendRead(parsed, at, age, max);
    }
}
