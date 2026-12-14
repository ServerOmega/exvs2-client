using System.Net;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Local.Update;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-13] An out-of-date Client plays offline: a newer Client release is out (pre.14 while this is pre.13), or a matchmaker says this
/// Client is below its minimum version. The verdict, the gate that holds cabs offline, the banner, the matchmaker's word and the running Client.
/// </summary>
public class OutdatedClientTests
{
    static AppVersion V(string s) => AppVersion.Parse(s);

    static UpdateStatus St(UpdateState state, string? available, string current = "0.1.0-pre.13") =>
        new(state, "", current, available, null, false, null, DateTimeOffset.Now, null);

    // ---------------------------------------------------------------- the verdict

    [Theory]
    [InlineData(UpdateState.Available)]
    [InlineData(UpdateState.Downloading)]
    [InlineData(UpdateState.Ready)]
    [InlineData(UpdateState.Installing)]
    [InlineData(UpdateState.Failed)]     // a failed download or a later failed check keeps what it found
    [InlineData(UpdateState.Checking)]   // a re-check in progress doesn't flip online play back on
    public void A_newer_release_turns_online_play_off_whatever_the_update_is_doing(UpdateState state)
    {
        var s = OutdatedClient.Compute(St(state, "0.1.0-pre.14"), V("0.1.0-pre.13"), updatesOff: false, developerBuild: false, serverSaid: false);
        Assert.True(s.Active);
        Assert.Equal(OutdatedWhy.NewerRelease, s.Why);
        Assert.Equal("0.1.0-pre.14", s.Version);
    }

    [Theory]
    [InlineData(UpdateState.Idle)]
    [InlineData(UpdateState.UpToDate)]
    [InlineData(UpdateState.NoReleases)]
    [InlineData(UpdateState.Off)]
    public void Nothing_newer_known_means_online_play_stays_on(UpdateState state)
    {
        Assert.False(OutdatedClient.Compute(St(state, null), V("0.1.0-pre.13"), false, false, false).Active);
        Assert.False(OutdatedClient.Compute(null, V("0.1.0-pre.13"), false, false, false).Active);
    }

    [Theory]
    [InlineData("0.1.0-pre.13")]      // same
    [InlineData("0.1.0-pre.12")]      // older
    [InlineData("0.1.0-pre.2")]       // older: the number counts as a number (2 < 13)
    [InlineData("not a version")]
    public void A_release_that_is_not_newer_changes_nothing(string found)
    {
        Assert.False(OutdatedClient.Compute(St(UpdateState.Available, found), V("0.1.0-pre.13"), false, false, false).Active);
    }

    [Fact]
    public void The_pre_release_numbers_compare_as_numbers_and_the_release_after_a_pre_release_is_newer()
    {
        Assert.True(OutdatedClient.Compute(St(UpdateState.Available, "0.1.0-pre.10"), V("0.1.0-pre.9"), false, false, false).Active);
        Assert.True(OutdatedClient.Compute(St(UpdateState.Available, "0.1.0"), V("0.1.0-pre.13"), false, false, false).Active);
        Assert.False(OutdatedClient.Compute(St(UpdateState.Available, "0.1.0-pre.9"), V("0.1.0-pre.13"), false, false, false).Active);
    }

    [Fact]
    public void Updates_turned_off_or_a_developer_build_ignore_the_release_check_but_a_matchmakers_word_always_counts()
    {
        var newer = St(UpdateState.Available, "0.1.0-pre.14");
        Assert.False(OutdatedClient.Compute(newer, V("0.1.0-pre.13"), updatesOff: true, developerBuild: false, serverSaid: false).Active);
        Assert.False(OutdatedClient.Compute(newer, V("0.1.0-pre.13"), updatesOff: false, developerBuild: true, serverSaid: false).Active);
        var said = OutdatedClient.Compute(null, V("0.1.0-pre.13"), updatesOff: true, developerBuild: true, serverSaid: true);
        Assert.True(said.Active);
        Assert.Equal(OutdatedWhy.ServerSaid, said.Why);
        Assert.Null(said.Version);
        // both: the newer release is named
        var both = OutdatedClient.Compute(newer, V("0.1.0-pre.13"), false, false, true);
        Assert.Equal(OutdatedWhy.NewerRelease, both.Why);
        Assert.Equal("0.1.0-pre.14", both.Version);
    }

    [Theory]
    [InlineData("0.1.0-pre.13", false)]
    [InlineData("0.1.0-pre.13+6fd82ee", false)]      // a release build: the commit after "+" is not a word
    [InlineData("0.1.0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("0.1.0-pre.13-test.abc1234", true)]
    [InlineData("0.1.0-pre.13+test.abc1234", true)]
    [InlineData("0.1.0-pre.13-dev", true)]
    [InlineData("0.1.0-local.3", true)]
    [InlineData("0.0.1-proto", true)]
    [InlineData("0.1.0-pre.13-TEST", true)]
    public void A_developer_or_test_build_is_told_apart_from_a_release(string? version, bool dev)
    {
        Assert.Equal(dev, OutdatedClient.IsDeveloperBuild(version));
    }

    [Fact]
    public void A_test_build_of_this_release_is_never_older_than_the_next_one_by_the_updaters_own_rules_but_is_still_exempt()
    {
        // the updater's rules (AppVersion) are the ones used: a test build is only exempt through IsDeveloperBuild
        Assert.True(OutdatedClient.IsDeveloperBuild("0.1.0-pre.13-test.abc"));
        Assert.False(OutdatedClient.Compute(St(UpdateState.Available, "0.1.0-pre.14"), V("0.1.0-pre.13-test.abc"), false, developerBuild: true, false).Active);
    }

    // ---------------------------------------------------------------- the gate

    static ClientOutdatedGate Gate(Func<UpdateStatus?> st, List<string> log, bool dev = false, Func<bool>? off = null) =>
        new(st, () => V("0.1.0-pre.13"), off ?? (() => false), dev, log.Add);

    [Fact]
    public void The_gate_cuts_the_next_boot_offline_remembers_the_folder_and_forgets_it_at_a_boot_that_is_not_cut()
    {
        UpdateStatus? st = null;
        var log = new List<string>();
        var g = Gate(() => st, log);
        Assert.False(g.CutBoot("C:/cab1"));
        Assert.False(g.Holds("C:/cab1"));
        Assert.Empty(log);

        st = St(UpdateState.Available, "0.1.0-pre.14");   // pre.14 is out
        Assert.True(g.CutBoot("C:/cab1"));
        Assert.True(g.Holds("C:/cab1"));
        Assert.True(g.CutBoot(null));                      // a cab that isn't one of this Client's folders is cut too
        Assert.False(g.Holds("C:/cab2"));
        Assert.Equal(OutdatedClient.Line, g.RowLine());

        st = null;                                          // updated (or the release was taken back)
        Assert.False(g.CutBoot("C:/cab1"));
        Assert.False(g.Holds("C:/cab1"));
        Assert.Null(g.RowLine());
    }

    [Fact]
    public void The_gate_logs_one_plain_line_when_online_play_turns_off_and_one_when_it_is_back()
    {
        UpdateStatus? st = null;
        var log = new List<string>();
        var g = Gate(() => st, log);
        for (var i = 0; i < 3; i++) g.State();
        Assert.Empty(log);
        st = St(UpdateState.Available, "0.1.0-pre.14");
        for (var i = 0; i < 3; i++) g.State();
        var line = Assert.Single(log);
        Assert.Contains("v0.1.0-pre.14", line);
        Assert.Contains("online play is off", line);
        Assert.Contains("Offline play still works", line);
        st = null;
        g.State(); g.State();
        Assert.Equal(2, log.Count);
        Assert.Contains("up to date again", log[1]);
    }

    [Fact]
    public void A_matchmakers_word_holds_until_the_Client_restarts_and_does_not_need_an_update_check()
    {
        var log = new List<string>();
        var g = Gate(() => null, log);
        Assert.False(g.Active);
        g.NoteServerSaid();
        Assert.True(g.Active);
        Assert.Equal(OutdatedWhy.ServerSaid, g.State().Why);
        Assert.Contains("matchmaking server", Assert.Single(log));
        Assert.True(Gate(() => null, new List<string>()).Active == false);   // a new process (the updated Client) starts clean
    }

    [Fact]
    public void A_gate_that_cannot_read_the_status_does_not_throw_and_does_not_cut_anything_off()
    {
        var g = Gate(() => throw new InvalidOperationException("x"), new List<string>());
        Assert.False(g.Active);
        g.NoteServerSaid();
        Assert.True(g.Active);   // the matchmaker's word still counts
    }

    // ---------------------------------------------------------------- the banner

    static UpdateBannerState Normal(UpdateStatus st, bool notify = true, bool selfUpdate = true) =>
        UpdateBanner.Compute(st, V("0.1.0-pre.13"), notify, false, selfUpdate, new Exvs2.CardServer.Core.Config.AppInstall
        { ProcessPath = "/home/p/client/exvs2-client", BaseDirectory = "/home/p/client", Home = "/home/p", ExeDirWritable = true, IsWindows = false });

    [Fact]
    public void The_banner_for_an_out_of_date_Client_is_the_update_banner_marked_offline()
    {
        var o = OutdatedClient.Compute(St(UpdateState.Available, "0.1.0-pre.14"), V("0.1.0-pre.13"), false, false, false);
        var b = UpdateBanner.ForOutdated(Normal(St(UpdateState.Available, "0.1.0-pre.14")), o, "portable");
        Assert.True(b.Show);
        Assert.True(b.Offline);
        Assert.Equal("0.1.0-pre.14", b.Version);
        Assert.Equal(UpdateBanner.ActUpdate, b.Action);   // the Update button is right there
    }

    [Fact]
    public void The_offline_banner_shows_even_when_the_banner_setting_is_off_because_the_player_needs_to_know_why()
    {
        var st = St(UpdateState.Available, "0.1.0-pre.14");
        Assert.False(Normal(st, notify: false).Show);   // the plain banner stays hidden
        var o = OutdatedClient.Compute(st, V("0.1.0-pre.13"), false, false, false);
        var shown = UpdateBanner.Compute(st, V("0.1.0-pre.13"), notify: true, false, true, new Exvs2.CardServer.Core.Config.AppInstall
        { ProcessPath = "/home/p/client/exvs2-client", BaseDirectory = "/home/p/client", Home = "/home/p", ExeDirWritable = true, IsWindows = false });
        Assert.True(UpdateBanner.ForOutdated(shown, o, "portable").Offline);
    }

    [Fact]
    public void A_matchmakers_word_with_no_newer_release_known_gives_a_banner_that_opens_the_Updates_page()
    {
        var o = OutdatedClient.Compute(null, V("0.1.0-pre.13"), true, false, true);
        var b = UpdateBanner.ForOutdated(UpdateBannerState.Hidden, o, "appimage");
        Assert.True(b.Show);
        Assert.True(b.Offline);
        Assert.Null(b.Version);
        Assert.Equal(UpdateBanner.ActUpdates, b.Action);
        Assert.Equal("appimage", b.Package);
    }

    [Fact]
    public void A_Client_that_is_up_to_date_gets_the_normal_banner_untouched()
    {
        var normal = Normal(St(UpdateState.UpToDate, null));
        Assert.Same(normal, UpdateBanner.ForOutdated(normal, OutdatedState.None, "portable"));
        var other = Normal(St(UpdateState.Available, "0.1.0-pre.14"));
        Assert.False(UpdateBanner.ForOutdated(other, OutdatedState.None, "portable").Offline);
    }

    // ---------------------------------------------------------------- the matchmaker's word

    [Fact]
    public void The_matchmakers_client_outdated_reason_is_read_as_its_own_word_and_other_reasons_are_unchanged()
    {
        Assert.Equal("client_outdated", TeamUpWire.ParseUpdateNeeded(JsonNode.Parse("{\"reason\":\"client_outdated\"}")));
        Assert.Equal("client_outdated", TeamUpWire.ParseUpdateNeeded(JsonNode.Parse("{\"reason\":\" Client_Outdated \"}")));
        Assert.Equal(TeamUpWire.ReasonRelayUnsupported, TeamUpWire.ParseUpdateNeeded(JsonNode.Parse("{\"reason\":\"relay_unsupported\"}")));
        Assert.Equal("update", TeamUpWire.ParseUpdateNeeded(JsonNode.Parse("{\"reason\":\"something_new\"}")));
        Assert.Equal("update", TeamUpWire.ParseUpdateNeeded(JsonNode.Parse("true")));
        Assert.Null(TeamUpWire.ParseUpdateNeeded(JsonNode.Parse("false")));
        Assert.Equal(OutdatedClient.ServerReason, TeamUpWire.ReasonClientOutdated);
    }

    // ---------------------------------------------------------------- the running Client

    [Fact]
    public async Task In_the_running_Client_a_matchmakers_word_cuts_the_next_cab_boot_offline_and_the_banner_says_so_and_cannot_be_dismissed()
    {
        await using var c = await TestClient.Start();
        var game = c.Rt.Server!.Context.Game;
        Assert.True(game.CabIntegrityBoot!("PCB-A", IPAddress.Loopback));          // up to date: the cab goes online as before
        Assert.False(game.CabIntegrityBlocked!("PCB-A"));
        var before = await c.Get("api/status?fresh=1");
        Assert.False(before["updateBanner"]!["offline"]!.GetValue<bool>());

        c.Rt.Outdated.NoteServerSaid();                                              // "client_outdated" in a presence reply

        Assert.False(game.CabIntegrityBoot!("PCB-A", IPAddress.Loopback));         // the next boot is offline
        Assert.True(game.CabIntegrityBlocked!("PCB-B"));
        var st = await c.Get("api/status?fresh=1");
        var b = st["updateBanner"]!;
        Assert.True(b["show"]!.GetValue<bool>());
        Assert.True(b["offline"]!.GetValue<bool>());
        Assert.Equal("updates", b["action"]!.GetValue<string>());
        Assert.Null(b["version"]);
        // the operator's Dismiss does not hide it
        await c.Post("api/op/update/banner/dismiss", new { version = "0.1.0-pre.14" });
        Assert.True((await c.Get("api/status?fresh=1"))["updateBanner"]!["offline"]!.GetValue<bool>());
        Assert.Contains(c.Rt.Log.Since(0, 5000), l => l.Text.Contains("online play is off", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_cab_row_and_Play_say_online_play_is_off_for_a_closed_cab_while_a_Client_is_out_of_date()
    {
        await using var c = await TestClient.Start();
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        var entry = c.Rt.Games.Add(dir, "CAB1");
        Assert.DoesNotContain(OutdatedClient.Line, c.Rt.Parity.CardLine(entry, running: false) ?? "");
        c.Rt.Outdated.NoteServerSaid();
        Assert.Equal(OutdatedClient.Line, c.Rt.Parity.CardLine(entry, running: false));
        Assert.Equal(OutdatedClient.Line, c.Rt.Parity.Cabs.OutdatedNote!());
        // a cab that was already running keeps the connection it booted with, so its row doesn't claim otherwise
        Assert.NotEqual(OutdatedClient.Line, c.Rt.Parity.CardLine(entry, running: true));
    }

    [Fact]
    public void The_web_page_draws_the_offline_banner_with_no_Dismiss_and_every_language_has_its_text()
    {
        string Find(string f) { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d is not null) { var p = Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Web", "wwwroot", f); if (File.Exists(p)) return p; d = d.Parent; } throw new FileNotFoundException(f); }
        var js = File.ReadAllText(Find("app.js"));
        var block = js[js.IndexOf("function showTopUpdateBanner", StringComparison.Ordinal)..js.IndexOf("function integrityHashText", StringComparison.Ordinal)];
        Assert.Contains("extra.update_banner_offline", block);
        Assert.Contains("extra.update_banner_offline_nover", block);
        Assert.Contains("b.offline", block);
        Assert.Contains("/updates.html", block);
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var t = JsonNode.Parse(File.ReadAllText(Find("i18n/" + loc + ".json")))!.AsObject();
            foreach (var k in new[] { "extra.update_banner_offline", "extra.update_banner_offline_nover", "extra.update_banner_open_updates" })
                Assert.False(string.IsNullOrWhiteSpace(t[k]?.GetValue<string>()), loc + ": " + k);
            Assert.Contains("{0}", t["extra.update_banner_offline"]!.GetValue<string>());
        }
    }
}
