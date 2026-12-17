using System.Net;
using System.Net.Http.Headers;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;
using Xunit;
using LcUser = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Route Battle CPU partner (LoadCard mst_mobile_suit_id / burst_type) and sortie options (battle_option_1..3).
/// Points and the on/off switch are not in the game schema; the LoadCard reply leaves the slots empty when the
/// switch is off or the balance cannot cover the loadout. Synthetic cards only.
/// </summary>
public class RouteBattleTests
{
    private sealed record Holder(TestClient C, long CardId, FakeCard Card, uint Pilot);

    [Fact]
    public void Published_point_table_matches_the_option_costs()
    {
        Assert.Equal(new[] { 20, 40, 20, 20, 20, 30, 10 }, RouteBattle.Options.Select(o => o.Cost).ToArray());
        Assert.Equal(60, RouteBattle.Cost(new[] { 1, 6, 7 }));
        Assert.Equal(90, RouteBattle.ClearAward(9));
        Assert.Equal(100, RouteBattle.ClearAward(10));
        Assert.Equal((10, 20, 30), (RouteBattle.LossAward(1), RouteBattle.LossAward(4), RouteBattle.LossAward(9)));
        Assert.Equal(0, RouteBattle.ClearAward(0));
    }

    [Fact]
    public async Task Editor_round_trips_the_partner_burst_options_points_and_switch()
    {
        var h = await Fresh(9301);
        await using var _c = h.C;
        var rev = (await h.C.Get("api/card/editor"))["revision"]!.GetValue<long>();
        var saved = await h.C.Post("api/card/editor", new
        {
            revision = rev,
            routeBattle = new { cpuSuitId = 1101, burstType = 2, optionsEnabled = true, options = new[] { 1, 6, 7 }, points = 300 },
        });
        var rb = saved["routeBattle"]!;
        Assert.Equal(1101, rb["cpuSuitId"]!.GetValue<int>());
        Assert.Equal(2, rb["burstType"]!.GetValue<int>());
        Assert.True(rb["optionsEnabled"]!.GetValue<bool>());
        Assert.Equal(300, rb["points"]!.GetValue<int>());
        Assert.Equal(60, rb["total"]!.GetValue<int>());
        Assert.Equal(new[] { 1, 6, 7 }, rb["options"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray());
        Assert.Equal(7, rb["catalog"]!.AsArray().Count);
        // the same LoadCard fields the cabinet already uses for the CPU partner
        Assert.Equal((1101, 2), (saved["profile"]!["defaultSuitId"]!.GetValue<int>(), saved["profile"]!["defaultBurstType"]!.GetValue<int>()));

        var mu = h.C.Rt.Server!.Context.Cards.FindById(h.CardId)!.LoadCard.MobileUserGroup;
        Assert.Equal((1101u, 2u, 1, 6, 7), (mu.MstMobileSuitId, mu.BurstType, mu.BattleOption1, mu.BattleOption2, mu.BattleOption3));
        Assert.Equal((300, true), Meta(h));

        var sent = (await Send(h.C, new FakeCab().Load(await CabSession(h), h.Pilot))).LoadCard.MobileUserGroup;
        Assert.Equal((1101u, 2u), (sent.MstMobileSuitId, sent.BurstType));
        Assert.Equal(new[] { 1, 6, 7 }, new[] { sent.BattleOption1, sent.BattleOption2, sent.BattleOption3 });

        Free(h);
        var off = await h.C.Post("api/card/editor", new
        {
            revision = (await h.C.Get("api/card/editor"))["revision"]!.GetValue<long>(),
            routeBattle = new { cpuSuitId = 1101, burstType = 2, optionsEnabled = false, options = new[] { 1, 6, 7 } },
        });
        Assert.False(off["routeBattle"]!["optionsEnabled"]!.GetValue<bool>());
        Assert.Equal(300, off["routeBattle"]!["points"]!.GetValue<int>());
        Assert.Equal(new[] { 1, 6, 7 }, off["routeBattle"]!["options"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray());
        Assert.True(h.C.Rt.Server!.Context.Cards.FindById(h.CardId)!.LoadCard.MobileUserGroup.HasBattleOption1);
        var hidden = (await Send(h.C, new FakeCab().Load(await CabSession(h), h.Pilot))).LoadCard.MobileUserGroup;
        Assert.False(hidden.HasBattleOption1);
        Assert.False(hidden.HasBattleOption2);
        Assert.False(hidden.HasBattleOption3);
        Assert.Equal(1101u, hidden.MstMobileSuitId);
    }

    [Fact]
    public async Task A_card_that_never_set_route_battle_still_loads_and_a_profile_suit_is_not_an_option()
    {
        var h = await Fresh(9303);
        await using var _c = h.C;
        var before = (await Send(h.C, new FakeCab().Load(await CabSession(h), h.Pilot))).LoadCard.MobileUserGroup;
        Assert.False(before.HasBattleOption1);
        Assert.Equal(0u, before.MstMobileSuitId);

        Free(h);
        var ed = await h.C.Get("api/card/editor");
        Assert.False(ed["routeBattle"]!["optionsEnabled"]!.GetValue<bool>());
        Assert.Equal(0, ed["routeBattle"]!["points"]!.GetValue<int>());
        await h.C.Post("api/card/editor", new { revision = ed["revision"]!.GetValue<long>(), profile = new { defaultSuitId = 1101, defaultBurstType = 1 } });
        var after = (await Send(h.C, new FakeCab().Load(await CabSession(h), h.Pilot))).LoadCard.MobileUserGroup;
        Assert.Equal((1101u, 1u), (after.MstMobileSuitId, after.BurstType));
        Assert.False(after.HasBattleOption1);
        Assert.Null(RouteBattle.Load(h.C.Rt.Server!.Context.Db, h.CardId));
    }

    [Fact]
    public async Task Over_budget_duplicates_and_unknown_options_are_refused()
    {
        var h = await Fresh(9304);
        await using var _c = h.C;
        async Task Bad(object route, string text)
        {
            var rev = (await h.C.Get("api/card/editor"))["revision"]!.GetValue<long>();
            var r = await h.C.PostRaw("api/card/editor", new { revision = rev, routeBattle = route });
            var body = await r.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
            Assert.Contains(text, body);
        }
        await Bad(new { optionsEnabled = true, options = new[] { 1, 6, 7 }, points = 50 }, "50");
        await Bad(new { optionsEnabled = true, options = new[] { 1, 1 }, points = 300 }, "once");
        await Bad(new { optionsEnabled = true, options = new[] { 1, 2, 3, 4 }, points = 300 }, "3");
        await Bad(new { optionsEnabled = true, options = new[] { 99 }, points = 300 }, "Unknown");
        await Bad(new { points = -1 }, "Points");
        Assert.Null(RouteBattle.Load(h.C.Rt.Server!.Context.Db, h.CardId));
    }

    [Fact]
    public async Task A_finished_route_adds_the_published_award_and_charges_the_loadout_once()
    {
        var h = await Fresh(9305);
        await using var _c = h.C;
        var rev = (await h.C.Get("api/card/editor"))["revision"]!.GetValue<long>();
        await h.C.Post("api/card/editor", new { revision = rev, routeBattle = new { optionsEnabled = true, options = new[] { 1, 6, 7 }, points = 300 } });

        var cab = new FakeCab();
        var session = await CabSession(h);
        await Send(h.C, Stage(cab, session, h.Pilot, difficulty: 1, clear: false, finalClear: false, cpu: true, playedAt: 1_700_000_100, continueData: false));
        Assert.Equal((250, true), Meta(h));   // 300 - 60 + 10

        // still in the route: no second charge and no award
        await Send(h.C, Stage(cab, session, h.Pilot, difficulty: 4, clear: true, finalClear: false, cpu: true, playedAt: 1_700_000_200, continueData: true));
        Assert.Equal(250, Meta(h).Points);

        // a lost stage with a human partner earns the loss points and does not charge the options
        await Send(h.C, Stage(cab, session, h.Pilot, difficulty: 4, clear: false, finalClear: false, cpu: false, playedAt: 1_700_000_300, continueData: false));
        Assert.Equal(270, Meta(h).Points);   // 250 + 20

        Free(h);
        await h.C.Post("api/card/editor", new { revision = (await h.C.Get("api/card/editor"))["revision"]!.GetValue<long>(), routeBattle = new { optionsEnabled = false } });
        await Send(h.C, Stage(cab, await CabSession(h), h.Pilot, difficulty: 9, clear: true, finalClear: true, cpu: true, playedAt: 1_700_000_400, continueData: false));
        Assert.Equal((360, false), Meta(h));   // 270 + 90, switch off so the 60 is not charged
    }

    [Fact]
    public async Task A_moved_card_keeps_the_balance_the_switch_and_the_slots()
    {
        await using var a = await TestServer.Start();
        await using var b = await TestServer.Start();
        var (_, pilot) = await new FakeCab().Login(a, FakeCard.Make(9302));
        var card = a.Ctx.Cards.FindByPilot(pilot)!;
        a.Ctx.Cards.Update(card.CardId, x =>
        {
            var mu = x.LoadCard.MobileUserGroup ??= new LcUser();
            mu.MstMobileSuitId = 1101;
            mu.BurstType = 2;
            RouteBattle.WriteSlots(mu, new[] { 1, 7 });
            return true;
        });
        RouteBattle.SaveMeta(a.Ctx.Db, card.CardId, 300, true, updatedAt: 1_700_000_000);
        var w = new StringWriter();
        CardExchange.Export(a.Ctx.Cards, "a", w);
        var rep = CardExchange.Import(b.Ctx.Cards, new StringReader(w.ToString()), "a", dryRun: false);
        Assert.Equal(1, rep.Imported);
        var moved = b.Ctx.Cards.FindByUid(card.Uid)!;
        var meta = RouteBattle.Load(b.Ctx.Db, moved.CardId);
        Assert.Equal((300, true), (meta!.Points, meta.Enabled));
        Assert.Equal(new[] { 1, 7 }, RouteBattle.Equipped(moved.LoadCard.MobileUserGroup).ToArray());
        Assert.Equal((1101u, 2u), (moved.LoadCard.MobileUserGroup.MstMobileSuitId, moved.LoadCard.MobileUserGroup.BurstType));
    }

    [Fact]
    public void The_route_battle_page_is_in_the_editor_and_stays_flat()
    {
        var js = System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("cardedit.js")!);
        var css = System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("cardedit.css")!);
        Assert.Contains("\"Route Battle\"", js);
        Assert.Contains("Use sortie options", js);
        Assert.Contains("Points you have", js);
        Assert.Contains("Numbers in [brackets] apply while Good Luck is equipped.", js);
        Assert.Contains(".rb-opt{", css.Replace(" ", ""));
        var block = css[css.IndexOf("Route Battle page", StringComparison.Ordinal)..];
        Assert.DoesNotContain("skew", block);
        Assert.DoesNotContain("clip-path", block);
    }

    private static (int Points, bool Enabled) Meta(Holder h)
    {
        var m = RouteBattle.Load(h.C.Rt.Server!.Context.Db, h.CardId);
        Assert.NotNull(m);
        return (m!.Points, m.Enabled);
    }

    private static void Free(Holder h) => h.C.Rt.Server!.Context.Cards.EndSessions(h.CardId);

    private static async Task<Holder> Fresh(int n)
    {
        var c = await TestClient.Start();
        var cab = new FakeCab();
        var fc = FakeCard.Make(n);
        var pre = await Send(c, cab.PreLoad(fc));
        Assert.True(pre.PreLoadCard.IsNewCard, pre.Error.ToString());
        var reg = await Send(c, cab.Register(fc, pre.PreLoadCard.SessionId));
        var card = c.Rt.Server!.Context.Cards.FindByPilot(reg.RegisterCard.PilotId)!;
        c.Rt.Server!.Context.Cards.Update(card.CardId, x =>
        {
            x.LoadCard.PilotDataGroup ??= new Response.Types.LoadCard.Types.PilotDataGroup();
            x.LoadCard.PilotDataGroup.MsSkills.Add(new Response.Types.LoadCard.Types.PilotDataGroup.Types.MSSkillGroup { MstMobileSuitId = 1101 });
            return true;
        });
        c.Rt.Server!.Context.Cards.EndSessions(card.CardId);
        await c.Post("api/card/login", new { accessCode = fc.AccessCode });
        return new Holder(c, card.CardId, fc, reg.RegisterCard.PilotId);
    }

    private static async Task<string> CabSession(Holder h)
    {
        var pre = await Send(h.C, new FakeCab().PreLoad(h.Card));
        Assert.False(pre.PreLoadCard.IsNewCard);
        Assert.Equal(h.Pilot, pre.PreLoadCard.AmId);
        return pre.PreLoadCard.SessionId;
    }

    private static Request Stage(FakeCab cab, string session, uint pilot, uint difficulty, bool clear, bool finalClear, bool cpu, ulong playedAt, bool continueData)
    {
        var r = cab.R(MethodType.MthdSaveStageResult);
        var stage = ProtoRequired.Fill(new Request.Types.SaveStageResult { SessionId = session, PilotId = pilot });
        stage.Result.Difficulty = difficulty;
        stage.Result.StageNum = 1;
        stage.Result.StageClearFlag = clear;
        stage.Result.CpuFlag = cpu;
        stage.Result.PlayedAt = playedAt;
        stage.Result.MstMobileSuitId = 1101;
        stage.Result.PartnerMobileSuitId = 8;
        if (finalClear) stage.Result.FinalStageClearFlag = true;
        if (continueData)
            stage.Result.SaveDataInfo = ProtoRequired.Fill(new Request.Types.SaveStageResult.Types.PlayResultGroup.Types.SaveDataInfo { PatternId = 1, Difficulty = difficulty, StageNum = 2, BossId1 = 1, MaxGauge = 100 });
        r.SaveStageResult = stage;
        return r;
    }

    private static async Task<Response> Send(TestClient c, Request req)
    {
        using var content = new ByteArrayContent(req.ToByteArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        content.Headers.Add("X-Nue-Protobuf-Revision", "141");
        using var resp = await c.Http.PostAsync("", content);
        var bytes = await resp.Content.ReadAsByteArrayAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.OK, resp.StatusCode + " " + System.Text.Encoding.UTF8.GetString(bytes));
        var parsed = Response.Parser.ParseFrom(bytes);
        Assert.Empty(ProtoRequired.Missing(parsed));
        Assert.Equal(Error.Success, parsed.Error);
        return parsed;
    }
}
