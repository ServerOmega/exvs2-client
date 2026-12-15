using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-15] Players page: a player whose filter keeps this Client's players apart gets a plain "can't connect because of a filter"
/// note. The matchmaker's public list says nothing about filters; the Client asks it per card with the tag secret (POST /tag/players/filtered)
/// and the page only gets the yes/no.</summary>
public sealed class PlayerFilterNoteTests
{
    private const string KeyA = "0123456789abcdef0123456789abcdef", KeyB = "fedcba9876543210fedcba9876543210";

    private static PlayerRow Row(string name, string state = "searching", string? key = null, JsonNode? room = null)
    {
        var o = new JsonObject { ["name"] = name, ["state"] = state, ["mode"] = "mix-match", ["connection"] = "wired", ["quality"] = "stable" };
        if (key is not null) o["profileKey"] = key;
        if (room is not null) o["room"] = room.DeepClone();
        return PlayerListClient.Clean(o);
    }

    private static FilterAnswer Ans(params (string? Name, string? Key)[] e) => new(e.Select(x => new FilterAnswer.Entry(x.Name, x.Key)).ToList());

    [Fact]
    public void The_answer_is_read_and_cleaned_and_a_disabled_or_odd_reply_is_no_answer()
    {
        Assert.Null(FilterAnswer.FromReply(null));
        Assert.Null(FilterAnswer.FromReply(JsonNode.Parse("{\"ok\":true,\"enabled\":false}")));
        Assert.Null(FilterAnswer.FromReply(JsonNode.Parse("{\"ok\":true}")));
        Assert.Null(FilterAnswer.FromReply(JsonNode.Parse("{\"enabled\":true}")));                  // no list
        var a = FilterAnswer.FromReply(JsonNode.Parse("{\"ok\":true,\"enabled\":true,\"blocked\":[{\"name\":\"CHAR\",\"profileKey\":\"" + KeyA + "\",\"wired\":\"only\"},{\"name\":\"SAYLA\"},{\"profileKey\":\"nope\"},5]}"))!;
        Assert.Equal(new[] { ("CHAR", KeyA), ("SAYLA", (string?)null) }, a.Blocked.Select(b => (b.Name!, b.ProfileKey)));
        Assert.Empty(FilterAnswer.FromReply(JsonNode.Parse("{\"enabled\":true,\"blocked\":[]}"))!.Blocked);
    }

    [Fact]
    public void Rows_are_marked_by_profile_key_or_a_name_that_is_on_one_row_only()
    {
        var rows = new List<PlayerRow>
        {
            Row("CHAR", key: KeyA), Row("OPEN", key: KeyB), Row("SAYLA"), Row("TWIN"), Row("TWIN"),
        };
        var marked = FilterAnswer.Mark(rows, new FilterAnswer?[] { Ans(("CHAR", KeyA), ("SAYLA", null), ("TWIN", null)) }, new HashSet<string>());
        Assert.Equal(new[] { "CHAR", "SAYLA" }, marked.Where(r => r.BlockedByFilter).Select(r => r.Name));   // TWIN is two rows: can't tell which, so neither
        // a key that differs is a different player, even with the same name
        var other = FilterAnswer.Mark(new[] { Row("CHAR", key: KeyB) }, new FilterAnswer?[] { Ans(("CHAR", KeyA)) }, new HashSet<string>());
        Assert.DoesNotContain(other, r => r.BlockedByFilter);
    }

    [Fact]
    public void A_row_is_marked_only_when_every_card_here_is_kept_apart_and_a_card_without_an_answer_means_no_note()
    {
        var rows = new[] { Row("CHAR", key: KeyA), Row("BUSY", "in_match", key: KeyB), Row("MINE", key: "11111111111111111111111111111111"),
            Row("ROOMIE", room: JsonNode.Parse("{\"kind\":\"public\",\"id\":7,\"name\":\"Fun\"}")) };
        var all = Ans(("CHAR", KeyA), ("BUSY", KeyB), ("MINE", "11111111111111111111111111111111"), ("ROOMIE", null));
        var own = new HashSet<string> { "MINE" };
        Assert.Equal(new[] { "CHAR" }, FilterAnswer.Mark(rows, new FilterAnswer?[] { all }, own).Where(r => r.BlockedByFilter).Select(r => r.Name));   // not in a match, own card or room
        Assert.Equal(new[] { "CHAR" }, FilterAnswer.Mark(rows, new FilterAnswer?[] { all, all }, own).Where(r => r.BlockedByFilter).Select(r => r.Name));
        Assert.DoesNotContain(FilterAnswer.Mark(rows, new FilterAnswer?[] { all, Ans(("OTHER", null)) }, own), r => r.BlockedByFilter);   // a second card can still meet CHAR
        Assert.DoesNotContain(FilterAnswer.Mark(rows, new FilterAnswer?[] { all, null }, own), r => r.BlockedByFilter);                      // no answer for a card
        Assert.DoesNotContain(FilterAnswer.Mark(rows, Array.Empty<FilterAnswer?>(), own), r => r.BlockedByFilter);
    }

    [Fact]
    public void The_public_list_never_carries_filters_and_a_row_has_no_field_for_them()
    {
        // an older (or this) matchmaker that sent a filters object on a public row would be ignored: rows are rebuilt from known fields only
        var o = JsonNode.Parse("{\"name\":\"CHAR\",\"state\":\"searching\",\"connection\":\"wired\",\"quality\":\"stable\",\"filters\":{\"wired\":\"only\",\"minBars\":5}}")!.AsObject();
        var json = JsonSerializer.Serialize(PlayerListClient.Clean(o), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("filters", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("minBars", json);
        Assert.DoesNotContain("blockedByFilter", json);
        Assert.Contains("\"blockedByFilter\":true", JsonSerializer.Serialize(PlayerListClient.Clean(o) with { BlockedByFilter = true }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Null(typeof(PlayerRow).GetProperty("Filters"));
    }

    [Fact]
    public void The_note_is_in_the_page_and_in_every_language_table()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        Assert.Contains("p.blockedByFilter", js);
        Assert.Contains("You can't connect to this player because of a filter.", js);
        Assert.DoesNotContain("ollback", js);
        foreach (var loc in new[] { "en", "es", "ja", "ko", "pt", "zh-Hans", "zh-Hant" })
        {
            var t = JsonNode.Parse(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!.AsObject();
            Assert.False(string.IsNullOrWhiteSpace(t["extra.pl_filter_note"]?.GetValue<string>()), loc);
            Assert.False(string.IsNullOrWhiteSpace(t["extra.pl_filter_note_tip"]?.GetValue<string>()), loc);
        }
    }

    /// <summary>Wraps the stub matchmaker: answers POST /tag/players/filtered with <see cref="Reply"/> and records who asked how.</summary>
    private sealed class FilteredStub(StubMatchmaker inner) : DelegatingHandler(inner)
    {
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Reply = "{\"ok\":true,\"enabled\":false}";
        public List<(string? Secret, string Body)> Asked { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/tag/players/filtered"))
            {
                var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
                lock (Asked) Asked.Add((r.Headers.TryGetValues("X-Tag-Secret", out var v) ? v.Single() : null, body));
                return new HttpResponseMessage(Status) { Content = new StringContent(Reply, Encoding.UTF8, "application/json") };
            }
            return await base.SendAsync(r, ct);
        }
    }

    private const string Players = """
        {"players":[
          {"name":"STRICT","state":"searching","mode":"mix-match","connection":"wired","quality":"stable","profileKey":"0123456789abcdef0123456789abcdef"},
          {"name":"EASY","state":"searching","mode":"mix-match","connection":"wired","quality":"stable","profileKey":"fedcba9876543210fedcba9876543210"}]}
        """;

    private static async Task<JsonNode> Flagged(TestClient c, Func<JsonArray, bool> done)
    {
        JsonNode api = null!;
        for (var i = 0; i < 60; i++)
        {
            api = await c.Get("api/players");
            if (done(api["server"]!["players"]!.AsArray())) break;
            await Task.Delay(50);
        }
        return api;
    }

    [Fact]
    public async Task The_players_api_asks_the_matchmaker_with_the_tag_secret_and_marks_only_the_player_it_names()
    {
        var (c, mm) = await ParityWebTests.Start(Players);
        await using var _ = c;
        var stub = new FilteredStub(mm) { Reply = "{\"ok\":true,\"enabled\":true,\"blocked\":[{\"name\":\"STRICT\",\"profileKey\":\"" + KeyA + "\"}]}" };
        c.Rt.Parity.Remote = new PlayerListClient(stub);
        await ParityWebTests.CardIn(c, FakeCard.Make(71));

        var api = await Flagged(c, rows => rows.Any(r => r!["blockedByFilter"] is not null));
        var rows = api["server"]!["players"]!.AsArray();
        Assert.True(rows.Single(r => r!["name"]!.GetValue<string>() == "STRICT")!["blockedByFilter"]!.GetValue<bool>());
        Assert.Null(rows.Single(r => r!["name"]!.GetValue<string>() == "EASY")!["blockedByFilter"]);
        lock (stub.Asked)
        {
            Assert.NotEmpty(stub.Asked);
            Assert.All(stub.Asked, a => { Assert.Equal("fake-tag-secret-for-tests", a.Secret); Assert.Matches("^\\{\"pilotId\":\\d+\\}$", a.Body); });
        }
        var text = api.ToJsonString();
        Assert.DoesNotContain("fake-tag-secret-for-tests", text);
        Assert.DoesNotContain("filters", text, StringComparison.OrdinalIgnoreCase);

        // a repeat refresh inside a few seconds reuses the answer
        var before = stub.Asked.Count;
        await c.Get("api/players");
        Assert.Equal(before, stub.Asked.Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]                                       // an older matchmaker
    [InlineData(HttpStatusCode.OK, "{\"ok\":true,\"enabled\":false}")]               // a server without the connection filter, or that doesn't know the card
    [InlineData(HttpStatusCode.InternalServerError, "oops")]
    [InlineData(HttpStatusCode.OK, "not json")]
    public async Task No_answer_means_no_note_and_the_list_still_works(HttpStatusCode status, string body)
    {
        var (c, mm) = await ParityWebTests.Start(Players);
        await using var _ = c;
        var stub = new FilteredStub(mm) { Status = status, Reply = body };
        c.Rt.Parity.Remote = new PlayerListClient(stub);
        await ParityWebTests.CardIn(c, FakeCard.Make(72));
        await Flagged(c, _ => { lock (stub.Asked) return stub.Asked.Count > 0; });
        var rows = (await c.Get("api/players"))["server"]!["players"]!.AsArray();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Null(r!["blockedByFilter"]));
    }
}
