using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Security;
using Microsoft.Extensions.Logging;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>A custom room as the cab and LM need it (docs/spec/CUSTOM-MATCH-ROOMS.md).</summary>
public sealed record RoomInfo(
    uint RoomId, string Code, uint TagType, uint MatchingType, DateTimeOffset Start, DateTimeOffset End, string Name,
    uint? MemberCount, uint? MemberLimit, uint ClassIdMin, uint ClassIdMax, uint? RuleType, uint? FesRuleType, uint? WorldId,
    uint? Timer, bool? RevengeFlag, bool? RandomStageOnly, uint? WinRateMin, uint? WinRateMax, uint? GradeIdMin, uint? GradeIdMax)
{
    /// <summary>[2026-11-19] Who made the room (owner controls on the web page). 0 when the registry didn't say.</summary>
    public uint OwnerPilotId { get; init; }
    public string OwnerName { get; init; } = "";
    /// <summary>Member pilot ids and names, when the registry sends them (rooms the pilot is in; never from a code lookup).</summary>
    public IReadOnlyList<uint> Members { get; init; } = Array.Empty<uint>();
    public IReadOnlyList<string> MemberNames { get; init; } = Array.Empty<string>();
    /// <summary>Preset room comment number (0 = none).</summary>
    public uint? Comment { get; init; }
    /// <summary>[2026-11-23 room federation] Name of the server that keeps the room (its home), when the matchmaker is
    /// federated. A room works from cabs on any peer server; the match is made on this one. Empty on a single server.</summary>
    public string HomeServer { get; init; } = "";
}

public interface IRoomRegistry
{
    /// <summary>Rooms the pilot is in today. Null when the registry is unreachable or not configured.</summary>
    Task<IReadOnlyList<RoomInfo>?> RoomsFor(uint pilotId, CancellationToken ct);
    /// <summary>The pilot's picked room if it is open now; null when none or unreachable.</summary>
    Task<RoomInfo?> SelectedFor(uint pilotId, CancellationToken ct);
    /// <summary>Records the pick. False when the pilot isn't a member or the registry is unreachable.</summary>
    Task<bool> Register(uint pilotId, uint roomId, CancellationToken ct);
    bool Configured { get; }
}

/// <summary>No matchmaker configured: no rooms, picks are refused.</summary>
public sealed class NoRoomRegistry : IRoomRegistry
{
    public bool Configured => false;
    public Task<IReadOnlyList<RoomInfo>?> RoomsFor(uint pilotId, CancellationToken ct) => Task.FromResult<IReadOnlyList<RoomInfo>?>(null);
    public Task<RoomInfo?> SelectedFor(uint pilotId, CancellationToken ct) => Task.FromResult<RoomInfo?>(null);
    public Task<bool> Register(uint pilotId, uint roomId, CancellationToken ct) => Task.FromResult(false);
}

/// <summary>
/// Client for the shared room registry on the matchmaker (licensed exvs2-matchmaking docs/CUSTOM_ROOMS.md, `/tag/rooms`).
/// Every call carries the shared tag secret header; the secret is never logged. Room codes are only ever sent in
/// request bodies and are masked in logs. A missing or old matchmaker (404) is treated as "registry down".
/// </summary>
public sealed partial class RoomRegistryClient : IRoomRegistry, IDisposable
{
    public void Dispose() => _http.Dispose();
    private readonly HttpClient _http;
    private readonly string _base;
    private readonly ILogger _log;

    public RoomRegistryClient(HttpClient http, string tagBaseUrl, string? secret, ILogger log)
    {
        _http = http;
        _base = tagBaseUrl.TrimEnd('/');
        _log = log;
        if (!string.IsNullOrEmpty(secret)) _http.DefaultRequestHeaders.Add("X-Tag-Secret", secret);
    }

    public bool Configured => true;

    public async Task<IReadOnlyList<RoomInfo>?> RoomsFor(uint pilotId, CancellationToken ct)
    {
        var node = await Get($"/rooms/pilot/{pilotId}", ct);
        if (node is null) return null;
        var arr = node as JsonArray ?? node["rooms"] as JsonArray ?? node["items"] as JsonArray;
        if (arr is null) return Array.Empty<RoomInfo>();
        var parsed = arr.Select(Parse).ToList();
        var unread = parsed.Count(r => r is null);
        if (unread > 0) _log.LogWarning("room registry list: {Unread} of {Total} rooms could not be read", unread, parsed.Count);
        return parsed.Where(r => r is not null).Select(r => r!).ToList();
    }

    public async Task<RoomInfo?> SelectedFor(uint pilotId, CancellationToken ct)
    {
        var node = await Get($"/rooms/pilot/{pilotId}/selected", ct);
        if (node is null) return null;
        return Parse(node["room"] ?? node);
    }

    public async Task<bool> Register(uint pilotId, uint roomId, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.PostAsJsonAsync(_base + "/rooms/register", new { pilotId, roomId }, ct);
            if (!resp.IsSuccessStatusCode) { _log.LogWarning("room registry register: HTTP {Status}", (int)resp.StatusCode); return false; }
            var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
            return IsOk(node?["status"]);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log.LogWarning("room registry unreachable: {Error}", Redact.Text(ex.Message));
            return false;
        }
    }

    private async Task<JsonNode?> Get(string path, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(_base + path, ct);
            if (resp.StatusCode == HttpStatusCode.NoContent) return new JsonObject();
            if (!resp.IsSuccessStatusCode)
            {
                if (path.StartsWith("/friends/", StringComparison.Ordinal)) await ThrowFriendFailure(resp, ct, path);
                _log.LogWarning("room registry {Path}: HTTP {Status}", path.Split('/')[1], (int)resp.StatusCode);
                return null;
            }
            var text = await resp.Content.ReadAsStringAsync(ct);
            return string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text);
        }
        catch (Exception ex) when (ex is (HttpRequestException or TaskCanceledException or JsonException) and not FriendRegistryException)
        {
            _log.LogWarning("room registry unreachable: {Error}", Redact.Text(ex.Message));
            return null;
        }
    }

    internal static bool IsOk(JsonNode? status) => status is JsonValue v &&
        ((v.TryGetValue<string>(out var s) && s.Equals("Ok", StringComparison.OrdinalIgnoreCase)) || (v.TryGetValue<int>(out var i) && i == 0));

    /// <summary>Tolerant parse: accepts the field spellings the registry has used (roomId/id/tagId, startUtc as ISO or Unix seconds).</summary>
    internal static RoomInfo? Parse(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        uint? U(params string[] names)
        {
            foreach (var name in names)
                if (o[name] is JsonValue v)
                {
                    if (v.TryGetValue<uint>(out var u)) return u;
                    if (v.TryGetValue<long>(out var l) && l >= 0 && l <= uint.MaxValue) return (uint)l;
                    if (v.TryGetValue<string>(out var s) && uint.TryParse(s, out var p)) return p;
                }
            return null;
        }
        bool? B(string name) => o[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
        string S(params string[] names)
        {
            foreach (var name in names) if (o[name] is JsonValue v && v.TryGetValue<string>(out var s)) return s;
            return "";
        }
        DateTimeOffset? D(params string[] names)
        {
            foreach (var name in names)
                if (o[name] is JsonValue v)
                {
                    if (v.TryGetValue<long>(out var secs)) return DateTimeOffset.FromUnixTimeSeconds(secs);
                    if (v.TryGetValue<string>(out var s) && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal, out var d)) return d;
                }
            return null;
        }
        var id = U("roomId", "id", "tagId");
        if (id is null or 0) return null;
        var start = D("startUtc", "start", "startDate", "opensAt");
        // The live matchmaker stores the close time as expiresUtc (CustomRoom.ExpiresUtc).
        // endUtc / end / endDate / closesAt are the names older docs and this Client's tests use.
        var end = D("endUtc", "expiresUtc", "expires", "expiryUtc", "expiresAt", "end", "endDate", "closesAt");
        if (start is null || end is null) return null;
        var members = o["members"] is JsonArray ma ? ma.Select(x => x is JsonValue xv && xv.TryGetValue<long>(out var l) && l > 0 && l <= uint.MaxValue ? (uint)l : 0u).Where(x => x != 0).ToList() : new List<uint>();
        var names = new List<string>();
        if (o["memberNames"] is JsonObject mn)
            foreach (var m in members.Count > 0 ? members.Select(x => x.ToString(System.Globalization.CultureInfo.InvariantCulture)) : mn.Select(kv => kv.Key))
                if (mn[m] is JsonValue nv && nv.TryGetValue<string>(out var nm)) names.Add(nm);
        return new RoomInfo(id.Value, S("code", "registrationCode"), U("tagType") ?? 2, U("matchingType") ?? 1, start.Value, end.Value,
            S("name", "tagName"), U("memberCount", "currentNum") ?? (members.Count > 0 ? (uint)members.Count : U("members")), U("memberLimit"), U("classIdMin") ?? 1, U("classIdMax") ?? 4,
            U("ruleType"), U("fesRuleType"), U("worldId"), U("timer"), B("revengeFlag"), B("randomStageOnly"),
            U("winRateLower", "winRateMin"), U("winRateUpper", "winRateMax"), U("gradeIdMin"), U("gradeIdMax"))
        {
            OwnerPilotId = U("ownerPilotId") ?? 0, OwnerName = S("ownerName"), Members = members, MemberNames = names, Comment = U("comment"),
            HomeServer = S("homeServer"),
        };
    }
}
