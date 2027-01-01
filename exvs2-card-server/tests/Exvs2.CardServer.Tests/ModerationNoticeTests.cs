using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-16] A banned or timed-out player is told the reason, and a timeout says when it ends in their local time.
/// An older server (404, or no moderation headers) must not show a ban or stop play.
/// </summary>
public class ModerationNoticeTests
{
    static readonly TimeZoneInfo East = TimeZoneInfo.CreateCustomTimeZone("test-east", TimeSpan.FromHours(-5), "test-east", "test-east");
    const string Until = "2026-12-16T18:00:00Z";
    const string When = "December 16, 2026, 1:00 PM";

    static ModerationHit Hit(string error, string reason, string? until, string scope, string kind, string? message = null) =>
        new(error, reason, until, scope, kind, message);

    static string Line(string error, string reason, string? until, string scope, string kind, string? message = null) =>
        ModerationText.Line(Hit(error, reason, until, scope, kind, message), East)!;

    [Fact]
    public void A_clear_answer_is_not_a_ban()
    {
        var read = ModerationText.Read(200, """{"blocked":false}""", null);
        Assert.Equal(ModerationReadKind.Clear, read.Kind);
        Assert.Null(read.Hit);
    }

    [Theory]
    [InlineData("card_banned", "local", "card-ban", "You can't play online: this card is banned. Reason: Griefing. Offline play still works.")]
    [InlineData("master_card_banned", "master", "card-ban", "You can't play online: this card is banned on the master server list. Reason: Griefing. Offline play still works.")]
    [InlineData("ip_banned", "local", "ip-ban", "You can't play online: this PC's connection is banned. Reason: Griefing. Offline play still works.")]
    [InlineData("master_ip_banned", "master", "ip-ban", "You can't play online: this PC's connection is banned on the master server list. Reason: Griefing. Offline play still works.")]
    public void A_ban_names_the_reason_and_says_offline_play_still_works(string error, string scope, string kind, string text)
    {
        Assert.Equal(text, Line(error, "Griefing", null, scope, kind, "You are banned until 18:00 UTC."));
        Assert.DoesNotContain("UTC", text);
    }

    [Fact]
    public void A_timeout_uses_the_players_local_time_and_a_master_timeout_says_so()
    {
        var local = Line("card_timeout", "Griefing.", Until, "local", "card-timeout",
            "You are timed out until 2026-12-16 18:00 UTC. Reason: Griefing.");
        Assert.Equal($"You can't play online: you are timed out until {When}. Reason: Griefing. Offline play still works.", local);
        Assert.DoesNotContain("UTC", local);
        var master = Line("master_card_timeout", "Griefing.", Until, "master", "card-timeout");
        Assert.Equal($"You can't play online: you are timed out on the master server list until {When}. Reason: Griefing. Offline play still works.", master);
    }

    [Fact]
    public void A_timeout_without_an_end_does_not_invent_one()
    {
        var text = Line("card_timeout", "Griefing", null, "local", "card-timeout");
        Assert.Equal("You can't play online: you are timed out. Reason: Griefing. Offline play still works.", text);
        Assert.DoesNotContain("until", text);
    }

    [Fact]
    public void Local_time_crosses_to_the_previous_evening()
    {
        Assert.Equal("December 15, 2026, 10:00 PM", ModerationText.LocalTime("2026-12-16T03:00:00Z", East));
        Assert.Equal("December 16, 2026, 6:00 PM", ModerationText.LocalTime(Until, TimeZoneInfo.Utc));
    }

    [Fact]
    public void An_empty_reason_says_none_was_given_and_control_characters_are_dropped()
    {
        Assert.Equal("You can't play online: this card is banned. Reason: No reason was given. Offline play still works.",
            Line("card_banned", "  \n\t ", null, "local", "card-ban"));
        Assert.Equal("You can't play online: this card is banned. Reason: Said too much. Offline play still works.",
            Line("card_banned", "Said\r\ntoo   much", null, "local", "card-ban"));
    }

    [Fact]
    public void Headers_win_over_the_body_and_missing_headers_are_not_a_ban()
    {
        var headers = new Dictionary<string, IEnumerable<string>>
        {
            ["x-exvs2-moderation"] = new[] { "master_ip_banned" },
            ["X-Exvs2-Moderation-Reason"] = new[] { "Shared account" },
            ["X-Exvs2-Moderation-Scope"] = new[] { "master" },
            ["X-Exvs2-Moderation-Kind"] = new[] { "ip-ban" },
            ["X-Exvs2-Moderation-Message"] = new[] { "This address is banned on the master server list. Reason: Shared account" },
        };
        var read = ModerationText.Read(200, """{"blocked":false}""", headers);
        Assert.Equal(ModerationReadKind.Blocked, read.Kind);
        Assert.Equal("master_ip_banned", read.Hit!.Error);
        Assert.Contains("this PC's connection is banned on the master server list", ModerationText.Line(read.Hit, East));

        var clear = ModerationText.Read(200, """{"blocked":false}""", new Dictionary<string, IEnumerable<string>>());
        Assert.Equal(ModerationReadKind.Clear, clear.Kind);

        var body = ModerationText.Read(200, """{"blocked":true,"error":"card_banned","reason":"Cheating","scope":"local","kind":"card-ban"}""", null);
        Assert.Equal(ModerationReadKind.Blocked, body.Kind);
        Assert.Equal("card_banned", body.Hit!.Error);
        Assert.Contains("this card is banned", ModerationText.Line(body.Hit, East));
    }

    [Fact]
    public void A_header_reason_falls_back_to_the_body_when_the_header_left_it_out()
    {
        var headers = new Dictionary<string, IEnumerable<string>> { ["X-Exvs2-Moderation"] = new[] { "card_timeout" } };
        var read = ModerationText.Read(200,
            """{"blocked":true,"error":"card_timeout","reason":"Griefing","until":"2026-12-16T18:00:00Z","scope":"local","kind":"card-timeout"}""",
            headers);
        Assert.Equal("Griefing", read.Hit!.Reason);
        Assert.Equal(Until, read.Hit.Until);
        Assert.Contains(When, ModerationText.Line(read.Hit, East));
    }

    [Theory]
    [InlineData(404)]
    [InlineData(500)]
    [InlineData(401)]
    public void An_error_status_is_not_a_ban(int status)
    {
        var read = ModerationText.Read(status, """{"blocked":true,"error":"card_banned","reason":"Nope"}""", null);
        Assert.NotEqual(ModerationReadKind.Blocked, read.Kind);
        Assert.Equal(status == 404 ? ModerationReadKind.Unsupported : ModerationReadKind.Failed, read.Kind);
    }

    [Fact]
    public void A_broken_body_is_not_a_ban()
    {
        Assert.Equal(ModerationReadKind.Failed, ModerationText.Read(200, "not json", null).Kind);
        Assert.Equal(ModerationReadKind.Failed, ModerationText.Read(200, "", null).Kind);
        Assert.Equal(ModerationReadKind.Failed, ModerationText.Read(200, """{"blocked":true}""", null).Kind);
    }

    [Fact]
    public void A_clear_or_unsupported_answer_drops_a_previous_ban_and_a_blip_keeps_it_briefly()
    {
        var zone = TimeZoneInfo.Utc;
        var hit = Hit("card_banned", "Griefing", null, "local", "card-ban");
        var now = new DateTimeOffset(2026, 12, 16, 18, 0, 0, TimeSpan.Zero);
        var shown = ModerationText.Decide(true, true, new[] { hit }, null, true, now, zone);
        Assert.NotNull(shown);
        Assert.Contains("this card is banned", shown!.Lines[0].Text);

        var still = ModerationText.Decide(true, false, Array.Empty<ModerationHit>(), shown, true, now.AddMinutes(1), zone);
        Assert.Same(shown, still);
        Assert.Null(ModerationText.Decide(true, false, Array.Empty<ModerationHit>(), shown, true, now.AddMinutes(3), zone));
        Assert.Null(ModerationText.Decide(true, true, Array.Empty<ModerationHit>(), shown, true, now, zone));
        Assert.Null(ModerationText.Decide(false, false, Array.Empty<ModerationHit>(), shown, true, now, zone));
    }

    [Fact]
    public void A_card_ban_is_shown_ahead_of_a_timeout_and_the_same_sentence_once()
    {
        var now = DateTimeOffset.UtcNow;
        var timeout = Hit("card_timeout", "Griefing", Until, "local", "card-timeout");
        var ban = Hit("card_banned", "Cheating", null, "local", "card-ban");
        var again = Hit("card_banned", "Cheating", null, "local", "card-ban");
        var view = ModerationText.Decide(true, true, new[] { timeout, ban, again }, null, true, now, East);
        Assert.Equal(2, view!.Lines.Count);
        Assert.Equal("card_banned", view.Lines[0].Error);
        Assert.Equal("card_timeout", view.Lines[1].Error);
        Assert.Equal(Until, view.Lines[1].Until);
    }

    [Fact]
    public async Task The_check_call_reads_a_block_and_treats_404_as_not_a_ban()
    {
        var handler = new ScriptedHandler();
        handler.Add(HttpStatusCode.OK, """{"blocked":true,"error":"card_timeout","reason":"Griefing","until":"2026-12-16T18:00:00Z","scope":"local","kind":"card-timeout"}""",
            ("X-Exvs2-Moderation", "card_timeout"), ("X-Exvs2-Moderation-Reason", "Griefing"), ("X-Exvs2-Moderation-Until", Until));
        using var http = new HttpClient(handler);
        var blocked = await ModerationCheck.PostAsync(http, "https://mm.example:28090/match", "12345678901234567890", 42, CancellationToken.None);
        Assert.Equal(ModerationReadKind.Blocked, blocked.Kind);
        Assert.Equal("https://mm.example:28090/moderation/v1/check", handler.Urls[0]);
        Assert.Contains("\"accessCode\":\"12345678901234567890\"", handler.Bodies[0]);
        Assert.Contains("\"pilotId\":42", handler.Bodies[0]);
        Assert.Contains(When, ModerationText.Line(blocked.Hit!, East));

        handler.Add(HttpStatusCode.NotFound, "no such path");
        var old = await ModerationCheck.PostAsync(http, "https://mm.example:28090/match", null, 0, CancellationToken.None);
        Assert.Equal(ModerationReadKind.Unsupported, old.Kind);
        Assert.Null(old.Hit);
        Assert.Equal("{}", handler.Bodies[1]);
    }

    [Fact]
    public async Task A_failed_call_is_not_a_ban()
    {
        using var http = new HttpClient(new ThrowHandler());
        var read = await ModerationCheck.PostAsync(http, "http://mm.example/match", null, 0, CancellationToken.None);
        Assert.Equal(ModerationReadKind.Failed, read.Kind);
        Assert.Null(ModerationCheck.BaseUrl("not a url"));
        Assert.Equal("http://mm.example:28090", ModerationCheck.BaseUrl("http://mm.example:28090/match"));
    }

    [Fact]
    public void Only_a_card_shaped_code_is_sent()
    {
        Assert.Equal("12345678901234567890", ClientModeration.CardCode(" 12345678901234567890 "));
        Assert.Equal("", ClientModeration.CardCode("no"));
        Assert.Equal("HASSPACE", ClientModeration.CardCode("has space"));
        Assert.Equal("", ClientModeration.CardCode("bad/code"));
    }

    [Fact]
    public void The_page_builds_the_same_sentences_and_status_carries_the_notice()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("app.js")!);
        Assert.Contains("You can't play online: {0}.{1}", js);
        Assert.Contains("You can't play online: this card is banned{0}.{1}", js);
        Assert.Contains("You can't play online: this PC's connection is banned{0}.{1}", js);
        Assert.Contains("moderation-banner", js);
        Assert.Contains("showModerationBanner(status.moderation)", js);
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("app.css")!);
        Assert.Contains(".moderation-banner", css);
    }

    [Fact]
    public async Task Status_shows_a_timeout_from_the_matchmaker_and_clears_it_when_the_server_has_no_check()
    {
        await using var c = await TestClient.Start();
        var before = await c.Get("api/status?fresh=1");
        Assert.True(before["moderation"] is null || before["moderation"]!.GetValueKind() == JsonValueKind.Null);

        var handler = new StickyHandler();
        c.Rt.Moderation.Handler = () => handler;
        c.Rt.Moderation.Zone = East;
        var path = c.Rt.Config.Path!;
        var cfg = Exvs2.CardServer.Core.Config.ConfigLoader.Load(path);
        cfg.Config.Matchmaking.MatchUrl = "http://127.0.0.1:9/match";
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(cfg.Config, Exvs2.CardServer.Core.Config.ServerConfig.JsonOptions));

        await c.Rt.Moderation.OnceAsync(CancellationToken.None);
        var st = await c.Get("api/status?fresh=1");
        var line = st["moderation"]!["lines"]![0]!;
        Assert.Equal("master_card_timeout", (string)line["error"]!);
        Assert.Equal("master", (string)line["scope"]!);
        Assert.Equal("card-timeout", (string)line["kind"]!);
        Assert.Equal(Until, (string)line["until"]!);
        Assert.Equal("Griefing", (string)line["reason"]!);
        var text = (string)line["text"]!;
        Assert.Contains("on the master server list", text);
        Assert.Contains(When, text);
        Assert.Contains("Griefing", text);
        Assert.Contains("Offline play still works.", text);
        Assert.DoesNotContain("UTC", text);
        Assert.DoesNotContain("1234", text);

        handler.Status = HttpStatusCode.NotFound;
        handler.Body = "";
        await c.Rt.Moderation.OnceAsync(CancellationToken.None);
        var cleared = await c.Get("api/status?fresh=1");
        Assert.True(cleared["moderation"] is null || cleared["moderation"]!.GetValueKind() == JsonValueKind.Null);
    }

    sealed class ScriptedHandler : HttpMessageHandler
    {
        readonly Queue<(HttpStatusCode Status, string Body, (string Name, string Value)[] Headers)> _next = new();
        public List<string> Urls { get; } = new();
        public List<string> Bodies { get; } = new();

        public void Add(HttpStatusCode status, string body, params (string Name, string Value)[] headers) => _next.Enqueue((status, body, headers));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.ToString());
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            var (status, body, headers) = _next.Count > 0 ? _next.Dequeue() : (HttpStatusCode.NotFound, "", Array.Empty<(string, string)>());
            var resp = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            foreach (var (name, value) in headers) resp.Headers.TryAddWithoutValidation(name, value);
            return resp;
        }
    }

    sealed class StickyHandler : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public string Body { get; set; } = """{"blocked":true,"error":"master_card_timeout","reason":"Griefing","until":"2026-12-16T18:00:00Z","scope":"master","kind":"card-timeout"}""";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(Body, Encoding.UTF8, "application/json") });
    }

    sealed class ThrowHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new HttpRequestException("down");
    }
}
