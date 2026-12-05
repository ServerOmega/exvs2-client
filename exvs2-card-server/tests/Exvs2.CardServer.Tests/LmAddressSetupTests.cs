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

/// <summary>[2026-11-28] The Linux LM address setup (NetworkManager first, pkexec second, manual last) and the F:/G: drive links.</summary>
public class LmAddressSetupTests
{
    private static readonly IPAddress Cab = IPAddress.Parse("10.0.0.128"), Lm = IPAddress.Parse("10.0.0.250");

    private sealed class Fake
    {
        public readonly List<string> Calls = new();
        public string Active = "Do Family 5Ghz:wlan0\nlo:lo\n";
        public string Method = "auto", Addresses = "--";
        public int ModifyExit, ReapplyExit, PkexecExit;
        public bool NmMissing, PkexecMissing;
        public bool HasLm;
        public string RouteSrc = "10.0.0.128";
        public ProcRunner Run => (file, args, _, _) =>
        {
            Calls.Add(file + " " + string.Join(" ", args));
            if (file == "nmcli")
            {
                if (NmMissing) throw new Win32Exception("nmcli not found");
                if (args.Contains("--active")) return Task.FromResult(new ProcResult(0, Active, ""));
                if (args.Contains("-f") && args.Contains("ipv4.method,ipv4.addresses")) return Task.FromResult(new ProcResult(0, $"ipv4.method:{Method}\nipv4.addresses:{Addresses}\n", ""));
                if (args[0] == "connection" && args[1] == "show") return Task.FromResult(new ProcResult(0, "connection.id: Do Family 5Ghz\nipv4.method: auto\n", ""));
                if (args[0] == "connection" && args[1] == "modify") return Task.FromResult(new ProcResult(ModifyExit, "", ModifyExit == 0 ? "" : "Error: not authorized"));
                if (args[0] == "device" && args[1] == "reapply") { if (ReapplyExit == 0) HasLm = true; return Task.FromResult(new ProcResult(ReapplyExit, "", ReapplyExit == 0 ? "" : "Error: reapply failed")); }
            }
            if (file == "ip" && args.Contains("route")) return Task.FromResult(new ProcResult(0, $"broadcast 10.0.0.255 dev wlan0 src {RouteSrc} uid 1000\n", ""));
            if (file == "pkexec")
            {
                if (PkexecMissing) throw new Win32Exception("pkexec not found");
                if (PkexecExit == 0) HasLm = true;
                return Task.FromResult(new ProcResult(PkexecExit, "", ""));
            }
            return Task.FromResult(new ProcResult(1, "", ""));
        };
        public bool Has(string iface, IPAddress ip) => HasLm && ip.Equals(Lm);
    }

    private static string Tmp() => Path.Combine(Path.GetTempPath(), "exvs2-lmaddr-" + Guid.NewGuid().ToString("n")[..10]);

    [Fact]
    public async Task NetworkManager_adds_the_address_keeps_the_cab_address_first_and_backs_up()
    {
        var f = new Fake(); var dir = Tmp();
        try
        {
            var o = await LmAddressSetup.ApplyAsync("wlan0", Cab, Lm, 24, dir, f.Run, f.Has, new DateTime(2026, 11, 28, 6, 5, 22));
            Assert.True(o.Ok); Assert.True(o.Persistent); Assert.True(o.Live);
            Assert.Equal("networkmanager", o.Method);
            Assert.Contains("nmcli connection modify Do Family 5Ghz ipv4.addresses 10.0.0.128/24, 10.0.0.250/24", f.Calls);
            Assert.Contains("nmcli device reapply wlan0", f.Calls);
            // the connection's method is never changed, and nothing needs root or a password prompt
            Assert.DoesNotContain(f.Calls, c => c.Contains("ipv4.method") && c.Contains("modify"));
            Assert.DoesNotContain(f.Calls, c => c.StartsWith("pkexec") || c.StartsWith("sudo"));
            // the settings backup was written before the change
            Assert.True(File.Exists(o.BackupFile));
            Assert.Contains("connection.id", File.ReadAllText(o.BackupFile!));
            Assert.EndsWith("nm-Do_Family_5Ghz-bak-20261128-060522.txt", o.BackupFile);
            Assert.Contains("10.0.0.250", o.Message);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task If_the_pc_would_send_broadcasts_from_the_lm_address_it_undoes_the_change()
    {
        var f = new Fake { Method = "manual", Addresses = "10.0.0.77/24", RouteSrc = "10.0.0.250" }; var dir = Tmp();
        try
        {
            var o = await LmAddressSetup.ApplyAsync("wlan0", Cab, Lm, 24, dir, f.Run, f.Has);
            Assert.False(o.Ok);
            Assert.Equal(string.Format(LmAddressSetup.SourceWrong, "10.0.0.250"), o.Message);
            // the original static list was put back and re-applied
            Assert.Equal("nmcli connection modify Do Family 5Ghz ipv4.addresses 10.0.0.77/24", f.Calls.Last(c => c.StartsWith("nmcli connection modify")));
            Assert.Equal("nmcli device reapply wlan0", f.Calls.Last());
            Assert.NotNull(o.Command);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
        Assert.True(await LmAddressSetup.SourceIsWrongAsync(new Fake { RouteSrc = "10.0.0.250" }.Run, "wlan0", Cab, 24, default));
        Assert.False(await LmAddressSetup.SourceIsWrongAsync(new Fake().Run, "wlan0", Cab, 24, default));
        Assert.Contains("10.0.0.255 oif wlan0", new Func<string>(() => { var g = new Fake(); LmAddressSetup.SourceIsWrongAsync(g.Run, "wlan0", Cab, 24, default).GetAwaiter().GetResult(); return string.Join("|", g.Calls); })());
    }

    [Fact]
    public async Task An_existing_static_list_keeps_its_order_and_gets_the_new_address_last()
    {
        var f = new Fake { Method = "manual", Addresses = "10.0.0.128/24, 10.0.0.77/24" }; var dir = Tmp();
        try
        {
            var o = await LmAddressSetup.ApplyAsync("wlan0", Cab, Lm, 24, dir, f.Run, f.Has);
            Assert.True(o.Ok);
            Assert.Contains("nmcli connection modify Do Family 5Ghz ipv4.addresses 10.0.0.128/24, 10.0.0.77/24, 10.0.0.250/24", f.Calls);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Escaped_connection_names_are_split_correctly()
    {
        var f = new Fake { Active = "Wired\\: connection 1:enp3s0\n" }; var dir = Tmp();
        try
        {
            var o = await LmAddressSetup.ApplyAsync("enp3s0", Cab, Lm, 24, dir, f.Run, f.Has);
            Assert.True(o.Ok);
            Assert.Contains(f.Calls, c => c.StartsWith("nmcli connection modify Wired: connection 1 "));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
        Assert.Equal(new[] { "a:b", "wlan0" }, LmAddressSetup.SplitEscaped("a\\:b:wlan0"));
    }

    [Fact]
    public async Task An_address_the_pc_already_has_runs_nothing()
    {
        var f = new Fake { HasLm = true };
        var o = await LmAddressSetup.ApplyAsync("wlan0", Cab, Lm, 24, Tmp(), f.Run, f.Has);
        Assert.True(o.Ok); Assert.Equal("none", o.Method);
        Assert.Empty(f.Calls);
    }

    [Fact]
    public async Task Without_NetworkManager_it_falls_back_to_pkexec_and_says_it_is_not_permanent()
    {
        var f = new Fake { NmMissing = true };
        var o = await LmAddressSetup.ApplyAsync("wlan0", Cab, Lm, 24, Tmp(), f.Run, f.Has);
        Assert.True(o.Ok); Assert.Equal("pkexec", o.Method); Assert.False(o.Persistent); Assert.True(o.Live);
        Assert.Contains("pkexec ip addr add 10.0.0.250/24 dev wlan0 noprefixroute", f.Calls);
        Assert.Contains("NetworkManager isn't available", o.Detail);
    }

    [Fact]
    public async Task A_refused_NetworkManager_change_falls_back_and_the_backup_stays()
    {
        var f = new Fake { ModifyExit = 1 }; var dir = Tmp();
        try
        {
            var o = await LmAddressSetup.ApplyAsync("wlan0", Cab, Lm, 24, dir, f.Run, f.Has);
            Assert.Equal("pkexec", o.Method);
            Assert.Contains("not authorized", o.Detail);
            Assert.DoesNotContain("nmcli device reapply wlan0", f.Calls);
            Assert.True(File.Exists(o.BackupFile));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task A_method_it_cannot_extend_is_not_touched()
    {
        var f = new Fake { Method = "shared" };
        var o = await LmAddressSetup.ApplyAsync("wlan0", Cab, Lm, 24, Tmp(), f.Run, f.Has);
        Assert.DoesNotContain(f.Calls, c => c.StartsWith("nmcli connection modify"));
        Assert.Equal("pkexec", o.Method);
    }

    [Fact]
    public async Task When_nothing_works_it_returns_the_exact_command_to_run_by_hand()
    {
        var f = new Fake { NmMissing = true, PkexecMissing = true };
        var o = await LmAddressSetup.ApplyAsync("wlan0", Cab, Lm, 24, Tmp(), f.Run, f.Has);
        Assert.False(o.Ok); Assert.Equal("manual", o.Method);
        Assert.Equal("sudo ip addr add 10.0.0.250/24 dev wlan0 noprefixroute", o.Command);
        Assert.Equal(LmAddressSetup.Manual, o.Message);
    }

    [Fact]
    public async Task Saved_but_not_applied_is_reported_as_not_live()
    {
        var f = new Fake { ReapplyExit = 1, PkexecExit = 126 }; var dir = Tmp();
        try
        {
            var o = await LmAddressSetup.ApplyAsync("wlan0", Cab, Lm, 24, dir, f.Run, f.Has);
            Assert.True(o.Ok); Assert.True(o.Persistent); Assert.False(o.Live);
            Assert.Equal(string.Format(LmAddressSetup.SavedNotLive, "10.0.0.250"), o.Message);
            Assert.NotNull(o.Command);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task A_free_address_is_picked_by_asking_the_lan_and_skipping_answers()
    {
        var asked = new List<string>();
        var ip = await LmAddressSetup.PickFreeAsync(Cab, 24, new[] { Cab }, a => { asked.Add(a.ToString()); return Task.FromResult(a.ToString() == "10.0.0.250"); });
        Assert.Equal("10.0.0.249", ip!.ToString());
        Assert.Equal(new[] { "10.0.0.250", "10.0.0.249" }, asked);
        Assert.Null(await LmAddressSetup.PickFreeAsync(Cab, 24, new[] { Cab }, _ => Task.FromResult(true))); // gives up after 12 questions
    }

    [Fact]
    public async Task In_use_means_a_ping_answer_or_a_live_neighbour_entry()
    {
        ProcRunner R(int pingExit, string neigh) => (file, _, _, _) => Task.FromResult(file == "ping" ? new ProcResult(pingExit, "", "") : new ProcResult(0, neigh, ""));
        Assert.True(await LmAddressSetup.AddressInUseAsync(Lm, "wlan0", R(0, "")));
        Assert.True(await LmAddressSetup.AddressInUseAsync(Lm, "wlan0", R(1, "10.0.0.250 lladdr aa:bb:cc:dd:ee:ff REACHABLE")));
        Assert.False(await LmAddressSetup.AddressInUseAsync(Lm, "wlan0", R(1, "10.0.0.250 FAILED")));
        Assert.False(await LmAddressSetup.AddressInUseAsync(Lm, "wlan0", R(1, "")));
    }

    [Fact]
    public void The_hint_offers_the_button_with_the_warning_and_the_endpoint_refuses_while_a_cab_runs()
    {
        var h = LanSetupHint.Build(new[] { new LmLanCandidate("wlan0", Cab, 24, true, true, false, 0, "wlan0") },
            new[] { new LmFolderLan("10.0.0.128", null, "EXVS2IB_V29") }, null, linux: true, firewall: LinuxFirewallHint.None);
        var json = JsonSerializer.Serialize(ClientLanHint.Dto(h), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var d = JsonDocument.Parse(json);
        Assert.True(d.RootElement.GetProperty("canAutoSetLmAddress").GetBoolean());
        Assert.Contains("briefly drop network connections", d.RootElement.GetProperty("autoSetLmAddressWarning").GetString());
        Assert.Contains("no cab is running", ClientLanHint.CabRunningForAddress);
        var src = File.ReadAllText(Path.Combine(Repo(), "src/Exvs2.CardServer/Web/ClientLanHint.cs"));
        var at = src.IndexOf("/api/op/lan/lm-address/apply", StringComparison.Ordinal);
        Assert.True(at > 0);
        var body = src[at..];
        // the cab-running refusal comes before anything is applied
        Assert.True(body.IndexOf("cab_running", StringComparison.Ordinal) < body.IndexOf("ApplyAsync", StringComparison.Ordinal));
        var js = File.ReadAllText(Path.Combine(Repo(), "src/Exvs2.CardServer/Web/wwwroot/app.js"));
        Assert.Contains("/api/op/lan/lm-address/apply", js);
        Assert.Contains("confirm(hint.autoSetLmAddressWarning)", js);
    }

    [Fact]
    public void Every_new_message_is_in_all_five_language_tables()
    {
        var wanted = new[]
        {
            LmAddressSetup.Warning, LmAddressSetup.SourceWrong, ReuseShim.Missing, LmAddressSetup.DoneNm, LmAddressSetup.DonePkexec, LmAddressSetup.SavedNotLive, LmAddressSetup.Manual, LmAddressSetup.AlreadyHere,
            ClientLanHint.AutoButton, ClientLanHint.CabRunningForAddress,
            "The LM already has its own address, or this PC has no usable LAN address.",
            "Couldn't find a free address on this network for the LM.",
            "This is only needed on Linux. On Windows, add the second address in the adapter settings or with Multi-cab IPs on Cabs.",
            "Can't set up the F: and G: drive links for this cab ({0}). Without them the cab shows 21-31. Check that you can write to the cab's Prefix folder.",
        };
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!;
            var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset("i18n.en.json")!))!;
            foreach (var w in wanted)
            {
                var key = en.First(p => p.Value == w).Key; // throws if the English text isn't in the table
                Assert.False(string.IsNullOrWhiteSpace(t[key]), loc + ": " + key);
            }
        }
        // the source files must not hard-code a server name or address
        var src = File.ReadAllText(Path.Combine(Repo(), "src/Exvs2.CardServer.Local/Net/LmAddressSetup.cs"));
        Assert.DoesNotMatch(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b", src);
    }

    // ---- F: / G: drive links (21-31 on Linux) ----

    [Fact]
    public void Proton_links_go_in_pfx_even_before_the_first_start_and_are_idempotent()
    {
        var game = Tmp(); var prefix = Path.Combine(game, ".exvs2-prefix");
        Directory.CreateDirectory(prefix); // EnsurePrefix made the empty folder; Proton has not created pfx yet
        try
        {
            var l = new LinuxRunner { Kind = RunnerKind.Proton };
            Assert.Equal(new[] { "f", "g" }, CabLaunch.EnsureGameDriveMappings(game, l, windows: false));
            foreach (var d in new[] { "f:", "g:" })
            {
                var link = Path.Combine(prefix, "pfx", "dosdevices", d);
                Assert.Equal(game, new FileInfo(link).LinkTarget);
            }
            Assert.Empty(CabLaunch.EnsureGameDriveMappings(game, l, windows: false));
        }
        finally { try { Directory.Delete(game, true); } catch { } }
    }

    [Fact]
    public void Wine_and_umu_use_the_prefix_folder_itself_and_a_custom_prefix_path_is_honoured()
    {
        var game = Tmp(); var own = Tmp();
        Directory.CreateDirectory(game); Directory.CreateDirectory(own);
        try
        {
            Assert.Equal(2, CabLaunch.EnsureGameDriveMappings(game, new LinuxRunner { Kind = RunnerKind.Wine }, windows: false).Count);
            Assert.True(new FileInfo(Path.Combine(game, ".exvs2-prefix", "dosdevices", "f:")).LinkTarget is not null);
            Assert.Equal(2, CabLaunch.EnsureGameDriveMappings(game, new LinuxRunner { Kind = RunnerKind.Umu, PrefixPath = own }, windows: false).Count);
            Assert.True(new FileInfo(Path.Combine(own, "dosdevices", "g:")).LinkTarget is not null);
        }
        finally { foreach (var p in new[] { game, own }) try { Directory.Delete(p, true); } catch { } }
    }

    [Fact]
    public void An_existing_drive_or_link_is_never_replaced_and_windows_and_native_do_nothing()
    {
        var game = Tmp(); var other = Tmp();
        Directory.CreateDirectory(game); Directory.CreateDirectory(other);
        try
        {
            var dos = Path.Combine(game, ".exvs2-prefix", "pfx", "dosdevices");
            Directory.CreateDirectory(dos);
            Directory.CreateSymbolicLink(Path.Combine(dos, "f:"), other);
            var l = new LinuxRunner { Kind = RunnerKind.Proton };
            Assert.Equal(new[] { "g" }, CabLaunch.EnsureGameDriveMappings(game, l, windows: false));
            Assert.Equal(other, new FileInfo(Path.Combine(dos, "f:")).LinkTarget); // left as the user had it
            Assert.Empty(CabLaunch.EnsureGameDriveMappings(game, l, windows: true));
            Assert.Empty(CabLaunch.EnsureGameDriveMappings(game, new LinuxRunner { Kind = RunnerKind.Native }, windows: false));
        }
        finally { foreach (var p in new[] { game, other }) try { Directory.Delete(p, true); } catch { } }
    }

    [Fact]
    public async Task Starting_a_cab_on_linux_links_f_and_g_right_after_the_prefix_is_made()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Tmp(); var data = Path.Combine(root, "data");
        var g = new GameFolderService(data, running: new NoCab());
        g.Add(ParityFixtures.GameFolder(root, "EXVS2IB_V29"), "V29");
        var l = new CabLauncher(data, g, new ExactExeRunningCheck(() => Array.Empty<string?>()), delay: (_, _) => Task.CompletedTask,
            startWatch: (_, _) => new CabLauncher.CabStartResult(9, true, 1, "x"));
        try
        {
            await l.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero);
            var game = Path.Combine(root, "EXVS2IB_V29");
            Assert.Equal(game, new FileInfo(Path.Combine(game, ".exvs2-prefix", "dosdevices", "f:")).LinkTarget);
            Assert.Equal(game, new FileInfo(Path.Combine(game, ".exvs2-prefix", "dosdevices", "g:")).LinkTarget);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    private static string Repo()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Exvs2CardServer.sln"))) d = d.Parent!;
        return d!.FullName;
    }

    private sealed class NoCab : ICabRunningCheck { public string? RunningIn(string folder) => null; }
}
