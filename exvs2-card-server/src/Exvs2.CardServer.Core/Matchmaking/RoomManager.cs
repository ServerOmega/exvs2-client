using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Security;
using Microsoft.Extensions.Logging;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>[2026-11-19] Room outcome names, the same set the matchmaker's registry answers with (number or name).</summary>
public enum RoomStatus { Ok = 0, NotFound = 1, Full = 2, NotMember = 3, TooManyRooms = 4, Invalid = 5, NotOwner = 6, NotAllowed = 7,
    /// <summary>[2026-11-23 room federation] The room lives on another server of the federation that did not answer.</summary>
    HomeUnreachable = 8, Down = 100,
    /// <summary>[2026-12-08 presence] The matchmaker is too old for this call (joining a public room from the player list).</summary>
    Unsupported = 101 }

public sealed record RoomOutcome(RoomStatus Status, RoomInfo? Room = null, string? Error = null)
{
    public bool Ok => Status == RoomStatus.Ok;
    public static RoomOutcome RegistryDown => new(RoomStatus.Down, null, "The matchmaker's room registry did not answer.");
}

/// <summary>What the owner fills in to make a room. Times are UTC; null = now / the registry's daily reset.</summary>
public sealed record RoomCreate(string Name, uint TagType, uint MatchingType, uint MemberLimit, uint RuleType = 1, uint FesRuleType = 0, uint Comment = 0,
    uint? ClassIdMin = null, uint? ClassIdMax = null, uint? WinRateLower = null, uint? WinRateUpper = null,
    DateTimeOffset? StartUtc = null, DateTimeOffset? EndUtc = null, uint Timer = 0, bool RevengeFlag = false, bool RandomStageOnly = false);

/// <summary>
/// [2026-11-19] Making, joining, leaving and closing custom rooms on the matchmaker's shared registry (`/tag/rooms`,
/// licensed exvs2-matchmaking CUSTOM_ROOMS.md). Codes travel in request bodies only and are masked in logs.
/// </summary>
public interface IRoomManager
{
    Task<RoomOutcome> Create(uint ownerPilotId, string ownerName, RoomCreate c, CancellationToken ct);
    Task<RoomOutcome> Join(string code, uint pilotId, string name, CancellationToken ct);
    Task<RoomOutcome> Leave(string code, uint pilotId, CancellationToken ct);
    Task<RoomOutcome> Close(string code, uint pilotId, CancellationToken ct);
    /// <summary>Room settings by code (no member ids). NotFound when there is no such room.</summary>
    Task<RoomOutcome> Lookup(string code, CancellationToken ct);
    /// <summary>[2026-12-08 presence] Join a PUBLIC room by its id (a player list's join link; no code). The matchmaker forwards it
    /// to the room's home when that is a linked server. Private rooms answer NotFound; older matchmakers Unsupported.</summary>
    Task<RoomOutcome> JoinPublic(long roomId, uint pilotId, string name, CancellationToken ct) =>
        Task.FromResult(new RoomOutcome(RoomStatus.Unsupported));
}

public static class RoomCodes
{
    /// <summary>"abc-def", " ABCDEF " → "ABCDEF". Null when it isn't 4-12 letters/digits.</summary>
    public static string? Normalize(string? code)
    {
        if (code is null) return null;
        var c = new string(code.Where(ch => ch is not ('-' or ' ' or '\t')).ToArray()).ToUpperInvariant();
        return c.Length is >= 4 and <= 12 && c.All(char.IsAsciiLetterOrDigit) ? c : null;
    }
}

internal static class RoomWire
{
    internal static RoomStatus Status(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return Enum.IsDefined(typeof(RoomStatus), i) ? (RoomStatus)i : RoomStatus.Invalid;
            if (v.TryGetValue<string>(out var s) && Enum.TryParse<RoomStatus>(s, true, out var e)) return e;
        }
        return RoomStatus.Invalid;
    }

    internal static object CreateBody(uint owner, string ownerName, RoomCreate c) => new
    {
        ownerPilotId = owner, ownerName, name = c.Name, tagType = c.TagType, matchingType = c.MatchingType, ruleType = c.RuleType,
        memberLimit = c.MemberLimit, fesRuleType = c.FesRuleType, comment = c.Comment,
        classIdMin = c.ClassIdMin, classIdMax = c.ClassIdMax, winRateLower = c.WinRateLower, winRateUpper = c.WinRateUpper,
        timer = c.Timer, revengeFlag = c.RevengeFlag, randomStageOnly = c.RandomStageOnly,
        startUtc = c.StartUtc?.UtcDateTime, endUtc = c.EndUtc?.UtcDateTime,
    };
}

public sealed partial class RoomRegistryClient : IRoomManager
{
    public Task<RoomOutcome> Create(uint ownerPilotId, string ownerName, RoomCreate c, CancellationToken ct) =>
        PostRoom("/rooms", RoomWire.CreateBody(ownerPilotId, ownerName, c), "create", null, ct);
    public Task<RoomOutcome> Join(string code, uint pilotId, string name, CancellationToken ct) => PostRoom("/rooms/join", new { code, pilotId, name }, "join", code, ct);
    public Task<RoomOutcome> Leave(string code, uint pilotId, CancellationToken ct) => PostRoom("/rooms/leave", new { code, pilotId }, "leave", code, ct);
    public Task<RoomOutcome> Close(string code, uint pilotId, CancellationToken ct) => PostRoom("/rooms/close", new { code, pilotId }, "close", code, ct);
    public Task<RoomOutcome> JoinPublic(long roomId, uint pilotId, string name, CancellationToken ct) =>
        PostRoom("/rooms/join-public", new { roomId, pilotId, name }, "join-public", null, ct, notFoundIsUnsupported: true);

    public async Task<RoomOutcome> Lookup(string code, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.PostAsJsonAsync(_base + "/rooms/lookup", new { code }, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                // an old matchmaker has no /tag/rooms at all: a 404 without our JSON shape means "registry down"
                var body = await resp.Content.ReadAsStringAsync(ct);
                return body.Contains("status", StringComparison.OrdinalIgnoreCase) ? new RoomOutcome(RoomStatus.NotFound) : RoomOutcome.RegistryDown;
            }
            if (resp.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                // [2026-11-23 room federation] the room's home server (another matchmaker) did not answer
                try
                {
                    var down = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
                    if ((int?)down?["status"] == (int)RoomStatus.HomeUnreachable)
                        return new RoomOutcome(RoomStatus.HomeUnreachable, null, (string?)down["error"]);
                }
                catch (System.Text.Json.JsonException) { }
            }
            if (!resp.IsSuccessStatusCode) { _log.LogWarning("room registry lookup: HTTP {Status}", (int)resp.StatusCode); return RoomOutcome.RegistryDown; }
            var node = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct));
            var payload = node?["room"] ?? node;
            var room = Parse(payload);
            if (room is not null) return new RoomOutcome(RoomStatus.Ok, room);
            // A 200 body that looks like a room but is missing fields we need is not "no such room".
            if (payload is JsonObject o && (o["roomId"] is not null || o["id"] is not null || o["startUtc"] is not null || o["expiresUtc"] is not null || o["endUtc"] is not null))
                return new RoomOutcome(RoomStatus.Invalid, null, "The matchmaker sent a room this Client couldn't read.");
            return new RoomOutcome(RoomStatus.NotFound);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log.LogWarning("room registry unreachable: {Error}", Redact.Text(ex.Message));
            return RoomOutcome.RegistryDown;
        }
    }

    private async Task<RoomOutcome> PostRoom(string path, object body, string what, string? code, CancellationToken ct, bool notFoundIsUnsupported = false)
    {
        try
        {
            using var resp = await _http.PostAsJsonAsync(_base + path, body, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (resp.StatusCode == HttpStatusCode.BadRequest) return new RoomOutcome(RoomStatus.Invalid, null, "The registry refused the request.");
            if (notFoundIsUnsupported && resp.StatusCode == HttpStatusCode.NotFound) return new RoomOutcome(RoomStatus.Unsupported);
            if (!resp.IsSuccessStatusCode)
            {
                _log.LogWarning("room registry {What}: HTTP {Status} code={Code}", what, (int)resp.StatusCode, Redact.RoomCode(code));
                return RoomOutcome.RegistryDown;   // 404 = a matchmaker from before /tag/rooms
            }
            var node = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
            var st = RoomWire.Status(node?["status"]);
            var room = Parse(node?["room"]);
            var err = node?["error"] is JsonValue ev && ev.TryGetValue<string>(out var es) ? es
                : node?["message"] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms : null;
            _log.LogInformation("room {What} status={Status} room={Room} code={Code}", what, st, room?.RoomId, Redact.RoomCode(code ?? room?.Code));
            return new RoomOutcome(st, room, err);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log.LogWarning("room registry unreachable: {Error}", Redact.Text(ex.Message));
            return RoomOutcome.RegistryDown;
        }
    }
}
