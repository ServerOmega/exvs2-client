using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

public sealed class ResearchProtocolTests
{
    internal const string Origin = "https://research.example";
    internal const string Match = "11111111111141118111111111111111";
    internal const string Observer = "22222222222242228222222222222222";
    internal const string Peer = "33333333333343338333333333333333";
    internal const string Token = "test-scoped-upload-capability";
    internal const string Serial = "test-peer-serial";
    internal const uint Room = 123;

    internal static JsonObject Session(uint pilot) => new()
    {
        ["version"] = 1, ["ok"] = true, ["roomId"] = Room, ["matchId"] = Match, ["observerSeatId"] = Observer,
        ["uploadToken"] = Token, ["expiresAt"] = DateTimeOffset.UtcNow.AddHours(23).ToString("O"),
        ["reportPath"] = "/research/v1/report", ["withdrawPath"] = "/research/v1/withdraw",
        ["seats"] = new JsonArray(
            new JsonObject { ["seatId"] = Observer, ["pk"] = SeatKeys.Pilot(Room, pilot), ["cpu"] = false },
            new JsonObject { ["seatId"] = Peer, ["pk"] = SeatKeys.Pilot(Room, 99), ["sk"] = SeatKeys.Serial(Room, Serial), ["cpu"] = false })
    };

    internal sealed class Server : HttpMessageHandler
    {
        internal uint Pilot { get; set; }
        internal bool Supported { get; set; } = true;
        internal HttpStatusCode ReportStatus { get; set; } = HttpStatusCode.OK;
        internal bool BadAck { get; set; }
        internal int DiscoveryCalls { get; private set; }
        internal int EnrollCalls { get; private set; }
        internal int WithdrawCalls { get; private set; }
        internal List<JsonNode> Reports { get; } = new();
        internal TaskCompletionSource<JsonNode> Reported { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Func<CancellationToken, Task>? BeforeSessionReply { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Assert.Equal(Origin, req.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.False(req.Headers.Contains("X-Tag-Secret"));
            Assert.False(req.Headers.Contains("X-Pilot-Proof"));
            Assert.False(req.Headers.Contains("X-Exvs2-Hook-Sha256"));
            var path = req.RequestUri.AbsolutePath;
            if (path == "/status")
            {
                DiscoveryCalls++;
                return Reply(HttpStatusCode.OK, Supported ? """{"research":{"version":1,"sessionPath":"/research/v1/session"}}""" : "{}");
            }
            var body = JsonNode.Parse(await req.Content!.ReadAsStringAsync(ct))!;
            if (path == "/research/v1/session")
            {
                EnrollCalls++;
                Assert.True(body["sharingEnabled"]!.GetValue<bool>());
                Assert.Equal(Pilot, body["pilotId"]!.GetValue<uint>());
                Assert.Equal(3, body.AsObject().Count);
                if (BeforeSessionReply is { } wait) await wait(ct);
                return Reply(HttpStatusCode.Created, Session(Pilot).ToJsonString());
            }
            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            Assert.Equal(Token, req.Headers.Authorization?.Parameter);
            if (path == "/research/v1/withdraw")
            {
                WithdrawCalls++;
                Assert.Equal(3, body.AsObject().Count);
                return Reply(HttpStatusCode.OK, """{"version":1,"ok":true,"status":"withdrawn"}""");
            }
            Assert.Equal("/research/v1/report", path);
            Reports.Add(body);
            Reported.TrySetResult(body);
            return Reply(ReportStatus, JsonSerializer.Serialize(new
            { version = 1, ok = true, status = "stored", reportId = BadAck ? "wrong-id" : body["reportId"]!.GetValue<string>() }));
        }
        private static HttpResponseMessage Reply(HttpStatusCode code, string body) => new(code)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    [Fact]
    public async Task Old_server_capability_is_cached_without_session_requests()
    {
        var server = new Server { Supported = false };
        var now = DateTimeOffset.UtcNow;
        using var protocol = new ResearchProtocol(server) { Now = () => now };
        Assert.False(await protocol.SupportedAsync(Origin, default));
        Assert.False(await protocol.SupportedAsync(Origin, default));
        Assert.Equal(1, server.DiscoveryCalls);
        Assert.Equal(0, server.EnrollCalls);
        now = now.AddMinutes(11);
        server.Supported = true;
        Assert.True(await protocol.SupportedAsync(Origin, default));
        Assert.Equal(2, server.DiscoveryCalls);
    }

    [Fact]
    public async Task Only_matching_committed_ack_is_accepted()
    {
        var server = new Server { BadAck = true };
        using var protocol = new ResearchProtocol(server);
        var id = Guid.NewGuid().ToString("N");
        var item = new ResearchOutbox.Item("observation", id, 1, "epoch", Origin, Token,
            JsonSerializer.Serialize(new ResearchReport(id, Match, Observer, "unknown"), ResearchProtocol.Json),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.Equal(ResearchSendStatus.Retry, (await protocol.SendAsync(item, default)).Status);
        server.BadAck = false;
        server.ReportStatus = HttpStatusCode.Accepted;
        Assert.Equal(ResearchSendStatus.Refused, (await protocol.SendAsync(item, default)).Status);
        server.ReportStatus = HttpStatusCode.OK;
        Assert.Equal(ResearchSendStatus.Accepted, (await protocol.SendAsync(item, default)).Status);
        server.ReportStatus = HttpStatusCode.NotFound;
        Assert.Equal(ResearchSendStatus.Unsupported, (await protocol.SendAsync(item, default)).Status);
        Assert.False(await protocol.SupportedAsync(Origin, default));
        Assert.Equal(0, server.DiscoveryCalls);
        server.ReportStatus = HttpStatusCode.Conflict;
        Assert.Equal(ResearchSendStatus.Refused, (await protocol.SendAsync(item, default)).Status);
    }

    [Fact]
    public void Session_identity_and_paths_are_strict_and_do_not_create_cross_origin_destinations()
    {
        var valid = Session(7);
        Assert.NotNull(ResearchProtocol.ParseSession(valid, 7, DateTimeOffset.UtcNow));
        Assert.Null(ResearchProtocol.ParseSession(valid, 8, DateTimeOffset.UtcNow));
        valid["reportPath"] = "https://other.example/research/v1/report";
        Assert.Null(ResearchProtocol.ParseSession(valid, 7, DateTimeOffset.UtcNow));
        Assert.Null(ResearchProtocol.Origin("http://research.example/match"));
        Assert.Null(ResearchProtocol.Origin("https://user:password@research.example/match"));
        Assert.Equal(Origin, ResearchProtocol.Origin(Origin + "/match"));
    }
}
