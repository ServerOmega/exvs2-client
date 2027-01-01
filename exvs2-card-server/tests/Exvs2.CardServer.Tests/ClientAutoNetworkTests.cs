using System.Collections;
using System.ComponentModel;
using System.Net;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-02 auto network] The Client follows the network by itself: a fake PC (adapters, router, NetworkManager, firewall)
/// is moved from home Wi-Fi to a phone hotspot and the cab's files, the LM's address, the firewall and the old network's
/// addresses are checked. Nothing here touches the real network or asks for a password.</summary>
public class ClientAutoNetworkTests
{
    internal static IPAddress Ip(string s) => IPAddress.Parse(s);
    internal static LmLanCandidate Nic(string ip, int order = 0, string iface = "wlan0") => new(iface, Ip(ip), 24, true, true, false, order, "Wi-Fi");

    /// <summary>One PC on a phone hotspot: NetworkManager keeps an address list per connection.</summary>
    internal sealed class Pc
    {
        public readonly List<string> Calls = new();
        public string Active = "Pixel hotspot";
        public readonly Dictionary<string, string> Lists = new() { ["Pixel hotspot"] = "--", ["Home WiFi"] = "192.168.1.69/24, 192.168.1.245/24" };
        public List<string> Fixed = new() { "192.168.43.20" };   // addresses the PC really has right now
        public bool Applied;
        public bool FirewallOpen;
        public int ModifyExit;
        public IReadOnlyList<LmLanCandidate> Adapters() => Fixed.Select((ip, i) => Nic(ip, i)).Concat(Applied ? Lists[Active].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(a => a.Split('/')[0]).Where(a => !Fixed.Contains(a)).Select(a => Nic(a, 5)) : Array.Empty<LmLanCandidate>()).ToList();
        public bool Has(string iface, IPAddress ip) => Adapters().Any(c => c.Address.Equals(ip));
        public ProcRunner Run => (file, args, _, _) =>
        {
            Calls.Add(file + " " + string.Join(" ", args));
            if (file == "nmcli")
            {
                if (args.Contains("--active")) return Task.FromResult(new ProcResult(0, Active + ":wlan0\nlo:lo\n", ""));
                var name = args[^1];
                if (args.Contains("ipv4.method,ipv4.addresses")) return Task.FromResult(new ProcResult(0, "ipv4.method:auto\nipv4.addresses:" + Lists[name] + "\n", ""));
                if (args[0] == "-t" && args.Contains("ipv4.addresses")) return Task.FromResult(new ProcResult(0, "ipv4.addresses:" + Lists[name] + "\n", ""));
                if (args[0] == "connection" && args[1] == "show") return Task.FromResult(new ProcResult(0, "connection.id: " + name + "\n", ""));
                if (args[0] == "connection" && args[1] == "modify")
                {
                    if (ModifyExit != 0) return Task.FromResult(new ProcResult(ModifyExit, "", "Error: not authorized"));
                    Lists[args[2]] = args[4] == "" ? "--" : args[4];
                    return Task.FromResult(new ProcResult(0, "", ""));
                }
                if (args[0] == "device" && args[1] == "reapply") { Applied = true; return Task.FromResult(new ProcResult(0, "", "")); }
            }
            if (file == "ip" && args.Contains("route")) return Task.FromResult(new ProcResult(0, "broadcast 192.168.43.255 dev wlan0 src 192.168.43.20 uid 1000\n", ""));
            if (file == "pkexec" || file == "sudo") { FirewallOpen = true; return Task.FromResult(new ProcResult(0, "", "")); }
            if (file == "ufw" || file == "firewall-cmd") return Task.FromResult(new ProcResult(0, "", ""));
            return Task.FromResult(new ProcResult(1, "", ""));
        };
    }

    static readonly LinuxFirewallHint Blocked = new(true, "ufw", new[] { "sudo ufw allow from 192.168.43.0/24 to any port 48000 proto udp" }, "blocked");

    internal static void Plug(TestClient c, Pc pc)
    {
        var an = c.Rt.AutoNetwork;
        an.Linux = true; an.Windows = false;
        an.Adapters = () => pc.Adapters();
        an.Gateways = () => new Dictionary<string, IPAddress> { ["wlan0"] = Ip("192.168.43.1") };
        an.Run = pc.Run;
        an.HasAddress = pc.Has;
        an.LinuxFirewallProbe = _ => pc.FirewallOpen ? LinuxFirewallHint.None : Blocked;
        an.ForeignLmProbe = () => null;
    }

    internal static string Folder(TestClient c, string name, string cabIp, string lmIp, bool snow = true)
    {
        var game = Path.Combine(c.Dir, name);
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, ExactExeRunningCheck.CabExe), new byte[64]);
        File.WriteAllText(Path.Combine(game, "config.ini"), $"[config]\nServer=127.0.0.1:28080\nIpAddress={cabIp}\n");
        File.WriteAllText(Path.Combine(game, "lmnfig.ini"), $"[config]\nIpAddress={lmIp}\n");
        if (snow)
            File.WriteAllText(Path.Combine(game, "SnowLauncher.ini"),
                $"[Game_Config]\nPCB_IpAddress={cabIp}\nLM_IpAddress={lmIp}\nPCB_InterfaceName=eth0\nServer=127.0.0.1:28080\n");
        return game;
    }

    internal static void Lan(TestClient c, string savedLanIp = "auto")
    {
        var lm = c.Rt.Settings.Lm;
        lm.Mode = LmMode.Local; lm.LanIp = savedLanIp; lm.DetectMs = 0;
        lm.SessionPort = FreeUdp(); lm.DiscoveryPort = FreeUdp();
    }

    internal static int FreeUdp() { using var s = new System.Net.Sockets.UdpClient(0); return ((IPEndPoint)s.Client.LocalEndPoint!).Port; }

    internal static string Ini(string game, string file, string key) =>
        File.ReadAllLines(Path.Combine(game, file)).Select(l => l.Split('=', 2)).Where(p => p.Length == 2 && p[0] == key).Select(p => p[1]).FirstOrDefault() ?? "(none)";

    [Fact]
    public async Task The_watcher_notices_a_route_source_change_even_when_all_addresses_still_exist()
    {
        await using var c = await TestClient.Start();
        c.Rt.AutoNetwork.Adapters = () => new[] { Nic("192.168.1.20"), Nic("192.168.1.21", order: 1) };
        var before = new NetSnapshot("wlan0", "192.168.1.20", 24, "192.168.1.1", "");
        var after = before with { Address = "192.168.1.21" };
        Assert.Equal(before.Key, after.Key);
        Assert.NotEqual(c.Rt.AutoNetwork.WatchKey(before), c.Rt.AutoNetwork.WatchKey(after));
    }

    [Fact]
    public async Task Moving_to_a_hotspot_rewrites_the_cab_and_lm_files_adds_the_lm_address_and_takes_back_the_old_networks()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); Plug(c, pc);
        var game = Folder(c, "V29", "192.168.1.69", "192.168.1.245");
        c.Rt.Games.Add(game, "V29");
        Lan(c, savedLanIp: "192.168.1.245");
        // the Client set this up on home Wi-Fi earlier and remembers what it added there
        AutoNetwork.SaveState(c.Rt.Config.DataDir, new AutoNetworkState
        {
            Key = new NetSnapshot("wlan0", "192.168.1.69", 24, "192.168.1.1", "Home WiFi").Key,
            Added = { new AddedAddress("192.168.1.245", "wlan0", "Home WiFi", "192.168.1.0/24", 24, DateTimeOffset.UtcNow) },
        });

        var r = await c.Rt.AutoNetwork.RunAsync(user: false);

        // cab = this PC's current address, LM = a free second address on the same subnet
        Assert.Equal("192.168.43.20", Ini(game, "config.ini", "IpAddress"));
        var lmIp = Ini(game, "lmnfig.ini", "IpAddress");
        Assert.Equal("192.168.43.20", lmIp);
        // SnowLauncher can't write the old network back: addresses follow, and the adapter name is this adapter (only the key that was there)
        Assert.Equal("192.168.43.20", Ini(game, "SnowLauncher.ini", "PCB_IpAddress"));
        Assert.Equal(lmIp, Ini(game, "SnowLauncher.ini", "LM_IpAddress"));
        Assert.Equal("wlan0", Ini(game, "SnowLauncher.ini", "PCB_InterfaceName"));
        Assert.Equal("(none)", Ini(game, "SnowLauncher.ini", "LM_InterfaceName"));
        // one cab shares this PC's address: no extra address is added, and no password prompt
        Assert.DoesNotContain(pc.Calls, x => x.StartsWith("pkexec") || x.StartsWith("sudo"));
        // the old network's address was taken back from the old connection only
        Assert.Contains("nmcli connection modify Home WiFi ipv4.addresses 192.168.1.69/24", pc.Calls);
        Assert.Equal("192.168.1.69/24", pc.Lists["Home WiFi"]);
        // the saved LM address is stale: back to Auto, never reused on the next network
        Assert.Equal("auto", c.Rt.Settings.Lm.LanIp);
        // the Client forgot the old extra address and added none on this network
        var st = AutoNetwork.LoadState(c.Rt.Config.DataDir);
        Assert.DoesNotContain(st.Added, a => a.Ip == "192.168.1.245");
        Assert.DoesNotContain(st.Added, a => a.Subnet == "192.168.43.0/24");
        Assert.NotNull(r.Message);
    }

    [Fact]
    public async Task Another_lm_or_relay_running_leaves_the_cab_and_lm_files_alone()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); Plug(c, pc);
        var game = Folder(c, "V29", "192.168.1.69", "192.168.1.245");
        c.Rt.Games.Add(game, "V29");
        Lan(c, savedLanIp: "192.168.1.245");
        c.Rt.AutoNetwork.ForeignLmProbe = () => ClientAutoNetwork.ForeignLmLine;

        var r = await c.Rt.AutoNetwork.RunAsync(user: false);

        Assert.Equal(AutoNetworkResult.NeedsFix, r.State);
        Assert.Equal(ClientAutoNetwork.ForeignLmLine, r.Message);
        Assert.DoesNotContain("\n", r.Message);
        Assert.Equal("192.168.1.69", Ini(game, "config.ini", "IpAddress"));
        Assert.Equal("192.168.1.245", Ini(game, "lmnfig.ini", "IpAddress"));
        Assert.Equal("192.168.1.245", Ini(game, "SnowLauncher.ini", "LM_IpAddress"));
        Assert.DoesNotContain(pc.Calls, x => x.Contains("connection modify"));
        Assert.Equal("192.168.1.245", c.Rt.Settings.Lm.LanIp);

        // a newly added folder is not rewritten either
        var g2 = Folder(c, "V29b", "10.9.9.9", "10.9.9.8");
        var e2 = c.Rt.Games.Add(g2, "V29b");
        var a = ClientLmQuickStart.AutoAddresses(c.Rt, e2, pc.Adapters());
        Assert.Equal("skipped", a.State);
        Assert.Equal(ClientAutoNetwork.ForeignLmLine, a.Message);
        Assert.Equal("10.9.9.8", Ini(g2, "lmnfig.ini", "IpAddress"));
    }

    [Fact]
    public async Task A_surviving_virtual_address_warns_to_restart_without_rewriting_a_running_game_and_quick_start_uses_Ethernet()
    {
        await using var c = await TestClient.Start();
        var an = c.Rt.AutoNetwork;
        an.Linux = false; an.Windows = true;
        an.Adapters = () => new[]
        {
            Nic("192.168.144.1", iface: "vEthernet (Default Switch)") with { Description = "Hyper-V Virtual Ethernet Adapter" },
            Nic("192.168.4.33", order: 1, iface: "Ethernet") with { Description = "Ethernet" },
        };
        an.Gateways = () => new Dictionary<string, IPAddress> { ["Ethernet"] = Ip("192.168.4.1") };
        an.ForeignLmProbe = () => null;
        an.CabsRunningOverride = () => 1;
        var game = Folder(c, "V29", "192.168.144.1", "192.168.144.1");
        c.Rt.Games.Add(game, "V29");
        Lan(c, "192.168.144.1");

        var r = await an.RunAsync(user: false);
        Assert.Equal(AutoNetworkResult.Waiting, r.State);
        Assert.Equal(ClientPortMap.UnroutedGame, an.Line);
        Assert.Equal("192.168.144.1", Ini(game, "config.ini", "IpAddress"));
        Assert.Equal("192.168.144.1", Ini(game, "lmnfig.ini", "IpAddress"));
        Assert.Equal("192.168.144.1", c.Rt.Settings.Lm.LanIp);

        var preview = await c.Post("api/op/lm/quick/preview", new { paths = new[] { game }, mode = "singleip", applyFirewall = false });
        Assert.Equal("192.168.4.33", preview["lmIp"]!.GetValue<string>());
        Assert.Equal("192.168.4.33", preview["folders"]![0]!["pcbIp"]!.GetValue<string>());
    }

    [Fact]
    public async Task Relay_and_one_lm_per_cab_keep_every_adapter_and_a_manual_lm_address_is_not_rejected()
    {
        await using var c = await TestClient.Start();
        var adapters = new[]
        {
            Nic("192.168.144.1", iface: "vEthernet (Default Switch)") with { Description = "Hyper-V Virtual Ethernet Adapter" },
            Nic("192.168.4.33", order: 1, iface: "Ethernet") with { Description = "Ethernet" },
        };
        c.Rt.AutoNetwork.Adapters = () => adapters;
        c.Rt.AutoNetwork.Gateways = () => new Dictionary<string, IPAddress> { ["Ethernet"] = Ip("192.168.4.1") };

        Lan(c);
        Assert.True(c.Rt.AutoNetwork.FollowsNetwork());
        Assert.Equal(new[] { "192.168.4.33" }, c.Rt.Lm.Adapters().Select(a => a.Address.ToString()));

        c.Rt.Settings.Lm.LanIp = "192.168.144.1";
        Assert.Contains(c.Rt.Lm.Adapters(), a => a.Address.ToString() == "192.168.144.1");

        c.Rt.Settings.Lm.LanIp = "auto";
        c.Rt.Settings.Lm.Mode = LmMode.Relay;
        Assert.False(c.Rt.AutoNetwork.FollowsNetwork());
        Assert.Equal(2, c.Rt.Lm.Adapters().Count);

        c.Rt.Settings.Lm.Mode = LmMode.Local;
        c.Rt.Settings.Lm.OneLmPerCab = true;
        Assert.False(c.Rt.AutoNetwork.FollowsNetwork());
        Assert.Equal(2, c.Rt.Lm.Adapters().Count);

        var listed = ClientLmIp.Read(c.Rt, adapters);
        var locals = (System.Collections.IEnumerable)listed.GetType().GetProperty("locals")!.GetValue(listed)!;
        Assert.Equal(2, locals.Cast<object>().Count());
    }

    [Fact]
    public async Task NeedsFix_is_not_retried_until_the_game_or_route_changes_and_the_foreign_lm_warning_is_logged_once()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); Plug(c, pc);
        var game = Folder(c, "V29", "10.9.9.9", "10.9.9.8");
        c.Rt.Games.Add(game, "V29");
        Lan(c);
        c.Rt.AutoNetwork.ForeignLmProbe = () => ClientAutoNetwork.ForeignLmLine;
        c.Rt.AutoNetwork.Debounce = TimeSpan.Zero;
        c.Rt.AutoNetwork.PollEvery = TimeSpan.FromHours(1);
        c.Rt.AutoNetwork.Start();

        await WaitUntil(() => c.Rt.Log.Since(0, 5000).Any(l => l.Text.Contains("another LM or relay is running")));
        var first = c.Rt.Log.Since(0, 5000).Count(l => l.Text.Contains("another LM or relay is running"));
        Assert.Equal(1, first);

        c.Rt.AutoNetwork.Kick();
        await Task.Delay(200);
        Assert.Equal(1, c.Rt.Log.Since(0, 5000).Count(l => l.Text.Contains("another LM or relay is running")));

        c.Rt.AutoNetwork.CabsRunningOverride = () => 1;
        c.Rt.AutoNetwork.Kick();
        await WaitUntil(() => c.Rt.AutoNetwork.Line == ClientAutoNetwork.ForeignLmLine);
        Assert.Equal(1, c.Rt.Log.Since(0, 5000).Count(l => l.Text.Contains("another LM or relay is running")));
    }

    static async Task WaitUntil(Func<bool> ok)
    {
        for (var i = 0; i < 50; i++)
        {
            if (ok()) return;
            await Task.Delay(50);
        }
        Assert.True(ok());
    }

    [Fact]
    public async Task Play_stops_with_one_line_naming_21_01_while_the_firewall_blocks_the_lm_and_Fix_opens_it_with_one_prompt()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc { Fixed = { "192.168.43.21" } }; Plug(c, pc);
        c.Rt.Games.Add(Folder(c, "V29", "192.168.43.20", "192.168.43.21"), "V29");
        Lan(c);

        var ex = await Assert.ThrowsAsync<PlayGateException>(() => c.Rt.Parity.HealNetworkAsync(default));
        Assert.Equal(AutoNetwork.FirewallBlockedLinux, ex.Message);
        Assert.Contains("21-01", ex.Message);
        Assert.DoesNotContain("\n", ex.Message);
        Assert.DoesNotContain(pc.Calls, x => x.StartsWith("pkexec"));        // Play itself never prompts
        Assert.Equal(AutoNetwork.FirewallBlockedLinux, await c.Rt.AutoNetwork.FirewallLineAsync());

        // Fix: one password prompt opens the ports for this subnet; then Play isn't blocked any more
        var fix = await c.Rt.AutoNetwork.RunAsync(user: true);
        Assert.Contains(pc.Calls, x => x == "pkexec ufw allow from 192.168.43.0/24 to any port 48000 proto udp");
        Assert.True(fix.Ok, fix.Message);
        await c.Rt.Parity.HealNetworkAsync(default);
        Assert.Null(await c.Rt.AutoNetwork.FirewallLineAsync());
    }

    [Fact]
    public async Task A_firewall_that_could_not_be_checked_does_not_block_play()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc { Fixed = { "192.168.43.21" }, FirewallOpen = true }; Plug(c, pc);
        c.Rt.Games.Add(Folder(c, "V29", "192.168.43.20", "192.168.43.21"), "V29");
        Lan(c);
        await c.Rt.Parity.HealNetworkAsync(default);
        Assert.Null(c.Rt.AutoNetwork.Line);
    }

    [Fact]
    public async Task A_one_cab_rewrite_does_not_need_an_adapter_change_so_a_refused_modify_never_comes_up()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc { ModifyExit = 1 }; Plug(c, pc);
        pc.FirewallOpen = true;
        var game = Folder(c, "V29", "192.168.1.69", "192.168.1.245");
        c.Rt.Games.Add(game, "V29");
        Lan(c);
        var r = await c.Rt.AutoNetwork.RunAsync(user: false);
        // one cab shares this PC's address, so a refused adapter change never comes up and Play is not blocked
        Assert.NotEqual(AutoNetworkResult.NeedsFix, r.State);
        Assert.DoesNotContain(pc.Calls, x => x.StartsWith("pkexec") || x.StartsWith("sudo"));
        Assert.DoesNotContain(pc.Calls, x => x.Contains("ipv4.addresses") && x.Contains("192.168.43."));
        Assert.Equal("192.168.43.20", Ini(game, "config.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(game, "lmnfig.ini", "IpAddress"));
        await c.Rt.Parity.HealNetworkAsync(default);
    }

    [Fact]
    public async Task Loopback_one_cab_moves_to_this_PCs_address_and_still_takes_back_a_gone_networks_addresses()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); Plug(c, pc);
        var game = Folder(c, "V29", "127.0.0.3", "127.0.0.2");
        c.Rt.Games.Add(game, "V29");
        Lan(c);
        AutoNetwork.SaveState(c.Rt.Config.DataDir, new AutoNetworkState
        {
            Added = { new AddedAddress("192.168.1.245", "wlan0", "Home WiFi", "192.168.1.0/24", 24, DateTimeOffset.UtcNow) },
        });
        var r = await c.Rt.AutoNetwork.RunAsync(user: false);
        Assert.NotEqual(AutoNetworkResult.NeedsFix, r.State);               // no administrator prompt
        Assert.Equal("192.168.43.20", Ini(game, "config.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(game, "lmnfig.ini", "IpAddress"));
        Assert.Equal("192.168.1.69/24", pc.Lists["Home WiFi"]);             // the Client's own leftover was taken back
        Assert.Empty(AutoNetwork.LoadState(c.Rt.Config.DataDir).Added);
    }

    [Fact]
    public async Task Settings_lists_a_cabs_address_as_used_by_that_cab_and_only_refuses_a_real_clash()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc { Fixed = { "192.168.43.20", "192.168.43.21" } }; Plug(c, pc);
        c.Rt.Games.Add(Folder(c, "V29", "192.168.43.20", "192.168.43.21"), "V29");
        var choices = ClientShell.LmIpChoices(c.Rt);
        Assert.Contains(choices, x => x.Value == "auto");
        Assert.Contains(choices, x => x.Value == "192.168.43.21");
        var cab = Assert.Single(choices, x => x.Value == "192.168.43.20");
        Assert.Contains("used by Cab 1", cab.Label);
        Assert.Null(cab.Warn);   // stand-in, one ticked cab: Single IP, not a clash
        var ok = await c.PostRaw("api/op/client/lm-ip", new { value = "192.168.43.20" });
        Assert.True(ok.IsSuccessStatusCode);

        // Official LM: the same address is still listed, with a one-line warning, and saving it is refused
        c.Rt.Settings.Lm.Mode = Exvs2.CardServer.Local.Lm.LmMode.Official;
        var official = Assert.Single(ClientShell.LmIpChoices(c.Rt), x => x.Value == "192.168.43.20");
        Assert.Contains("used by Cab 1", official.Label);
        Assert.Equal("The Official LM can't use a cab's own address.", official.Warn);
        var bad = await c.PostRaw("api/op/client/lm-ip", new { value = "192.168.43.20" });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("Official LM can", await bad.Content.ReadAsStringAsync());
        Assert.Contains("cab", await bad.Content.ReadAsStringAsync());
        c.Rt.Settings.Lm.Mode = Exvs2.CardServer.Local.Lm.LmMode.Local;
        var auto = await c.PostRaw("api/op/client/lm-ip", new { value = "auto" });
        Assert.True(auto.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Two_ticked_cabs_on_the_same_address_are_listed_and_refused()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc { Fixed = { "192.168.43.20" } }; Plug(c, pc);
        c.Rt.Games.Add(Folder(c, "V29", "192.168.43.20", "192.168.43.20"), "V29");
        c.Rt.Games.Add(Folder(c, "V29_P2", "192.168.43.20", "192.168.43.20"), "V29_P2");
        var cab = Assert.Single(ClientShell.LmIpChoices(c.Rt), x => x.Value == "192.168.43.20");
        Assert.Contains("used by Cab 1 and Cab 2", cab.Label);
        Assert.Equal("That address is used by more than one cab, so the LM can't share it.", cab.Warn);
        var bad = await c.PostRaw("api/op/client/lm-ip", new { value = "192.168.43.20" });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("more than one cab", await bad.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_fix_button_runs_the_same_automatic_setup()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc { Fixed = { "192.168.43.21" }, FirewallOpen = true }; Plug(c, pc);
        var game = Folder(c, "V29", "192.168.1.69", "192.168.43.21");
        c.Rt.Games.Add(game, "V29");
        Lan(c, savedLanIp: "192.168.1.69");
        var res = await c.Post("api/op/lm/quick/fix", new { });
        Assert.Equal("192.168.43.20", Ini(game, "config.ini", "IpAddress"));
        Assert.Equal("auto", c.Rt.Settings.Lm.LanIp);
        Assert.NotNull(res["message"]);
    }

    [Fact]
    public async Task A_windows_pc_with_some_loopback_cabs_repairs_them_without_an_admin_prompt_and_leaves_fitting_cabs()
    {
        // The PC that reported "Your network changed" on every Play: one static adapter holding the LM's and the cabs' addresses, a test
        // loopback adapter, a VPN, and cabs on both the LAN and 127.0.0.x. No state file yet (first run).
        await using var c = await TestClient.Start();
        var pc = new Pc();
        var an = c.Rt.AutoNetwork;
        an.Windows = true; an.Linux = false;
        an.Adapters = () => new[]
        {
            Nic("192.168.1.245", 0, "Ethernet"), Nic("192.168.1.69", 1, "Ethernet"), Nic("192.168.1.71", 2, "Ethernet"),
            Nic("192.168.1.72", 3, "Ethernet"), Nic("192.168.1.73", 4, "Ethernet"), Nic("10.245.0.2", 5, "LM-Test"), Nic("10.10.0.2", 6, "N2N"),
        };
        an.Gateways = () => new Dictionary<string, IPAddress> { ["Ethernet"] = Ip("192.168.1.254") };
        an.Run = pc.Run;
        an.WindowsFirewallProbe = () => WindowsFirewallHint.None;
        var games = new[] { Folder(c, "Test", "192.168.1.245", "127.0.0.2"), Folder(c, "V29", "192.168.1.69", "127.0.0.2"), Folder(c, "P2", "127.0.0.4", "127.0.0.2", snow: false), Folder(c, "P3", "127.0.0.5", "127.0.0.2", snow: false) };
        foreach (var g in games) c.Rt.Games.Add(g, Path.GetFileName(g));
        Lan(c, savedLanIp: "192.168.1.73");

        var r = await an.RunAsync(user: false);
        Assert.NotEqual(AutoNetworkResult.NeedsFix, r.State);   // no administrator prompt
        // Cabs already on this PC stay; loopback cabs and the loopback LM move onto existing adapter addresses.
        Assert.Equal("192.168.1.245", Ini(games[0], "config.ini", "IpAddress"));
        Assert.Equal("192.168.1.69", Ini(games[1], "config.ini", "IpAddress"));
        Assert.DoesNotContain("127.0.0.", Ini(games[2], "config.ini", "IpAddress"));
        Assert.DoesNotContain("127.0.0.", Ini(games[3], "config.ini", "IpAddress"));
        Assert.Equal("192.168.1.73", Ini(games[0], "lmnfig.ini", "IpAddress"));
        Assert.Equal("192.168.1.73", Ini(games[1], "lmnfig.ini", "IpAddress"));
        Assert.Equal("192.168.1.73", Ini(games[2], "lmnfig.ini", "IpAddress"));
        Assert.Equal("192.168.1.73", Ini(games[3], "lmnfig.ini", "IpAddress"));
        // KeepAuto may set Settings.Lm.LanIp to auto; the folder files are the source of truth here.
        Assert.DoesNotContain(pc.Calls, x => x.Contains("modify") || x.StartsWith("pkexec"));
    }

    [Fact]
    public async Task A_windows_one_cab_setup_that_does_not_fit_shares_this_pcs_address_with_no_administrator_prompt()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc();
        var an = c.Rt.AutoNetwork;
        an.Windows = true; an.Linux = false;
        an.Adapters = () => new[] { Nic("192.168.1.245", 0, "Ethernet") };
        an.Gateways = () => new Dictionary<string, IPAddress> { ["Ethernet"] = Ip("192.168.1.254") };
        an.Run = pc.Run;
        an.WindowsFirewallProbe = () => WindowsFirewallHint.None;
        var game = Folder(c, "V29", "192.168.1.69", "192.168.1.200");   // addresses this PC doesn't have
        c.Rt.Games.Add(game, "V29");
        Lan(c);
        // one cab: Play can set both to this PC's own address with no administrator prompt
        await c.Rt.Parity.HealNetworkAsync(default);
        Assert.Equal("192.168.1.245", Ini(game, "config.ini", "IpAddress"));
        Assert.Equal("192.168.1.245", Ini(game, "lmnfig.ini", "IpAddress"));
        Assert.DoesNotContain(pc.Calls, x => x.StartsWith("pkexec") || x.StartsWith("sudo"));
        Assert.NotEqual(AutoNetwork.NeedsSetupWindows, c.Rt.AutoNetwork.Line);
    }
}
