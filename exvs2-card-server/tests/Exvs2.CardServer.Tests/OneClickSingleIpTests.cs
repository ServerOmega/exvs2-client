using System.Net;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Web;
using Xunit;
using static Exvs2.CardServer.Tests.ClientAutoNetworkTests;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-03] Single IP is one step: add the game folder. The Client finds this PC's current network address, writes it
/// to the cab and the stand-in LM (same address), follows it when it changes (never under a running game), and falls back to this
/// computer only when there is no network. Nothing here touches the real network.</summary>
public class OneClickSingleIpTests
{
    static IReadOnlyDictionary<string, IPAddress> Gw(string iface, string ip) => new Dictionary<string, IPAddress> { [iface] = Ip(ip) };
    static NetSnapshot Home() => new("wlan0", "192.168.1.64", 24, "192.168.1.1", "Home WiFi");
    static NetSnapshot Hotspot() => new("wlan0", "192.168.43.20", 24, "192.168.43.1", "Pixel hotspot");

    static AutoNetworkInput Input(NetSnapshot? snap, IReadOnlyList<LmLanCandidate> adapters, string cab, string lm, AutoNetworkState? st = null) =>
        new(snap, adapters, st ?? new AutoNetworkState(), new[] { new QuickFolderIn("/cabs/V29", "V29", true, cab, lm, "127.0.0.1:28080", 1) },
            "auto", null, 28080, false, LinuxFirewallHint.None, WindowsFirewallHint.None);

    // ---- which address is "this PC's" ----

    [Fact]
    public void Two_addresses_on_the_wifi_card_pick_the_same_one_every_time_whatever_order_the_system_lists_them()
    {
        var a = new[] { Nic("192.168.1.250", 0), Nic("192.168.1.64", 0) };
        var b = a.Reverse().ToArray();
        var s1 = AutoNetwork.Take(a, Gw("wlan0", "192.168.1.1"), _ => null)!;
        var s2 = AutoNetwork.Take(b, Gw("wlan0", "192.168.1.1"), _ => null)!;
        Assert.Equal("192.168.1.64", s1.Address);
        Assert.Equal(s1.Address, s2.Address);
    }

    [Fact]
    public void An_address_the_Client_added_itself_never_wins_over_the_PCs_own()
    {
        var adapters = new[] { Nic("192.168.1.10", 0), Nic("192.168.1.64", 0) };
        var snap = AutoNetwork.Take(adapters, Gw("wlan0", "192.168.1.1"), _ => null, new HashSet<string> { "192.168.1.10" })!;
        Assert.Equal("192.168.1.64", snap.Address);
    }

    [Fact]
    public void An_old_address_left_on_the_card_from_another_network_is_ignored_and_no_address_gives_none()
    {
        var adapters = new[] { Nic("192.168.1.64", 0), Nic("192.168.43.20", 1) };
        Assert.Equal("192.168.43.20", AutoNetwork.Take(adapters, Gw("wlan0", "192.168.43.1"), _ => null)!.Address);
        Assert.Null(AutoNetwork.Take(Array.Empty<LmLanCandidate>(), Gw("wlan0", "192.168.1.1"), _ => null));
    }

    // ---- adding the folder ----

    [Fact]
    public async Task Adding_one_folder_writes_the_same_current_address_to_the_cab_and_the_lm_with_no_input()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); pc.Fixed.Clear(); pc.Fixed.AddRange(new[] { "192.168.43.20", "192.168.43.77" });
        Plug(c, pc);
        var game = Folder(c, "V29", "127.0.0.3", "127.0.0.2");
        var entry = c.Rt.Games.Add(game, "V29");
        Lan(c);

        var r = ClientLmQuickStart.AutoAddresses(c.Rt, entry);

        Assert.Equal("ok", r.State);
        Assert.Equal("192.168.43.20", Ini(game, "config.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(game, "lmnfig.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(game, "SnowLauncher.ini", "PCB_IpAddress"));
        Assert.Equal("192.168.43.20", Ini(game, "SnowLauncher.ini", "LM_IpAddress"));
        Assert.DoesNotContain(pc.Calls, x => x.StartsWith("pkexec") || x.StartsWith("sudo"));   // no password for one cab
        Assert.False(AutoNetwork.LoadState(c.Rt.Config.DataDir).LoopbackFallback);
    }

    [Fact]
    public async Task The_wizard_plan_for_one_folder_is_single_IP_on_that_address_without_a_mode_being_sent()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); Plug(c, pc);
        var game = Folder(c, "V29", "127.0.0.3", "127.0.0.2");
        c.Rt.Games.Add(game, "V29");

        var plan = ClientLmQuickStart.BuildPlan(c.Rt, new ClientLmQuickStart.PreviewBody { Paths = new List<string> { game } });

        Assert.Equal(LmNetworkMode.SingleIp, plan.Mode);
        Assert.Equal("192.168.43.20", plan.LmIp);
        Assert.Equal(plan.LmIp, Assert.Single(plan.Folders).PcbIp);
        Assert.Empty(plan.AddressesToAdd);
        Assert.DoesNotContain(plan.Notes, n => n == AutoNetwork.NoNetworkFallback);
    }

    // ---- the address changes ----

    [Fact]
    public void A_changed_address_is_written_again_to_the_cab_and_the_lm_as_one_shared_address()
    {
        var d = AutoNetwork.Decide(Input(Hotspot(), new[] { Nic("192.168.43.20", -1) }, "192.168.1.64", "192.168.1.64", new AutoNetworkState { Key = Home().Key }));
        Assert.True(d.NetworkChanged);
        Assert.True(d.NeedsFolderWrite);
        Assert.Equal(LmNetworkMode.SingleIp, d.Plan!.Mode);
        Assert.Equal("192.168.43.20", d.Plan.LmIp);
        Assert.Equal("192.168.43.20", Assert.Single(d.Plan.Folders).PcbIp);
    }

    [Fact]
    public async Task While_the_game_is_running_nothing_is_touched_and_one_plain_line_says_so_then_it_updates_once_the_game_is_closed()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); Plug(c, pc);
        var game = Folder(c, "V29", "192.168.1.64", "192.168.1.64");
        c.Rt.Games.Add(game, "V29");
        Lan(c);
        AutoNetwork.SaveState(c.Rt.Config.DataDir, new AutoNetworkState { Key = Home().Key });

        c.Rt.AutoNetwork.CabsRunningOverride = () => 1;
        var waiting = await c.Rt.AutoNetwork.RunAsync(user: false);
        Assert.Equal(AutoNetworkResult.Waiting, waiting.State);
        Assert.Equal(AutoNetwork.GameRunningChanged, waiting.Message);
        Assert.DoesNotContain("\n", waiting.Message);
        Assert.Equal("192.168.1.64", Ini(game, "config.ini", "IpAddress"));
        Assert.Equal("192.168.1.64", Ini(game, "lmnfig.ini", "IpAddress"));

        c.Rt.AutoNetwork.CabsRunningOverride = () => 0;
        var done = await c.Rt.AutoNetwork.RunAsync(user: false);
        Assert.NotEqual(AutoNetworkResult.Waiting, done.State);   // (the real LM can't bind to the pretend address here; the files are what count)
        Assert.Equal("192.168.43.20", Ini(game, "config.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(game, "lmnfig.ini", "IpAddress"));
    }

    // ---- no network ----

    [Fact]
    public async Task With_no_network_address_one_folder_uses_this_computer_only_and_says_so_in_one_line()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); pc.Fixed.Clear(); Plug(c, pc);
        var game = Folder(c, "V29", "192.168.1.64", "192.168.1.250");
        var entry = c.Rt.Games.Add(game, "V29");
        Lan(c);

        var plan = ClientLmQuickStart.BuildPlan(c.Rt, new ClientLmQuickStart.PreviewBody { Paths = new List<string> { game } });
        Assert.Equal(LmNetworkMode.SingleIp, plan.Mode);
        Assert.False(plan.CanApply);
        Assert.Contains(plan.Problems, s => s.Contains("isn't on a network", StringComparison.OrdinalIgnoreCase));

        var r = ClientLmQuickStart.AutoAddresses(c.Rt, entry);
        Assert.NotEqual("ok", r.State);
        Assert.Equal("192.168.1.64", Ini(game, "config.ini", "IpAddress"));
        Assert.Equal("192.168.1.250", Ini(game, "lmnfig.ini", "IpAddress"));
        Assert.False(AutoNetwork.LoadState(c.Rt.Config.DataDir).LoopbackFallback);
    }

    [Fact]
    public void A_loopback_fallback_moves_to_single_IP_by_itself_when_a_network_shows_up_but_a_chosen_loopback_setup_is_left_alone()
    {
        var lan = new[] { Nic("192.168.1.64", -1) };
        var fell = AutoNetwork.Decide(Input(Home(), lan, "127.0.0.3", "127.0.0.2", new AutoNetworkState { Key = Home().Key, LoopbackFallback = true }));
        Assert.True(fell.NeedsFolderWrite);
        Assert.Equal(LmNetworkMode.SingleIp, fell.Plan!.Mode);
        Assert.Equal("192.168.1.64", fell.Plan.LmIp);
        Assert.Equal("192.168.1.64", Assert.Single(fell.Plan.Folders).PcbIp);

        var chosen = AutoNetwork.Decide(Input(Home(), lan, "127.0.0.3", "127.0.0.2", new AutoNetworkState { Key = Home().Key }));
        Assert.True(chosen.NeedsFolderWrite);
        Assert.Equal(LmNetworkMode.SingleIp, chosen.Plan!.Mode);
        Assert.Equal("192.168.1.64", chosen.Plan.LmIp);
    }


    [Fact]
    public void Single_IP_details_show_the_shared_address_note_only_once()
    {
        var folders = new[] { new QuickFolderIn("/cabs/V29", "V29", false, "192.168.1.80", "192.168.1.245", "127.0.0.1:28080", 1) };
        var p = LmQuickStart.Plan(folders, new[] { Nic("192.168.1.10") }, "127.0.0.1:28080", LmNetworkMode.SingleIp, windows: true, adapterDhcp: true);
        Assert.Equal(1, p.Notes.Count(n => n == LmQuickStart.SingleIpNote));
    }

    [Fact]
    public async Task Re_running_this_computer_one_cab_on_an_already_listed_folder_rewrites_loopback_ips_and_does_not_throw()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); Plug(c, pc);
        var game = Folder(c, "Test", "127.0.0.3", "127.0.0.2");
        c.Rt.Games.Add(game, "Test");
        Lan(c);

        var body = new ClientLmQuickStart.PreviewBody { Paths = new List<string> { game }, Mode = "singleip" };
        var first = await ClientLmQuickStart.ApplyAsync(c.Rt, ClientLmQuickStart.BuildPlan(c.Rt, body), applyFirewall: false, CancellationToken.None);
        Assert.DoesNotContain("GameFolderException", first.Message, StringComparison.Ordinal);
        Assert.Equal("192.168.43.20", Ini(game, "config.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(game, "lmnfig.ini", "IpAddress"));

        var again = await ClientLmQuickStart.ApplyAsync(c.Rt, ClientLmQuickStart.BuildPlan(c.Rt, body), applyFirewall: false, CancellationToken.None);
        Assert.DoesNotContain("GameFolderException", again.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("already in the list", again.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("192.168.43.20", Ini(game, "config.ini", "IpAddress"));
        Assert.Single(c.Rt.Games.List());
    }

    [Fact]
    public async Task Applying_when_the_plan_wrongly_says_the_folder_is_new_updates_it_instead_of_failing()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); Plug(c, pc);
        var game = Folder(c, "Test", "127.0.0.3", "127.0.0.2");
        c.Rt.Games.Add(game, "Test");
        Lan(c);

        var plan = LmQuickStart.Plan(
            new[] { new QuickFolderIn(game, "Test", Listed: false, "127.0.0.3", "127.0.0.2", "127.0.0.1:28080", 1) },
            pc.Adapters(),
            "127.0.0.1:28080",
            LmNetworkMode.SingleIp);
        Assert.True(plan.CanApply, string.Join(" ", plan.Problems));
        Assert.False(Assert.Single(plan.Folders).AlreadyListed);

        var r = await ClientLmQuickStart.ApplyAsync(c.Rt, plan, applyFirewall: false, CancellationToken.None);
        Assert.DoesNotContain("GameFolderException", r.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("already in the list", r.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("192.168.43.20", Ini(game, "config.ini", "IpAddress"));
        Assert.Equal("192.168.43.20", Ini(game, "lmnfig.ini", "IpAddress"));
        Assert.Single(c.Rt.Games.List());
    }

    [Fact]
    public async Task The_quick_apply_api_returns_a_plain_line_and_never_names_GameFolderException()
    {
        await using var c = await TestClient.Start();
        var pc = new Pc(); Plug(c, pc);
        var game = Folder(c, "Test", "127.0.0.3", "127.0.0.2");
        c.Rt.Games.Add(game, "Test");
        Lan(c);

        var r = await c.PostRaw("/api/op/lm/quick/apply", new { paths = new[] { game }, mode = "singleip", applyFirewall = false });
        var body = await r.Content.ReadAsStringAsync();
        Assert.DoesNotContain("GameFolderException", body, StringComparison.Ordinal);
        Assert.DoesNotContain("unexpected error", body, StringComparison.OrdinalIgnoreCase);
        Assert.True(r.IsSuccessStatusCode, $"{(int)r.StatusCode} {body}");

        var again = await c.PostRaw("/api/op/lm/quick/apply", new { paths = new[] { game }, mode = "singleip", applyFirewall = false });
        var againBody = await again.Content.ReadAsStringAsync();
        Assert.DoesNotContain("GameFolderException", againBody, StringComparison.Ordinal);
        Assert.DoesNotContain("unexpected error", againBody, StringComparison.OrdinalIgnoreCase);
        Assert.True(again.IsSuccessStatusCode, $"{(int)again.StatusCode} {againBody}");
        Assert.Equal("192.168.43.20", Ini(game, "config.ini", "IpAddress"));
    }

    [Fact]
    public async Task A_game_folder_error_from_the_API_is_the_plain_reason_never_the_exception_type()
    {
        await using var c = await TestClient.Start();
        var r = await c.PostRaw("/api/op/games/add", new { path = "/no/such/game/folder", name = "Missing" });
        var body = await r.Content.ReadAsStringAsync();
        Assert.False(r.IsSuccessStatusCode);
        Assert.DoesNotContain("GameFolderException", body, StringComparison.Ordinal);
        Assert.DoesNotContain("unexpected error", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"error\":\"game_folder\"", body, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(body));
    }

    [Fact]
    public void ServerHost_never_puts_a_raw_exception_type_in_the_player_message()
    {
        var src = File.ReadAllText(Path.Combine(RepoRoot(), "src", "Exvs2.CardServer", "Hosting", "ServerHost.cs"));
        Assert.DoesNotContain("ex.GetType().Name", src);
        Assert.Contains("catch (GameFolderException", src);
        Assert.DoesNotContain("unexpected error: \" + ex.GetType().Name", src);
    }

    static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Hosting", "ServerHost.cs")))
            d = d.Parent;
        return d!.FullName;
    }

}
