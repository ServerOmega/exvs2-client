using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-14] The check before a cab starts (netcode settings that differ from the defaults are put back, and when that can't run the player
/// is told in one plain line) and the "different netcode settings" line shown while a card is searching.</summary>
public sealed class NetcodeBeforeStartTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-netstart-" + Guid.NewGuid().ToString("N"));
    public NetcodeBeforeStartTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private sealed class Run : ICabRunningCheck
    {
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? RunningIn(string folder) => Busy.Contains(Path.GetFullPath(folder)) ? "the game is running from this folder; close it first" : null;
    }

    private string Dir(string name) { var d = Path.Combine(_root, name + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Get(string cab, string key) => IniText.Parse(File.ReadAllBytes(Ini(cab))).Get("hook", key) ?? "(missing)";
    private static string Locked() => HookDllSettings.DefaultIni(lockNetcode: true);

    // the player from the online tagging report: a stale ini with PingProfileLow.SmartDelayMargin=0 (the default is 1) and MicroDupSendMs off
    private static string Stale() => Locked()
        .Replace("PingProfileLow.SmartDelayMargin=1\r\n", "PingProfileLow.SmartDelayMargin=0\r\n")
        .Replace("StallTrigger=4\r\n", "StallTrigger=8\r\n");

    private string Ship()
    {
        var ship = Dir("ship");
        File.WriteAllBytes(Path.Combine(ship, ExeFingerprints.HookDllName), new byte[] { 1, 2, 3, 4 });
        return ship;
    }

    private string Cab(string name, string ini)
    {
        var d = Dir(name);
        File.WriteAllBytes(Path.Combine(d, "vsac29_Release.exe"), new byte[] { 9 });
        File.WriteAllText(Path.Combine(d, "config.ini"), "[config]\r\nServer=127.0.0.1:28080\r\n");
        File.WriteAllText(Ini(d), ini, Encoding.ASCII);
        return d;
    }

    [Fact]
    public void The_comparison_lists_the_keys_that_differ_and_writes_nothing()
    {
        Assert.Contains("PingProfileLow.SmartDelayMargin", Stale());
        var cab = Cab("a", Stale());
        var before = File.ReadAllBytes(Ini(cab));
        var s = new HookDllSettings(new Run(), Ship());
        var diff = s.NetcodeDifferences(cab);
        Assert.Contains("PingProfileLow.SmartDelayMargin 0 -> 1", diff);
        Assert.Contains("StallTrigger 8 -> 4", diff);
        Assert.Equal(before, File.ReadAllBytes(Ini(cab)));
        Assert.Empty(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
    }

    [Fact]
    public void A_missing_key_a_missing_ini_and_unlocked_netcode_are_not_differences()
    {
        var s = new HookDllSettings(new Run(), Ship());
        var cab = Cab("b", "[hook]\r\nEnabled=1\r\n");   // every netcode key missing: the hook runs its built-in defaults
        Assert.Empty(s.NetcodeDifferences(cab));
        Assert.Empty(s.NetcodeDifferences(Dir("noini")));
        var cab2 = Cab("c", Stale());
        s.LockNetcode = false;   // an operator unlocked netcode: the values are theirs
        Assert.Empty(s.NetcodeDifferences(cab2));
        Assert.Equal(HookDllSettings.NetcodeStartState.Ok, s.CheckNetcodeBeforeStart(cab2).State);
        Assert.Equal("0", Get(cab2, "PingProfileLow.SmartDelayMargin"));
    }

    [Fact]
    public void Settings_that_differ_are_put_back_before_the_cab_starts_and_matching_ones_are_left_alone()
    {
        var s = new HookDllSettings(new Run(), Ship());
        var cab = Cab("d", Stale());
        var r = s.CheckNetcodeBeforeStart(cab);
        Assert.Equal(HookDllSettings.NetcodeStartState.Reset, r.State);
        Assert.Equal("", r.Message);
        Assert.Equal("1", Get(cab, "PingProfileLow.SmartDelayMargin"));
        Assert.Equal("4", Get(cab, "StallTrigger"));
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.OfFolder(cab));
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));   // the old ini was kept

        var again = s.CheckNetcodeBeforeStart(cab);
        Assert.Equal(HookDllSettings.NetcodeStartState.Ok, again.State);
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));   // nothing rewritten
    }

    [Fact]
    public void When_a_program_from_the_game_folder_is_running_nothing_is_touched_and_the_player_gets_one_plain_line()
    {
        var run = new Run();
        var s = new HookDllSettings(run, Ship());
        var cab = Cab("e", Stale());
        run.Busy.Add(Path.GetFullPath(cab));
        var before = File.ReadAllBytes(Ini(cab));
        var r = s.CheckNetcodeBeforeStart(cab);
        Assert.Equal(HookDllSettings.NetcodeStartState.CouldNotReset, r.State);
        Assert.Equal(HookDllSettings.NetcodeBusyMessage, r.Message);
        Assert.Equal(before, File.ReadAllBytes(Ini(cab)));
        foreach (var m in new[] { HookDllSettings.NetcodeBusyMessage, HookDllSettings.NetcodeLockedFileMessage })
        {
            Assert.DoesNotContain("\n", m);
            Assert.DoesNotContain("roll" + "back", m, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void A_locked_ini_file_is_reported_not_thrown()
    {
        if (!OperatingSystem.IsWindows()) return;   // a Windows sharing lock; other systems have no mandatory file locks
        var s = new HookDllSettings(new Run(), Ship());
        var cab = Cab("f", Stale());
        using var hold = new FileStream(Ini(cab), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var r = s.CheckNetcodeBeforeStart(cab);
        Assert.Equal(HookDllSettings.NetcodeStartState.CouldNotReset, r.State);
        Assert.Equal(HookDllSettings.NetcodeLockedFileMessage, r.Message);
    }

    private async Task<IReadOnlyList<CabLaunchReceipt>> Start(string cab, ICabRunningCheck folderRun, List<string> started)
    {
        var data = Dir("data");
        var g = new GameFolderService(data, running: new NoCab());
        g.Add(cab, "V29");
        var l = new CabLauncher(data, g, new ExactExeRunningCheck(() => Array.Empty<string?>()), start: psi => { started.Add(psi.FileName); return 1; },
            delay: (_, _) => Task.CompletedTask, reuseShim: () => "/pack/native/libexvs2reuse.so");
        l.Installer = new HookDllSettings(folderRun, Ship());
        return await l.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero);
    }

    private sealed class NoCab : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    [Fact]
    public async Task Starting_a_cab_resets_the_settings_and_says_nothing_extra()
    {
        var cab = Cab("g", Stale());
        var started = new List<string>();
        var r = (await Start(cab, new Run(), started)).Single();
        Assert.True(r.Started);
        Assert.DoesNotContain("netcode", r.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("1", Get(cab, "PingProfileLow.SmartDelayMargin"));
        Assert.Single(started);
    }

    [Fact]
    public async Task Starting_a_cab_whose_settings_cant_be_reset_still_starts_and_tells_the_player_in_plain_words()
    {
        var cab = Cab("h", Stale());
        var run = new Run();
        run.Busy.Add(Path.GetFullPath(cab));
        var started = new List<string>();
        var r = (await Start(cab, run, started)).Single();
        Assert.True(r.Started);
        Assert.Contains(HookDllSettings.NetcodeBusyMessage, r.Message);
        Assert.Equal("0", Get(cab, "PingProfileLow.SmartDelayMargin"));   // never changed under a running program
        Assert.Single(started);
    }

    [Theory]
    [InlineData("{\"keptApart\":{\"reason\":\"netcode_settings\"}}", "kept_apart_netcode")]
    [InlineData("{\"keptApart\":{\"reason\":\"Netcode-Settings\"}}", "kept_apart_netcode")]
    [InlineData("{\"keptApart\":\"netcode_settings\"}", "kept_apart_netcode")]
    [InlineData("{\"keptApart\":{\"reason\":\"something_else\"}}", null)]
    [InlineData("{\"ok\":true}", null)]
    public void An_optional_matchmaker_word_for_different_netcode_settings_is_read_and_anything_else_is_ignored(string json, string? expect)
        => Assert.Equal(expect, PlayerListClient.ParseConn(JsonNode.Parse(json)!.AsObject())!.KeptApart);

    [Fact]
    public async Task A_searching_card_in_a_cab_with_different_netcode_settings_gets_one_plain_line_and_a_matching_cab_gets_none()
    {
        var (c, _) = await ParityWebTests.Start();
        await using var _c = c;
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        File.Copy(c.Rt.Hooks.ShippedDll, Path.Combine(dir, ExeFingerprints.HookDllName), true);
        File.WriteAllText(Ini(dir), Stale());
        c.Rt.Games.Add(dir, "CAB1");
        await ParityWebTests.CardIn(c, FakeCard.Make(45));
        var card = (Id: c.Rt.Parity.CardsInFolder(dir).Single(), 0);
        c.Rt.Parity.Here.Seen(card.Id);

        // not searching: nothing to say
        c.Rt.Parity.ConnStatus[card.Id] = ConnReply.NoFilters;
        Assert.Empty((await c.Get("api/op/teamup"))["lines"]!.AsArray());

        // searching: the card says why it can't find anyone, ahead of any other line
        c.Rt.Parity.ConnStatus[card.Id] = ConnReply.NoFilters with { Search = new ConnSearch(12, 0, 3, 20) };
        var lines = (await c.Get("api/op/teamup"))["lines"]!.AsArray();
        Assert.Equal("own_netcode_differs", Assert.Single(lines)!["state"]!.GetValue<string>());

        // an operator who unlocked netcode on purpose gets the matching line instead
        c.Rt.Hooks.LockNetcode = false;
        Assert.Equal("own_netcode_unlocked", (await c.Get("api/op/teamup"))["lines"]!.AsArray().Single()!["state"]!.GetValue<string>());
        c.Rt.Hooks.LockNetcode = true;

        // the reset puts it right: the line goes away (the next Client start or cab start does this)
        c.Rt.Hooks.EnsureIniKeys(dir);
        Assert.Empty((await c.Get("api/op/teamup"))["lines"]!.AsArray());

        // the matchmaker's own word shows while the card's cab is fine
        c.Rt.Parity.ConnStatus[card.Id] = ConnReply.NoFilters with { Search = new ConnSearch(12, 0, 3, 20), KeptApart = TeamUpWire.KeptApartNetcode };
        Assert.Equal("kept_apart_netcode", (await c.Get("api/op/teamup"))["lines"]!.AsArray().Single()!["state"]!.GetValue<string>());
    }

    [Fact]
    public void The_page_has_one_plain_line_for_each_netcode_word_in_every_language_without_naming_a_secret_feature()
    {
        string Find(string f) { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d is not null) { var p = Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Web", "wwwroot", f); if (File.Exists(p)) return p; d = d.Parent; } throw new FileNotFoundException(f); }
        var js = File.ReadAllText(Find("app.js"));
        foreach (var w in new[] { "own_netcode_differs", "own_netcode_unlocked", "kept_apart_netcode" }) Assert.Contains(w + ":", js);
        foreach (var loc in new[] { "en", "es", "pt", "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var t = JsonNode.Parse(File.ReadAllText(Find("i18n/" + loc + ".json")))!.AsObject();
            foreach (var k in new[] { "differs", "unlocked", "kept_apart" })
            {
                var text = t["extra.netcode_search_" + k]?.GetValue<string>();
                Assert.False(string.IsNullOrWhiteSpace(text), loc + " " + k);
                Assert.DoesNotContain("roll" + "back", text!, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("\n", text);
            }
        }
    }
}
