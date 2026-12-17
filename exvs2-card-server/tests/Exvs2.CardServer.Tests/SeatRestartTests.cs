using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>"Change seat and restart cab": only that cab's exact process, seat protection, backup + undo. Processes are mocked.</summary>
public class SeatRestartTests
{
    private sealed class FakeProcs : ICabProcessControl
    {
        public readonly Dictionary<int, string> Alive = new();
        public bool Stubborn, Immortal;
        public readonly List<string> Calls = new();
        public IReadOnlyList<int> Find(string exePath) => Alive.Where(kv => ExactExeRunningCheck.SameExe(kv.Value, exePath)).Select(kv => kv.Key).ToList();
        public bool AskToClose(int pid) { Calls.Add("ask " + pid); if (!Stubborn) Alive.Remove(pid); return true; }
        public bool HasExited(int pid) => !Alive.ContainsKey(pid);
        public void Kill(int pid) { Calls.Add("kill " + pid); if (!Immortal) Alive.Remove(pid); }
    }

    private static byte[] TestMode(long networkId)
    {
        var storage = new JsonObject
        {
            [TestModeFile.NetworkIdKey] = new JsonObject { ["type"] = "int", ["value"] = networkId },
            [".TestModeParam.a.battleMode"] = new JsonObject { ["type"] = "int", ["value"] = 2 },
        };
        var body = Encoding.UTF8.GetBytes(new JsonObject { ["format_version"] = 1, ["storage"] = storage }.ToJsonString());
        return TestModeFile.Pack(1, body, Array.Empty<byte>());
    }

    private static string Folder(string root, string name, int seat)
    {
        var game = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(game, "29"));
        File.WriteAllBytes(Path.Combine(game, "vsac29_Release.exe"), Array.Empty<byte>());
        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\r\nIpAddress=192.168.0.10\r\n");
        File.WriteAllBytes(Path.Combine(game, "29", "testmode_pcb.json"), TestMode(seat - 1));
        return game;
    }

    private static async Task<(TestClient C, FakeProcs P, List<ProcessStartInfo> Started, string V29, string P2)> Make()
    {
        var c = await TestClient.Start();
        var started = new List<ProcessStartInfo>();
        var p = new FakeProcs();
        c.Rt.Parity.Cabs = new CabLauncher(c.Data, c.Rt.Games, new ExactExeRunningCheck(() => p.Alive.Values.ToList()!), psi => { started.Add(psi); return 1; }, (_, _) => Task.CompletedTask);
        c.Rt.SeatChange.Processes = p;
        c.Rt.SeatChange.CloseWait = TimeSpan.FromMilliseconds(300);
        c.Rt.SeatChange.KillWait = TimeSpan.FromMilliseconds(300);
        c.Rt.SeatChange.Delay = (_, _) => Task.Delay(5);
        c.Rt.Parity.Settings.ExternalLm = true;   // tests run with the built-in LM Off
        var v29 = Folder(c.Dir, "EXVS2IB_V29", 1);
        var p2 = Folder(c.Dir, "EXVS2IB_V29_P2", 2);
        c.Rt.Games.Add(v29, "V29"); c.Rt.Games.Add(p2, "P2");
        p.Alive[11] = Path.Combine(v29, "vsac29_Release.exe");
        p.Alive[22] = Path.Combine(p2, "vsac29_Release.exe");
        return (c, p, started, v29, p2);
    }

    private static long Seat(string folder) { Assert.True(TestModeFile.TryParse(File.ReadAllBytes(Path.Combine(folder, "29", "testmode_pcb.json")), out var t, out _)); return t!.Ints[TestModeFile.NetworkIdKey].Value + 1; }
    private static long Battle(string folder) { TestModeFile.TryParse(File.ReadAllBytes(Path.Combine(folder, "29", "testmode_pcb.json")), out var t, out _); return t!.Ints[".TestModeParam.a.battleMode"].Value; }

    [Fact]
    public async Task ChangesSeat_ClosesOnlyThatCab_KeepsBattleMode_AndStartsItAgain()
    {
        var (c, p, started, v29, p2) = await Make();
        await using var _ = c;
        var r = await c.Rt.SeatChange.ChangeSeatAsync("V29", 3, "test");
        Assert.True(r.Ok, r.Message + " | " + string.Join(" / ", r.Steps));
        Assert.Equal(new[] { "ask 11" }, p.Calls);                // graceful close, only V29's pid
        Assert.True(p.Alive.ContainsKey(22));                     // V29_P2 untouched
        Assert.Equal(3, Seat(v29));
        Assert.Equal(2, Seat(p2));
        Assert.Equal(2, Battle(v29));                             // battleMode never touched
        Assert.Single(started);
        Assert.Equal(v29, started[0].WorkingDirectory);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(v29, "29"), "testmode_pcb.json" + GameFolderService.BackupTag + "*"));
        var log = string.Join("\n", c.Rt.Log.Since(0, 5000).Select(l => l.Text));
        Assert.Contains("Asking the cab (pid 11) to close", log);
        Assert.Contains("Started again", log);
    }

    [Fact]
    public async Task StubbornCab_IsEndedByExactPid_Only()
    {
        var (c, p, _, v29, _) = await Make();
        await using var _c = c;
        p.Stubborn = true;
        var r = await c.Rt.SeatChange.ChangeSeatAsync("V29", 4, "test");
        Assert.True(r.Ok, r.Message);
        Assert.Equal(new[] { "ask 11", "kill 11" }, p.Calls);
        Assert.True(p.Alive.ContainsKey(22));
        Assert.Equal(4, Seat(v29));
    }

    [Fact]
    public async Task CabThatWontClose_IsLeftAlone_AndNothingIsWritten()
    {
        var (c, p, started, v29, _) = await Make();
        await using var _c = c;
        p.Stubborn = true; p.Immortal = true;
        var r = await c.Rt.SeatChange.ChangeSeatAsync("V29", 4, "test");
        Assert.False(r.Ok);
        Assert.Equal(1, Seat(v29));
        Assert.Empty(started);
    }

    [Fact]
    public async Task TakenSeat_SameSeat_AndNoLm_AreRefused_WithoutClosingAnything()
    {
        var (c, p, started, v29, _) = await Make();
        await using var _c = c;
        Assert.Contains("taken", c.Rt.SeatChange.Check("V29", 2).Refused);          // P2 is on seat 2: seat protection
        Assert.Contains("already on seat 1", c.Rt.SeatChange.Check("V29", 1).Refused);
        Assert.False((await c.Rt.SeatChange.ChangeSeatAsync("V29", 2, "test")).Ok);
        c.Rt.Parity.Settings.ExternalLm = false;                                       // built-in LM is Off in tests
        Assert.Contains("LM isn't running", c.Rt.SeatChange.Check("V29", 5).Refused);
        Assert.False((await c.Rt.SeatChange.ChangeSeatAsync("V29", 5, "test")).Ok);
        Assert.Empty(p.Calls);
        Assert.Empty(started);
        Assert.Equal(1, Seat(v29));
        Assert.Contains(2, c.Rt.SeatChange.Check("V29", null).TakenSeats);
    }

    [Fact]
    public async Task Undo_PutsTheBackupBack_AndRestartsTheCab()
    {
        var (c, p, started, v29, _) = await Make();
        await using var _c = c;
        var changed = await c.Rt.SeatChange.ChangeSeatAsync("V29", 5, "test");
        Assert.True(changed.Ok, changed.Message + " | " + string.Join(" / ", changed.Steps));
        p.Alive[33] = Path.Combine(v29, "vsac29_Release.exe");   // relaunched cab
        var u = await c.Rt.SeatChange.UndoAsync("V29", "test");
        Assert.True(u.Ok, u.Message + " | " + string.Join(" / ", u.Steps));
        Assert.Equal(1, Seat(v29));
        Assert.Contains("ask 33", p.Calls);
        Assert.Equal(2, started.Count);
    }

    [Fact]
    public async Task WebRoutes_CheckAndChange_AreOperatorOnly()
    {
        var (c, _, _, v29, _) = await Make();
        await using var _c = c;
        var k = await c.Get("api/op/cabs/seat-check?name=V29&seat=6");
        Assert.Equal(1, k["currentSeat"]!.GetValue<int>());
        Assert.True(k["running"]!.GetValue<bool>());
        Assert.Null(k["refused"]);
        var r = await c.Post("api/op/cabs/seat", new { name = "V29", seat = 6 });
        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.Equal(6, Seat(v29));
        using var raw = new HttpClient { BaseAddress = c.Http.BaseAddress };
        Assert.False((await raw.PostAsync("api/op/cabs/seat", new StringContent("{\"name\":\"V29\",\"seat\":7}", Encoding.UTF8, "application/json"))).IsSuccessStatusCode);
        Assert.Equal(6, Seat(v29));
    }

    [Fact]
    public async Task Start_without_LM_lets_seat_check_skip_the_LM_requirement()
    {
        var (c, p, started, v29, _) = await Make();
        await using var _c = c;
        c.Rt.Parity.Settings.ExternalLm = false;
        Assert.Contains("LM isn't running", c.Rt.SeatChange.Check("V29", 5).Refused);
        c.Rt.Games.SetStartWithoutLm("V29", true);
        Assert.Null(c.Rt.SeatChange.Check("V29", 5).Refused);
        Assert.True((await c.Rt.SeatChange.ChangeSeatAsync("V29", 5, "test")).Ok);
        Assert.Equal(5, Seat(v29));
        Assert.NotEmpty(started);
    }

    // ---- [2026-11-28] swap two cabs' seats, and "Change and save" ----
    [Fact]
    public async Task Check_offers_a_swap_for_another_cabs_seat_but_only_when_asked()
    {
        var (c, _, _, _, _) = await Make();
        await using var _c = c;
        var plain = c.Rt.SeatChange.Check("V29", 2);                       // desktop window / old callers: still refused
        Assert.Contains("taken", plain.Refused);
        Assert.Null(plain.SwapWith);
        var k = c.Rt.SeatChange.Check("V29", 2, restart: true, allowSwap: true);
        Assert.Null(k.Refused);
        Assert.NotNull(k.SwapWith);
        Assert.Single(k.SeatOwners!);
        Assert.False((await c.Rt.SeatChange.ChangeSeatAsync("V29", 2, "test")).Ok);   // never two cabs on one seat
    }

    [Fact]
    public async Task SaveOnly_writes_the_seat_and_never_closes_or_starts_the_cab()
    {
        var (c, p, started, v29, _) = await Make();
        await using var _c = c;
        c.Rt.Parity.Settings.ExternalLm = false;                            // restart would be refused (no LM); save is not
        var r = await c.Rt.SeatChange.SaveSeatAsync("V29", 5, "test");
        Assert.True(r.Ok, r.Message);
        Assert.Equal(5, Seat(v29));
        Assert.Equal(2, Battle(v29));
        Assert.Empty(p.Calls);                                              // no ask, no kill
        Assert.True(p.Alive.ContainsKey(11));                               // still running
        Assert.Empty(started);
        Assert.Contains("next time it starts", r.Message);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(v29, "29"), "testmode_pcb.json" + GameFolderService.BackupTag + "*"));
        Assert.False((await c.Rt.SeatChange.SaveSeatAsync("V29", 2, "test")).Ok);   // P2's seat: swap, not a save
    }

    [Fact]
    public async Task SwapSave_swaps_both_files_with_backups_and_touches_no_process()
    {
        var (c, p, started, v29, p2) = await Make();
        await using var _c = c;
        var chk = c.Rt.SeatChange.CheckSwap("V29", "P2", restart: false);
        Assert.Null(chk.Refused);
        Assert.Equal(1, chk.SeatA); Assert.Equal(2, chk.SeatB);
        var r = await c.Rt.SeatChange.SwapSeatsAsync("V29", "P2", restart: false, "test");
        Assert.True(r.Ok, r.Message + " | " + string.Join(" / ", r.Steps));
        Assert.Equal(2, Seat(v29)); Assert.Equal(1, Seat(p2));
        Assert.Equal(2, Battle(v29)); Assert.Equal(2, Battle(p2));
        Assert.Empty(p.Calls); Assert.Empty(started);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(v29, "29"), "testmode_pcb.json" + GameFolderService.BackupTag + "*"));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(p2, "29"), "testmode_pcb.json" + GameFolderService.BackupTag + "*"));
    }

    [Fact]
    public async Task SwapRestart_closes_both_swaps_and_starts_both_again()
    {
        var (c, p, started, v29, p2) = await Make();
        await using var _c = c;
        var r = await c.Rt.SeatChange.SwapSeatsAsync("V29", "P2", restart: true, "test");
        Assert.True(r.Ok, r.Message + " | " + string.Join(" / ", r.Steps));
        Assert.Contains("ask 11", p.Calls); Assert.Contains("ask 22", p.Calls);
        Assert.Equal(2, Seat(v29)); Assert.Equal(1, Seat(p2));
        Assert.Equal(2, started.Count);
        Assert.Contains(started, s => s.WorkingDirectory == v29);
        Assert.Contains(started, s => s.WorkingDirectory == p2);
    }

    [Fact]
    public async Task Swap_is_refused_for_the_same_cab_or_a_cab_without_a_seat_and_writes_nothing()
    {
        var (c, p, started, v29, p2) = await Make();
        await using var _c = c;
        Assert.NotNull(c.Rt.SeatChange.CheckSwap("V29", "V29", false).Refused);
        Assert.False((await c.Rt.SeatChange.SwapSeatsAsync("V29", "V29", false, "test")).Ok);
        Assert.Equal(1, Seat(v29)); Assert.Equal(2, Seat(p2));
        Assert.Empty(p.Calls); Assert.Empty(started);
    }

    [Fact]
    public async Task WebRoutes_swap_check_and_swap_and_save()
    {
        var (c, p, started, v29, p2) = await Make();
        await using var _c = c;
        var k = await c.Get("api/op/cabs/seat-check?name=V29&seat=2");
        Assert.Null(k["refused"]);
        Assert.NotNull(k["swapWith"]);
        var chk = await c.Get("api/op/cabs/seat-swap-check?a=V29&b=P2&save=true");
        Assert.Null(chk["refused"]);
        var r = await c.Post("api/op/cabs/seat-swap", new { name = "V29", with = "P2", save = true });
        Assert.True(r["ok"]!.GetValue<bool>(), r.ToJsonString());
        Assert.Equal(2, Seat(v29)); Assert.Equal(1, Seat(p2));
        Assert.Empty(started);
        var s = await c.Post("api/op/cabs/seat", new { name = "V29", seat = 9, save = true });
        Assert.True(s["ok"]!.GetValue<bool>(), s.ToJsonString());
        Assert.Equal(9, Seat(v29));
        Assert.Empty(started); Assert.Empty(p.Calls);
    }
    }
