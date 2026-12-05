using Exvs2.CardServer.Protocol.Game;
using Rsp = Exvs2.CardServer.Protocol.Game.Response.Types;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24] Boot replies the way the previous card server sent them (CARD-SERVER-GAPS section 3).</summary>
public class BootReplyParityTests
{
    [Fact]
    public async Task RegisterPcb_asks_for_sram_clear_far_maintenance_and_ipv4_by_default()
    {
        await using var s = await TestServer.Start();
        var reg = (await s.Send(new FakeCab().RegisterPcb())).RegisterPcb;
        Assert.True(reg.SramClear);
        Assert.Equal(2_005_364_002ul, reg.NextMaintenanceStartAt);
        Assert.Equal(2_005_364_004ul, reg.NextMaintenanceEndAt);
        Assert.True(reg.HasIpv4Flag);
        Assert.True(reg.Ipv4Flag);
    }

    [Fact]
    public async Task RegisterPcb_boot_flags_follow_the_settings()
    {
        var cfg = TestServer.BaseConfig();
        cfg.GameData.SramClear = false;
        cfg.GameData.NextMaintenanceStartAt = 0;
        cfg.GameData.NextMaintenanceEndAt = 0;
        cfg.GameData.Ipv4Flag = false;
        await using var s = await TestServer.Start(cfg);
        var reg = (await s.Send(new FakeCab().RegisterPcb())).RegisterPcb;
        Assert.False(reg.SramClear);
        Assert.Equal(0ul, reg.NextMaintenanceStartAt);
        Assert.False(reg.Ipv4Flag);
    }

    /// <summary>
    /// The previous server's LoadGameData object also had base_win_point, base_lose_point, win_bonus,
    /// win/lose_result_top_bonus, ob_pass_bonus_gp, release_cpu_scenes, player level exp, triad courses and wanted levels,
    /// but none of them had a field number (they were never serialized), and the game's IB schema has no such fields.
    /// The wire reply is the captured tables file. This keeps anyone from "adding" them to the IB reply.
    /// </summary>
    [Theory]
    [InlineData("base_win_point")] [InlineData("base_lose_point")] [InlineData("win_bonus")] [InlineData("win_result_top_bonus")]
    [InlineData("lose_result_top_bonus")] [InlineData("ob_pass_bonus_gp")] [InlineData("release_cpu_scenes")] [InlineData("release_cpu_courses")]
    [InlineData("player_level_exp2")] [InlineData("wanted_attack_level")] [InlineData("release_game_rules")] [InlineData("p_level_bonus_rate")]
    public void Old_unserialized_LoadGameData_values_are_not_in_the_IB_schema(string field)
    {
        Assert.Null(Rsp.LoadGameData.Descriptor.FindFieldByName(field));
    }
}
