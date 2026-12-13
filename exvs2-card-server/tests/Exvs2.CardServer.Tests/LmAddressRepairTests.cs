using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Web;
using Xunit;
using static Exvs2.CardServer.Tests.ClientAutoNetworkTests;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-10] "X has no LM address yet. Press Fix, then Play again." that Fix and the Settings address never cleared. The Play gate now
/// repairs a cab's LM address itself (the stand-in LM's address into that cab's lmnfig.ini, backed up first), for any cab Play refuses
/// ticked or not; Fix repairs the refused cab too and only says "Fixed" when the same check now passes; a folder with no lmnfig.ini
/// is not held back; and the line names the cab by its folder label only (never the matchmaking server it points at).
/// </summary>
public class LmAddressRepairTests
{
    const string Here = "192.168.43.20";
    static readonly IReadOnlySet<string> Local = new HashSet<string> { Here, "192.168.43.21" };

    static void Env(TestClient c, string? lanIp = Here) => c.Rt.Parity.GateEnv = () => (Local, lanIp);

    static string Plain(TestClient c, string name, string cabIp, string lmFileBody)
    {
        var game = Folder(c, name, cabIp, Here);
        // SnowLauncher.ini keeps a stale LM address that SnowLauncher would write back
        var snow = Path.Combine(game, "SnowLauncher.ini");
        File.WriteAllText(snow, File.ReadAllText(snow).Replace("LM_IpAddress=" + Here, "LM_IpAddress=10.9.9.8"));
        if (lmFileBody == "(none)") File.Delete(Path.Combine(game, "lmnfig.ini"));
        else File.WriteAllText(Path.Combine(game, "lmnfig.ini"), lmFileBody);
        return game;
    }

    // ---- the pure check ----
    [Fact]
    public void Problems_name_the_kind_and_a_folder_without_lmnfig_ini_is_not_held_back()
    {
        var here = new[] { Here, "192.168.43.21" };
        var p = PlayGate.Problems(new[]
        {
            new PlayGateCab("A", Here, null),                         // lmnfig.ini there, no address
            new PlayGateCab("B", Here, "10.9.9.8"),                   // not on this PC
            new PlayGateCab("C", Here, "192.168.43.21"),              // on this PC but not the stand-in's
            new PlayGateCab("D", "10.9.9.9", Here),                   // the cab's own address
            new PlayGateCab("E", Here, null, LmFile: false),          // no lmnfig.ini at all: nothing to check
        }, here, Here);
        Assert.Equal(new[] { PlayGateKind.LmMissing, PlayGateKind.LmNotHere, PlayGateKind.LmDiffers, PlayGateKind.CabNotHere }, p.Select(x => x.Kind).ToArray());
        Assert.DoesNotContain(p, x => x.Cab.Name == "E");
        Assert.All(p.Take(3), x => Assert.True(x.LmRepairable));
        Assert.False(p[3].LmRepairable);
    }

    // ---- the Play gate repairs the LM address itself ----
    [Theory]
    [InlineData("[config]\nIpAddress=\n")]                                // empty value
    [InlineData("[config]\nServer=127.0.0.1:28080\n")]                    // key missing
    [InlineData("[config]\nIpAddress=not-an-address\n")]                  // unreadable value
    [InlineData("[config]\nIpAddress=192.168.43.20 ; mine\n")]            // a comment after it
    [InlineData("[config]\nIpAddress=10.9.9.8\n")]                        // an address that isn't on this PC
    [InlineData("[config]\nIpAddress=192.168.43.21\n")]                   // on this PC, but not the stand-in LM's
    public async Task Play_repairs_a_cabs_lm_address_without_any_typing(string lmnfig)
    {
        await using var c = await TestClient.Start();
        Lan(c, savedLanIp: Here); Env(c);
        var game = Plain(c, "Avengers! Doomsday (Completed Edition)", Here, lmnfig);
        var e = c.Rt.Games.Add(game, "Avengers! Doomsday (Completed Edition)");

        Assert.Null(c.Rt.Parity.GateProblem(new[] { e.Id }, repair: true));

        Assert.Equal(Here, Ini(game, "lmnfig.ini", "IpAddress").Split(';')[0].Trim());
        Assert.Empty(c.Rt.Parity.GateRefusedIds);
        Assert.Contains(Directory.GetFiles(game), f => Path.GetFileName(f).StartsWith("lmnfig.ini.bak", StringComparison.OrdinalIgnoreCase));   // backed up first
        Assert.Equal(Here, Ini(game, "SnowLauncher.ini", "LM_IpAddress"));
    }

    [Fact]
    public async Task A_cab_not_ticked_for_Play_is_repaired_when_its_own_Play_button_gates_it()
    {
        // The reported state: the cab's own Play button gates this cab even though it isn't ticked for Play, while Fix only looked at ticked folders.
        await using var c = await TestClient.Start();
        Lan(c, savedLanIp: Here); Env(c);
        var ticked = Plain(c, "Cab 1", Here, $"[config]\nIpAddress={Here}\n");
        var other = Plain(c, "Avengers! Doomsday (Completed Edition)", "192.168.43.21", "[config]\nIpAddress=\n");
        c.Rt.Games.Add(ticked, "Cab 1");
        var e = c.Rt.Games.Add(other, "Avengers! Doomsday (Completed Edition)");
        c.Rt.Games.SetLaunchWithPlay(e.Id, false);

        Assert.Null(c.Rt.Parity.GateProblem(new[] { e.Id }, repair: true));
        Assert.Equal(Here, Ini(other, "lmnfig.ini", "IpAddress"));
    }

    [Fact]
    public async Task The_line_names_the_cab_by_its_folder_label_never_the_matchmaking_server()
    {
        await using var c = await TestClient.Start();
        Lan(c, savedLanIp: Here); Env(c, lanIp: null);   // no usable stand-in address: nothing can be written
        var game = Plain(c, "Avengers! Doomsday (Completed Edition)", Here, "[config]\nIpAddress=\n");
        var e = c.Rt.Games.Add(game, "Avengers! Doomsday (Completed Edition)");
        c.Rt.Config.Config.Matchmaking.Label = "Some Region";   // the saved server's own name: it used to ride along in the line

        var why = c.Rt.Parity.GateProblem(new[] { e.Id }, repair: true);

        Assert.Equal(PlayGate.NoLmAddress("Avengers! Doomsday (Completed Edition)"), why);
        Assert.DoesNotContain("Client default", why);
        Assert.DoesNotContain("Some Region", why);
        Assert.Equal(new[] { e.Id }, c.Rt.Parity.GateRefusedIds);
        Assert.Equal("", Ini(game, "lmnfig.ini", "IpAddress"));   // nothing was changed
    }

    [Fact]
    public async Task A_folder_without_lmnfig_ini_is_not_refused_and_no_file_is_made()
    {
        await using var c = await TestClient.Start();
        Lan(c, savedLanIp: Here); Env(c);
        var game = Plain(c, "NoLm", Here, "(none)");
        var e = c.Rt.Games.Add(game, "NoLm");

        Assert.Null(c.Rt.Parity.GateProblem(new[] { e.Id }, repair: true));
        Assert.False(File.Exists(Path.Combine(game, "lmnfig.ini")));
    }

    // ---- Fix ----
    [Fact]
    public async Task Fix_repairs_the_cab_Play_just_refused_even_when_nothing_is_ticked_and_says_fixed_only_when_Play_would_go()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc { FirewallOpen = true }; Plug(c, pc);
        Lan(c, savedLanIp: Here); Env(c);
        var game = Plain(c, "Avengers! Doomsday (Completed Edition)", Here, "[config]\nIpAddress=\n");
        var e = c.Rt.Games.Add(game, "Avengers! Doomsday (Completed Edition)");
        c.Rt.Games.SetLaunchWithPlay(e.Id, false);

        // Play (this cab's own button) is refused once the stand-in address is not known; the refused cab is remembered
        Env(c, lanIp: null);
        Assert.NotNull(c.Rt.Parity.GateProblem(new[] { e.Id }, repair: true));
        Assert.Equal(new[] { e.Id }, c.Rt.Parity.GateRefusedIds);
        var still = await c.Post("api/op/lm/quick/fix", new { });
        Assert.False(still["ok"]!.GetValue<bool>());
        Assert.Equal(PlayGate.NoLmAddress("Avengers! Doomsday (Completed Edition)"), still["message"]!.GetValue<string>());

        // the stand-in LM has its address: Fix writes it into that cab (unticked, so the old Fix said "Tick a game folder for Play first")
        Env(c);
        var res = await c.Post("api/op/lm/quick/fix", new { });
        Assert.True(res["ok"]!.GetValue<bool>(), res.ToJsonString());
        Assert.Equal("Fixed. Press Play.", res["message"]!.GetValue<string>());
        Assert.Equal(Here, Ini(game, "lmnfig.ini", "IpAddress"));
        Assert.Empty(c.Rt.Parity.GateRefusedIds);
    }

    [Fact]
    public async Task Fix_with_nothing_ticked_and_nothing_refused_keeps_its_one_line()
    {
        await using var c = await TestClient.Start();
        Plug(c, new Pc());
        Lan(c, savedLanIp: Here);
        var e = c.Rt.Games.Add(Plain(c, "Cab", Here, $"[config]\nIpAddress={Here}\n"), "Cab");
        c.Rt.Games.SetLaunchWithPlay(e.Id, false);
        var res = await c.Post("api/op/lm/quick/fix", new { });
        Assert.False(res["ok"]!.GetValue<bool>());
        Assert.Equal("Tick a game folder for Play first.", res["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Fix_still_leaves_an_unticked_cab_that_Play_did_not_refuse_alone()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc { FirewallOpen = true }; Plug(c, pc);
        Lan(c, savedLanIp: Here); Env(c);
        var ticked = Plain(c, "Test", Here, "[config]\nIpAddress=\n");
        var v29 = Plain(c, "V29", "192.168.43.21", "[config]\nIpAddress=10.10.0.3\n");
        c.Rt.Games.Add(ticked, "Test");
        var e29 = c.Rt.Games.Add(v29, "V29");
        c.Rt.Games.SetLaunchWithPlay(e29.Id, false);
        var before = File.ReadAllText(Path.Combine(v29, "lmnfig.ini")) + File.ReadAllText(Path.Combine(v29, "config.ini"));
        var files = Directory.GetFiles(v29).OrderBy(x => x).ToList();

        await c.Post("api/op/lm/quick/fix", new { });

        Assert.Equal(before, File.ReadAllText(Path.Combine(v29, "lmnfig.ini")) + File.ReadAllText(Path.Combine(v29, "config.ini")));
        Assert.Equal(files, Directory.GetFiles(v29).OrderBy(x => x).ToList());
    }
}

/// <summary>No test may ever show a real administrator (UAC) prompt: the admin step is declined for the whole test assembly.</summary>
internal static class NoElevationInTests
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Init() => Exvs2.CardServer.Local.Net.WindowsPowerShell.NeverElevate = true;
}
