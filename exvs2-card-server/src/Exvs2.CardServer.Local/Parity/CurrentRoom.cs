using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Exvs2.CardServer.Core.Play;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>[2026-11-20 current room] One seat of the room view (exvs2-lobbies GET /tag/room/{pilotId}), already filtered
/// to the public fields. Pk / Sk are the matchmaker's per-room hashes (<see cref="SeatKeys"/>), never ids or serials.</summary>
public sealed partial record RoomSeat(
    [property: JsonPropertyName("side")] int Side,
    [property: JsonPropertyName("you")] bool You,
    [property: JsonPropertyName("cpu")] bool Cpu,
    [property: JsonPropertyName("home")] string Home,
    [property: JsonPropertyName("server")] string? Server,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("hidden")] bool Hidden,
    [property: JsonPropertyName("region")] string? Region,
    [property: JsonPropertyName("bars")] int Bars,
    [property: JsonPropertyName("connection")] string Connection,
    [property: JsonPropertyName("quality")] string Quality,
    [property: JsonPropertyName("favMsId")] uint FavMsId,
    [property: JsonPropertyName("classId")] uint ClassId,
    [property: JsonPropertyName("grade")] uint Grade,
    [property: JsonPropertyName("pk")] string? Pk,
    [property: JsonPropertyName("sk")] string? Sk,
    [property: JsonPropertyName("pingMs")] int? PingMs = null,
    [property: JsonPropertyName("pingMaxMs")] int? PingMaxMs = null,
    [property: JsonPropertyName("pingSource")] string? PingSource = null,
    [property: JsonPropertyName("serverRttMs")] int? ServerRttMs = null)
{
    /// <summary>[2026-11-22 profiles] Opaque profile key when this player shares a profile (null = not sharing).</summary>
    [JsonPropertyName("profileKey"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileKey { get; init; }

    /// <summary>[2026-12-17 friend id] The seat's Friend ID (pilot id) when the matchmaker sends it (0 = older matchmaker).</summary>
    [JsonIgnore]
    public uint PilotId { get; init; }

    /// <summary>[2026-12-06 room data] The post-match report this player's own Client shared (newer matchmakers only).
    /// Not kept in snapshots: <see cref="SharedReportStore"/> keeps it.</summary>
    [JsonIgnore]
    public SharedReport? Shared { get; init; }

    /// <summary>[2026-12-06 room data] This cab's own live delay / stalls as its Client sent them (newer matchmakers only).</summary>
    [JsonIgnore]
    public SeatLiveShared? LiveShared { get; init; }

    public MatchNet.SeatInfo Info() => new(Pk, Sk, Name, Hidden, Server, Region, Bars, Connection, Quality, Home);
    /// <summary>Snapshot copies drop live numbers, but keep the room's relay slot to identify later connection-failure reports.</summary>
    public RoomSeat WithoutLive() => this with { PingMs = null, PingMaxMs = null, PingSource = null, ServerRttMs = null, Shared = null, LiveShared = null, Relayed = false };
}

public sealed partial record RoomSnap(
    [property: JsonPropertyName("roomId")] uint RoomId,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("crossServer")] bool CrossServer,
    [property: JsonPropertyName("hostServer")] string? HostServer,
    [property: JsonPropertyName("ageSeconds")] double AgeSeconds,
    [property: JsonPropertyName("seats")] IReadOnlyList<RoomSeat> Seats);

/// <summary>[2026-12-06 room data] A cab's own live numbers, sent by its Client through the matchmaker.</summary>
public sealed record SeatLiveShared(int? Delay, int? StartDelay, long? StallEvents, long? StallFrames, double? LossPercent);

/// <summary>[2026-11-22 drops] The matchmaker marked this player as having dropped out of the match (a disconnect or a
/// failed load). Kept in snapshots (it is not a live number). Older matchmakers never send it.</summary>
public sealed partial record RoomSeat
{
    [JsonPropertyName("dropped"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Dropped { get; init; }

    /// <summary>[2026-11-24 first drop] This seat was the first one named in the earliest drop report (the game has no
    /// per-seat disconnect time). Left out when not, so older snapshots and matchmakers stay readable.</summary>
    [JsonPropertyName("firstDrop"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FirstDrop { get; init; }

    /// <summary>[2026-12-16 load exit] "quit", "killed", or "closed" when a Client saw this player's game leave during
    /// loading. Null when the matchmaker didn't say. Not inferred from a lost connection. See <see cref="LoadExit"/>.</summary>
    [JsonPropertyName("loadExit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LoadExit { get; init; }

    /// <summary>[2026-12-16 load exit] How many quit or process-end-during-loading reports the server has for this player
    /// lately (2–99). Null when it didn't say. Connection failures are not part of this count.</summary>
    [JsonPropertyName("loadExitCount"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LoadExitCount { get; init; }

    /// <summary>[2026-12-09 relay indicator] The matchmaker says this seat's game data goes through its relay right now. Only a
    /// matchmaker that carries the room's relay says so; older ones and rooms relayed elsewhere never send it (= direct or
    /// unknown, show nothing). A live fact, so snapshots drop it (<see cref="WithoutLive"/>).</summary>
    [JsonPropertyName("relayed"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Relayed { get; init; }

    /// <summary>[2026-12-09 relay indicator] The seat's slot (0-7) in the room's relay session; the hook's relay state names seats
    /// slot + 1. Lets this Client match its own cab's relay state to seats. Null = no relay for the room, or an older matchmaker.</summary>
    [JsonPropertyName("relaySlot"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RelaySlot { get; init; }

    /// <summary>[2026-12-11 room issues] Why this seat had trouble in this room, as words from <see cref="RoomIssueWire"/> (never joined,
    /// never reached the relay, old hook, could not be heard; port words only on the asking player's own seat). Null = nothing
    /// known, or an older matchmaker. Kept in snapshots (not a live number) except the self-only port words.</summary>
    [JsonPropertyName("issues"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Issues { get; init; }

    /// <summary>[2026-12-11 room issues] With the "dead" word: "silent" (it stopped responding) or "unreachable" (nothing came through).</summary>
    [JsonPropertyName("deadKind"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeadKind { get; init; }

    /// <summary>[2026-12-13 room disconnect v2] With the "pair" word: the other seat's per-room key (the two couldn't connect to each other).</summary>
    [JsonPropertyName("pairWith"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PairWith { get; init; }

    /// <summary>[2026-12-13 room ipv6 tag] Whether this player's PC has usable IPv6, as its own Client said through the matchmaker (a yes / no
    /// flag, never an address). Null = not reported (an older Client or matchmaker, or no answer): nothing is shown. Kept in snapshots
    /// (a fact about the PC, not a live number).</summary>
    [JsonPropertyName("ipv6"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Ipv6 { get; init; }

    /// <summary>[2026-12-20 VPN tag] This player's Client said their game traffic goes through a VPN (through the matchmaker). False when not said.</summary>
    [JsonPropertyName("vpn"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Vpn { get; init; }
}

/// <summary>[2026-11-22 drops] "drop" when the matchmaker ended this room because a player dropped out (null = still on,
/// or an older matchmaker). EndedAgoSeconds: how long ago.</summary>
public sealed partial record RoomSnap
{
    [JsonPropertyName("ended"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Ended { get; init; }
    [JsonPropertyName("endedAgoSeconds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? EndedAgoSeconds { get; init; }

    /// <summary>[2026-12-10 room outcome] Why the room ended, from the matchmaker: played / failed / noshow / drop (null = the server
    /// doesn't say; "ended" keeps its old meaning, "drop").</summary>
    [JsonPropertyName("endReason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EndReason { get; init; }
}

/// <summary>What the matchmaker said about one card's room.</summary>
public enum RoomAnswer { InRoom, NotInRoom, Unsupported, Failed, Refused }

/// <summary>GET {base}/tag/room/{pilotId} with X-Tag-Secret. Same base URL, 3 s timeout and size cap as the player list.</summary>
public sealed class CurrentRoomClient
{
    public const int MaxSeats = 8;
    private readonly HttpClient _http;

    public CurrentRoomClient(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(Core.Matchmaking.PilotProofSigner.Wrap(handler ?? Core.Matchmaking.MmHttp.Signed(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }, 64 * 1024))) { Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize = 64 * 1024 };
        _http.DefaultRequestHeaders.UserAgent.TryParseAdd(Core.BuildInfo.UserAgent);
    }

    public async Task<(RoomAnswer Answer, RoomSnap? Room)> FetchAsync(string? matchUrl, string? secret, uint pilotId, CancellationToken ct)
    {
        var (a, r, _) = await FetchWithRelayAsync(matchUrl, secret, pilotId, ct);
        return (a, r);
    }

    /// <summary>[2026-12-09 relay fallback] The room view plus the asking card's relay grant, when the matchmaker sent one
    /// (field <c>relay</c>; older matchmakers send none). A NotInRoom reply may explicitly authorize an original queued pair
    /// through <c>pairTransport</c>. Neither grant is kept with the room snapshot.</summary>
    public async Task<(RoomAnswer Answer, RoomSnap? Room, RelayGrantInfo? Relay)> FetchWithRelayAsync(string? matchUrl, string? secret, uint pilotId, CancellationToken ct)
    {
        var b = PlayerListClient.BaseUrl(matchUrl);
        if (b is null || string.IsNullOrWhiteSpace(secret) || pilotId == 0) return (RoomAnswer.Failed, null, null);
        using var req = new HttpRequestMessage(HttpMethod.Get, b + "/tag/room/" + pilotId.ToString(CultureInfo.InvariantCulture));
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            // matchmakers from before 2026-11-20 don't have the route
            if (resp.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed) return (RoomAnswer.Unsupported, null, null);
            if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) return (RoomAnswer.Refused, null, null);
            if (!resp.IsSuccessStatusCode) return (RoomAnswer.Failed, null, null);
            JsonObject? o;
            try { o = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)) as JsonObject; } catch (JsonException) { return (RoomAnswer.Failed, null, null); }
            var (answer, room) = Parse(o);
            return (answer, room, answer == RoomAnswer.InRoom ? RelayGrantParse.Parse(o?["relay"]) :
                answer == RoomAnswer.NotInRoom ? RelayGrantParse.ParsePairTransport(o?["pairTransport"]) : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException) { return (RoomAnswer.Failed, null, null); }
    }

    /// <summary>
    /// [2026-11-21 live ping] POST {base}/tag/room/ping with X-Tag-Secret. Seat keys and millisecond RTTs only;
    /// never serials. Older matchmakers return 404 / 405, which we treat as unsupported (false).
    /// </summary>
    /// <param name="self">[2026-12-06 room data] this Client's own cabs' live delay / stalls (sk + numbers), or null.</param>
    public async Task<bool> ReportPingsAsync(string? matchUrl, string? secret, uint roomId,
        IReadOnlyList<(string Sk, int RttMs, int? MaxMs)> seats, CancellationToken ct, IReadOnlyList<(string Sk, SeatLiveShared Live)>? self = null,
        IReadOnlyList<(string Sk, IReadOnlyList<int> Slots)>? relay = null, IReadOnlyList<(string Sk, bool Has)>? ipv6 = null,
        string? pk = null, IReadOnlyList<(string Sk, int RttMs)>? preBattle = null)
    {
        // [2026-12-13 ping limit] the game's own pre-battle ping from the reporter's cab (pk) to each seat: rttMs carries the same number for
        // older matchmakers (an ordinary measured sample), preRttMs tells a newer one it came from the game's pre-battle check
        preBattle ??= Array.Empty<(string, int)>();
        var b = PlayerListClient.BaseUrl(matchUrl);
        self ??= Array.Empty<(string, SeatLiveShared)>();
        relay ??= Array.Empty<(string, IReadOnlyList<int>)>();
        ipv6 ??= Array.Empty<(string, bool)>();
        if (b is null || string.IsNullOrWhiteSpace(secret) || roomId == 0 || (seats.Count == 0 && self.Count == 0 && relay.Count == 0 && ipv6.Count == 0 && preBattle.Count == 0)) return false;
        // [2026-12-09 relay indicator] "self" also carries, per cab with a relay grant, the relay slots of the peers it reaches through the
        // relay (kind "relay"); nothing is added when no cab has a grant, so older matchmakers see the same body as before
        var selfRows = self.Take(MaxSeats).Select(x => (object)new { sk = x.Sk, delay = x.Live.Delay, startDelay = x.Live.StartDelay, stallEvents = x.Live.StallEvents, stallFrames = x.Live.StallFrames, lossPercent = x.Live.LossPercent })
            .Concat(relay.Take(MaxSeats).Select(x => (object)new { sk = x.Sk, kind = "relay", slots = x.Slots.Where(v => v is >= 0 and <= 7).Distinct().Take(8).ToList() }))
            // [2026-12-13 room ipv6 tag] per own cab: does this PC have usable IPv6 (true / false only; unknown is never sent; no address). Older matchmakers ignore the row.
            .Concat(ipv6.Take(MaxSeats).Select(x => (object)new { sk = x.Sk, kind = "v6", ipv6 = x.Has }))
            .ToList();
        var body = JsonSerializer.Serialize(new
        {
            roomId,
            pk = Key(pk),
            seats = seats.Select(s => (object)new { sk = s.Sk, rttMs = s.RttMs, maxRttMs = s.MaxMs })
                .Concat(preBattle.Where(x => x.RttMs is > 0 and < 5000 && Key(x.Sk) is not null).Take(MaxSeats)
                    .Select(x => (object)new { sk = x.Sk, rttMs = x.RttMs, preRttMs = x.RttMs })).ToList(),
            self = selfRows.Count == 0 ? null : selfRows,
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
        using var req = new HttpRequestMessage(HttpMethod.Post, b + "/tag/room/ping") { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed) return false;
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException) { return false; }
    }

    /// <summary>
    /// [2026-11-22 drops] POST {base}/tag/room/drop with X-Tag-Secret: the game on a cab here reported that this match
    /// failed (SaveFailedBattleLogOn). Per-room pilot keys only (the reporter's own seat and the seats the game blamed);
    /// never ids or serials. Older matchmakers answer 404 / 405 (false).
    /// </summary>
    public async Task<bool> ReportDropAsync(string? matchUrl, string? secret, uint roomId, string reporterPk, IReadOnlyList<string> dropped, CancellationToken ct)
    {
        var b = PlayerListClient.BaseUrl(matchUrl);
        if (b is null || string.IsNullOrWhiteSpace(secret) || roomId == 0 || Key(reporterPk) is null) return false;
        var body = JsonSerializer.Serialize(new { roomId, pk = reporterPk, dropped = dropped.Select(Key).Where(k => k is not null).Distinct().Take(MaxSeats).ToList() });
        using var req = new HttpRequestMessage(HttpMethod.Post, b + "/tag/room/drop") { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed) return false;
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException) { return false; }
    }

    /// <summary>
    /// [2026-12-16 load exit] POST {base}/tag/room/load-exit with X-Tag-Secret. This Client saw its own game quit
    /// (<c>quit</c>), the process end without a crash (<c>killed</c>), or the game stop with no readable exit code
    /// (<c>closed</c>) while the hook said the versus screen (loading). The body is the room id, this seat's per-room
    /// key, and that kind. Older matchmakers answer 404 / 405 (false). The server echoes <c>loadExit</c> on the seat
    /// and, if it counts, <c>loadExitCount</c> for quit and killed only.
    /// </summary>
    public async Task<bool> ReportLoadExitAsync(string? matchUrl, string? secret, uint roomId, string reporterPk, string kind, CancellationToken ct)
        => (await ReportLoadExitStatusAsync(matchUrl, secret, roomId, pk: reporterPk, kind, ct)).Ok;

    /// <summary>[2026-12-16 log] Same POST as <see cref="ReportLoadExitAsync"/>, with the HTTP status (null when nothing was
    /// sent or no answer came) and a short result word for the Client log.</summary>
    public async Task<(bool Ok, int? Status, string Result)> ReportLoadExitStatusAsync(string? matchUrl, string? secret, uint roomId, string pk, string kind, CancellationToken ct)
    {
        var b = PlayerListClient.BaseUrl(matchUrl);
        if (b is null || string.IsNullOrWhiteSpace(secret) || roomId == 0 || Key(pk) is null || !LoadExit.IsKind(kind)) return (false, null, "not sent (missing server, key or room)");
        var body = JsonSerializer.Serialize(new { roomId, pk, kind });
        using var req = new HttpRequestMessage(HttpMethod.Post, b + "/tag/room/load-exit") { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            var status = (int)resp.StatusCode;
            if (resp.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed) return (false, status, "server does not support load-exit reports");
            return (resp.IsSuccessStatusCode, status, resp.IsSuccessStatusCode ? "accepted" : "refused");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException) { return (false, null, "no answer (" + ex.GetType().Name + ")"); }
    }

    /// <summary>Only the public fields; anything else is dropped. Bad values become "unknown" / null / 0.
    /// [2026-11-22 drops] Plus the seats' "dropped" flags and the room's "ended" ("drop" only).
    /// [2026-11-24 first drop] Plus "firstDrop" on the seat the matchmaker marked as first (older matchmakers omit it).</summary>
    public static (RoomAnswer, RoomSnap?) Parse(JsonObject? o)
    {
        var (answer, snap) = ParseCore(o);
        // [2026-12-11 room issues] not in a room any more, but the matchmaker still remembers why the last one failed: a stub
        // (room id + seat keys + words) that the room watch merges into the finished room it already holds
        if (answer == RoomAnswer.NotInRoom && snap is null && RoomIssueWire.ParseLastRoom(o?[RoomIssueWire.LastRoomField]) is { } last)
            return (answer, last);
        if (snap is null || o?["room"] is not JsonObject r) return (answer, snap);
        var raw = (r["seats"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Take(MaxSeats).ToList();
        var seats = snap.Seats.Select((s, i) =>
        {
            if (i >= raw.Count || s.Cpu) return s;
            var dropped = B(raw[i]["dropped"]);
            var first = dropped && B(raw[i]["firstDrop"]);
            // [2026-12-06 room data] what the player's own Client shared (only about that same seat)
            var shared = MatchShare.Parse(raw[i]["shared"]) is { } sh && sh.Pk == s.Pk ? sh : null;
            var live = ParseLive(raw[i]["live"] as JsonObject, s.Sk);
            if (shared is not null || live is not null) s = s with { Shared = shared, LiveShared = live };
            // [2026-12-11 room issues] the matchmaker's per-seat trouble words (router words are on every affected seat)
            if (RoomIssueWire.ParseCodes(raw[i]["issues"]) is { } codes)
                s = s with { Issues = codes, DeadKind = codes.Contains(RoomIssueWire.Dead) ? RoomIssueWire.ParseDeadKind(raw[i]["deadKind"]) : null,
                    PairWith = codes.Contains(RoomIssueWire.Pair) ? RoomIssueWire.ParsePairWith(raw[i]["pairWith"]) : null };
            // [2026-12-13 room ipv6 tag] true / false only; anything else (text, numbers, missing) is "not reported"
            if (raw[i]["ipv6"] is JsonValue iv && iv.TryGetValue<bool>(out var has)) s = s with { Ipv6 = has };
            if (raw[i]["vpn"] is JsonValue vpv && vpv.TryGetValue<bool>(out var vpnb) && vpnb) s = s with { Vpn = true };   // [2026-12-20 VPN tag]
            var exit = LoadExit.ParseKind(Str(raw[i]["loadExit"]));
            var count = LoadExit.ParseCount(raw[i]["loadExitCount"]);
            if (exit is not null || count is not null) s = s with { LoadExit = exit, LoadExitCount = count };
            return dropped ? s with { Dropped = true, FirstDrop = first } : s;
        }).ToList();
        if (!seats.Any(s => s.FirstDrop) && seats.Count(s => s.Dropped) == 1)
            seats = seats.Select(s => s.Dropped ? s with { FirstDrop = true } : s).ToList();
        var ended = Str(r["ended"]) == "drop" ? "drop" : null;
        double? ago = ended is not null && r["endedAgoSeconds"] is JsonValue ev && ev.TryGetValue<double>(out var e) && double.IsFinite(e) ? Math.Round(Math.Clamp(e, 0, 86400), 1) : null;
        return (answer, snap with { Seats = seats, Ended = ended, EndedAgoSeconds = ago, EndReason = RoomOutcomeWire.Reason(r[RoomOutcomeWire.EndReasonField]) });
    }

    internal static SeatLiveShared? ParseLive(JsonObject? o, string? sk)
    {
        if (o is null || sk is null || Str(o["sk"]) != sk) return null;
        int? R(string k, int max) => I(o[k]) is int v && v >= 0 && v <= max ? v : null;
        double? loss = o["lossPercent"] is JsonValue lv && double.TryParse(lv.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var l) && double.IsFinite(l) && l >= 0 && l <= 100 ? Math.Round(l, 2) : null;
        var x = new SeatLiveShared(R("delay", 60), R("startDelay", 60), R("stallEvents", 1_000_000), R("stallFrames", 10_000_000), loss);
        return x.Delay is null && x.StallEvents is null && x.StallFrames is null && x.StartDelay is null && x.LossPercent is null ? null : x;
    }

    /// <summary>
    /// [2026-12-06 room data] POST {base}/tag/room/report: the post-match report of one of this Client's players (per-room
    /// keys and numbers only). Older matchmakers answer 404 / 405 (false).
    /// </summary>
    public async Task<bool> ReportResultAsync(string? matchUrl, string? secret, uint roomId, SharedReport report, CancellationToken ct)
    {
        var b = PlayerListClient.BaseUrl(matchUrl);
        if (b is null || string.IsNullOrWhiteSpace(secret) || roomId == 0 || !MatchShare.IsKey(report.Pk)) return false;
        var body = new JsonObject { ["roomId"] = roomId, ["pk"] = report.Pk, ["report"] = MatchShare.ToJson(report) }.ToJsonString();
        using var req = new HttpRequestMessage(HttpMethod.Post, b + "/tag/room/report") { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return false;
            var o = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)) as JsonObject;
            return B(o?["ok"]);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException) { return false; }
    }

    public async Task<bool> ReportPeerRttAsync(string? matchUrl, string? secret, uint roomId, string pk,
        IReadOnlyList<P2PPeerRtt> peers, CancellationToken ct)
    {
        var b = PlayerListClient.BaseUrl(matchUrl);
        if (b is null || string.IsNullOrWhiteSpace(secret) || roomId == 0 || !MatchShare.IsKey(pk) || peers.Count is < 1 or > 8
            || peers.Any(p => !MatchShare.IsKey(p.Sk) || p.P50Ms is < 1 or > 1000 || p.Samples < 1
                || !double.IsFinite(p.AgeSeconds) || p.AgeSeconds is < 0 or > 86400)) return false;
        using var request = new HttpRequestMessage(HttpMethod.Post, b + "/tag/room/peer-rtt")
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { v = 1, roomId, pk, peers }),
        };
        request.Headers.Add("X-Tag-Secret", secret.Trim());
        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) return false;
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) is JsonObject o && B(o["ok"]);
    }

    /// <summary>[2026-12-06 room data] GET {base}/tag/room/reports/{roomId}?pk=: every report shared for a room this card
    /// sat in. Null = not supported or failed; empty = none yet.</summary>
    public async Task<IReadOnlyList<SharedReport>?> FetchReportsAsync(string? matchUrl, string? secret, uint roomId, string askerPk, CancellationToken ct)
    {
        var b = PlayerListClient.BaseUrl(matchUrl);
        if (b is null || string.IsNullOrWhiteSpace(secret) || roomId == 0 || !MatchShare.IsKey(askerPk)) return null;
        using var req = new HttpRequestMessage(HttpMethod.Get, b + "/tag/room/reports/" + roomId.ToString(CultureInfo.InvariantCulture) + "?pk=" + askerPk);
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            if (JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)) is not JsonObject o) return null;
            return (o["reports"] as JsonArray ?? new JsonArray()).Take(MaxSeats).Select(MatchShare.Parse).Where(x => x is not null).Select(x => x!).ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException) { return null; }
    }

    /// <summary>[2026-12-06 room data] GET {base}/tag/room/suit-names: the server's own suit names (id → name), or null.</summary>
    public async Task<Dictionary<string, string>?> FetchSuitNamesAsync(string? matchUrl, string? secret, CancellationToken ct)
    {
        var b = PlayerListClient.BaseUrl(matchUrl);
        if (b is null || string.IsNullOrWhiteSpace(secret)) return null;
        using var req = new HttpRequestMessage(HttpMethod.Get, b + "/tag/room/suit-names");
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            if (JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)) is not JsonObject o || o["suits"] is not JsonObject m) return null;
            return FlairLabels.Parse(new JsonObject { ["suits"] = m.DeepClone() }.ToJsonString()).Suits.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException) { return null; }
    }

    private static (RoomAnswer, RoomSnap?) ParseCore(JsonObject? o)
    {
        if (o is null) return (RoomAnswer.Failed, null);
        if (!B(o["inRoom"]) || o["room"] is not JsonObject r) return (RoomAnswer.NotInRoom, null);
        var id = U(r["roomId"]);
        if (id == 0) return (RoomAnswer.NotInRoom, null);
        var seats = new List<RoomSeat>();
        foreach (var s in (r["seats"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().Take(MaxSeats))
        {
            var cpu = B(s["cpu"]);
            var hidden = !cpu && B(s["hidden"]);
            var cls = hidden ? 0 : CardFlair.Class(U(s["classId"]));
            seats.Add(new RoomSeat((int)Math.Min(U(s["side"]), 2), B(s["you"]), cpu,
                Word(Str(s["home"]), "self", "peer", "cpu"),
                cpu ? null : Label(Str(s["server"])),
                cpu || hidden ? null : PlayerListClient.CleanName(Str(s["name"])),
                hidden,
                cpu || hidden ? null : RegionCodes.Clean(Str(s["region"])) is { Length: > 0 } rg ? rg : null,
                (int)Math.Min(U(s["bars"]), 5),
                Word(Str(s["connection"]), "wired", "wifi"),
                Word(Str(s["quality"]), "stable", "unstable"),
                hidden ? 0 : CardFlair.Ms(U(s["favMsId"])), cls, cls == 0 ? 0 : CardFlair.GradeOf(U(s["grade"])),
                Key(Str(s["pk"])), Key(Str(s["sk"])),
                LivePing.ClampMs(I(s["pingMs"])), LivePing.ClampMs(I(s["pingMaxMs"])),
                LivePing.Word(LivePing.ParseSource(Str(s["pingSource"]))) is { Length: > 0 } src ? src : null,
                LivePing.ClampMs(I(s["serverRttMs"])))
            {
                ProfileKey = cpu || hidden ? null : Core.Stats.PlayerProfiles.CleanKey(Str(s["profileKey"])),
                PilotId = cpu || hidden ? 0 : PlayerListClient.PilotOf(s["pilotId"]),
                Relayed = !cpu && B(s["relayed"]),
                RelaySlot = !cpu && I(s["relaySlot"]) is int rs and >= 0 and <= 7 ? rs : null,
            });
        }
        return (RoomAnswer.InRoom, new RoomSnap(id, Label(Str(r["mode"])) ?? "", B(r["crossServer"]), Label(Str(r["hostServer"])),
            r["ageSeconds"] is JsonValue av && av.TryGetValue<double>(out var age) && double.IsFinite(age) ? Math.Round(Math.Clamp(age, 0, 86400), 1) : 0, seats));
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    private static bool B(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    private static uint U(JsonNode? n) => n is JsonValue v && long.TryParse(v.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out var l) && l > 0 && l <= uint.MaxValue ? (uint)l : 0;
    private static int? I(JsonNode? n) => n is JsonValue v && int.TryParse(v.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : null;
    private static string Word(string? v, params string[] ok) => v is not null && ok.Contains(v) ? v : "unknown";
    /// <summary>A per-room seat key: 16 lowercase hex characters.</summary>
    internal static string? Key(string? k) => k is { Length: 16 } && k.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? k : null;
    /// <summary>A server or mode label: printable, 40 characters at most.</summary>
    internal static string? Label(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = new string(s.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length == 0 ? null : t.Length > 40 ? t[..40] : t;
    }
}

/// <summary>
/// [2026-11-20 post-match summary] The room view of each match, kept so the card's match history can name the other
/// players and put the game's network rows on the right seat later (data/room-snapshots.json, newest 300, 60 days).
/// Names, servers, regions and per-room hashes only: no ids, serials or addresses.
/// </summary>
public sealed class RoomSnapshotStore
{
    public const int Keep = 300;
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(60);
    private readonly string? _file;
    private readonly object _gate = new();
    private List<Entry> _list;

    public sealed class Entry
    {
        public uint RoomId { get; set; }
        public long FirstSeen { get; set; }
        public long LastSeen { get; set; }
        public string Mode { get; set; } = "";
        public bool CrossServer { get; set; }
        public string? HostServer { get; set; }
        public List<RoomSeat> Seats { get; set; } = new();
        /// <summary>[2026-12-17 failed matches] "drop" once a view said a player dropped out (sticky). Null = not said.</summary>
        public string? Ended { get; set; }
        /// <summary>[2026-12-17 failed matches] The matchmaker's end reason (played / failed / noshow / drop), once a view said it.</summary>
        public string? EndReason { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <param name="dataDir">null = memory only (tests).</param>
    public RoomSnapshotStore(string? dataDir)
    {
        _file = dataDir is null ? null : Path.Combine(dataDir, "room-snapshots.json");
        _list = new();
        if (_file is not null && File.Exists(_file))
            try { _list = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(_file), Json) ?? new(); }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { _list = new(); }
    }

    /// <summary>Records (or refreshes) a room. A seat already known keeps its name if the new view lost it (card went out).</summary>
    public void Note(RoomSnap room, DateTimeOffset now)
    {
        lock (_gate)
        {
            var at = now.ToUnixTimeSeconds();
            var e = _list.FirstOrDefault(x => x.RoomId == room.RoomId && at - x.LastSeen < 6 * 3600);
            if (e is null) { e = new Entry { RoomId = room.RoomId, FirstSeen = at }; _list.Add(e); }
            e.LastSeen = at; e.Mode = room.Mode; e.CrossServer = room.CrossServer; e.HostServer = room.HostServer ?? e.HostServer;
            // [2026-12-17 failed matches] how the room ended, for Match history (a later view without the words keeps them)
            if (room.Ended is { Length: > 0 } ended) e.Ended = ended;
            if (room.EndReason is { Length: > 0 } reason) e.EndReason = reason;
            var merged = new List<RoomSeat>();
            foreach (var s in room.Seats)
            {
                var old = s.Pk is null ? null : e.Seats.FirstOrDefault(o => o.Pk == s.Pk);
                // "you" is per asking card: not kept
                merged.Add(((old is not null && s.Name is null && !s.Hidden ? s with { Name = old.Name } : s) with { You = false, Sk = s.Sk ?? old?.Sk, RelaySlot = s.RelaySlot ?? old?.RelaySlot, ProfileKey = s.ProfileKey ?? (s.Hidden ? null : old?.ProfileKey),
                    PilotId = s.PilotId != 0 ? s.PilotId : s.Hidden ? 0 : old?.PilotId ?? 0 }).WithoutLive());
            }
            // seats seen earlier but missing now (another card's view) stay
            foreach (var o in e.Seats) if (o.Pk is not null && merged.All(m => m.Pk != o.Pk)) merged.Add(o);
            // [2026-11-22 drops] once a seat dropped out it stays marked, whatever a later view says
            // [2026-11-24 first drop] the first-drop seat is also sticky; if none is marked and only one dropped, that one
            for (var i = 0; i < merged.Count; i++)
            {
                if (merged[i].Pk is not { } dk) continue;
                var oldDrop = e.Seats.FirstOrDefault(o => o.Pk == dk);
                if (oldDrop is null) continue;
                if (!merged[i].Dropped && oldDrop.Dropped) merged[i] = merged[i] with { Dropped = true };
                if (!merged[i].FirstDrop && oldDrop.FirstDrop) merged[i] = merged[i] with { Dropped = true, FirstDrop = true };
                if (merged[i].LoadExit is null && oldDrop.LoadExit is not null) merged[i] = merged[i] with { LoadExit = oldDrop.LoadExit };
                if (merged[i].LoadExitCount is null && oldDrop.LoadExitCount is not null) merged[i] = merged[i] with { LoadExitCount = oldDrop.LoadExitCount };
            }
            // [2026-12-11 room issues] trouble words stay with the seat once known
            for (var i = 0; i < merged.Count; i++)
            {
                if (merged[i].Pk is not { } ik || merged[i].Issues is { Count: > 0 }) continue;
                var oldIssue = e.Seats.FirstOrDefault(o => o.Pk == ik);
                if (oldIssue?.Issues is { Count: > 0 }) merged[i] = merged[i] with { Issues = oldIssue.Issues, DeadKind = oldIssue.DeadKind, PairWith = oldIssue.PairWith };
            }
            if (!merged.Any(s => s.FirstDrop) && merged.Count(s => s.Dropped && !s.Cpu) == 1)
                merged = merged.Select(s => s.Dropped && !s.Cpu ? s with { FirstDrop = true } : s).ToList();
            else if (merged.Count(s => s.FirstDrop) > 1)
            {
                var keep = merged.First(s => s.FirstDrop).Pk;
                merged = merged.Select(s => s.FirstDrop && s.Pk != keep ? s with { FirstDrop = false } : s).ToList();
            }
            e.Seats = merged.Take(CurrentRoomClient.MaxSeats).ToList();
            Prune(at);
            Save();
        }
    }

    /// <summary>The room seen nearest to <paramref name="playedAtUnix"/> (the game's match start) with this id.</summary>
    public Entry? Find(uint roomId, long playedAtUnix)
    {
        lock (_gate)
            return _list.Where(x => x.RoomId == roomId && playedAtUnix >= x.FirstSeen - 6 * 3600 && playedAtUnix <= x.LastSeen + 6 * 3600)
                .OrderBy(x => Math.Abs(x.FirstSeen - playedAtUnix)).FirstOrDefault();
    }

    public int Count { get { lock (_gate) return _list.Count; } }

    /// <summary>[2026-12-17 failed matches] Copies of the remembered rooms this pilot sat in, newest first (at most <paramref name="max"/>).</summary>
    public IReadOnlyList<Entry> ForPilot(uint pilot, int max = Keep)
    {
        if (pilot == 0) return Array.Empty<Entry>();
        lock (_gate)
            return _list.Where(x => { var pk = Core.Play.SeatKeys.Pilot(x.RoomId, pilot); return x.Seats.Any(s => s.Pk == pk); })
                .OrderByDescending(x => x.FirstSeen).Take(Math.Max(0, max))
                .Select(x => new Entry { RoomId = x.RoomId, FirstSeen = x.FirstSeen, LastSeen = x.LastSeen, Mode = x.Mode, CrossServer = x.CrossServer,
                    HostServer = x.HostServer, Seats = x.Seats.ToList(), Ended = x.Ended, EndReason = x.EndReason })
                .ToList();
    }

    /// <summary>[2026-11-22 profiles] The profile key last seen with this player name in a remembered room (null = none,
    /// or two different keys share the name). Lets a name on Match history / Replays open a shared profile.</summary>
    public string? KeyByName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        lock (_gate)
        {
            var keys = _list.OrderByDescending(x => x.LastSeen).SelectMany(x => x.Seats)
                .Where(s => !s.Hidden && s.ProfileKey is not null && string.Equals(s.Name, name, StringComparison.Ordinal))
                .Select(s => s.ProfileKey!).Distinct().Take(2).ToList();
            return keys.Count == 1 ? keys[0] : null;
        }
    }

    /// <summary>[2026-11-23] The profile key last seen for this pilot in a remembered room (seat keys are per-room hashes of
    /// the pilot, so this checks each room's hash). Null = not seen, hidden, not sharing, or two different keys.</summary>
    public string? KeyByPilot(uint pilot)
    {
        if (pilot == 0) return null;
        lock (_gate)
        {
            var keys = _list.OrderByDescending(x => x.LastSeen)
                .SelectMany(x => { var pk = Core.Play.SeatKeys.Pilot(x.RoomId, pilot); return x.Seats.Where(s => s.Pk == pk); })
                .Where(s => !s.Hidden && s.ProfileKey is not null).Select(s => s.ProfileKey!).Distinct().Take(2).ToList();
            return keys.Count == 1 ? keys[0] : null;
        }
    }

    /// <summary>[2026-11-24] Public flair last seen for this pilot in a remembered room (favorite suit, class, grade).
    /// Null = not seen, hidden, or no flair was reported.</summary>
    public (uint FavMsId, uint ClassId, uint Grade)? FlairByPilot(uint pilot)
    {
        if (pilot == 0) return null;
        lock (_gate)
        {
            foreach (var x in _list.OrderByDescending(e => e.LastSeen))
            {
                var pk = Core.Play.SeatKeys.Pilot(x.RoomId, pilot);
                var s = x.Seats.FirstOrDefault(seat => seat.Pk == pk && !seat.Hidden);
                if (s is not null && (s.FavMsId != 0 || s.ClassId != 0)) return (s.FavMsId, s.ClassId, s.Grade);
            }
            return null;
        }
    }

    private void Prune(long at)
    {
        var cut = at - (long)MaxAge.TotalSeconds;
        _list.RemoveAll(x => x.LastSeen < cut);
        if (_list.Count > Keep) _list = _list.OrderByDescending(x => x.LastSeen).Take(Keep).ToList();
    }

    private void Save()
    {
        if (_file is null) return;
        try
        {
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_list, Json));
            File.Move(tmp, _file, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// [2026-12-06 room data] Post-match reports other players' Clients shared through the matchmaker, kept for the Current
/// room page and Match history (data/room-shared-reports.json, newest 1200, 60 days). Per-room keys and numbers only.
/// </summary>
public sealed class SharedReportStore
{
    public const int Keep = 1200;
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(60);
    private readonly string? _file;
    private readonly object _gate = new();
    private List<Entry> _list = new();

    public sealed class Entry
    {
        public uint RoomId { get; set; }
        public long At { get; set; }
        public SharedReport Report { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <param name="dataDir">null = memory only (tests).</param>
    public SharedReportStore(string? dataDir)
    {
        _file = dataDir is null ? null : Path.Combine(dataDir, "room-shared-reports.json");
        if (_file is not null && File.Exists(_file))
            try { _list = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(_file), Json) ?? new(); }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { _list = new(); }
        _list.RemoveAll(e => e.Report is null || MatchShare.Parse(JsonSerializer.SerializeToNode(e.Report, Json)) is null);
    }

    /// <summary>Adds or replaces reports (same room, player, rematch number and start time). True when anything changed.</summary>
    public bool Note(uint roomId, IEnumerable<SharedReport> reports, DateTimeOffset now)
    {
        var changed = false;
        lock (_gate)
        {
            var at = now.ToUnixTimeSeconds();
            foreach (var r in reports)
            {
                if (roomId == 0 || !MatchShare.IsKey(r.Pk)) continue;
                var i = _list.FindIndex(e => e.RoomId == roomId && e.Report.Pk == r.Pk && e.Report.Revenge == r.Revenge && Math.Abs(e.Report.PlayedAt - r.PlayedAt) <= 300);
                if (i >= 0)
                {
                    if (JsonSerializer.Serialize(_list[i].Report, Json) == JsonSerializer.Serialize(r, Json)) continue;
                    _list[i] = new Entry { RoomId = roomId, At = at, Report = r };
                }
                else _list.Add(new Entry { RoomId = roomId, At = at, Report = r });
                changed = true;
            }
            if (!changed) return false;
            var cut = at - (long)MaxAge.TotalSeconds;
            _list.RemoveAll(e => e.At < cut);
            if (_list.Count > Keep) _list = _list.OrderByDescending(e => e.At).Take(Keep).ToList();
            Save();
            return true;
        }
    }

    /// <summary>Every report kept for this room (any rematch: the summary picks the one that fits).</summary>
    public IReadOnlyList<SharedReport> ForRoom(uint roomId)
    {
        lock (_gate) return _list.Where(e => e.RoomId == roomId).Select(e => e.Report).ToList();
    }

    public int Count { get { lock (_gate) return _list.Count; } }

    private void Save()
    {
        if (_file is null) return;
        try
        {
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_list, Json));
            File.Move(tmp, _file, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
