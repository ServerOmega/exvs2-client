using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Google.Protobuf;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-23 confirmed leaderboard] After every online result (and every drop) the Client confirms it to the
/// match's matchmaker (POST /tag/result-claim), through a queue that survives restarts and never sends a claim twice.</summary>
public class ResultClaimTests : IDisposable
{
    private const string Url = "http://mm.example.test:28090/match";
    private const string Secret = "claim-test-secret-not-real";
    private const uint Room = 0x80E00007;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "claims-" + Guid.NewGuid().ToString("n")[..12]);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    /// <summary>Records each POST; answers with <see cref="Status"/>.</summary>
    private sealed class Mm : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string? ResponseBody { get; set; }
        public bool Throw { get; set; }
        public List<(string Path, string? Secret, JsonObject Body)> Calls { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (Throw) throw new HttpRequestException("down");
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!.AsObject();
            lock (Calls) Calls.Add((req.RequestUri!.AbsolutePath, req.Headers.TryGetValues("X-Tag-Secret", out var v) ? v.First() : null, body));
            var payload = ResponseBody ?? (Status == HttpStatusCode.OK ? "{\"ok\":true,\"watched\":true}" : "{\"ok\":false}");
            return new HttpResponseMessage(Status) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        }
    }

    private string File1 => Path.Combine(_dir, ResultClaimQueue.FileName);
    private ResultClaimQueue Queue(Mm mm, Func<DateTimeOffset>? now = null, string? secret = Secret)
    {
        var q = new ResultClaimQueue(File1, u => u == Url ? secret : null, mm);
        if (now is not null) q.Now = now;
        return q;
    }

    private static ResultClaim Claim(uint pilot = 1_000_001, string outcome = "win", uint room = Room, DateTimeOffset? at = null) =>
        new(Url, pilot, room, outcome, "sha256:abc", new uint[] { 1_000_002, 0, pilot }, at ?? DateTimeOffset.UtcNow);

    [Fact]
    public async Task An_idle_round_does_not_rewrite_the_queue_file()
    {
        // [2026-12-06 perf] nothing due and nothing expired: the file is left alone (it was rewritten every 15 s)
        var mm = new Mm();
        await using var q = Queue(mm);
        Assert.True(q.Enqueue(Claim()));
        Assert.Equal(1, await q.SendDueAsync());
        var stamp = DateTime.UtcNow.AddMinutes(-5);
        File.SetLastWriteTimeUtc(File1, stamp);
        Assert.Equal(0, await q.SendDueAsync());
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(File1));
        Assert.True(q.Enqueue(Claim(pilot: 1_000_003)));   // a new claim is still written at once
        Assert.NotEqual(stamp, File.GetLastWriteTimeUtc(File1));
    }

    [Fact]
    public async Task A_claim_is_sent_once_with_the_tag_secret_and_only_ids_and_outcome()
    {
        var mm = new Mm();
        await using var q = Queue(mm);
        Assert.True(q.Enqueue(Claim()));
        Assert.False(q.Enqueue(Claim()));                 // the game retried the save: not queued twice
        Assert.Equal(1, await q.SendDueAsync());
        var call = Assert.Single(mm.Calls);
        Assert.Equal("/tag/result-claim", call.Path);
        Assert.Equal(Secret, call.Secret);
        Assert.Equal(1_000_001u, (uint)call.Body["pilotId"]!);
        Assert.Equal(Room, (uint)call.Body["roomId"]!);
        Assert.Equal("win", (string?)call.Body["outcome"]);
        Assert.Equal("sha256:abc", (string?)call.Body["resultHash"]);
        Assert.Equal(new uint[] { 1_000_002 }, call.Body["seen"]!.AsArray().Select(x => (uint)x!).ToArray());   // no zero, not itself
        Assert.Equal(new[] { "pilotId", "roomId", "outcome", "resultHash", "seen" }, call.Body.Select(kv => kv.Key).ToArray());
        // already accepted: the same claim again (a second save, after a restart too) is never sent again
        Assert.False(q.Enqueue(Claim()));
        await q.SendDueAsync();
        Assert.Single(mm.Calls);
        Assert.Equal(0, q.Pending);
        await using var q2 = Queue(mm);
        Assert.False(q2.Enqueue(Claim()));
        Assert.DoesNotContain(Secret, File.ReadAllText(File1));
    }

    [Fact]
    public async Task Matchmaker_down_keeps_the_claim_across_a_restart_and_retries_with_backoff()
    {
        var mm = new Mm { Throw = true };
        var now = DateTimeOffset.UtcNow;
        await using (var q = Queue(mm, () => now))
        {
            q.Enqueue(Claim(outcome: "loss", at: now));
            Assert.Equal(0, await q.SendDueAsync());
            Assert.Equal(1, q.Pending);
            Assert.Equal(1, q.Snapshot().Single().Tries);
        }
        // the Client restarts while the matchmaker is still down: the claim is still there, and waits for its backoff
        mm.Throw = false;
        mm.Status = HttpStatusCode.ServiceUnavailable;
        await using var q2 = Queue(mm, () => now);
        Assert.Equal(1, q2.Pending);
        Assert.Equal(0, await q2.SendDueAsync());
        Assert.Empty(mm.Calls);                            // not due yet (15 s)
        now = now.AddSeconds(16);
        Assert.Equal(0, await q2.SendDueAsync());          // 503: retried later (30 s)
        Assert.Single(mm.Calls);
        now = now.AddSeconds(10);
        await q2.SendDueAsync();
        Assert.Single(mm.Calls);
        mm.Status = HttpStatusCode.OK;
        now = now.AddSeconds(25);
        Assert.Equal(1, await q2.SendDueAsync());
        Assert.Equal(2, mm.Calls.Count);
        Assert.Equal("loss", (string?)mm.Calls[^1].Body["outcome"]);
        Assert.Equal(0, q2.Pending);
    }

    [Fact]
    public async Task Older_matchmaker_bad_requests_and_too_old_claims_are_dropped_a_missing_secret_waits()
    {
        var mm = new Mm { Status = HttpStatusCode.NotFound };
        var now = DateTimeOffset.UtcNow;
        await using var q = Queue(mm, () => now);
        q.Enqueue(Claim(pilot: 1));
        await q.SendDueAsync();
        Assert.Equal(0, q.Pending);                        // 404: this matchmaker has no claims yet; nothing to retry
        mm.Status = HttpStatusCode.BadRequest;
        q.Enqueue(Claim(pilot: 2));
        await q.SendDueAsync();
        Assert.Equal(0, q.Pending);
        // no secret for that matchmaker yet: kept (sent once the owner sets it), never sent without one
        await using var nosec = new ResultClaimQueue(Path.Combine(_dir, "b.json"), _ => null, mm) { Now = () => now };
        nosec.Enqueue(Claim(pilot: 3));
        await nosec.SendDueAsync();
        Assert.Equal(1, nosec.Pending);
        Assert.Equal(2, mm.Calls.Count);
        // past the matchmaker's claim window: dropped
        now = now.AddHours(27);
        await nosec.SendDueAsync();
        Assert.Equal(0, nosec.Pending);
        // no matchmaker at all (offline / local play): nothing queued
        Assert.False(q.Enqueue(Claim() with { MatchUrl = null }));
        Assert.False(q.Enqueue(Claim() with { RoomId = 0 }));
    }

    [Fact]
    public async Task LbKey_and_board_are_sent_together_or_not_at_all()
    {
        // [2026-11-23 fed-release]
        var mm = new Mm();
        await using var q = Queue(mm);
        var key = new string('c', 32);
        Assert.True(q.Enqueue(Claim(pilot: 11) with { LbKey = key, Board = "class-solo" }));
        Assert.True(q.Enqueue(Claim(pilot: 12) with { LbKey = key }));          // no board: neither is sent
        Assert.True(q.Enqueue(Claim(pilot: 13) with { LbKey = "short", Board = "mix" }));
        Assert.Equal(3, await q.SendDueAsync());
        var b11 = mm.Calls.Single(c => (uint)c.Body["pilotId"]! == 11).Body;
        Assert.Equal(key, (string?)b11["lbKey"]);
        Assert.Equal("class-solo", (string?)b11["board"]);
        Assert.Equal(new[] { "pilotId", "roomId", "outcome", "resultHash", "seen", "lbKey", "board" }, b11.Select(kv => kv.Key).ToArray());
        foreach (var p in new uint[] { 12, 13 })
        {
            var b = mm.Calls.Single(c => (uint)c.Body["pilotId"]! == p).Body;
            Assert.False(b.ContainsKey("lbKey"));
            Assert.False(b.ContainsKey("board"));
        }
        // kept across a restart
        mm.Throw = true;
        Assert.True(q.Enqueue(Claim(pilot: 14) with { LbKey = key, Board = "mix" }));
        await q.SendDueAsync();
        await using var q2 = Queue(mm);
        Assert.Equal(key, q2.Snapshot().Single().LbKey);
    }

    /// <summary>Answers 403, optionally marked X-Tag-Key: pilot-claimed (the matchmaker's "this pilot isn't yours").</summary>
    private sealed class Forbid : HttpMessageHandler
    {
        public bool PilotClaimed { get; set; }
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var r = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"ok\":false,\"error\":\"pilot-not-yours\"}") };
            if (PilotClaimed) r.Headers.Add("X-Tag-Key", "pilot-claimed");
            return Task.FromResult(r);
        }
    }

    [Fact]
    public async Task A_pilot_the_matchmaker_says_is_not_ours_is_dropped_other_403s_are_retried()
    {
        // [2026-11-23 fed-release]
        var now = DateTimeOffset.UtcNow;
        var plain = new Forbid();
        await using (var q = new ResultClaimQueue(Path.Combine(_dir, "p.json"), _ => Secret, plain) { Now = () => now })
        {
            q.Enqueue(Claim(pilot: 21));
            await q.SendDueAsync();
            Assert.Equal(1, q.Pending);    // a secret not set up yet on the matchmaker: kept, retried
        }
        var mine = new Forbid { PilotClaimed = true };
        await using var q2 = new ResultClaimQueue(Path.Combine(_dir, "m.json"), _ => Secret, mine) { Now = () => now };
        q2.Enqueue(Claim(pilot: 22));
        await q2.SendDueAsync();
        Assert.Equal(0, q2.Pending);       // never ours: retrying can't help
        Assert.Equal(1, mine.Calls);
    }

    [Fact]
    public async Task A_corrupt_queue_file_is_set_aside_and_the_queue_starts_empty()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(File1, "{not json");
        await using var q = Queue(new Mm());
        Assert.Equal(0, q.Pending);
        Assert.Single(Directory.GetFiles(_dir, ResultClaimQueue.FileName + ".corrupt-*"));
        Assert.True(q.Enqueue(Claim()));
    }

    [Fact]
    public async Task Not_in_match_400_is_logged_and_retried_other_400s_are_dropped()
    {
        // [2026-11-23 result-fixes] a remapped tag-team claim used to be marked Done and never resent
        var mm = new Mm
        {
            Status = HttpStatusCode.BadRequest,
            ResponseBody = """{"ok":false,"error":"not-in-match","message":"This player is not in that match."}""",
        };
        var now = DateTimeOffset.UtcNow;
        var logs = new List<string>();
        await using var q = Queue(mm, () => now);
        q.Log = s => logs.Add(s);
        q.Enqueue(Claim(pilot: 21));
        Assert.Equal(0, await q.SendDueAsync());
        Assert.Equal(1, q.Pending);                           // not marked Done
        Assert.Contains(logs, s => s.Contains("not-in-match") && s.Contains("400"));
        Assert.DoesNotContain(logs, s => s.Contains("claim-test-secret"));
        mm.Status = HttpStatusCode.OK;
        mm.ResponseBody = null;
        now = now.AddSeconds(16);
        Assert.Equal(1, await q.SendDueAsync());
        Assert.Equal(0, q.Pending);
        Assert.Equal(2, mm.Calls.Count);

        mm.Status = HttpStatusCode.BadRequest;
        mm.ResponseBody = """{"ok":false,"error":"missing_fields"}""";
        q.Enqueue(Claim(pilot: 22));
        Assert.Equal(0, await q.SendDueAsync());
        Assert.Equal(0, q.Pending);                           // a generic 400 is still dropped
    }

    [Fact]
    public async Task Optional_partner_survives_the_queue_restart_and_is_sent_only_when_known()
    {
        var mm = new Mm();
        await using (var q = Queue(mm))
        {
            Assert.True(q.Enqueue(Claim(pilot: 31) with { Partner = 32 }));
            Assert.True(q.Enqueue(Claim(pilot: 32) with { Partner = 0 })); // CPU / none is explicit
            Assert.True(q.Enqueue(Claim(pilot: 33)));                    // old queued item: absent, not zero
            Assert.Equal(32u, q.Snapshot().First(x => x.PilotId == 31).Partner);
        }
        await using var q2 = Queue(mm);
        Assert.Equal(3, await q2.SendDueAsync());
        Assert.Equal(32u, (uint)mm.Calls.Single(c => (uint)c.Body["pilotId"]! == 31).Body["partner"]!);
        Assert.Equal(0u, (uint)mm.Calls.Single(c => (uint)c.Body["pilotId"]! == 32).Body["partner"]!);
        Assert.False(mm.Calls.Single(c => (uint)c.Body["pilotId"]! == 33).Body.ContainsKey("partner"));
    }

    // ------------------------------------------------------------- game side

    private static Request WithRoom(Request r, uint room, params (uint Pilot, bool Cpu)[] foes)
    {
        var res = r.SaveVsmOnResult.Result;
        res.RoomId = room;
        res.MstMobileSuitId = 313;
        foreach (var f in foes) res.Foes.Add(ProtoRequired.Fill(new AdversaryManGroup { PilotId = f.Pilot, CpuFlag = f.Cpu ? 1u : 0u }));
        res.Partner = ProtoRequired.Fill(new AdversaryManGroup { PilotId = 0, CpuFlag = 1 });
        return r;
    }

    [Fact]
    public async Task The_card_server_raises_a_claim_after_each_online_save_and_abandon_on_a_drop()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.MatchUrl = Url;
        await using var s = await TestServer.Start(cfg);
        var claims = new List<ResultClaim>();
        s.Ctx.Game.ResultClaimed += c => { lock (claims) claims.Add(c); };
        var cab = new FakeCab();
        var (session, pilot) = await cab.Login(s, FakeCard.Make(77));
        var played = 1_794_730_125UL;
        Assert.Equal(Error.Success, (await s.Send(WithRoom(cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmFree, played), Room, (2_000_001, false), (0, true)))).Error);
        Assert.Equal(Error.Success, (await s.Send(cab.OnlineResult(session, pilot, false, OnlineMatchingMode.OmmFree, played + 10))).Error);   // no room: no claim
        var c = Assert.Single(claims);
        Assert.Equal((Url, pilot, Room, "win"), (c.MatchUrl, c.PilotId, c.RoomId, c.Outcome));
        Assert.Equal(0u, c.Partner); // CPU partner is explicit, not an old Client
        Assert.Equal(new uint[] { 2_000_001 }, c.Seen);   // the CPU seat and the CPU partner are not listed
        // the same hash the matchmaker's own card server computes for this save (room|playedAt|suit|win|mode)
        var expect = "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{Room}|{played}|313|True|{(int)OnlineMatchingMode.OmmFree}"))).ToLowerInvariant()[..32];
        Assert.Equal(expect, c.ResultHash);
        // [fed-release] the card's opaque leaderboard key + the board, so the matchmaker moves the right row
        Assert.Matches("^[0-9a-f]{32}$", c.LbKey!);
        Assert.Equal("mix", c.Board);
        var cls = WithRoom(cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmClass, played + 5), Room + 2, (2_000_001, false));
        cls.SaveVsmOnResult.Result.TagTeamId = 9;
        cls.SaveVsmOnResult.ShuffleFlag = false;   // [2026-11-25 class-rank] the team selector
        cls.SaveVsmOnResult.Result.Partner = ProtoRequired.Fill(new AdversaryManGroup { PilotId = 2_000_007, CpuFlag = 0 });
        Assert.Equal(Error.Success, (await s.Send(cls)).Error);
        Assert.Equal(2, claims.Count);
        Assert.Equal(2_000_007u, claims[1].Partner);
        Assert.Equal((c.LbKey, "class-team"), (claims[1].LbKey, claims[1].Board));   // same card, same key
        claims.RemoveAt(1);

        var drop = cab.R(MethodType.MthdSaveFailedBattleLogOn);
        drop.SaveFailedBattleLogOn = ProtoRequired.Fill(new Request.Types.SaveFailedBattleLogOn { PilotId = pilot, PlayedAt = played + 20, RoomId = Room + 1, MyFaultFlag = true, LocId = "TESTLOC0" });
        Assert.Equal(Error.Success, (await s.Send(drop)).Error);
        Assert.Equal(2, claims.Count);
        Assert.Equal((pilot, Room + 1, "abandon"), (claims[1].PilotId, claims[1].RoomId, claims[1].Outcome));
        Assert.Null(claims[1].LbKey);   // an abandon moves no row
    }

    [Fact]
    public async Task The_Client_queues_the_claim_for_the_cabs_matchmaker_with_its_secret()
    {
        await using var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, ConfigLoader.FileName);
            var cfg = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(path), ServerConfig.JsonOptions)!;
            cfg.Matchmaking.MatchUrl = "http://127.0.0.1:9/match";
            File.WriteAllText(path, JsonSerializer.Serialize(cfg, ServerConfig.JsonOptions));
            File.WriteAllText(Path.Combine(dir, "data", cfg.Matchmaking.TagSecretFile), Secret);
        });
        c.Rt.Settings.SetupComplete = true;
        var a = await CurrentRoomTests.MakeCard(c, 543, "ALPHA");
        var cab = new FakeCab();
        var req = cab.R(MethodType.MthdSaveFailedBattleLogOn);
        req.SaveFailedBattleLogOn = ProtoRequired.Fill(new Request.Types.SaveFailedBattleLogOn { PilotId = a.Pilot, PlayedAt = 1_794_730_125, RoomId = Room, MyFaultFlag = false, LocId = "TESTLOC0" });
        using (var game = new HttpClient { BaseAddress = new Uri(c.Rt.WebUrl + "/") })
        using (var content = new ByteArrayContent(MessageExtensions.ToByteArray(req)))
        {
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-protobuf");
            (await game.PostAsync("", content)).EnsureSuccessStatusCode();
        }
        var claims = c.Rt.Parity.Claims;
        var item = Assert.Single(claims.Snapshot());
        Assert.Equal(("http://127.0.0.1:9/match", a.Pilot, Room, "abandon"), (item.Url, item.PilotId, item.RoomId, item.Outcome));
        Assert.Equal(Secret, c.Rt.Parity.SecretForMatchUrl("http://127.0.0.1:9/match"));
        Assert.Null(c.Rt.Parity.SecretForMatchUrl("http://other.example.test/match"));
        var file = File.ReadAllText(Path.Combine(c.Data, ResultClaimQueue.FileName));
        Assert.Contains("abandon", file);
        Assert.DoesNotContain(Secret, file);
    }
}
