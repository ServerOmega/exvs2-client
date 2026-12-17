using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Net;
using Xunit;

namespace Exvs2.CardServer.Tests;

public class CardIdentityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cardid-" + Guid.NewGuid().ToString("N"));
    public CardIdentityTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public void Generated_cards_have_the_game_format_and_differ()
    {
        var seen = new HashSet<string>();
        for (var i = 0; i < 200; i++)
        {
            var c = CardIdentity.Generate();
            Assert.Matches("^[1-9][0-9]{19}$", c.AccessCode);
            Assert.Matches("^[0-9A-F]{32}$", c.ChipId);
            Assert.True(c.Valid);
            Assert.True(seen.Add(c.AccessCode));
        }
    }

    [Fact]
    public void Generate_skips_taken_cards_and_gives_up_after_50()
    {
        var n = 0;
        var c = CardIdentity.Generate(_ => ++n < 3);
        Assert.Equal(3, n);
        Assert.True(c.Valid);
        Assert.Throws<GameFolderException>(() => CardIdentity.Generate(_ => true));
    }

    [Fact]
    public void Masked_and_ToString_show_only_the_last_4()
    {
        var c = new CardIdentity("12345678901234567890", "ABCDEF0123456789ABCDEF0123456789");
        Assert.Equal("•••• 7890", c.Masked);
        Assert.DoesNotContain("1234567890123", c.ToString());
        Assert.DoesNotContain("ABCDEF", c.ToString());
    }

    [Fact]
    public void Card_ini_round_trip_and_same_card_rules()
    {
        var c = CardIdentity.Generate();
        c.WriteFolder(_root);
        var text = File.ReadAllText(Path.Combine(_root, "card.ini"));
        Assert.StartsWith("[card]\r\naccessCode=", text);
        Assert.Equal(82, text.Length);   // same size as the cabs' card.ini on the user's PC
        var back = CardIdentity.ReadFolder(_root)!;
        Assert.Equal(c.AccessCode, back.AccessCode); Assert.Equal(c.ChipId, back.ChipId);
        Assert.True(c.SameCard(new CardIdentity(c.AccessCode.ToLowerInvariant(), "00000000000000000000000000000000")));
        Assert.True(c.SameCard(new CardIdentity("11111111111111111111", c.ChipId.ToLowerInvariant())));
        Assert.Throws<GameFolderException>(() => new CardIdentity("12", "34").WriteFolder(_root));
    }
}

public class CardSwapperTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cardswap-" + Guid.NewGuid().ToString("N"));
    private readonly List<GameFolderEntry> _folders = new();
    private readonly Busy _busy = new();
    public CardSwapperTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }
    private sealed class Busy : ICabRunningCheck { public HashSet<string> Running = new(); public string? RunningIn(string f) => Running.Contains(CabRunningCheck.Norm(f)) ? "the game is running from this folder; close it first" : null; }

    private CardIdentity Cab(string name, CardIdentity? card = null)
    {
        var p = Path.Combine(_root, name); Directory.CreateDirectory(p);
        card ??= CardIdentity.Generate(); card.WriteFolder(p);
        _folders.Add(new GameFolderEntry { Id = name.ToLowerInvariant(), Name = name, Path = p });
        return card;
    }
    private CardSwapper Svc(Func<CardIdentity, bool>? onServer = null) => new(Path.Combine(_root, "data"), () => _folders, _busy, onServer, () => new DateTime(2026, 11, 21, 3, 0, 0).AddMilliseconds(Interlocked.Increment(ref _tick)));
    private int _tick;

    [Fact]
    public void Swap_assigns_the_client_card_and_undo_puts_the_old_assignment_back_without_writing_card_ini()
    {
        var a = Cab("CabA"); Cab("CabB");
        var before = File.ReadAllText(Path.Combine(_folders[0].Path, "card.ini"));
        var svc = Svc();
        // Seed a Client card from the folder identity so there is something to undo to (the file itself is not used).
        new CabCardStore(Path.Combine(_root, "data")).Assign(_folders[0].Id, a);
        var (v, newCard) = svc.AddRandom("Spare");
        var r = svc.Swap("caba", v.Id);
        Assert.Null(r.Backup);
        Assert.Equal(before, File.ReadAllText(Path.Combine(_folders[0].Path, "card.ini")));
        Assert.Equal(newCard.Masked, svc.Cabs().First().Masked);
        Assert.True(CardIdentity.ReadFolder(_folders[0].Path)!.SameCard(a));
        Assert.Contains(svc.List(), s => s.Masked == a.Masked && s.Label.Contains("before swap"));
        Assert.True(svc.Cabs().First().CanUndo);
        svc.Undo("caba");
        Assert.Equal(before, File.ReadAllText(Path.Combine(_folders[0].Path, "card.ini")));
        Assert.Equal(a.Masked, svc.Cabs().First().Masked);
    }

    [Fact]
    public void Swap_is_refused_while_the_cab_runs_and_for_a_card_in_another_cab()
    {
        Cab("CabA"); var b = Cab("CabB");
        var svc = Svc();
        var vb = svc.AddCurrent("cabb", null);
        var ex = Assert.Throws<GameFolderException>(() => svc.Swap("caba", vb.Id));
        Assert.Contains("already in CabB", ex.Message);
        var (vr, _) = svc.AddRandom(null);
        _busy.Running.Add(CabRunningCheck.Norm(_folders[0].Path));
        var before = File.ReadAllText(Path.Combine(_folders[0].Path, "card.ini"));
        var live = svc.Swap("caba", vr.Id);   // [2026-12-05] running cab: allowed, used at its next card read
        Assert.Contains("The new card is used the next time the cab reads a card.", live.Message);
        Assert.Contains("The new card is used the next time the cab reads a card.", svc.Undo("caba").Message);
        Assert.Equal(before, File.ReadAllText(Path.Combine(_folders[0].Path, "card.ini")));
        Assert.Empty(Directory.EnumerateFiles(_folders[0].Path, "card.ini.bak-swap-*"));
        Assert.True(CardIdentity.ReadFolder(_folders[1].Path)!.SameCard(b));
    }

    [Fact]
    public void Random_cards_are_unique_against_cabs_list_and_server()
    {
        var a = Cab("CabA");
        var serverHits = 0;
        var svc = Svc(c => ++serverHits <= 2);   // the server "has" the first two candidates
        var (_, card) = svc.AddRandom("x");
        Assert.True(serverHits >= 3);
        Assert.False(card.SameCard(a));
        Assert.True(svc.Taken(a));
        Assert.True(svc.Taken(card));
    }

    [Fact]
    public void Remove_only_edits_the_list_and_rename_cleans_labels()
    {
        var a = Cab("CabA");
        var svc = Svc();
        var v = svc.AddCurrent("caba", "  Main\u0007 card  ");
        Assert.Equal("Main card", v.Label);
        svc.Rename(v.Id, "Ranked");
        Assert.Equal("Ranked", svc.List().Single().Label);
        svc.Remove(v.Id);
        Assert.Empty(svc.List());
        Assert.True(CardIdentity.ReadFolder(_folders[0].Path)!.SameCard(a));   // the cab still has it
    }

    [Fact]
    public void Removed_cab_cards_are_detected_and_forgetting_them_does_not_touch_cab_files()
    {
        Assert.Equal("EXVS2IB_V29_P5", CardSwapper.FolderHintFromLabel("EXVS2IB_V29_P5 card"));
        Assert.Equal("CabA", CardSwapper.FolderHintFromLabel("CabA card (before swap)"));
        Assert.Null(CardSwapper.FolderHintFromLabel("New card 1234"));
        Assert.Null(CardSwapper.FolderHintFromLabel("Ranked"));

        var a = Cab("CabA");
        var p5 = Cab("EXVS2IB_V29_P5");
        var svc = Svc();
        var keep = svc.AddCurrent("caba", null);
        var gone = svc.AddCurrent("exvs2ib_v29_p5", null);
        var (rand, _) = svc.AddRandom(null);
        var aIni = File.ReadAllText(Path.Combine(_folders[0].Path, "card.ini"));
        var p5Ini = File.ReadAllText(Path.Combine(_folders[1].Path, "card.ini"));
        _folders.RemoveAll(f => f.Name == "EXVS2IB_V29_P5");

        Assert.False(CardSwapper.IsFromRemovedCab(keep.Label, "CabA", _folders));
        Assert.True(CardSwapper.IsFromRemovedCab(gone.Label, null, _folders));
        Assert.False(CardSwapper.IsFromRemovedCab(rand.Label, null, _folders));

        Assert.Equal(1, svc.RemoveFromRemovedCabs());
        Assert.DoesNotContain(svc.List(), s => s.Label == gone.Label);
        Assert.Contains(svc.List(), s => s.Label == keep.Label);
        Assert.Contains(svc.List(), s => s.Label == rand.Label);
        Assert.Equal(aIni, File.ReadAllText(Path.Combine(_root, "CabA", "card.ini")));
        Assert.Equal(p5Ini, File.ReadAllText(Path.Combine(_root, "EXVS2IB_V29_P5", "card.ini")));

        // put it back on the list, then forget just that row
        _folders.Add(new GameFolderEntry { Id = "exvs2ib_v29_p5", Name = "EXVS2IB_V29_P5", Path = Path.Combine(_root, "EXVS2IB_V29_P5") });
        gone = svc.AddCurrent("exvs2ib_v29_p5", null);
        _folders.RemoveAll(f => f.Name == "EXVS2IB_V29_P5");
        Assert.Equal(1, svc.RemoveFromSignInList(gone.Masked, gone.Label));
        Assert.DoesNotContain(svc.List(), s => s.Masked == gone.Masked && s.Label == gone.Label);
        Assert.Equal(p5Ini, File.ReadAllText(Path.Combine(_root, "EXVS2IB_V29_P5", "card.ini")));
    }

    [Fact]
    public void Views_never_carry_the_secrets()
    {
        var a = Cab("CabA");
        var svc = Svc();
        svc.AddCurrent("caba", null); var (_, r) = svc.AddRandom(null);
        var json = JsonSerializer.Serialize(new { cards = svc.List(), cabs = svc.Cabs() });
        foreach (var secret in new[] { a.AccessCode, a.ChipId, r.AccessCode, r.ChipId })
        {
            Assert.DoesNotContain(secret, json);
            Assert.DoesNotContain(secret[..12], json);
        }
        Assert.Contains(a.Masked, json.Replace("\\u2022", "•"));
    }

    [Fact]
    public void Undo_refuses_a_card_that_is_now_in_another_cab()
    {
        var a = Cab("CabA"); Cab("CabB");
        var svc = Svc();
        var (v, _) = svc.AddRandom(null);
        svc.Swap("caba", v.Id);
        var saved = svc.List().First(s => s.Masked == a.Masked);
        svc.Swap("cabb", saved.Id);                        // CabA's old card went to CabB
        Assert.Throws<GameFolderException>(() => svc.Undo("caba"));
    }
}

public class NewCabSlotsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "slots-" + Guid.NewGuid().ToString("N"));
    public NewCabSlotsTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    [Fact]
    public void Next_free_folder_ip_and_seat()
    {
        var main = Path.Combine(_root, "EXVS2IB_V29");
        Directory.CreateDirectory(main);
        Directory.CreateDirectory(Path.Combine(_root, "EXVS2IB_V29_P2"));
        File.WriteAllText(Path.Combine(_root, "EXVS2IB_V29_P2", "x"), "used");
        Directory.CreateDirectory(Path.Combine(_root, "EXVS2IB_V29_P3"));                 // empty: usable
        var listed = new[] { Path.Combine(_root, "EXVS2IB_V29_P4") };
        var p = NewCabSlots.Paths(main, listed, 2);
        Assert.Equal(new[] { "EXVS2IB_V29_P3", "EXVS2IB_V29_P5" }, p.Select(Path.GetFileName));
        Assert.Equal(new[] { "EXVS2IB_V29_P5" }, NewCabSlots.Paths(Path.Combine(_root, "EXVS2IB_V29_P4"), listed.Append(Path.Combine(_root, "EXVS2IB_V29_P3")), 1).Select(Path.GetFileName));
        Assert.Equal(new[] { "192.168.1.70", "192.168.1.74" }, NewCabSlots.Ips("192.168.1.69", new[] { "192.168.1.71", "192.168.1.72", "192.168.1.73", null }, 2));
        Assert.Equal(new[] { "10.0.0.2" }, NewCabSlots.Ips("10.0.0.253", Array.Empty<string>(), 1));   // skips .254/.255/.0/.1
        Assert.Empty(NewCabSlots.Ips("not-an-ip", Array.Empty<string>(), 1));
        Assert.Equal(new[] { 2, 5 }, NewCabSlots.Seats(new int?[] { 1, 3, 4, null }, 2));
    }

    [Fact]
    public void A_creating_leftover_does_not_steal_the_next_Pn_name()
    {
        var main = Path.Combine(_root, "EXVS2IB_V29");
        Directory.CreateDirectory(main);
        Directory.CreateDirectory(Path.Combine(_root, "EXVS2IB_V29_P2"));
        File.WriteAllText(Path.Combine(_root, "EXVS2IB_V29_P2", "x"), "used");
        Directory.CreateDirectory(Path.Combine(_root, "EXVS2IB_V29_P5.creating"));
        File.WriteAllText(Path.Combine(_root, "EXVS2IB_V29_P5.creating", "stuck.pem"), "x");
        var listed = new[] { main, Path.Combine(_root, "EXVS2IB_V29_P2") };
        Assert.Equal(new[] { "EXVS2IB_V29_P3", "EXVS2IB_V29_P4", "EXVS2IB_V29_P5" }, NewCabSlots.Paths(main, listed, 3).Select(Path.GetFileName));
    }

    [Fact]
    public void Existing_siblings_find_nonempty_Pn_folders_and_mark_which_are_listed()
    {
        var main = Path.Combine(_root, "EXVS2IB_V29");
        Directory.CreateDirectory(main); File.WriteAllText(Path.Combine(main, "vsac29_Release.exe"), "x");
        Directory.CreateDirectory(Path.Combine(_root, "EXVS2IB_V29_P2")); File.WriteAllText(Path.Combine(_root, "EXVS2IB_V29_P2", "x"), "used");
        Directory.CreateDirectory(Path.Combine(_root, "EXVS2IB_V29_P3")); File.WriteAllText(Path.Combine(_root, "EXVS2IB_V29_P3", "x"), "used");
        Directory.CreateDirectory(Path.Combine(_root, "EXVS2IB_V29_P4")); // empty: ignored
        var listed = new[] { main };
        var fromMain = NewCabSlots.ExistingSiblings(main, listed);
        Assert.Equal(new[] { "EXVS2IB_V29", "EXVS2IB_V29_P2", "EXVS2IB_V29_P3" }, fromMain.Select(x => x.Name));
        Assert.True(fromMain[0].Listed);
        Assert.False(fromMain[1].Listed);
        Assert.False(fromMain[2].Listed);
        // starting from _P2 still finds the base folder and the other siblings
        var fromP2 = NewCabSlots.ExistingSiblings(Path.Combine(_root, "EXVS2IB_V29_P2"), listed);
        Assert.Equal(fromMain.Select(x => x.Name), fromP2.Select(x => x.Name));
        Assert.Empty(NewCabSlots.ExistingSiblings(Path.Combine(_root, "nope"), listed));
    }
}

public class MultiCabIpsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "netip-" + Guid.NewGuid().ToString("N"));
    public MultiCabIpsTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    /// <summary>Fake PowerShell: Run answers the adapter read; RunElevated records the script and writes a canned result.</summary>
    private sealed class FakePs : IPowerShell
    {
        public string AdaptersJson = "";
        public Func<string, string>? Elevated;   // script text -> result json
        public bool Cancel;
        public List<string> Scripts = new();
        public PsResult Run(string script, TimeSpan timeout) => new(0, AdaptersJson);
        public PsResult RunElevated(string scriptFile, string resultFile, TimeSpan timeout)
        {
            var s = File.ReadAllText(scriptFile); Scripts.Add(s);
            if (Cancel) return new(1, "", Cancelled: true);
            var r = Elevated?.Invoke(s) ?? "{}"; File.WriteAllText(resultFile, r); return new(0, r);
        }
    }

    private static NicInfo Eth(bool dhcp = false, params (string ip, bool skip)[] addrs) => new()
    {
        Index = 12, Alias = "Ethernet", Guid = "{ABC}", Dhcp = dhcp, Gateway = new() { "192.168.1.254" }, Dns = new() { "192.168.1.254" },
        Addresses = addrs.Select(a => new NicAddress { Ip = a.ip, Prefix = 24, SkipAsSource = a.skip, Origin = dhcp ? "Dhcp" : "Manual", State = "Preferred" }).ToList(),
        Persistent = addrs.Select(a => a.ip).ToList(),
    };
    private static readonly List<CabIpNeed> Needs = new()
    {
        new("EXVS2IB_V29", "192.168.1.69", 1, "cab"), new("EXVS2IB_V29_P2", "192.168.1.73", 2, "cab"),
        new("EXVS2IB_V29_P5", "192.168.1.74", 5, "cab"), new("EXVS2IB_V29, EXVS2IB_V29_P2", "192.168.1.245", null, "lm"),
    };

    [Fact]
    public void Plan_adds_only_missing_addresses_and_never_lists_user_ones()
    {
        var nic = Eth(false, ("192.168.1.69", false), ("192.168.1.73", false), ("192.168.1.245", false));
        var p = MultiCabIps.Plan(Needs, new[] { nic }, new MultiCabState());
        Assert.Empty(p.Problems);
        Assert.Equal(new[] { "192.168.1.74" }, p.ToAdd);
        Assert.Equal("Ethernet", p.Adapter);
        Assert.Equal("present", p.Rows.First(r => r.Ip == "192.168.1.69").State);
        Assert.Equal("missing", p.Rows.First(r => r.Ip == "192.168.1.74").State);
        // SkipAsSource fix: keep .69 (cab 1) for normal traffic, offer .73 and .245
        Assert.Equal(new[] { "192.168.1.73", "192.168.1.245" }, p.SkipFixCandidates);
    }

    [Fact]
    public void Plan_refuses_dhcp_unless_experimental_convert_and_flags_shared_cab_ips_and_bad_values()
    {
        var nic = Eth(true, ("192.168.1.69", false));
        Assert.Contains(MultiCabIps.Plan(Needs, new[] { nic }, new MultiCabState()).Problems, x => x.Contains("DHCP"));
        var conv = MultiCabIps.Plan(Needs, new[] { nic }, new MultiCabState(), convertDhcp: true);
        Assert.Empty(conv.Problems); Assert.Contains(conv.Notes, x => x.StartsWith("Experimental"));
        var dup = MultiCabIps.Plan(new List<CabIpNeed> { new("A", "192.168.1.69", 1, "cab"), new("B", "192.168.1.69", 2, "cab") }, new[] { Eth(false, ("192.168.1.69", false)) }, new MultiCabState());
        Assert.Empty(dup.Problems);   // [2026-12-04] a shared cab IP never blocks: the Client moves the later cab by itself (CabIpRepairTests)
        Assert.Empty(dup.ToAdd);
        var evil = MultiCabIps.Plan(new List<CabIpNeed> { new("A", "192.168.1.80'; Remove-Item C:\\ -Recurse; '", 1, "cab") }, new[] { Eth(false, ("192.168.1.69", false)) }, new MultiCabState());
        Assert.Empty(evil.ToAdd); Assert.Equal("bad", evil.Rows.Single().State);
        var away = MultiCabIps.Plan(new List<CabIpNeed> { new("A", "10.9.9.9", 1, "cab") }, new[] { Eth(false, ("192.168.1.69", false)) }, new MultiCabState());
        Assert.True(away.SingleCab);
        Assert.False(away.CanTurnOn);
        Assert.DoesNotContain(away.Problems, x => x.Contains("No network adapter"));
        Assert.Contains(MultiCabIps.SingleCabNote, away.Notes);

        var twoAway = MultiCabIps.Plan(new List<CabIpNeed> { new("A", "10.9.9.9", 1, "cab"), new("B", "10.9.9.10", 2, "cab") }, new[] { Eth(false, ("192.168.1.69", false)) }, new MultiCabState());
        Assert.False(twoAway.SingleCab);
        Assert.Contains(twoAway.Problems, x => x.Contains("No network adapter"));
    }

    [Fact]
    public void A_single_cab_on_loopback_does_not_offer_turn_on_and_says_nothing_is_needed_here()
    {
        var p = MultiCabIps.Plan(
            new List<CabIpNeed> { new("Test", "127.0.0.3", 1, "cab"), new("Test", "127.0.0.2", null, "lm") },
            new[] { Eth(false, ("192.168.1.245", false)) },
            new MultiCabState());
        Assert.True(p.SingleCab);
        Assert.False(p.CanTurnOn);
        Assert.Empty(p.Problems);
        Assert.Equal(new[] { MultiCabIps.SingleCabNote }, p.Notes);
        Assert.All(p.Rows, r => Assert.NotEqual("bad", r.State));
        Assert.DoesNotContain(p.Rows, r => (r.Note ?? "").Contains("No adapter", StringComparison.Ordinal));
    }

    [Fact]
    public void On_script_uses_active_store_skip_as_source_and_duplicate_checks()
    {
        var nic = Eth(false, ("192.168.1.69", false), ("192.168.1.73", false));
        var p = MultiCabIps.Plan(Needs, new[] { nic }, new MultiCabState());
        var s = MultiCabIps.OnScript(p, fixSkip: false, convertDhcp: false, nic, @"C:\data\r.json", @"C:\data\restore.ps1");
        Assert.Contains("New-NetIPAddress -InterfaceIndex 12 -IPAddress '192.168.1.74' -PrefixLength 24 -SkipAsSource $true -PolicyStore ActiveStore", s);
        Assert.Contains("New-NetIPAddress -InterfaceIndex 12 -IPAddress '192.168.1.245'", s);
        Assert.Contains("$ping.Send('192.168.1.74', 700)", s);
        Assert.Contains("'Duplicate'", s);
        Assert.DoesNotContain("-IPAddress '192.168.1.69'", s);   // user's own address is never touched
        Assert.DoesNotContain("Set-NetIPAddress", s);            // fix off by default
        Assert.DoesNotContain("Dhcp Disabled", s);
        var withFix = MultiCabIps.OnScript(p, fixSkip: true, convertDhcp: false, nic, @"C:\r.json", @"C:\x.ps1");
        Assert.Contains("Set-NetIPAddress -InterfaceIndex 12 -IPAddress '192.168.1.73' -SkipAsSource $true", withFix);
    }

    [Fact]
    public void Turn_on_saves_a_snapshot_and_off_removes_only_what_on_added()
    {
        var ps = new FakePs { AdaptersJson = JsonSerializer.Serialize(new[] { Eth(false, ("192.168.1.69", false), ("192.168.1.73", false)) }, new JsonSerializerOptions(JsonSerializerDefaults.Web)) };
        ps.Elevated = s => s.Contains("New-NetIPAddress") ? "{\"added\":[\"192.168.1.74\",\"192.168.1.245\"],\"skipped\":[],\"fixed\":[],\"errors\":[],\"dhcpConverted\":false}" : "{\"removed\":[\"192.168.1.74\",\"192.168.1.245\"],\"kept\":[],\"errors\":[]}";
        var svc = new MultiCabIps(_root, ps);
        var on = svc.TurnOn(Needs, fixSkip: false, convertDhcp: false);
        Assert.True(on.Ok, on.Message);
        var st = svc.LoadState();
        Assert.True(st.On); Assert.Equal("{ABC}", st.AdapterGuid); Assert.Equal(new[] { "192.168.1.74", "192.168.1.245" }, st.Added);
        Assert.NotNull(st.Snapshot); Assert.Equal(2, st.Snapshot!.Addresses.Count);
        var off = svc.TurnOff();
        Assert.True(off.Ok, off.Message);
        var offScript = ps.Scripts.Last();
        Assert.Contains("Remove-NetIPAddress -InterfaceIndex 12 -IPAddress '192.168.1.74' -PolicyStore ActiveStore", offScript);
        Assert.Contains("-PolicyStore PersistentStore", offScript);   // never removes one that became permanent
        Assert.DoesNotContain("'192.168.1.69'", offScript); Assert.DoesNotContain("'192.168.1.73'", offScript);
        Assert.False(svc.LoadState().On);
    }

    [Fact]
    public void Cancelled_uac_changes_nothing_and_a_restart_reads_as_off()
    {
        var ps = new FakePs { AdaptersJson = JsonSerializer.Serialize(new[] { Eth(false, ("192.168.1.69", false)) }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Cancel = true };
        var svc = new MultiCabIps(_root, ps);
        var r = svc.TurnOn(Needs, false, false);
        Assert.True(r.Cancelled);
        Assert.Equal(MultiCabIps.AdminDeclinedMessage, r.Message);
        Assert.False(svc.LoadState().On);
        // state says On with an added address that is no longer on the adapter (the PC restarted)
        File.WriteAllText(Path.Combine(_root, MultiCabIps.StateFile), JsonSerializer.Serialize(new MultiCabState { On = true, Added = new() { "192.168.1.74" }, AdapterIndex = 12 }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var st = svc.GetStatus();
        Assert.False(st.On); Assert.Contains("restarted", st.Note);
    }

    [Fact]
    public void Cancelled_uac_on_off_leaves_the_switch_on()
    {
        var ps = new FakePs { AdaptersJson = JsonSerializer.Serialize(new[] { Eth(false, ("192.168.1.69", false)) }, new JsonSerializerOptions(JsonSerializerDefaults.Web)), Cancel = true };
        var svc = new MultiCabIps(_root, ps);
        File.WriteAllText(Path.Combine(_root, MultiCabIps.StateFile), JsonSerializer.Serialize(new MultiCabState { On = true, Added = new() { "192.168.1.74" }, AdapterIndex = 12 }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var r = svc.TurnOff();
        Assert.True(r.Cancelled);
        Assert.Equal(MultiCabIps.AdminDeclinedMessage, r.Message);
        Assert.True(svc.LoadState().On);
    }

    [Fact]
    public void Adapter_json_parses_as_array_or_single_object_and_results_only_trust_ipv4()
    {
        var one = "{\"index\":3,\"alias\":\"Ethernet\",\"guid\":\"{G}\",\"dhcp\":false,\"virtual\":false,\"gateway\":[\"192.168.1.254\"],\"dns\":[],\"addresses\":[{\"ip\":\"192.168.1.69\",\"prefix\":24,\"skipAsSource\":false,\"origin\":\"Manual\",\"state\":\"Preferred\"}],\"persistent\":[\"192.168.1.69\"]}";
        Assert.Single(MultiCabIps.ParseAdapters(one));
        Assert.Equal(2, MultiCabIps.ParseAdapters("[" + one + "," + one + "]").Count);
        Assert.Empty(MultiCabIps.ParseAdapters(""));
        var (added, _, _, errors, _) = MultiCabIps.ParseResult("{\"added\":[\"192.168.1.74\",\"x; rm\"],\"errors\":[]}");
        Assert.Equal(new[] { "192.168.1.74" }, added); Assert.Empty(errors);
        Assert.NotEmpty(MultiCabIps.ParseResult("garbage").Errors);
    }

    [Fact]
    public void Dhcp_convert_script_registers_the_startup_restore_and_restore_turns_dhcp_back_on()
    {
        var nic = Eth(true, ("192.168.1.50", false));
        var p = MultiCabIps.Plan(new List<CabIpNeed> { new("A", "192.168.1.70", 1, "cab") }, new[] { nic }, new MultiCabState(), convertDhcp: true);
        var s = MultiCabIps.OnScript(p, false, true, nic, @"C:\r.json", @"C:\d\restore-dhcp.ps1");
        Assert.Contains("/SC ONSTART", s); Assert.Contains("Set-NetIPInterface -InterfaceIndex 12 -Dhcp Disabled", s);
        Assert.Contains("-IPAddress '192.168.1.50' -PrefixLength 24 -DefaultGateway '192.168.1.254'", s);
        Assert.True(s.IndexOf("/SC ONSTART", StringComparison.Ordinal) < s.IndexOf("Dhcp Disabled", StringComparison.Ordinal));   // restore task first
        var restore = MultiCabIps.RestoreScript(new MultiCabState { AdapterGuid = "{ABC}", AdapterIndex = 12, Snapshot = nic, DhcpConverted = true });
        Assert.Contains("-Dhcp Enabled", restore); Assert.Contains("-ResetServerAddresses", restore); Assert.Contains("/Delete /TN", restore);
    }

    [Fact]
    public void Persist_on_script_writes_persistent_store_then_active_store_and_off_removes_both()
    {
        var nic = Eth(false, ("192.168.1.69", false));
        var p = MultiCabIps.Plan(new List<CabIpNeed> { new("A", "192.168.1.74", 1, "cab"), new("LM", "192.168.1.245", null, "lm") }, new[] { nic }, new MultiCabState());
        var on = MultiCabIps.OnScript(p, fixSkip: true, convertDhcp: false, nic, @"C:\r.json", @"C:\x.ps1", persist: true);
        var persistAt = on.IndexOf("New-NetIPAddress -InterfaceIndex 12 -IPAddress '192.168.1.74' -PrefixLength 24 -SkipAsSource $true -PolicyStore PersistentStore", StringComparison.Ordinal);
        var activeAt = on.IndexOf("New-NetIPAddress -InterfaceIndex 12 -IPAddress '192.168.1.74' -PrefixLength 24 -SkipAsSource $true -PolicyStore ActiveStore", StringComparison.Ordinal);
        Assert.True(persistAt >= 0, on);
        Assert.True(activeAt >= 0, on);
        Assert.True(persistAt < activeAt);
        var off = MultiCabIps.OffScript(new MultiCabState { AdapterIndex = 12, Added = new() { "192.168.1.74", "192.168.1.245" }, Persist = true }, @"C:\r.json", @"C:\x.ps1");
        Assert.Contains("Remove-NetIPAddress -InterfaceIndex 12 -IPAddress '192.168.1.74' -PolicyStore PersistentStore", off);
        Assert.Contains("Remove-NetIPAddress -InterfaceIndex 12 -IPAddress '192.168.1.74' -PolicyStore ActiveStore", off);
        var tempOff = MultiCabIps.OffScript(new MultiCabState { AdapterIndex = 12, Added = new() { "192.168.1.74" }, Persist = false }, @"C:\r.json", @"C:\x.ps1");
        Assert.DoesNotContain("Remove-NetIPAddress -InterfaceIndex 12 -IPAddress '192.168.1.74' -PolicyStore PersistentStore", tempOff);
    }

    [Fact]
    public void Dhcp_convert_and_off_never_run_restore_script_from_user_data_folder()
    {
        var nic = Eth(true, ("192.168.1.50", false));
        var ps = new FakePs { AdaptersJson = JsonSerializer.Serialize(new[] { nic }, new JsonSerializerOptions(JsonSerializerDefaults.Web)) };
        ps.Elevated = s => s.Contains("New-NetIPAddress")
            ? "{\"added\":[\"192.168.1.70\"],\"skipped\":[],\"fixed\":[],\"errors\":[],\"dhcpConverted\":true}"
            : "{\"removed\":[\"192.168.1.70\"],\"kept\":[],\"errors\":[]}";
        var svc = new MultiCabIps(_root, ps);
        var on = svc.TurnOn(new List<CabIpNeed> { new("A", "192.168.1.70", 1, "cab") }, fixSkip: false, convertDhcp: true);
        Assert.True(on.Ok, on.Message);

        // restore-dhcp.ps1 must never be created in the user-writable Client data folder
        Assert.False(File.Exists(Path.Combine(_root, "netip", "restore-dhcp.ps1")));
        var onScript = ps.Scripts[0];
        var taskLine = onScript.Split('\n').First(l => l.Contains("schtasks.exe /Create"));
        Assert.DoesNotContain(_root, taskLine);
        Assert.Contains("$env:ProgramData", onScript);
        Assert.Contains("SetAccessRuleProtection($true, $false)", onScript);
        Assert.Contains("S-1-5-18", onScript);
        Assert.Contains("S-1-5-32-544", onScript);
        Assert.Contains("ReparsePoint", onScript);
        Assert.Contains("/TR $tr", taskLine);

        // TurnOff must also never create or invoke restore-dhcp.ps1 in the user-writable data folder
        var off = svc.TurnOff();
        Assert.True(off.Ok, off.Message);
        Assert.False(File.Exists(Path.Combine(_root, "netip", "restore-dhcp.ps1")));
        var offScript = ps.Scripts[1];
        Assert.DoesNotContain(Path.Combine(_root, "netip", "restore-dhcp.ps1"), offScript);
        Assert.Contains("-Dhcp Enabled", offScript);
        Assert.Contains("/Delete /TN", offScript);
    }

    [Fact]
    public void Elevated_arguments_verify_script_sha256_and_reject_reparse_points()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes("Write-Output 'ok'");
        var sha = WindowsPowerShell.Sha256Hex(bytes);
        var args = WindowsPowerShell.BuildElevatedArguments(@"C:\Users\player\data\netip\on-1.ps1", sha);
        Assert.Contains("-EncodedCommand ", args);
        Assert.DoesNotContain(" -File ", args);
        var b64 = args[(args.IndexOf("-EncodedCommand ", StringComparison.Ordinal) + "-EncodedCommand ".Length)..];
        var decoded = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(b64));
        Assert.Contains(sha, decoded);
        Assert.Contains("ReparsePoint", decoded);
        Assert.Contains("script hash mismatch", decoded);
        Assert.Throws<ArgumentException>(() => WindowsPowerShell.BuildElevatedArguments(@"C:\x.ps1", "not-a-hash"));
    }
}
