using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-21 player region] Players choose Auto (default, detect from public IP), None, or a manual region.</summary>
public sealed class PlayerRegionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("preg-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Theory]
    [InlineData("jp", "JP")]
    [InlineData("none", RegionCodes.None)]
    [InlineData("NONE", RegionCodes.None)]
    [InlineData("auto", RegionCodes.Auto)]
    [InlineData("AUTO", RegionCodes.Auto)]
    [InlineData("", "")]
    [InlineData(null, "")]
    [InlineData("Mars", "")]
    public void CleanPlayer(string? v, string want) => Assert.Equal(want, RegionCodes.CleanPlayer(v));

    [Fact]
    public void Shown_uses_detected_for_auto_and_never_the_server_as_a_fallback()
    {
        Assert.Equal("KR", RegionCodes.Shown("KR", "NA"));
        Assert.Equal("", RegionCodes.Shown("none", "NA"));
        Assert.Equal("NA", RegionCodes.Shown("", "NA"));
        Assert.Equal("NA", RegionCodes.Shown("auto", "NA"));
        Assert.Equal("", RegionCodes.Shown("", ""));
        Assert.Null(RegionCodes.Resolve("none", "EU"));
        Assert.Equal("JP", RegionCodes.Resolve("auto", "JP"));
        Assert.True(RegionCodes.IsAuto("") && RegionCodes.IsAuto("auto") && !RegionCodes.IsAuto("JP") && !RegionCodes.IsAuto("none"));
        Assert.Equal("", PlayerListClient.ViaOf("NA", "NA"));
        Assert.Equal("TWN", PlayerListClient.ViaOf("NA", "TWN"));
        Assert.Equal("TWN", PlayerListClient.ViaOf("", "TWN"));
        Assert.Equal("", PlayerListClient.ViaOf("EU", ""));
    }

    [Fact]
    public void Store_keeps_codes_and_none_and_forgets_not_set()
    {
        var s = new PlayerRegionStore(_dir);
        Assert.Equal("", s.Get(1));
        s.Set(1, "twn"); s.Set(2, "None"); s.Set(3, "Atlantis");
        Assert.Equal("TWN", s.Get(1));
        Assert.Equal(RegionCodes.None, s.Get(2));
        Assert.Equal("", s.Get(3));
        s.Set(1, "");
        Assert.Equal("", new PlayerRegionStore(_dir).Get(1));
        Assert.Equal(RegionCodes.None, new PlayerRegionStore(_dir).Get(2));
        Assert.True(PlayerRegionStore.Valid("") && PlayerRegionStore.Valid("auto") && PlayerRegionStore.Valid("none") && PlayerRegionStore.Valid("jp"));
        Assert.False(PlayerRegionStore.Valid("Mars"));
        s.Set(4, "auto");
        Assert.Equal(RegionCodes.Auto, new PlayerRegionStore(_dir).Get(4));
        File.WriteAllText(Path.Combine(_dir, "player-region.json"), "{broken");
        Assert.Equal("", new PlayerRegionStore(_dir).Get(2));   // damaged file = not set, never a crash
    }

    [Fact]
    public void SameRegion_is_part_of_the_connection_prefs_and_persisted()
    {
        var f = new ConnFilterStore(_dir);
        f.Set(5, new ConnPrefs("anyone", 0, false, SameRegion: true));
        Assert.True(new ConnFilterStore(_dir).Prefs(5).SameRegion);
        Assert.True(f.AnyStrict(new long[] { 5 }));
        f.Set(5, ConnPrefs.Default);
        Assert.False(new ConnFilterStore(_dir).Prefs(5).SameRegion);
    }

    [Fact]
    public void Players_rows_none_hides_and_missing_region_does_not_fall_back_to_the_server()
    {
        var reply = JsonNode.Parse("""{"region":"TWN","players":[{"name":"A","region":"JP"},{"name":"B","region":"none"},{"name":"C"},{"name":"D","region":"Mars"},{"name":"E","region":"NA"}]}""")!.AsObject();
        var rows = ((JsonArray)reply["players"]!).Select(n => PlayerListClient.Clean((JsonObject)n!, "TWN")).ToDictionary(r => r.Name!);
        Assert.Equal("JP", rows["A"].Region);
        Assert.Equal("TWN", rows["A"].Via);
        Assert.Equal("", rows["B"].Region);
        Assert.Equal("TWN", rows["B"].Via);
        Assert.Equal("", rows["C"].Region);
        Assert.Equal("TWN", rows["C"].Via);
        Assert.Equal("", rows["D"].Region);
        Assert.Equal("NA", rows["E"].Region);
        Assert.Equal("TWN", rows["E"].Via);
        Assert.Equal("", PlayerListClient.Clean(JsonNode.Parse("""{"name":"E","region":"NA"}""")!.AsObject(), "NA").Via);
    }

    [Fact]
    public void Presence_reply_region_fields_are_read()
    {
        var r = PlayerListClient.ParseConn(JsonNode.Parse("""{"connFilter":{"enabled":true,"regionFilter":true},"connection":{"region":"eu","sameRegion":true}}""")!.AsObject())!;
        Assert.True(r.RegionFilter);
        Assert.Equal("EU", r.Region);
        Assert.True(r.SameRegion);
    }

    [Fact]
    public async Task Owner_only_api_sent_with_presence_and_shown_on_here_rows()
    {
        var (c, mm) = await ParityWebTests.Start("""{"region":"NA","players":[]}""");
        await using var _ = c;
        c.Rt.Parity.AnswerProbes = false;
        var card = FakeCard.Make(71);
        await ParityWebTests.CardIn(c, card);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.Http.GetAsync("api/card/region")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostRaw("api/card/region", new { region = "JP" })).StatusCode);
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId })).IsSuccessStatusCode);

        var g = await c.Get("api/card/region");
        Assert.Equal("auto", g["region"]!.GetValue<string>());
        Assert.Equal("NA", g["serverRegion"]!.GetValue<string>());
        Assert.Equal("", g["shown"]!.GetValue<string>());          // Auto, nothing detected yet: no chip, not the server's NA
        Assert.Equal("NA", g["via"]!.GetValue<string>());
        Assert.Equal(RegionCodes.All.Count, g["regions"]!.AsArray().Count);
        Assert.NotNull(g["name"]);
        foreach (var bad in new[] { card.AccessCode, card.ChipId, "pilotId", "127.0.0.1" }) Assert.DoesNotContain(bad, g.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostRaw("api/card/region", new { region = "Mars" })).StatusCode);
        using (var raw = new HttpClient { BaseAddress = c.Http.BaseAddress })   // cross-site / no session
            Assert.NotEqual(HttpStatusCode.OK, (await raw.PostAsync("api/card/region", new StringContent("{\"region\":\"JP\"}", Encoding.UTF8, "application/json"))).StatusCode);

        // pick JP: saved, sent with presence, shown on this Client's own rows
        Assert.Equal("JP", (await c.Post("api/card/region", new { region = "jp" }))["region"]!.GetValue<string>());
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        Assert.Contains(mm.Snapshot(), x => x.Path == "/tag/presence" && x.Body.Contains("\"region\":\"JP\""));
        var here = (await c.Get("api/players"))["here"]!.AsArray();
        Assert.Equal("JP", here.Single()!["region"]!.GetValue<string>());

        // None: sent as "none", no chip here, no fallback to NA
        await c.Post("api/card/region", new { region = "none" });
        Assert.Equal("none", (await c.Get("api/card/region"))["region"]!.GetValue<string>());
        Assert.Equal("", (await c.Get("api/card/region"))["shown"]!.GetValue<string>());
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        Assert.Contains("\"region\":\"none\"", mm.Snapshot().Last(x => x.Path == "/tag/presence").Body);
        Assert.Equal("", (await c.Get("api/players"))["here"]!.AsArray().Single()!["region"]!.GetValue<string>());

        // back to Auto (former "Not set"): "auto" goes out; the here row does not pick up the server's NA
        await c.Post("api/card/region", new { region = "" });
        Assert.Equal("auto", (await c.Get("api/card/region"))["region"]!.GetValue<string>());
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        Assert.Contains("\"region\":\"auto\"", mm.Snapshot().Last(x => x.Path == "/tag/presence").Body);
        var autoHere = (await c.Get("api/players"))["here"]!.AsArray().Single()!;
        Assert.Equal("", autoHere["region"]!.GetValue<string>());
        Assert.Equal("NA", autoHere["via"]!.GetValue<string>());

        // same region only, through the Connection settings
        await c.Post("api/card/connfilter", new { sameRegion = true });
        Assert.True((await c.Get("api/card/connfilter"))["sameRegion"]!.GetValue<bool>());
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        Assert.Contains("\"regionFilter\":\"same\"", mm.Snapshot().Last(x => x.Path == "/tag/presence").Body);
    }

    [Fact]
    public async Task Presence_still_sends_region_now_that_hide_is_gone()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        c.Rt.Parity.AnswerProbes = false;
        var card = FakeCard.Make(72);
        await ParityWebTests.CardIn(c, card);
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId })).IsSuccessStatusCode);
        await c.Post("api/card/region", new { region = "KR" });
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostRaw("api/card/playerlist", new { hidden = true })).StatusCode);
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        var last = JsonNode.Parse(mm.Snapshot().Last(x => x.Path == "/tag/presence").Body)!;
        Assert.False(last["hidden"]!.GetValue<bool>());
        Assert.Equal("KR", last["region"]!.GetValue<string>());
    }

    [Fact]
    public void Picker_is_on_my_card_player_settings_and_setup_and_shares_one_component()
    {
        string A(string n) => System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(n)!);
        Assert.DoesNotContain("id=\"region-summary\"", A("card.html"));   // [2026-11-22] the Region tab of Player settings only
        // [2026-12-03] Setup has no region step any more (Auto by default); the picker is on My card / Player settings
        Assert.DoesNotContain("data-step=\"region\"", A("setup.html"));
        Assert.Contains("player region", A("setup.html"));
        var app = A("app.js");
        Assert.Contains("window.exvs2RegionPicker = regionPicker", app);
        Assert.DoesNotContain("drawRegion()", app);   // [2026-11-22] no Profile summary; Player settings > Region only
        var ce = A("cardedit.js");
        Assert.Contains("window.exvs2RegionPicker(", ce);
        Assert.Contains("\"Region\", \"Profile\", \"Connection\"", ce);
        Assert.Contains("None (show no region)", app);
        Assert.Contains("Auto (detect from this PC's public IP)", app);
        Assert.DoesNotContain("Not set (server's region)", app);
        Assert.Contains("window.exvs2ViaChip = viaChip", app);
        Assert.Contains("text: \"via \"", app);
    }

    [Fact]
    public void Presence_reply_playerRegion_is_used_for_auto_even_when_filters_are_off()
    {
        var off = PlayerListClient.ParseConn(JsonNode.Parse("""{"ok":true,"playerRegion":"na","connFilter":{"enabled":false}}""")!.AsObject())!;
        Assert.False(off.Enabled);
        Assert.Equal("NA", off.PlayerRegion);
        var on = PlayerListClient.ParseConn(JsonNode.Parse("""{"ok":true,"playerRegion":"na","connFilter":{"enabled":true},"connection":{"region":"TWN"}}""")!.AsObject())!;
        Assert.Equal("NA", on.PlayerRegion);
        Assert.Equal("TWN", on.Region);
    }

    [Fact]
    public async Task Auto_here_row_uses_matchmaker_playerRegion_not_the_server_and_leave_fires_on_switch()
    {
        var (c, mm) = await ParityWebTests.Start("""{"region":"TWN","players":[]}""");
        await using var _ = c;
        c.Rt.Parity.AnswerProbes = false;
        mm.PresenceReply = """{"ok":true,"playerRegion":"NA","connFilter":{"enabled":false}}""";
        var card = FakeCard.Make(73);
        await ParityWebTests.CardIn(c, card);
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId })).IsSuccessStatusCode);
        Assert.Equal("auto", (await c.Get("api/card/region"))["region"]!.GetValue<string>());
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        Assert.Contains("\"region\":\"auto\"", mm.Snapshot().Last(x => x.Path == "/tag/presence").Body);
        var here = (await c.Get("api/players"))["here"]!.AsArray().Single()!;
        Assert.Equal("NA", here["region"]!.GetValue<string>());
        Assert.Equal("TWN", here["via"]!.GetValue<string>());
        Assert.Equal("NA", (await c.Get("api/card/region"))["shown"]!.GetValue<string>());
        Assert.Equal("NA", (await c.Get("api/card/region"))["autoRegion"]!.GetValue<string>());
        foreach (var bad in new[] { "127.0.0.1", "0.0.0.0", card.AccessCode, card.ChipId })
            Assert.DoesNotContain(bad, (await c.Get("api/players")).ToJsonString(), StringComparison.OrdinalIgnoreCase);

        var left = c.Rt.Parity.PresenceLeft;
        await c.Rt.Parity.AfterLiveSwitchAsync("http://old.example:28080/match", "old-secret", CancellationToken.None);
        Assert.True(c.Rt.Parity.PresenceLeft > left);
        // leave is posted to the previous server (not necessarily the current fake MM)
        foreach (var call in mm.Snapshot().Where(x => x.Path == "/tag/presence"))
            Assert.DoesNotContain("127.0.0.1", call.Body, StringComparison.OrdinalIgnoreCase);
    }
}

