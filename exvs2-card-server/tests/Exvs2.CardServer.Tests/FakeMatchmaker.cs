using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Tests;

/// <summary>An in-process stand-in for the matchmaker's /tag room registry, shaped after the licensed CUSTOM_ROOMS.md.</summary>
public sealed class FakeMatchmaker : HttpMessageHandler
{
    public const string Secret = "test-tag-secret-not-real";
    public bool Down { get; set; }
    /// <summary>Live matchmaker shape: close time is expiresUtc (ISO), not endUtc.</summary>
    public bool UseMatchmakerExpiresUtc { get; set; }
    /// <summary>Create answers status Ok with no room object (the bug the live registry used to trigger in this Client).</summary>
    public bool CreateReturnsEmptyRoom { get; set; }
    public Dictionary<uint, List<JsonObject>> Rooms { get; } = new();
    public Dictionary<uint, uint> Selected { get; } = new();
    public List<string> Calls { get; } = new();
    public List<string?> SecretsSeen { get; } = new();

    public static JsonObject Room(uint id, string code, string name, DateTimeOffset start, DateTimeOffset end, uint tagType = 2, bool expiresUtc = false)
    {
        var o = new JsonObject
        {
            ["roomId"] = id, ["code"] = code, ["name"] = name, ["tagType"] = tagType, ["matchingType"] = 1,
            ["startUtc"] = start.ToString("O"), ["memberCount"] = 3, ["memberLimit"] = 8,
        };
        // Live matchmaker: CustomRoom.ExpiresUtc → expiresUtc (ISO DateTime). Tests default to endUtc (unix seconds).
        if (expiresUtc) o["expiresUtc"] = end.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss");
        else o["endUtc"] = end.ToUnixTimeSeconds();
        return o;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var path = req.RequestUri!.AbsolutePath;
        Calls.Add(req.Method + " " + path);
        SecretsSeen.Add(req.Headers.TryGetValues("X-Tag-Secret", out var v) ? v.First() : null);
        if (Down) return new HttpResponseMessage(HttpStatusCode.NotFound);
        if (SecretsSeen[^1] != Secret) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries); // tag rooms pilot {id} [selected]
        if (req.Method == HttpMethod.Get && parts.Length >= 4 && parts[1] == "rooms" && parts[2] == "pilot" && uint.TryParse(parts[3], out var pilot))
        {
            var mine = Rooms.TryGetValue(pilot, out var l) ? l : new List<JsonObject>();
            if (parts.Length == 5)
            {
                if (!Selected.TryGetValue(pilot, out var sel)) return new HttpResponseMessage(HttpStatusCode.NoContent);
                var room = mine.FirstOrDefault(r => (uint)r["roomId"]! == sel);
                return room is null ? new HttpResponseMessage(HttpStatusCode.NoContent) : Json(room.DeepClone());
            }
            return Json(new JsonArray(mine.Select(r => (JsonNode)r.DeepClone()).ToArray()));
        }
        if (req.Method == HttpMethod.Post && path.EndsWith("/rooms/register"))
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
            uint p = (uint)body["pilotId"]!, room = (uint)body["roomId"]!;
            bool member = Rooms.TryGetValue(p, out var l) && l.Any(r => (uint)r["roomId"]! == room);
            if (member) Selected[p] = room;
            return Json(new JsonObject { ["status"] = member ? "Ok" : "NotMember" });
        }
        // [2026-11-19] make / join / leave / close / lookup, shaped after the licensed registry API (200 {status, room, error})
        if (req.Method == HttpMethod.Post && parts.Length >= 2 && parts[1] == "rooms" && !RoomsApiMissing)
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            Bodies.Add(body.ToJsonString());
            var op = parts.Length == 2 ? "create" : parts[2];
            JsonObject? ByCode(string? code) => Rooms.Values.SelectMany(x => x).FirstOrDefault(r => string.Equals((string?)r["code"], code, StringComparison.OrdinalIgnoreCase));
            JsonObject R(int status, JsonObject? room = null, string? error = null) => new() { ["status"] = status, ["room"] = room?.DeepClone(), ["error"] = error };
            switch (op)
            {
                case "create":
                {
                    uint owner = (uint)body["ownerPilotId"]!;
                    var id = NextRoomId++;
                    var code = "QW" + id.ToString("0000");
                    var start = body["startUtc"] is JsonValue sv ? DateTimeOffset.Parse((string)sv!) : DateTimeOffset.UtcNow;
                    var end = body["endUtc"] is JsonValue ev ? DateTimeOffset.Parse((string)ev!) : DateTimeOffset.UtcNow.AddHours(6);
                    var room = Room(id, code, (string)body["name"]!, start, end, (uint)body["tagType"]!, UseMatchmakerExpiresUtc);
                    room["matchingType"] = (uint)body["matchingType"]!; room["memberLimit"] = (uint)body["memberLimit"]!;
                    room["classIdMin"] = body["classIdMin"]?.DeepClone(); room["classIdMax"] = body["classIdMax"]?.DeepClone();
                    room["ownerPilotId"] = owner; room["ownerName"] = (string?)body["ownerName"];
                    if (HomeServer is not null) room["homeServer"] = HomeServer;
                    room["members"] = new JsonArray(owner); room["memberNames"] = new JsonObject { [owner.ToString()] = (string?)body["ownerName"] }; room["memberCount"] = 1;
                    (Rooms.TryGetValue(owner, out var l) ? l : Rooms[owner] = new()).Add(room);
                    return Json(R(0, CreateReturnsEmptyRoom ? null : room));
                }
                case "lookup":
                {
                    if (JoinHomeDown)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{\"status\":8,\"error\":\"No open room with that code here, and Server C did not answer (the room may be there). Try again in a minute.\"}") };
                    var room = ByCode((string?)body["code"]);
                    if (room is null) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"status\":1}") };
                    var sum = (JsonObject)room.DeepClone(); sum.Remove("members"); sum.Remove("memberNames");
                    return Json(sum);
                }
                case "join":
                {
                    if (JoinHomeDown) return Json(R(8, null, "The room's home server (Server C) did not answer. Try again in a minute."));
                    var room = ByCode((string?)body["code"]);
                    if (room is null) return Json(R(1));
                    uint p = (uint)body["pilotId"]!;
                    var members = room["members"]!.AsArray();
                    if (members.Count >= (int)(uint)room["memberLimit"]!) return Json(R(2));
                    members.Add(p); room["memberNames"]![p.ToString()] = (string?)body["name"]; room["memberCount"] = members.Count;
                    (Rooms.TryGetValue(p, out var l) ? l : Rooms[p] = new()).Add(room);
                    return Json(R(0, room));
                }
                case "leave":
                case "close":
                {
                    var room = ByCode((string?)body["code"]);
                    if (room is null) return Json(R(1));
                    uint p = (uint)body["pilotId"]!;
                    bool owner = (uint)room["ownerPilotId"]! == p;
                    if (op == "close" && !owner) return Json(R(6));
                    if (op == "close" || owner) foreach (var l in Rooms.Values) l.Remove(room);
                    else { Rooms[p].Remove(room); }
                    return Json(R(0));
                }
            }
        }
        // POST /tag/names: the 2026-11-15 matchmaker name store used by Friends and tag teams
        if (req.Method == HttpMethod.Post && parts.Length == 2 && parts[1] == "names")
        {
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            Bodies.Add(body.ToJsonString());
            uint id = (uint)body["pilotId"]!;
            var name = ((string?)body["name"] ?? "").Trim();
            if (id == 0 || name.Length == 0) return new HttpResponseMessage(HttpStatusCode.BadRequest);
            var changed = !Names.TryGetValue(id, out var oldName) || oldName != name;
            Names[id] = name;
            return Json(new JsonObject { ["ok"] = true, ["updated"] = changed ? 1 : 0 });
        }
        // [2026-11-19] /tag/friends and /tag/invites, shaped after the licensed exvs2-matchmaking API
        if (parts.Length >= 2 && parts[1] == "friends" && !FriendsApiMissing)
        {
            if (path == "/tag/friends/capabilities")
            {
                if (CapabilitiesUnreachable) throw new HttpRequestException("synthetic capabilities outage");
                return FriendsCapabilities is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(FriendsCapabilities.DeepClone());
            }
            // [2026-12-14] cross-server friends: "Move my friends list to this server"
            if (path == "/tag/friends/home" && req.Method == HttpMethod.Post)
            {
                Bodies.Add(req.Content is null ? "" : await req.Content.ReadAsStringAsync(ct));
                return HomeReply is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(HomeReply.DeepClone());
            }
            if (req.Method == HttpMethod.Get && parts.Length == 3 && BeforeFriendRead is { } before)
                await before();
            if (FriendsErrorCode is { } error)
                return new HttpResponseMessage(FriendsErrorStatus) { Content = new StringContent((FriendsErrorBody ?? new JsonObject
                {
                    ["ok"] = false, ["error"] = error, ["message"] = "untrusted upstream detail",
                }).ToJsonString()) };
            if (req.Method == HttpMethod.Get && parts.Length >= 3 && uint.TryParse(parts[2], out var me))
            {
                if (parts.Length == 4 && parts[3] == "blocked") return Json(new JsonArray(Blocked.Where(b => b.By == me).Select(b => (JsonNode)b.Whom).ToArray()));
                var tab = System.Web.HttpUtility.ParseQueryString(req.RequestUri.Query)["tab"] ?? "friends";
                IEnumerable<(uint Id, string Kind)> rows = tab switch
                {
                    "incoming" => Pending.Where(x => x.To == me).Select(x => (x.From, "incoming")),
                    "outgoing" => Pending.Where(x => x.From == me).Select(x => (x.To, "outgoing")),
                    "blocked" => Blocked.Where(x => x.By == me).Select(x => (x.Whom, "blocked")),
                    _ => FriendPairs.Where(x => x.A == me || x.B == me).Select(x => (x.A == me ? x.B : x.A, "friend")),
                };
                var items = rows.Select(r => (JsonNode)new JsonObject { ["pilotId"] = r.Id, ["name"] = Names.GetValueOrDefault(r.Id, ""), ["kind"] = r.Kind }).ToArray();
                return Json(new JsonObject { ["tab"] = tab, ["page"] = 1, ["pageSize"] = 25, ["total"] = items.Length, ["totalPages"] = 1, ["items"] = new JsonArray(items),
                    ["counts"] = new JsonObject { ["friends"] = FriendPairs.Count(x => x.A == me || x.B == me), ["incoming"] = Pending.Count(x => x.To == me), ["outgoing"] = Pending.Count(x => x.From == me), ["blocked"] = Blocked.Count(x => x.By == me) } });
            }
            if (req.Method == HttpMethod.Post && parts.Length == 3)
            {
                var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
                Bodies.Add(body.ToJsonString());
                if (PilotClaimed)
                {
                    var r = new HttpResponseMessage(HttpStatusCode.Forbidden);
                    r.Headers.Add("X-Tag-Key", "pilot-claimed");
                    return r;
                }
                if (parts[2] == "request")
                {
                    uint from = (uint)body["fromPilotId"]!, to = (uint)body["toPilotId"]!;
                    Names[from] = (string?)body["fromName"] ?? "";
                    string res;
                    if (Blocked.Contains((to, from))) res = "RefusedBlocked";
                    else if (Blocked.Contains((from, to))) res = "RefusedYouBlocked";
                    else if (FriendPairs.Any(x => (x.A == from && x.B == to) || (x.A == to && x.B == from))) res = "AlreadyFriends";
                    else if (Pending.Remove((to, from))) { FriendPairs.Add((from, to)); res = "BecameFriends"; }
                    else if (!Pending.Add((from, to))) res = "AlreadyPending";
                    else res = "Sent";
                    return Json(new JsonObject { ["result"] = res });
                }
                uint pp = (uint)body["pilotId"]!;
                Names[pp] = (string?)body["name"] ?? "";
                var results = new JsonArray();
                foreach (var o in body["others"]!.AsArray().Select(x => (uint)x!))
                {
                    string res = parts[2] switch
                    {
                        "accept" => Pending.Remove((o, pp)) ? Add(() => FriendPairs.Add((o, pp)), "Accepted") : "NotFound",
                        "decline" => Pending.Remove((o, pp)) ? "Removed" : "NotFound",
                        "remove" => FriendPairs.RemoveWhere(x => (x.A == o && x.B == pp) || (x.A == pp && x.B == o)) > 0 ? "Removed" : "NotFound",
                        "block" => Blocked.Add((pp, o)) ? Add(() => FriendPairs.RemoveWhere(x => (x.A == o && x.B == pp) || (x.A == pp && x.B == o)), "Blocked") : "AlreadyBlocked",
                        "unblock" => Blocked.Remove((pp, o)) ? "Unblocked" : "NotFound",
                        _ => "RefusedInvalid",
                    };
                    results.Add(new JsonObject { ["pilotId"] = o, ["result"] = res });
                }
                return Json(new JsonObject { ["ok"] = true, ["results"] = results });
            }
        }
        if (parts.Length >= 2 && parts[1] == "invites")
        {
            if (req.Method == HttpMethod.Get && parts.Length == 4 && parts[2] == "for" && uint.TryParse(parts[3], out var who))
                return Json(new JsonArray(Invites.Values.Where(i => (uint)i["creatorPilotId"]! == who || (uint?)i["partnerPilotId"] == who).Select(i => i.DeepClone()).ToArray()));
            if (req.Method == HttpMethod.Get && parts.Length == 3)
                return Invites.TryGetValue(parts[2], out var one) ? Json(one.DeepClone()) : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (req.Method == HttpMethod.Post)
            {
                var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
                Bodies.Add(body.ToJsonString());
                HttpResponseMessage Bad(string e) => new(HttpStatusCode.BadRequest) { Content = new StringContent(new JsonObject { ["error"] = e }.ToJsonString(), Encoding.UTF8, "application/json") };
                uint p = (uint)body["pilotId"]!;
                if (parts.Length == 2)
                {
                    var code = "INV" + (NextInvite++).ToString("00000");
                    Invites[code] = new JsonObject { ["code"] = code, ["creatorPilotId"] = p, ["creatorName"] = (string?)body["name"], ["partnerPilotId"] = 0u, ["partnerName"] = "", ["createdUtc"] = DateTimeOffset.UtcNow.ToString("o"), ["settings"] = new JsonObject() };
                    return Json(new JsonObject { ["code"] = code });
                }
                if (parts.Length == 3 && parts[2] == "join")
                {
                    if (!Invites.TryGetValue(((string?)body["code"] ?? "").ToUpperInvariant(), out var inv)) return Bad("Invitation not found.");
                    if ((uint)inv["creatorPilotId"]! == p) return Bad("You can't join your own invitation.");
                    if ((uint)inv["partnerPilotId"]! != 0) return Bad("That invitation was already used.");
                    inv["partnerPilotId"] = p; inv["partnerName"] = (string?)body["name"];
                    return Json(inv.DeepClone());
                }
                if (parts.Length == 4 && Invites.TryGetValue(parts[2], out var it))
                {
                    bool member = (uint)it["creatorPilotId"]! == p || (uint)it["partnerPilotId"]! == p;
                    if (!member) return Bad("Not your team.");
                    if (parts[3] == "settings") { it["settings"] = new JsonObject { ["teamName"] = (string?)body["teamName"], ["bgmId"] = (uint?)body["bgmId"] ?? 0 }; return Json(new JsonObject { ["ok"] = true }); }
                    if (parts[3] == "delete") { Invites.Remove(parts[2]); return Json(new JsonObject { ["ok"] = true, ["deleted"] = true }); }
                }
                return Bad("Invitation not found.");
            }
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    public uint NextRoomId { get; set; } = 900;
    /// <summary>[2026-11-23 room federation] A federated registry stamps rooms with their home server's name.</summary>
    public string? HomeServer { get; set; }
    /// <summary>[room federation] Join answers HomeUnreachable (8): the room's home peer did not answer.</summary>
    public bool JoinHomeDown { get; set; }
    /// <summary>Acts like a matchmaker from before /tag/rooms (POSTs 404 with no JSON).</summary>
    public bool RoomsApiMissing { get; set; }
    public List<string> Bodies { get; } = new();
    public bool FriendsApiMissing { get; set; }
    public JsonObject? FriendsCapabilities { get; set; }
    /// <summary>[2026-12-14] Reply to POST /tag/friends/home (null = 404, an older matchmaker).</summary>
    public JsonObject? HomeReply { get; set; }
    public bool CapabilitiesUnreachable { get; set; }
    public string? FriendsErrorCode { get; set; }
    public JsonObject? FriendsErrorBody { get; set; }
    public Func<Task>? BeforeFriendRead { get; set; }
    public HttpStatusCode FriendsErrorStatus { get; set; } = HttpStatusCode.Conflict;
    /// <summary>403 + X-Tag-Key: pilot-claimed on friend writes (this Client's key does not own the pilot).</summary>
    public bool PilotClaimed { get; set; }
    public HashSet<(uint A, uint B)> FriendPairs { get; } = new();
    public HashSet<(uint From, uint To)> Pending { get; } = new();
    public HashSet<(uint By, uint Whom)> Blocked { get; } = new();
    public Dictionary<uint, string> Names { get; } = new();
    public Dictionary<string, JsonObject> Invites { get; } = new();
    public int NextInvite { get; set; } = 1;
    private static string Add(Action a, string r) { a(); return r; }

    private static HttpResponseMessage Json(JsonNode n) => new(HttpStatusCode.OK) { Content = new StringContent(n.ToJsonString(), Encoding.UTF8, "application/json") };

}
