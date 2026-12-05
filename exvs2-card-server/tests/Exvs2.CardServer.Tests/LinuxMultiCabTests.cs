using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-28] Linux multi-cab: new cabs start with the main cab's runner, a copied Wine prefix isn't made (and a broken one is
/// repaired), the runner is checked up front, and Multi-cab IPs works through NetworkManager.
/// </summary>
public class LinuxMultiCabTests
{
    private static string Tmp() => Path.Combine(Path.GetTempPath(), "exvs2-mc-" + Guid.NewGuid().ToString("n")[..10]);
    private sealed class NoCab : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    private static (string Root, string Data, GameFolderService Games, string Main, string P2) TwoCabs(bool linkData)
    {
        var root = Tmp(); var data = Path.Combine(root, "data");
        var games = new GameFolderService(data, running: new NoCab());
        var main = ParityFixtures.GameFolder(root, "EXVS2IB_V29");
        Directory.CreateDirectory(Path.Combine(main, "data"));
        var p2 = ParityFixtures.GameFolder(root, "EXVS2IB_V29_P2");
        if (linkData) Directory.CreateSymbolicLink(Path.Combine(p2, "data"), Path.Combine(main, "data"));
        games.Add(main, "V29"); games.Add(p2, "V29_P2");
        return (root, data, games, main, p2);
    }

    private static CabLauncher Launcher(string data, GameFolderService g, Action<System.Diagnostics.ProcessStartInfo> seen) =>
        new(data, g, new ExactExeRunningCheck(() => Array.Empty<string?>()), start: psi => { seen(psi); return 1; }, delay: (_, _) => Task.CompletedTask, reuseShim: () => null);

    private static readonly LinuxRunner ProtonRunner = new() { Kind = RunnerKind.Proton, RunnerPath = "/opt/proton/GE", SteamClientPath = "/opt/steam", Env = { ["WINEDLLOVERRIDES"] = "xinput9_1_0=n,b" } };

    [Fact]
    public async Task A_cab_without_a_profile_starts_like_the_cab_its_data_folder_links_to_and_keeps_its_own_prefix()
    {
        if (OperatingSystem.IsWindows()) return;
        var (root, data, games, main, p2) = TwoCabs(linkData: true);
        try
        {
            System.Diagnostics.ProcessStartInfo? seen = null;
            var l = Launcher(data, games, p => seen = p);
            l.SaveProfile(new CabLaunchProfile { Name = "V29", Linux = new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = ProtonRunner.RunnerPath, SteamClientPath = ProtonRunner.SteamClientPath, PrefixPath = "/shared/prefix", Env = { ["WINEDLLOVERRIDES"] = "xinput9_1_0=n,b" } } });
            var r = await l.StartAsync(new[] { "V29_P2" }, _ => Task.CompletedTask, TimeSpan.Zero);
            Assert.True(r.Single().Started, r.Single().Message);
            Assert.Equal(Path.Combine("/opt/proton/GE", "proton"), seen!.FileName);
            Assert.Equal(Path.Combine(p2, ".exvs2-prefix"), seen.Environment["STEAM_COMPAT_DATA_PATH"]);   // never the main cab's shared prefix
            Assert.Equal("xinput9_1_0=n,b", seen.Environment["WINEDLLOVERRIDES"]);
            var saved = l.Profiles().Single(p => p.Name == "V29_P2").Linux!;
            Assert.Equal(RunnerKind.Proton, saved.Kind); Assert.Null(saved.PrefixPath);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Without_a_data_link_the_only_runner_in_use_is_inherited_but_two_different_ones_are_not_guessed()
    {
        if (OperatingSystem.IsWindows()) return;
        var (root, data, games, main, p2) = TwoCabs(linkData: false);
        try
        {
            System.Diagnostics.ProcessStartInfo? seen = null;
            var l = Launcher(data, games, p => seen = p);
            l.SaveProfile(new CabLaunchProfile { Name = "V29", Linux = CabLauncher.CloneRunner(ProtonRunner) });
            await l.StartAsync(new[] { "V29_P2" }, _ => Task.CompletedTask, TimeSpan.Zero);
            Assert.EndsWith("proton", seen!.FileName);

            // a third cab beside two cabs that use different runners: no guess, plain Wine as before
            var p3 = ParityFixtures.GameFolder(root, "EXVS2IB_V29_P3"); games.Add(p3, "V29_P3");
            var p4 = ParityFixtures.GameFolder(root, "EXVS2IB_V29_P4"); games.Add(p4, "V29_P4");
            l.SaveProfile(new CabLaunchProfile { Name = "V29_P2", Linux = new LinuxRunner { Kind = RunnerKind.Wine, RunnerPath = "/usr/bin/wine" } });
            await l.StartAsync(new[] { "V29_P4" }, _ => Task.CompletedTask, TimeSpan.Zero);
            Assert.Equal("wine", seen!.FileName);
            Assert.DoesNotContain(l.Profiles(), p => p.Name == "V29_P4");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void The_linked_cab_maker_copies_the_main_cabs_runner_to_the_new_cab_at_once()
    {
        if (OperatingSystem.IsWindows()) return;
        var (root, data, games, _, _) = TwoCabs(linkData: true);
        try
        {
            var l = Launcher(data, games, _ => { });
            l.SaveProfile(new CabLaunchProfile { Name = "V29", Linux = CabLauncher.CloneRunner(ProtonRunner) });
            l.InheritProfile("V29_P2", "V29");
            Assert.Equal("/opt/proton/GE", l.Profiles().Single(p => p.Name == "V29_P2").Linux!.RunnerPath);
            // an existing profile of the new cab is never replaced
            l.SaveProfile(new CabLaunchProfile { Name = "V29_P2", Linux = new LinuxRunner { Kind = RunnerKind.Wine, RunnerPath = "/usr/bin/wine" } });
            l.InheritProfile("V29_P2", "V29");
            Assert.Equal(RunnerKind.Wine, l.Profiles().Single(p => p.Name == "V29_P2").Linux!.Kind);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void A_missing_runner_is_named_before_the_start_instead_of_a_bare_no_such_file()
    {
        var none = new Func<string, bool>(_ => false); var yes = new Func<string, bool>(_ => true);
        var ex = Assert.Throws<GameFolderException>(() => CabLaunch.CheckRunnerAvailable(null, windows: false, onPath: none));
        Assert.Equal(CabLaunch.NoRunner, ex.Message);
        CabLaunch.CheckRunnerAvailable(null, windows: false, onPath: yes);
        CabLaunch.CheckRunnerAvailable(null, windows: true, onPath: none);   // Windows starts the exe itself
        var dir = Tmp(); Directory.CreateDirectory(dir);
        try
        {
            var p = Assert.Throws<GameFolderException>(() => CabLaunch.CheckRunnerAvailable(new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = dir }, windows: false));
            Assert.Contains(dir, p.Message);
            File.WriteAllText(Path.Combine(dir, "proton"), "#!/bin/sh");
            CabLaunch.CheckRunnerAvailable(new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = dir }, windows: false);
            Assert.Throws<GameFolderException>(() => CabLaunch.CheckRunnerAvailable(new LinuxRunner { Kind = RunnerKind.Wine, RunnerPath = "/nonexistent/wine" }, windows: false));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task A_cab_that_cannot_find_its_runner_says_so_in_the_receipt()
    {
        if (OperatingSystem.IsWindows()) return;
        var (root, data, games, _, _) = TwoCabs(linkData: false);
        try
        {
            // the real starter (no injected one): a Proton folder without a proton script is refused with a clear message
            var l = new CabLauncher(data, games, new ExactExeRunningCheck(() => Array.Empty<string?>()), reuseShim: () => null);
            l.SaveProfile(new CabLaunchProfile { Name = "V29_P2", Linux = new LinuxRunner { Kind = RunnerKind.Proton, RunnerPath = Path.Combine(root, "no-proton") } });
            var r = await l.StartAsync(new[] { "V29_P2" }, _ => Task.CompletedTask, TimeSpan.Zero);
            Assert.False(r.Single().Started);
            Assert.StartsWith("Didn't start: The Proton folder set for this cab has no proton script", r.Single().Message);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ---- the Wine prefix ----

    [Fact]
    public void A_prefix_copied_without_its_links_gets_c_and_z_back_but_a_fresh_one_is_left_alone()
    {
        if (OperatingSystem.IsWindows()) return;
        var game = Tmp(); var pfx = Path.Combine(game, ".exvs2-prefix", "pfx");
        Directory.CreateDirectory(Path.Combine(pfx, "drive_c")); Directory.CreateDirectory(Path.Combine(pfx, "dosdevices"));
        try
        {
            var l = new LinuxRunner { Kind = RunnerKind.Proton };
            CabLaunch.EnsureGameDriveMappings(game, l, windows: false);
            var dos = Path.Combine(pfx, "dosdevices");
            Assert.Equal("../drive_c", new FileInfo(Path.Combine(dos, "c:")).LinkTarget);
            Assert.Equal("/", new FileInfo(Path.Combine(dos, "z:")).LinkTarget);
            Assert.Equal(game, new FileInfo(Path.Combine(dos, "f:")).LinkTarget);
            // idempotent, and a link that is already there is never replaced
            File.Delete(Path.Combine(dos, "z:")); Directory.CreateSymbolicLink(Path.Combine(dos, "z:"), "/tmp");
            CabLaunch.EnsureGameDriveMappings(game, l, windows: false);
            Assert.Equal("/tmp", new FileInfo(Path.Combine(dos, "z:")).LinkTarget);

            var fresh = Tmp(); Directory.CreateDirectory(Path.Combine(fresh, ".exvs2-prefix"));
            try
            {
                CabLaunch.EnsureGameDriveMappings(fresh, l, windows: false);
                var fdos = Path.Combine(fresh, ".exvs2-prefix", "pfx", "dosdevices");
                Assert.False(Path.Exists(Path.Combine(fdos, "c:")) || new FileInfo(Path.Combine(fdos, "c:")).LinkTarget is not null);   // Proton makes them
            }
            finally { try { Directory.Delete(fresh, true); } catch { } }
        }
        finally { try { Directory.Delete(game, true); } catch { } }
    }

    [Fact]
    public void A_new_linked_cab_never_copies_the_main_cabs_wine_prefix()
    {
        var root = Tmp(); var main = Path.Combine(root, "MAIN"); var cab = Path.Combine(root, "MAIN_P2");
        Directory.CreateDirectory(Path.Combine(main, "data")); Directory.CreateDirectory(Path.Combine(main, "29"));
        Directory.CreateDirectory(Path.Combine(main, ".exvs2-prefix", "pfx", "drive_c"));
        File.WriteAllText(Path.Combine(main, ".exvs2-prefix", "pfx", "user.reg"), "x");
        File.WriteAllText(Path.Combine(main, ".exvs2-prefix", "version"), "x");
        File.WriteAllBytes(Path.Combine(main, "vsac29_Release.exe"), new byte[] { 1 });
        File.WriteAllText(Path.Combine(main, "config.ini"), "[config]\r\n");
        try
        {
            var plan = new LinkedCabFolders(running: new NoCab()).Preview(main, cab);
            Assert.True(plan.Ok, string.Join(" ", plan.Problems));
            Assert.DoesNotContain(plan.Steps, s => s.RelPath.StartsWith(".exvs2-prefix", StringComparison.Ordinal));
            Assert.Contains(plan.Steps, s => s.Kind == LinkedCabFolders.Kind.Copy && s.RelPath == "config.ini");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // ---- Multi-cab IPs on Linux ----

    private static readonly IPAddress Primary = IPAddress.Parse("10.0.0.128");
    private static LmLanCandidate Nic(string ip, int order, bool gw = true) => new("wlan0", IPAddress.Parse(ip), 24, gw, true, false, order);
    private static IReadOnlyList<LmLanCandidate> Adapters() => new[] { Nic("10.0.0.128", 0), Nic("10.0.0.250", 1), Nic("10.0.0.249", 2) };

    [Fact]
    public void The_plan_lists_only_the_missing_addresses_that_belong_on_this_PCs_network()
    {
        var needs = new List<CabIpNeed> { new("V29", "10.0.0.128", 1, "cab"), new("V29_P2", "10.0.0.129", 2, "cab"), new("V29_P3", "10.0.0.130", 3, "cab"), new("V29_P2, V29_P3", "10.0.0.249", null, "lm") };
        var p = LinuxMultiCabIps.Plan(needs, Adapters(), new LinuxMultiCabState());
        Assert.Equal(new[] { "10.0.0.129", "10.0.0.130" }, p.ToAdd);
        Assert.Empty(p.Problems);
        Assert.Equal("wlan0", p.Adapter); Assert.Equal("10.0.0.128", p.Primary); Assert.Equal(24, p.Prefix);
        Assert.Equal(new[] { "present", "missing", "missing", "present" }, p.Rows.Select(r => r.State));

        // after On: the addresses we added show as added
        var on = new LinuxMultiCabState { On = true, Added = { "10.0.0.129", "10.0.0.130" } };
        var after = LinuxMultiCabIps.Plan(needs, new[] { Nic("10.0.0.128", 0), Nic("10.0.0.129", 1), Nic("10.0.0.130", 2), Nic("10.0.0.249", 3) }, on);
        Assert.Empty(after.ToAdd);
        Assert.Equal(new[] { "present", "added", "added", "present" }, after.Rows.Select(r => r.State));
        Assert.Contains(LinuxMultiCabIps.NothingToAdd, after.Notes);
    }

    [Fact]
    public void An_address_on_another_network_or_a_typo_is_refused_with_its_own_reason_and_a_duplicate_never_blocks()
    {
        var needs = new List<CabIpNeed> { new("A", "192.168.5.9", 1, "cab"), new("B", "10.0.0.130", 2, "cab"), new("C", "10.0.0.130", 3, "cab"), new("D", "10.0.0.x", 4, "cab") };
        var p = LinuxMultiCabIps.Plan(needs, Adapters(), new LinuxMultiCabState());
        Assert.Contains(string.Format(LinuxMultiCabIps.OffNetwork, "192.168.5.9", "10.0.0.0/24"), p.Problems);
        Assert.DoesNotContain(p.Problems, x => x.Contains("more than one cab"));   // [2026-12-04] the Client moves the later cab by itself
        Assert.Contains(string.Format(LinuxMultiCabIps.NotValid, "10.0.0.x"), p.Problems);
        Assert.DoesNotContain("192.168.5.9", p.ToAdd);
        Assert.Equal(new[] { "bad", "missing", "missing", "bad" }, p.Rows.Select(r => r.State));
        Assert.Contains(LinuxMultiCabIps.NoLan, LinuxMultiCabIps.Plan(needs, Array.Empty<LmLanCandidate>(), new LinuxMultiCabState()).Problems);
    }

    [Fact]
    public void A_single_cab_does_not_offer_turn_on_even_on_loopback_or_with_no_lan()
    {
        var one = new List<CabIpNeed> { new("Test", "127.0.0.3", 1, "cab"), new("Test", "127.0.0.2", null, "lm") };
        var p = LinuxMultiCabIps.Plan(one, Adapters(), new LinuxMultiCabState());
        Assert.True(p.SingleCab);
        Assert.Empty(p.ToAdd);
        Assert.Empty(p.Problems);
        Assert.Contains(MultiCabIps.SingleCabNote, p.Notes);
        Assert.DoesNotContain(LinuxMultiCabIps.LinuxNote, p.Notes);
        var offline = LinuxMultiCabIps.Plan(one, Array.Empty<LmLanCandidate>(), new LinuxMultiCabState());
        Assert.True(offline.SingleCab);
        Assert.Empty(offline.Problems);
        Assert.Contains(MultiCabIps.SingleCabNote, offline.Notes);
    }

    private sealed class Nm
    {
        public readonly List<string> Calls = new();
        public string Addresses = "10.0.0.128/24, 10.0.0.250/24";
        public readonly HashSet<string> Live = new() { "10.0.0.128", "10.0.0.250" };
        public Func<string, IReadOnlyList<string>, ProcResult>? Extra;
        public ProcRunner Run => (file, args, _, _) =>
        {
            Calls.Add(file + " " + string.Join(" ", args));
            if (file == "nmcli")
            {
                if (args.Contains("--active")) return Task.FromResult(new ProcResult(0, "Home WiFi:wlan0\nlo:lo\n", ""));
                if (args.Contains("-f") && args.Contains("ipv4.method,ipv4.addresses")) return Task.FromResult(new ProcResult(0, $"ipv4.method:auto\nipv4.addresses:{Addresses}\n", ""));
                if (args.Contains("-f") && args.Contains("ipv4.addresses")) return Task.FromResult(new ProcResult(0, $"ipv4.addresses:{Addresses}\n", ""));
                if (args[0] == "connection" && args[1] == "show") return Task.FromResult(new ProcResult(0, "connection.id: Home WiFi\n", ""));
                if (args[0] == "connection" && args[1] == "modify") { Addresses = args[^1]; return Task.FromResult(new ProcResult(0, "", "")); }
                if (args[0] == "device" && args[1] == "reapply")
                {
                    Live.Clear();
                    foreach (var a in Addresses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) Live.Add(a.Split('/')[0]);
                    return Task.FromResult(new ProcResult(0, "", ""));
                }
            }
            if (file == "ip" && args.Contains("route")) return Task.FromResult(new ProcResult(0, "broadcast 10.0.0.255 dev wlan0 src 10.0.0.128 uid 1000\n", ""));
            return Task.FromResult(Extra?.Invoke(file, args) ?? new ProcResult(1, "", ""));
        };
        public bool Has(string iface, IPAddress ip) => Live.Contains(ip.ToString());
    }

    [Fact]
    public async Task On_adds_every_missing_cab_address_in_one_networkmanager_change_with_the_main_address_first()
    {
        var nm = new Nm(); var dir = Tmp();
        try
        {
            var adds = new[] { IPAddress.Parse("10.0.0.129"), IPAddress.Parse("10.0.0.130"), IPAddress.Parse("10.0.0.131") };
            var o = await LmAddressSetup.ApplyManyAsync("wlan0", Primary, adds, 24, dir, nm.Run, nm.Has, new DateTime(2026, 11, 28, 8, 0, 0));
            Assert.True(o.Ok); Assert.True(o.Live); Assert.True(o.Persistent);
            Assert.Equal("networkmanager", o.Method);
            Assert.Single(nm.Calls, c => c.StartsWith("nmcli connection modify"));
            Assert.Single(nm.Calls, c => c.StartsWith("nmcli device reapply"));
            Assert.Equal("10.0.0.128/24, 10.0.0.250/24, 10.0.0.129/24, 10.0.0.130/24, 10.0.0.131/24", nm.Addresses);
            Assert.True(File.Exists(o.BackupFile));
            // again: nothing left to add, nothing is changed
            nm.Calls.Clear();
            var again = await LmAddressSetup.ApplyManyAsync("wlan0", Primary, adds, 24, dir, nm.Run, nm.Has);
            Assert.True(again.Ok); Assert.Equal("none", again.Method); Assert.Empty(nm.Calls);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Off_takes_back_only_the_addresses_On_added_and_leaves_the_rest_of_the_connection_alone()
    {
        var nm = new Nm { Addresses = "10.0.0.128/24, 10.0.0.250/24, 10.0.0.129/24, 10.0.0.130/24" };
        nm.Live.UnionWith(new[] { "10.0.0.129", "10.0.0.130" });
        var dir = Tmp();
        try
        {
            var o = await LmAddressSetup.RemoveManyAsync("wlan0", new[] { IPAddress.Parse("10.0.0.129"), IPAddress.Parse("10.0.0.130") }, 24, dir, nm.Run, nm.Has);
            Assert.True(o.Ok, o.Message + " " + o.Detail);
            Assert.Equal("10.0.0.128/24, 10.0.0.250/24", nm.Addresses);
            Assert.DoesNotContain(nm.Calls, c => c.StartsWith("pkexec"));
            // nothing of ours left on the connection: no change, a plain message
            nm.Calls.Clear();
            var none = await LmAddressSetup.RemoveManyAsync("wlan0", new[] { IPAddress.Parse("10.0.0.129") }, 24, dir, nm.Run, nm.Has);
            Assert.True(none.Ok); Assert.Equal(LmAddressSetup.NothingToRemove, none.Message);
            Assert.DoesNotContain(nm.Calls, c => c.Contains("connection modify"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Off_removes_a_live_only_address_with_the_password_prompt_and_gives_the_command_when_that_fails()
    {
        var nm = new Nm { Addresses = "10.0.0.128/24" };
        nm.Live.Add("10.0.0.129");   // added earlier with pkexec: live, never saved
        nm.Extra = (file, args) => { if (file == "pkexec") { nm.Live.Remove("10.0.0.129"); return new ProcResult(0, "", ""); } return null!; };
        var dir = Tmp();
        try
        {
            var o = await LmAddressSetup.RemoveManyAsync("wlan0", new[] { IPAddress.Parse("10.0.0.129") }, 24, dir, nm.Run, nm.Has);
            Assert.True(o.Ok);
            Assert.Contains(nm.Calls, c => c == "pkexec ip addr del 10.0.0.129/24 dev wlan0");

            var bad = new Nm { Addresses = "10.0.0.128/24" }; bad.Live.Add("10.0.0.129");
            var f = await LmAddressSetup.RemoveManyAsync("wlan0", new[] { IPAddress.Parse("10.0.0.129") }, 24, dir, bad.Run, bad.Has);
            Assert.False(f.Ok); Assert.Equal(LmAddressSetup.ManualRemove, f.Message);
            Assert.Equal("sudo ip addr del 10.0.0.129/24 dev wlan0", f.Command);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void The_state_file_round_trips_and_a_damaged_one_reads_as_off()
    {
        var dir = Tmp();
        try
        {
            Assert.False(LinuxMultiCabIps.LoadState(dir).On);
            LinuxMultiCabIps.SaveState(dir, new LinuxMultiCabState { On = true, Adapter = "wlan0", Prefix = 24, Added = { "10.0.0.129" } });
            var s = LinuxMultiCabIps.LoadState(dir);
            Assert.True(s.On); Assert.Equal(new[] { "10.0.0.129" }, s.Added); Assert.Equal("wlan0", s.Adapter);
            File.WriteAllText(LinuxMultiCabIps.StatePath(dir), "{not json");
            Assert.False(LinuxMultiCabIps.LoadState(dir).On);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ---- wiring, languages, no hard-coded addresses ----

    private static string Repo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Exvs2CardServer.sln"))) d = d.Parent!;
        return d!.FullName;
    }

    [Fact]
    public void The_endpoints_and_page_are_wired_for_linux_and_cabs_must_be_closed_first()
    {
        var cs = File.ReadAllText(Path.Combine(Repo(), "src/Exvs2.CardServer/Web/ClientMultiCab.cs"));
        Assert.Contains("OperatingSystem.IsLinux()", cs);
        Assert.Contains("LmAddressSetup.ApplyManyAsync", cs);
        Assert.Contains("LmAddressSetup.RemoveManyAsync", cs);
        Assert.Contains("InheritProfile", cs);
        Assert.True(cs.IndexOf("LinuxMultiCabIps.CabRunning", StringComparison.Ordinal) < cs.IndexOf("ApplyManyAsync", StringComparison.Ordinal));
        var js = File.ReadAllText(Path.Combine(Repo(), "src/Exvs2.CardServer/Web/wwwroot/multicab.js"));
        Assert.Contains("d.linux", js);
        Assert.Contains("#mc-ipintro-linux", js);
        var html = File.ReadAllText(Path.Combine(Repo(), "src/Exvs2.CardServer/Web/wwwroot/cabs.html"));
        foreach (var id in new[] { "mc-ipintro-linux", "mc-ipadmin-linux", "mc-ipdlgadmin-linux", "mc-fixskipwrap", "mc-ipintro-win", "mc-ipadmin-win", "mc-ipdlgadmin-win" })
            Assert.Contains($"id=\"{id}\"", html);
        // no address of any network is hard-coded in the new code
        foreach (var f in new[] { "src/Exvs2.CardServer.Local/Net/LinuxMultiCabIps.cs", "src/Exvs2.CardServer/Web/ClientMultiCab.cs" })
            Assert.DoesNotMatch(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b", File.ReadAllText(Path.Combine(Repo(), f)));
    }

    [Fact]
    public void Every_new_message_and_page_text_is_in_all_five_language_tables()
    {
        var wanted = new[]
        {
            LinuxMultiCabIps.NotValid, LinuxMultiCabIps.OffNetwork, LinuxMultiCabIps.Duplicate, LinuxMultiCabIps.NothingToAdd, LinuxMultiCabIps.NoLan,
            LinuxMultiCabIps.CabRunning, LinuxMultiCabIps.NotOn, LinuxMultiCabIps.LinuxNote, LmAddressSetup.RemovedNm, LmAddressSetup.NothingToRemove, LmAddressSetup.ManualRemove,
            CabLaunch.NoRunner, CabLaunch.ProtonMissing, "The runner for this cab ({0}) can't be found. Pick it again in this cab's Linux settings (Runner).",
            "Setting up the addresses…", "Removing the addresses…",
            "Every cab on this PC binds its own IPv4 address (config.ini IpAddress), and Linux can't bind an address this PC doesn't have. Turn on adds the missing ones to your network connection in NetworkManager; Turn off removes only what Turn on added.",
            "Close your cabs first: applying can briefly drop network connections, including the LM's. No password is normally needed; if NetworkManager refuses, you get the exact command to run.",
            "The cab addresses are added to (or removed from) your network connection. Network connections, including the LM's, can drop for a moment.",
        };
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset("i18n.en.json")!))!;
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!;
            foreach (var w in wanted)
            {
                var key = en.First(p => p.Value == w).Key;   // throws if the English text isn't in the table
                Assert.False(string.IsNullOrWhiteSpace(t[key]), loc + ": " + key);
                foreach (var ph in System.Text.RegularExpressions.Regex.Matches(w, @"\{\d\}").Select(m => m.Value).Distinct())
                    Assert.Contains(ph, t[key]);   // a translation keeps every placeholder
            }
        }
        // the page text in cabs.html (the Linux paragraphs) is the same text as in the tables
        var html = File.ReadAllText(Path.Combine(Repo(), "src/Exvs2.CardServer/Web/wwwroot/cabs.html"));
        foreach (var w in wanted.Where(w => !w.Contains("{0}") && w.Length > 60 && !w.StartsWith("Nothing to add") ))
            if (w.StartsWith("Every cab on this PC binds its own IPv4 address (config.ini IpAddress), and Linux") || w.StartsWith("Close your cabs first: applying") || w.StartsWith("The cab addresses are added"))
                Assert.Contains(System.Net.WebUtility.HtmlEncode(w).Replace("&#39;", "'"), html.Replace("\\'", "'"));
    }
}
