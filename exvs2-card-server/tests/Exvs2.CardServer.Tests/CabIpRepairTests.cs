using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Net;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-04] Multi-cab IPs are automatic: a shared, missing or invalid cab address is replaced by a free one, a valid unique one is left alone.</summary>
public class CabIpRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cabiprepair-" + Guid.NewGuid().ToString("N")[..10]);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    static RepairCab Cab(string n, string? ip, int seat) => new(n, ip, seat);
    static PresentIp P(string ip, int prefix = 24) => new(ip, prefix);

    // The shape of the player's PC: Ethernet 192.168.1.245 and an LM-Test loopback adapter with five 10.245.0.x addresses.
    static readonly PresentIp[] Pc = { P("192.168.1.245"), P("10.245.0.2"), P("10.245.0.69"), P("10.245.0.71"), P("10.245.0.72"), P("10.245.0.73") };
    static readonly RepairCab[] Four =
    {
        Cab("Cab 1 (A)", "192.168.1.245", 1), Cab("Cab 2 (A)", "10.245.0.2", 2), Cab("Cab 3 (B)", "192.168.1.69", 3), Cab("Cab 4 (B)", "192.168.1.69", 4),
    };

    [Fact]
    public void A_duplicate_keeps_the_first_cab_and_moves_only_the_later_one_to_an_address_this_PC_already_has()
    {
        // 192.168.1.69 must be on this PC or both B cabs would move (an address the game cannot bind is never kept).
        var onPc = Pc.Concat(new[] { P("192.168.1.69") }).ToArray();
        var plan = CabIpRepair.Plan(Four, new[] { "10.245.0.69" }, onPc);   // .69 on 10.245 is the stand-in LM's, so a cab can't have it
        var m = Assert.Single(plan.Moves);
        Assert.Equal("Cab 4 (B)", m.Name); Assert.Equal("duplicate", m.Why); Assert.Equal("Cab 3 (B)", m.SharedWith);
        Assert.Equal("10.245.0.71", m.To);
        Assert.Equal("Cab 4 (B) was moved to 10.245.0.71 because it shared an address with Cab 3 (B).", CabIpRepair.Line(plan));
        // without an LM claim the lowest free address on the PC is used
        Assert.Equal("10.245.0.69", CabIpRepair.Plan(Four, Array.Empty<string>(), onPc).Moves.Single().To);
    }

    [Fact]
    public void A_valid_unique_address_that_is_on_this_PC_is_left_alone_and_a_lone_cab_off_this_PC_is_moved()
    {
        var onPc = new[] { Cab("A", "192.168.1.245", 1), Cab("B", "10.245.0.2", 2) };
        Assert.Empty(CabIpRepair.Plan(onPc, Array.Empty<string>(), Pc).Moves);

        // Several cabs: a unique LAN address not yet on this PC is left for Multi-cab IPs to add.
        var cabs = new[] { Cab("A", "192.168.1.245", 1), Cab("B", "10.245.0.2", 2), Cab("C", "172.16.4.9", 3) };
        Assert.Empty(CabIpRepair.Plan(cabs, Array.Empty<string>(), Pc).Moves);

        var one = Assert.Single(CabIpRepair.Plan(new[] { Cab("Only", "172.16.4.9", 1) }, Array.Empty<string>(), Pc).Moves);
        Assert.Equal("Only", one.Name);
        Assert.Equal("not-on-pc", one.Why);
        Assert.Equal("192.168.1.245", one.To);
    }

    [Fact]
    public void A_missing_or_invalid_address_gets_a_free_one_and_a_valid_one_next_to_it_is_untouched()
    {
        var cabs = new[] { Cab("A", "192.168.1.245", 1), Cab("B", null, 2), Cab("C", "192.168.1.x", 3), Cab("D", "10.245.0.71", 4), Cab("E", "224.0.0.1", 5) };
        var plan = CabIpRepair.Plan(cabs, Array.Empty<string>(), Pc);
        Assert.Equal(new[] { "B", "C", "E" }, plan.Moves.Select(m => m.Name));
        Assert.Equal(new[] { "missing", "invalid", "invalid" }, plan.Moves.Select(m => m.Why));
        Assert.Equal(new[] { "10.245.0.2", "10.245.0.69", "10.245.0.72" }, plan.Moves.Select(m => m.To));
        Assert.DoesNotContain(plan.Moves, m => m.Name is "A" or "D");
        Assert.Equal(plan.Moves.Count, plan.Moves.Select(m => m.To).Distinct().Count());
    }

    [Fact]
    public void Without_a_free_address_on_the_PC_the_next_free_address_on_the_same_subnet_is_used_like_a_new_linked_cab()
    {
        var cabs = new[] { Cab("A", "192.168.1.245", 1), Cab("B", "192.168.1.245", 2), Cab("C", "192.168.1.245", 3) };
        var plan = CabIpRepair.Plan(cabs, new[] { "192.168.1.246" }, new[] { P("192.168.1.245") });
        Assert.Equal(new[] { "192.168.1.247", "192.168.1.248" }, plan.Moves.Select(m => m.To));
        Assert.Equal(new[] { "A", "A" }, plan.Moves.Select(m => m.SharedWith));
    }

    [Fact]
    public void The_first_cab_is_the_lowest_seat_not_the_first_in_the_list_and_a_move_never_takes_a_later_cabs_address()
    {
        var cabs = new[] { Cab("Late", "10.0.0.5", 3), Cab("Early", "10.0.0.5", 1), Cab("Other", "10.0.0.6", 2) };
        var plan = CabIpRepair.Plan(cabs, Array.Empty<string>(), new[] { P("10.0.0.5", 24), P("10.0.0.6", 24), P("10.0.0.7", 24) });
        var m = Assert.Single(plan.Moves);
        Assert.Equal("Late", m.Name); Assert.Equal("10.0.0.7", m.To); Assert.Equal("Early", m.SharedWith);
    }

    [Fact]
    public void Loopback_cabs_move_to_an_address_this_PC_already_has_and_never_to_another_127_0_0_x()
    {
        var cabs = new[] { Cab("A", "127.0.0.3", 1), Cab("B", "127.0.0.3", 2), Cab("C", "", 3) };
        var plan = CabIpRepair.Plan(cabs, new[] { "127.0.0.2" }, new[] { P("192.168.1.245") });
        Assert.Equal(3, plan.Moves.Count);
        Assert.All(plan.Moves, m => Assert.False(m.To.StartsWith("127.", StringComparison.Ordinal)));
        Assert.Equal("192.168.1.245", plan.Moves[0].To);
        Assert.Equal("not-on-pc", plan.Moves[0].Why);
        Assert.Contains("isn't on this PC", CabIpRepair.Line(plan)!);
    }

    [Fact]
    public void One_cab_on_this_PCs_address_is_left_alone_and_a_loopback_or_missing_one_is_moved_there()
    {
        Assert.Empty(CabIpRepair.Plan(new[] { Cab("Only", "192.168.1.245", 1) }, Array.Empty<string>(), Pc).Moves);
        var missing = Assert.Single(CabIpRepair.Plan(new[] { Cab("Only", "", 1) }, Array.Empty<string>(), Pc).Moves);
        Assert.Equal("192.168.1.245", missing.To);
        Assert.Equal("missing", missing.Why);
        var bad = Assert.Single(CabIpRepair.Plan(new[] { Cab("Only", "not an ip", 1) }, Array.Empty<string>(), Pc).Moves);
        Assert.Equal("192.168.1.245", bad.To);
        var loop = Assert.Single(CabIpRepair.Plan(new[] { Cab("Only", "127.0.0.3", 1) }, new[] { "127.0.0.2" }, Pc).Moves);
        Assert.Equal("192.168.1.245", loop.To);
        Assert.Equal("not-on-pc", loop.Why);
        Assert.Equal(CabIpRepairPlan.None, CabIpRepair.Plan(Array.Empty<RepairCab>(), Array.Empty<string>(), Pc));
    }

    [Fact]
    public void Several_moves_make_one_plain_line()
    {
        var plan = CabIpRepair.Plan(new[] { Cab("A", "10.0.0.5", 1), Cab("B", "10.0.0.5", 2), Cab("C", null, 3) }, Array.Empty<string>(), new[] { P("10.0.0.5"), P("10.0.0.6"), P("10.0.0.7") });
        Assert.Equal("B was moved to 10.0.0.6 because it shared an address with A. C had no address, so it was given 10.0.0.7.", CabIpRepair.Line(plan));
    }

    [Fact]
    public void Multi_cab_plan_never_blocks_on_a_shared_address()
    {
        var needs = Four.Select(c => new CabIpNeed(c.Name, c.Ip!, c.Seat, "cab")).ToList();
        var nic = new NicInfo { Index = 12, Alias = "Ethernet", Guid = "{G}", Gateway = new() { "192.168.1.254" }, Addresses = new() { new NicAddress { Ip = "192.168.1.245", Prefix = 24, Origin = "Manual", State = "Preferred" } } };
        var p = MultiCabIps.Plan(needs, new[] { nic }, new MultiCabState());
        Assert.Empty(p.Problems);
        Assert.True(p.CanTurnOn);
        Assert.Equal(new[] { "192.168.1.69" }, p.ToAdd);
    }

    // ---- the real files ----

    sealed class Running : ICabRunningCheck { public HashSet<string> Folders = new(); public string? RunningIn(string f) => Folders.Contains(f) ? "vsac29_Release.exe" : null; }

    string MakeCab(string name, string ip, string lmIp, int seat, bool bom = false)
    {
        var dir = Path.Combine(_root, name); Directory.CreateDirectory(Path.Combine(dir, "29"));
        File.WriteAllBytes(Path.Combine(dir, "vsac29_Release.exe"), Array.Empty<byte>());
        var cfg = $"[config]\r\nserial=AbC{seat}\r\nTerminal={seat}\r\nIpAddress={ip}\r\nServer=127.0.0.1:28080\r\n[display]\r\nResolution=720p\r\n";
        File.WriteAllBytes(Path.Combine(dir, "config.ini"), (bom ? new byte[] { 0xEF, 0xBB, 0xBF } : Array.Empty<byte>()).Concat(Encoding.UTF8.GetBytes(cfg)).ToArray());
        File.WriteAllText(Path.Combine(dir, "lmnfig.ini"), $"[config]\r\nIpAddress={lmIp}\r\nServer=127.0.0.1:28080\r\n");
        return dir;
    }

    [Fact]
    public void Run_moves_a_single_cabs_loopback_cab_and_lm_to_this_PCs_address()
    {
        var dir = MakeCab("Test", "127.0.0.3", "127.0.0.2", 1);
        var svc = new GameFolderService(Path.Combine(_root, "data-loop"), new Running(), new LogFeed(), () => new DateTime(2026, 12, 4, 12, 0, 0, 5));
        svc.Add(dir, "Test");
        var r = CabIpAutoFix.Run(svc, new[] { "127.0.0.2" }, new[] { P("192.168.1.245") });
        var moved = Assert.Single(r.Moved);
        Assert.Equal("Test", moved.Name);
        Assert.Equal("192.168.1.245", moved.To);
        Assert.Equal("192.168.1.245", Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(dir, "config.ini"))).Split("IpAddress=", 2)[1][..13]);
        Assert.Contains("IpAddress=192.168.1.245", File.ReadAllText(Path.Combine(dir, "lmnfig.ini")));
        Assert.Contains("IpAddress=192.168.1.245", File.ReadAllText(Path.Combine(dir, "config.ini")));
        Assert.DoesNotContain("IpAddress=127.", File.ReadAllText(Path.Combine(dir, "config.ini")));
        Assert.DoesNotContain("IpAddress=127.", File.ReadAllText(Path.Combine(dir, "lmnfig.ini")));
    }

    [Fact]
    public void Run_rewrites_only_the_IpAddress_line_of_the_later_cab_with_a_backup_and_leaves_the_others_byte_for_byte()
    {
        var dirs = new[] { MakeCab("c1", "192.168.1.245", "10.245.0.71", 1), MakeCab("c2", "10.245.0.2", "10.245.0.71", 2), MakeCab("c3", "192.168.1.69", "10.245.0.71", 3), MakeCab("c4", "192.168.1.69", "10.245.0.71", 4) };
        var svc = new GameFolderService(Path.Combine(_root, "data"), new Running(), new LogFeed(), () => new DateTime(2026, 12, 4, 11, 0, 0, 5));
        foreach (var (d, i) in dirs.Select((d, i) => (d, i))) svc.Add(d, "Cab " + (i + 1));
        var before = dirs.Select(d => File.ReadAllBytes(Path.Combine(d, "config.ini"))).ToArray();

        var present = new[] { P("192.168.1.245"), P("10.245.0.2"), P("192.168.1.69") };
        var r = CabIpAutoFix.Run(svc, new[] { "10.245.0.71" }, present);
        // cab 3 already has a unique address that is on this PC, so only the later cab that shares it moves
        var moved = Assert.Single(r.Moved);
        Assert.Equal("Cab 4", moved.Name);
        Assert.Equal("192.168.1.70", moved.To);
        Assert.Equal("Cab 4 was moved to 192.168.1.70 because it shared an address with Cab 3.", r.Line);

        for (var i = 0; i < 3; i++) Assert.Equal(before[i], File.ReadAllBytes(Path.Combine(dirs[i], "config.ini")));
        var after = File.ReadAllBytes(Path.Combine(dirs[3], "config.ini"));
        Assert.False(after.Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }));
        var text = Encoding.UTF8.GetString(after);
        Assert.Equal(Encoding.UTF8.GetString(before[3]).Replace("IpAddress=192.168.1.69", "IpAddress=192.168.1.70"), text);
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
        // a timestamped backup of the old file
        var bak = Assert.Single(Directory.GetFiles(dirs[3], "config.ini" + GameFolderService.BackupTag + "*"));
        Assert.Contains("20261204-110000", bak);
        Assert.Equal(before[3], File.ReadAllBytes(bak));
        Assert.Equal("[config]\r\nIpAddress=10.245.0.71\r\nServer=127.0.0.1:28080\r\n", File.ReadAllText(Path.Combine(dirs[3], "lmnfig.ini")));   // the LM file is untouched

        // a second run has nothing left to do
        Assert.Null(CabIpAutoFix.Run(svc, new[] { "10.245.0.71" }, present).Line);
    }

    [Fact]
    public void Run_leaves_a_running_cab_alone_and_says_it_moves_when_the_game_closes()
    {
        var dirs = new[] { MakeCab("r1", "10.0.0.5", "10.0.0.9", 1), MakeCab("r2", "10.0.0.5", "10.0.0.9", 2) };
        var running = new Running();
        var svc = new GameFolderService(Path.Combine(_root, "data"), running, new LogFeed());
        svc.Add(dirs[0], "Cab 1"); svc.Add(dirs[1], "Cab 2");
        running.Folders.Add(dirs[1]);
        var before = File.ReadAllBytes(Path.Combine(dirs[1], "config.ini"));
        var r = CabIpAutoFix.Run(svc, Array.Empty<string>(), new[] { P("10.0.0.5"), P("10.0.0.6") });
        Assert.Empty(r.Moved);
        Assert.Equal("Cab 2 shares an address with Cab 1. It gets its own address as soon as its game is closed.", r.Line);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(dirs[1], "config.ini")));
    }

    [Fact]
    public void Run_with_one_folder_changes_nothing()
    {
        var d = MakeCab("solo", "192.168.1.5", "192.168.1.5", 1);
        var svc = new GameFolderService(Path.Combine(_root, "data"), new Running(), new LogFeed());
        svc.Add(d, "Cab 1");
        var before = File.ReadAllBytes(Path.Combine(d, "config.ini"));
        Assert.Null(CabIpAutoFix.Run(svc, Array.Empty<string>(), new[] { P("192.168.1.5") }).Line);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(d, "config.ini")));
    }

    [Fact]
    public void Run_moves_a_single_cabs_Radmin_cab_and_LM_address_to_the_real_LAN_address_and_logs_a_plain_line()
    {
        // The copied install: config.ini and lmnfig.ini both hold a Radmin address, and the Radmin adapter is on this PC.
        var dir = MakeCab("Radmin", "26.88.4.7", "26.88.4.7", 1);
        var svc = new GameFolderService(Path.Combine(_root, "data-radmin"), new Running(), new LogFeed(), () => new DateTime(2026, 12, 9, 12, 0, 0, 5));
        svc.Add(dir, "Radmin");
        var info = new List<string>();
        var r = CabIpAutoFix.Run(svc, new[] { "26.88.4.7" }, new[] { P("26.88.4.7", 8), P("192.168.1.20") }, info.Add);
        var moved = Assert.Single(r.Moved);
        Assert.Equal("vpn", moved.Why);
        Assert.Equal("192.168.1.20", moved.To);
        Assert.Contains("IpAddress=192.168.1.20", File.ReadAllText(Path.Combine(dir, "config.ini")));
        Assert.Contains("IpAddress=192.168.1.20", File.ReadAllText(Path.Combine(dir, "lmnfig.ini")));
        Assert.DoesNotContain("26.", File.ReadAllText(Path.Combine(dir, "config.ini")).Replace("serial=", ""));
        Assert.Equal("Radmin was set to a VPN address (Radmin, Hamachi or similar), so it was moved to 192.168.1.20.", r.Line);
        var logged = Assert.Single(info);
        Assert.Contains("VPN address", logged);
        Assert.DoesNotContain("26.88", logged);   // the log line names no address
        Assert.DoesNotContain("192.168", logged);
        Assert.Single(Directory.GetFiles(dir, "config.ini" + GameFolderService.BackupTag + "*"));
    }

    [Fact]
    public void A_VPN_address_is_moved_only_when_this_PC_has_an_ordinary_one_and_a_LAN_alias_is_never_touched()
    {
        // only VPN addresses on this PC: nothing better exists, so the cab is left as it is
        Assert.Empty(CabIpRepair.Plan(new[] { Cab("A", "26.88.4.7", 1) }, Array.Empty<string>(), new[] { P("26.88.4.7", 8) }).Moves);
        // a deliberate per-cab LAN alias that is not on this PC yet stays (Multi-cab IPs adds it); the VPN cab moves to a real address
        var cabs = new[] { Cab("A", "192.168.1.20", 1), Cab("B", "172.16.4.9", 2), Cab("C", "100.101.2.3", 3) };
        var plan = CabIpRepair.Plan(cabs, Array.Empty<string>(), new[] { P("192.168.1.20"), P("192.168.1.21"), P("100.101.2.3", 10) });
        var m = Assert.Single(plan.Moves);
        Assert.Equal("C", m.Name); Assert.Equal("vpn", m.Why); Assert.Equal("192.168.1.21", m.To);
        // Hamachi (25/8) and the last Tailscale address count, the first address past it does not
        Assert.Equal("vpn", CabIpRepair.Plan(new[] { Cab("H", "25.4.5.6", 1) }, Array.Empty<string>(), new[] { P("192.168.1.20"), P("25.4.5.6", 8) }).Moves.Single().Why);
        Assert.Empty(CabIpRepair.Plan(new[] { Cab("T", "100.128.0.1", 1) }, Array.Empty<string>(), new[] { P("100.128.0.1"), P("192.168.1.20") }).Moves);
    }

    [Fact]
    public void The_present_list_leaves_VPN_addresses_out_while_a_real_one_exists()
    {
        var radmin = new Exvs2.CardServer.Local.Lm.LmLanCandidate("Radmin VPN", System.Net.IPAddress.Parse("26.88.4.7"), 8, false, true, false, 0, "Famatech Radmin VPN Ethernet Adapter");
        var zt = new Exvs2.CardServer.Local.Lm.LmLanCandidate("ZeroTier One [abcd]", System.Net.IPAddress.Parse("10.147.17.5"), 24, false, true, false, 1, "ZeroTier Virtual Port");
        var present = CabIpRepair.PresentFrom(new[] { radmin, zt, Eth() });
        Assert.Equal(new[] { "192.168.1.245", "10.147.17.5" }, present.Select(x => x.Ip));   // Radmin's 26.x is gone; ZeroTier (any range) keeps the older rule: listed after the real adapter
        // a PC with only a VPN keeps it (the message about it is shown elsewhere)
        Assert.Single(CabIpRepair.PresentFrom(new[] { radmin }));
    }

    static Exvs2.CardServer.Local.Lm.LmLanCandidate Eth() => new("Ethernet", System.Net.IPAddress.Parse("192.168.1.245"), 24, true, true, false, 0);
}
