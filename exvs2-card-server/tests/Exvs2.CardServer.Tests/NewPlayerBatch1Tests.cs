using System.Net;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Logging;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-02] New-player batch 1: zero-typing addresses, the Play gate, fresh card ids on import, the leftover
/// card.ini line, the locked netcode profile switch, and log rotation by local day. Synthetic data and test-range addresses only.</summary>
public class NewPlayerBatch1Tests
{
    static LmLanCandidate Nic(string ip) => new("eth0", IPAddress.Parse(ip), 24, true, true, false, 0);

    // ---- item 1: Add folder picks the addresses itself ----
    [Fact]
    public void Copied_folder_with_a_stale_lm_gets_only_this_computer_and_the_lm_address_is_set()
    {
        var added = new QuickFolderIn("/cabs/A", "A", false, "10.9.9.9", "10.9.9.8", "10.9.9.7:28080", 1);   // from another PC
        var p = FolderAutoAddress.Plan(added, Array.Empty<QuickFolderIn>(), new[] { Nic("192.168.50.10") }, "auto", 28080);
        Assert.True(p.Write, p.Note);
        Assert.Equal(LmNetworkMode.SingleIp, p.Mode);
        Assert.Equal("192.168.50.10", p.LmIp);
        Assert.Equal("192.168.50.10", p.PcbIp);
        Assert.NotEqual("10.9.9.8", p.LmIp);
        Assert.True(p.SetLmAddress);
        Assert.Null(p.Note);

        var offline = FolderAutoAddress.Plan(added, Array.Empty<QuickFolderIn>(), Array.Empty<LmLanCandidate>(), "auto", 28080);
        Assert.False(offline.Write);
        Assert.Equal(LmNetworkMode.SingleIp, offline.Mode);
        Assert.False(FolderAutoAddress.IsLoopback(offline.LmIp) && offline.LmIp is { Length: > 0 } && offline.LmIp != "127.0.0.1");
        Assert.Equal(FolderAutoAddress.NeedsQuickStart, offline.Note);
    }

    [Fact]
    public void Second_folder_joins_the_lm_the_first_one_uses_and_never_moves_it()
    {
        var first = new QuickFolderIn("/cabs/A", "A", true, "192.168.50.10", "192.168.50.10", "127.0.0.1:28080", 1);
        var added = new QuickFolderIn("/cabs/B", "B", false, "10.9.9.9", "10.9.9.8", null, null);
        var p = FolderAutoAddress.Plan(added, new[] { first }, new[] { Nic("192.168.50.10") }, "192.168.50.10", 28080);
        // A second cab needs its own address, which Quick start adds (never a 127.0.0.x stand-in).
        Assert.False(p.Write);
        Assert.Equal(FolderAutoAddress.NeedsQuickStart, p.Note);
        Assert.False((p.LmIp ?? "").StartsWith("127.", StringComparison.Ordinal));

        Assert.Null(FolderAutoAddress.CurrentLm("10.9.9.8", Array.Empty<QuickFolderIn>(), new[] { "192.168.50.10" }));   // not on this PC
        Assert.Equal("192.168.50.10", FolderAutoAddress.CurrentLm("auto", new[] { first with { LmIp = "192.168.50.10" } }, new[] { "192.168.50.10" }));
    }

    [Fact]
    public void Lan_setup_that_needs_a_new_adapter_address_is_left_to_quick_start()
    {
        var first = new QuickFolderIn("/cabs/A", "A", true, "192.168.50.10", "192.168.50.10", "127.0.0.1:28080", 1);
        var added = new QuickFolderIn("/cabs/B", "B", false, null, null, null, null);
        var p = FolderAutoAddress.Plan(added, new[] { first }, new[] { Nic("192.168.50.10") }, "192.168.50.10", 28080);
        Assert.False(p.Write);
        Assert.Equal(FolderAutoAddress.NeedsQuickStart, p.Note);
    }

    [Fact]
    public void Default_network_choice_is_one_cab_on_this_PC_with_plain_labels()
    {
        Assert.Equal(LmNetworkMode.SingleIp, LmQuickStart.DefaultMode(new[] { Nic("192.168.50.10") }));
        Assert.Equal("This computer, one cab", LmQuickStart.Label(LmNetworkMode.SingleIp));
        Assert.Equal("Only this computer", LmQuickStart.Label(LmNetworkMode.ThisPcOnly)); // label kept for older saved plans
        Assert.Equal("Also other cabinets on my network", LmQuickStart.Label(LmNetworkMode.Lan));
        var html = System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("setup.html")!);
        // the question is always shown and one cab on this PC's address is the first, ticked choice
        Assert.Contains("id=\"qs-mode-single\" value=\"singleip\" checked", html);
        Assert.DoesNotContain("id=\"qs-mode-local\" value=\"thispconly\" checked", html);
    }

    // ---- item 2: Play is blocked by one line with a Fix ----
    [Fact]
    public void Play_gate_returns_one_line_per_problem_and_null_when_ready()
    {
        var here = new[] { "192.168.50.10", "192.168.50.11" };
        Assert.Null(PlayGate.Check(new[] { new PlayGateCab("A", "192.168.50.10", "192.168.50.10") }, here, "192.168.50.10"));
        Assert.Equal(PlayGate.LmNotHere("A"), PlayGate.Check(new[] { new PlayGateCab("A", "192.168.50.10", "10.9.9.8") }, here, "192.168.50.10"));
        Assert.Equal(PlayGate.LmDiffers("A"), PlayGate.Check(new[] { new PlayGateCab("A", "192.168.50.10", "192.168.50.11") }, here, "192.168.50.10"));
        // 127.0.0.x is not on a real adapter, so Play stops instead of letting the game fail with "failed to find interface".
        Assert.Equal(PlayGate.LmNotHere("A"), PlayGate.Check(new[] { new PlayGateCab("A", "127.0.0.3", "127.0.0.2") }, here, "127.0.0.2"));
        Assert.Equal(PlayGate.CabNotHere("A"), PlayGate.Check(new[] { new PlayGateCab("A", "10.9.9.9", "192.168.50.10") }, here, "192.168.50.10"));
        Assert.Equal(PlayGate.NoLmAddress("A"), PlayGate.Check(new[] { new PlayGateCab("A", null, null) }, here, null));
        // [2026-12-08] The stand-in is still on an address this PC lost: not the cab's fault, so no "different LM address" line.
        var moved = new HashSet<string> { "192.168.50.20", "192.168.50.21" };
        Assert.Null(PlayGate.Check(new[] { new PlayGateCab("Cab 2", "192.168.50.21", "192.168.50.20") }, moved, "192.168.50.10"));
        foreach (var m in new[] { PlayGate.LmNotHere("A"), PlayGate.LmDiffers("A"), PlayGate.CabNotHere("A"), PlayGate.NoLmAddress("A") })
        {
            Assert.Contains("Press Fix", m);
            Assert.DoesNotContain("\n", m);
            Assert.DoesNotContain("127.", m);   // no addresses in the message
        }
    }

    // ---- item 29: logs roll at the local midnight ----
    [Fact]
    public void Log_day_key_follows_the_given_time_zone_not_utc()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test-8", TimeSpan.FromHours(-8), "test-8", "test-8");
        var at = new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero);   // 19:00 the day before at UTC-8
        Assert.Equal("20261201", JsonLinesLoggerProvider.DayKey(at, zone));
        Assert.Equal("20261202", JsonLinesLoggerProvider.DayKey(at, TimeZoneInfo.Utc));
    }

    // ---- item 3: imports always land on a new card id ----
    [Fact]
    public async Task Old_server_import_puts_each_card_on_a_new_identity_and_never_twice()
    {
        using var f = new LegacyFixture();
        var a = FakeCard.Make(701);
        f.AddCard(a, "FRESH", wins: 5, losses: 2, battles: 1);
        await using var s = await TestServer.Start();
        var saved = new List<(string Label, string Access, string Chip)>();
        LegacyImportOptions Opt(bool apply) => new()
        {
            SourcePath = f.DbPath, ServerId = 1, Apply = apply, Label = "old", FreshIdentity = true,
            SaveFreshCard = (l, ac, ch) => saved.Add((l, ac, ch)),
        };

        var dry = LegacyImport.Run(s.Ctx.Cards, Opt(false));
        Assert.Equal(1, dry.Imported);
        Assert.Empty(saved);                                              // a preview saves no card
        Assert.Equal(0, s.Ctx.Cards.CardCount());

        var rep = LegacyImport.Run(s.Ctx.Cards, Opt(true));
        Assert.True(rep.ParityOk);
        Assert.Equal((1, 1), (rep.Imported, rep.FreshCards));
        Assert.Null(s.Ctx.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid));   // the old id is not a card here
        var (label, access, chip) = Assert.Single(saved);
        Assert.Equal("FRESH", label);
        Assert.NotEqual(a.AccessCode, access);
        Assert.Equal(20, access.Length); Assert.Equal(32, chip.Length);
        var neu = s.Ctx.Cards.FindByUid(CardKeys.Derive(access, chip).Uid)!;
        Assert.Equal("FRESH", neu.Name);
        Assert.Equal((5u, 2u), (neu.Profile.TotalWin, neu.Profile.TotalLose));          // stats copied
        Assert.NotEqual(1_000_001u, neu.PilotId);                                        // not the old public pilot id
        Assert.Equal(neu.PilotId, neu.Profile.PilotId);
        Assert.NotEqual(CardKeys.Derive(a.AccessCode, a.ChipId).LeaderboardKey, CardKeys.Derive(access, chip).LeaderboardKey);
        Assert.Equal(new[] { neu.CardId }, s.Ctx.Cards.FindByAccessCode(a.AccessCode));          // the old code finds the new card
        Assert.Equal(new[] { neu.CardId }, s.Ctx.Cards.FindByAccessCode(access));                // and so does its own new code
        Assert.Equal(new[] { neu.CardId }, s.Ctx.Cards.FindByAccessCode(a.AccessCode));          // the old code finds the new card
        Assert.Equal(new[] { neu.CardId }, s.Ctx.Cards.FindByAccessCode(access));                // and so does its own new code

        var again = LegacyImport.Run(s.Ctx.Cards, Opt(true));
        Assert.Equal((0, 1), (again.Imported, again.AlreadyPresent));                    // never a second copy
        Assert.Single(saved);
        Assert.Equal(1, s.Ctx.Cards.CardCount());
    }

    [Fact]
    public async Task Web_import_saves_the_new_card_for_swap_and_says_so_without_ids()
    {
        await using var c = await TestClient.Start(freshImport: true);
        using var f = new LegacyFixture();
        var a = FakeCard.Make(702);
        f.AddCard(a, "WEBFRESH", wins: 3, losses: 1, battles: 0);
        var r = await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        Assert.Equal(1, r["freshCards"]!.GetValue<int>());
        var text = r.ToJsonString();
        Assert.DoesNotContain(a.AccessCode, text);
        Assert.Null(c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid));
        var list = await c.Get("api/op/cards/saved");
        var card = Assert.Single(list["cards"]!.AsArray())!;
        Assert.Equal("WEBFRESH", card["label"]!.GetValue<string>());   // one name: the in-game name the imported card carries
        Assert.DoesNotContain("accessCode", list.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        // the old access code signs in to the NEW card (it is linked to it); the old identity itself stays unused
        var login = await c.PostRaw("api/card/login", new { accessCode = a.AccessCode });
        Assert.True(login.IsSuccessStatusCode, await login.Content.ReadAsStringAsync());
        Assert.Equal("WEBFRESH", (await c.Get("api/card/me"))["name"]!.GetValue<string>());
        Assert.Contains("Your progress was imported onto a new card on this Client", Asset("app.js"));
    }

    // ---- item 28: a leftover card.ini is not used and never written ----
    [Fact]
    public async Task Add_folder_with_a_leftover_card_ini_says_it_is_not_used_and_leaves_it_alone()
    {
        await using var c = await TestClient.Start();
        var g = ParityFixtures.GameFolder(c.Dir, "LEFT");
        var ini = Path.Combine(g, CardIdentity.FileName);
        var before = "[card]\r\naccessCode=99990000000000000703\r\nchipId=FAKECHIP00000703DEADBEEFCAFE0000\r\n";
        File.WriteAllText(ini, before);
        var r = await c.Post("api/op/games/add", new { path = g, name = "LEFT" });
        Assert.Contains(GameFolderService.LeftoverCardNote, r["cardNote"]!.GetValue<string>());
        Assert.Equal(before, File.ReadAllText(ini));
        Assert.Contains("The card file left in this folder isn't used.", Asset("app.js"));
    }

    // ---- items 14-16: the shared netcode profile and its operator switch ----
    [Fact]
    public async Task Netcode_is_locked_until_an_operator_unlocks_it_and_the_patches_api_says_so()
    {
        await using var c = await TestClient.Start();
        Assert.True(c.Rt.Hooks.LockNetcode);
        var p = await c.Get("api/op/patches");
        Assert.True(p["netcodeLocked"]!.GetValue<bool>());
        Assert.Contains(p["netcodeProfile"]!.AsArray(), x => x!["key"]!.GetValue<string>() == "DynamicInputDelay" && x["value"]!.GetValue<string>() == "1");
        await c.Post("api/op/settings", new { netcodeUnlocked = true });
        Assert.False(c.Rt.Hooks.LockNetcode);
        Assert.False((await c.Get("api/op/patches"))["netcodeLocked"]!.GetValue<bool>());
        Assert.True((await c.Get("api/op/backups"))["netcodeUnlocked"]!.GetValue<bool>());
        await c.Post("api/op/settings", new { netcodeUnlocked = false });
        Assert.True(c.Rt.Hooks.LockNetcode);
        var js = Asset("app.js");
        Assert.Contains("Unlock netcode settings (testing only)", js);
        Assert.Contains("Same for every player", js);
        Assert.DoesNotContain("XBoost", js);
        Assert.DoesNotContain("XBoost", Asset("setup.html"));
    }

    // ---- item 21: three Settings groups ----
    [Fact]
    public void Settings_tabs_are_grouped_for_a_new_player()
    {
        var js = Asset("settings-tabs.js");
        Assert.Contains("group(\"Getting started\"", js);
        Assert.Contains("group(\"Play online\"", js);
        Assert.Contains("group(\"Advanced\"", js);
        Assert.Contains("language: \"start\", games: \"start\", controls: \"start\", pc: \"start\", matchmaking: \"online\", hook: \"online\", room: \"online\", lm: \"online\"", js);
    }

    static string Asset(string name) => System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(name)!);
}
