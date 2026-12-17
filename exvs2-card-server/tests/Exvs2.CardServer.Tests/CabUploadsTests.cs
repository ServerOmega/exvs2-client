using Exvs2.CardServer.Web;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] Cab replay / result-screenshot uploads (old server's PreSaveReplay / SaveResultCapture). Synthetic bytes.</summary>
public class CabUploadsTests
{
    private static Request PreSave(uint pilot, ulong at) => new()
    {
        Type = MethodType.MthdPreSaveReplay, RequestId = "1",
        PreSaveReplay = new Request.Types.PreSaveReplay
        {
            ReplaySize = 1000, PlayedAt = at, StageId = 12, MobileUserId = pilot, MatchingMode = 1, TeamType = 0, BattleClass = 0,
            Pilots = { new Request.Types.PreSaveReplay.Types.PilotGroup { PilotId = pilot, MstMobileSuitId = 1101, PlayerName = "ALPHA" } },
        },
    };

    private static async Task<(TestClient C, Core.Cards.CardRecord Card, string Host)> Setup(bool on)
    {
        var c = await TestClient.Start();
        await c.Post("api/op/settings", new { cabUploads = on });
        var (card, _) = c.Rt.Server!.Context.Cards.Create(CardKeys.Derive(FakeCard.Make(2701).AccessCode, FakeCard.Make(2701).ChipId), TestServer.BaseConfig());
        return (c, card, c.Http.BaseAddress!.Authority);
    }

    [Fact]
    public async Task On_by_default_and_turned_off_the_game_hears_not_saved()
    {
        var (c, card, host) = await Setup(false);
        await using var _c = c;
        var r = await c.Rt.Server!.Context.Game.HandleAsync(PreSave(card.PilotId, 1_760_000_000), null, host, default);
        Assert.Equal((0u, ""), (r.PreSaveReplay.Status, r.PreSaveReplay.Url));
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.PutAsync("upload/replays/" + new string('a', 32), new ByteArrayContent(new byte[] { 1 }))).StatusCode);
    }

    [Fact]
    public async Task On_by_default_the_game_gets_an_upload_url()
    {
        var c = await TestClient.Start();
        await using var _c = c;
        Assert.True(c.Rt.Settings.CabUploads);
        Assert.True((bool)(await c.Get("api/op/settings"))["cabUploads"]!);
        var (card, _) = c.Rt.Server!.Context.Cards.Create(CardKeys.Derive(FakeCard.Make(2701).AccessCode, FakeCard.Make(2701).ChipId), TestServer.BaseConfig());
        var r = await c.Rt.Server!.Context.Game.HandleAsync(PreSave(card.PilotId, 1_760_000_000), null, c.Http.BaseAddress!.Authority, default);
        Assert.Equal(1u, r.PreSaveReplay.Status);
    }

    [Fact]
    public void Saved_off_stays_off_and_a_missing_value_is_on()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2up-cfg-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "client.json"), """{ "cabUploads": false }""");
            Assert.False(ClientSettings.Load(dir).CabUploads);
            File.WriteAllText(Path.Combine(dir, "client.json"), """{ }""");
            Assert.True(ClientSettings.Load(dir).CabUploads);
            Assert.True(new ClientSettings().CabUploads);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Replay_upload_uses_a_one_time_url_and_lists_for_operator_and_owner()
    {
        var (c, card, host) = await Setup(true);
        await using var _c = c;
        var game = c.Rt.Server!.Context.Game;
        var r = await game.HandleAsync(PreSave(card.PilotId, 1_760_000_000), null, host, default);
        Assert.Equal(1u, r.PreSaveReplay.Status);
        var m = Regex.Match(r.PreSaveReplay.Url, @"^http://(?<h>[^/]+)/upload/replays/(?<t>[0-9a-f]{32})$");
        Assert.True(m.Success, r.PreSaveReplay.Url);
        Assert.Equal(host, m.Groups["h"].Value);
        Assert.DoesNotContain(card.PilotId.ToString(), r.PreSaveReplay.Url);                    // a token, no ids

        var bytes = Enumerable.Range(0, 1000).Select(i => (byte)i).ToArray();
        var put = await c.Http.PutAsync(new Uri(r.PreSaveReplay.Url).PathAndQuery.TrimStart('/'), new ByteArrayContent(bytes));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.PutAsync(new Uri(r.PreSaveReplay.Url).PathAndQuery.TrimStart('/'), new ByteArrayContent(bytes))).StatusCode);   // single use
        Assert.Equal(2u, (await game.HandleAsync(PreSave(card.PilotId, 1_760_000_000), null, host, default)).PreSaveReplay.Status);          // already stored
        Assert.Equal(0u, (await game.HandleAsync(PreSave(999_999, 1_760_000_001), null, host, default)).PreSaveReplay.Status);               // unknown pilot

        var list = await c.Get("api/uploads");
        var item = list["items"]!.AsArray().Single()!;
        Assert.Equal("replays", (string)item["kind"]!);
        Assert.Equal("ALPHA", (string)item["pilots"]![0]!);
        Assert.Equal(12u, (uint)item["stageId"]!);
        Assert.DoesNotContain("pilotId", list.ToJsonString());
        var dl = await c.Http.GetAsync($"api/uploads/file?kind=replays&file={(string)item["file"]!}");
        Assert.Equal(bytes, await dl.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("api/uploads/file?kind=replays&file=..%2F..%2Fcardserver.json")).StatusCode);

        var up = game.Uploads!;
        Assert.Single(up.List(card.CardId));
        Assert.Empty(up.List(card.CardId + 1));                                                    // an owner sees only their own
    }

    [Fact]
    public async Task Screenshot_needs_the_cards_own_session()
    {
        var (c, card, host) = await Setup(true);
        await using var _c = c;
        var ctx = c.Rt.Server!.Context;
        var sid = ctx.Cards.OpenSession(card.CardId, null, "PCB", TimeSpan.FromMinutes(5));
        Request Cap(uint pilot, string session) => new() { Type = MethodType.MthdSaveResultCapture, RequestId = "2",
            SaveResultCapture = new Request.Types.SaveResultCapture { PilotId = pilot, SessionId = session, PlayedAt = 1_760_000_100, LocId = "", Paid = false, Mode = 1 } };
        Assert.Empty((await ctx.Game.HandleAsync(Cap(card.PilotId + 1, sid), null, host, default)).SaveResultCapture.Url);
        Assert.Empty((await ctx.Game.HandleAsync(Cap(card.PilotId, "nope"), null, host, default)).SaveResultCapture.Url);
        var url = Assert.Single((await ctx.Game.HandleAsync(Cap(card.PilotId, sid), null, host, default)).SaveResultCapture.Url);
        Assert.Equal(HttpStatusCode.OK, (await c.Http.PutAsync(new Uri(url).PathAndQuery.TrimStart('/'), new ByteArrayContent(Encoding.ASCII.GetBytes("fake-jpeg")))).StatusCode);
        Assert.Equal("captures", ctx.Game.Uploads!.List(card.CardId).Single().Kind);
    }

    [Fact]
    public async Task Too_big_or_empty_uploads_are_refused_and_leave_nothing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2up-" + Guid.NewGuid().ToString("n")[..8]);
        var up = new CabUploads(dir, () => true);
        var t = up.Grant(CabUploads.Captures, 5, 1_760_000_000)!;
        Assert.Equal(413, await up.AcceptAsync(CabUploads.Captures, t, new MemoryStream(new byte[CabUploads.MaxCapture + 1]), null, default));
        var t2 = up.Grant(CabUploads.Captures, 5, 1_760_000_001)!;
        Assert.Equal(400, await up.AcceptAsync(CabUploads.Captures, t2, new MemoryStream(), 0, default));
        Assert.Equal(404, await up.AcceptAsync(CabUploads.Replays, up.Grant(CabUploads.Captures, 5, 1)!, new MemoryStream(new byte[] { 1 }), 1, default));   // wrong kind
        Assert.Empty(up.List());
        Assert.Empty(Directory.GetFiles(Path.Combine(dir, CabUploads.Captures)));
        Assert.Null(new CabUploads(dir, () => false).Grant(CabUploads.Replays, 5, 1));
    }
}
