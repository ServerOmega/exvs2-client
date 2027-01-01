using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-06 integrity gate] One verdict per game folder (game exe, hook DLL, bngrw.dll). A cab that fails gets no online matchmaker from the
/// card server at all, with or without a server picked, re-checked at every boot; the banner, the cab row, Play and presence follow the same verdict.
/// </summary>
public class IntegrityGateTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "integrity-" + Guid.NewGuid().ToString("n")[..12]);
    string Data => Path.Combine(_root, "data");
    public IntegrityGateTests() { Directory.CreateDirectory(Data); Directory.CreateDirectory(Path.Combine(_root, "ship")); File.WriteAllBytes(Shipped, HookB); }
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    static readonly byte[] ExeB = Encoding.ASCII.GetBytes("original game exe fixture"), HookB = Encoding.ASCII.GetBytes("official hook fixture"),
        ReaderB = Encoding.ASCII.GetBytes("supported card reader fixture"), Odd = Encoding.ASCII.GetBytes("something else entirely");
    string Shipped => Path.Combine(_root, "ship", ExeFingerprints.HookDllName);
    const string Serial = "PCBINTGATE01";
    static readonly string Tag = Redact.Serial(Serial);

    string Cab(string name, byte[]? exe, byte[]? hook, byte[]? reader, string serial = Serial)
    {
        var d = Path.Combine(_root, name); Directory.CreateDirectory(d);
        if (exe is not null) File.WriteAllBytes(Path.Combine(d, GameExeTrust.CabFileName), exe);
        if (hook is not null) File.WriteAllBytes(Path.Combine(d, ExeFingerprints.HookDllName), hook);
        if (reader is not null) File.WriteAllBytes(Path.Combine(d, CardReaderTrust.FileName), reader);
        File.WriteAllText(Path.Combine(d, "config.ini"), "[config]\r\nserial=" + serial + "\r\n");
        return d;
    }

    string Good(string name = "CAB1") => Cab(name, ExeB, HookB, ReaderB);

    CabIntegrity Check() => new(new GameExeTrust(Data, new[] { Sha(ExeB) }), new HookTrust(Data, () => Shipped), new CardReaderTrust(Data, new[] { Sha(ReaderB) }));

    // ------------------------------------------------------------------ the verdict

    [Fact]
    public void A_folder_whose_three_files_pass_is_clean()
    {
        var v = Check().Evaluate(Good());
        Assert.True(v.Ok); Assert.False(v.Blocks); Assert.Null(v.RowLine); Assert.Empty(v.BannerLines("Cab 1"));
    }

    [Fact]
    public void Each_file_fails_on_its_own_and_all_three_can_fail_together()
    {
        var c = Check();
        Assert.Equal(new[] { new IntegrityProblem(IntegrityPart.Exe, IntegrityState.Modified) }, c.Evaluate(Cab("A", Odd, HookB, ReaderB)).Problems);
        Assert.Equal(new[] { new IntegrityProblem(IntegrityPart.Hook, IntegrityState.Modified) }, c.Evaluate(Cab("B", ExeB, Odd, ReaderB)).Problems);
        Assert.Equal(new[] { new IntegrityProblem(IntegrityPart.Hook, IntegrityState.Missing) }, c.Evaluate(Cab("C", ExeB, null, ReaderB)).Problems);
        Assert.Equal(new[] { new IntegrityProblem(IntegrityPart.Reader, IntegrityState.Modified) }, c.Evaluate(Cab("D", ExeB, HookB, Odd)).Problems);
        Assert.Equal(new[] { new IntegrityProblem(IntegrityPart.Reader, IntegrityState.Missing) }, c.Evaluate(Cab("E", ExeB, HookB, null)).Problems);
        var all = c.Evaluate(Cab("F", Odd, Odd, Odd));
        Assert.Equal(new[] { IntegrityPart.Exe, IntegrityPart.Hook, IntegrityPart.Reader }, all.Problems.Select(p => p.Part));
        Assert.All(all.Problems, p => Assert.Equal(IntegrityState.Modified, p.State));
    }

    [Fact]
    public void A_test_override_for_each_file_still_counts_as_ok()
    {
        var c = Check();
        var d = Cab("OV", Odd, Odd, Odd);
        Assert.Equal(3, c.Evaluate(d).Problems.Count);
        File.WriteAllText(Path.Combine(Data, GameExeTrust.OverrideFileName), "[\"" + Sha(Odd) + "\"]");
        if (DevOverrides.HonoredInThisBuild) Assert.DoesNotContain(c.Evaluate(d).Problems, p => p.Part == IntegrityPart.Exe);
        else Assert.Contains(c.Evaluate(d).Problems, p => p.Part == IntegrityPart.Exe);   // [2026-12-10] a Release build ignores the exe override too
        File.WriteAllText(Path.Combine(Data, HookTrust.OverrideFileName), "[\"" + Sha(Odd) + "\"]");
        File.WriteAllText(Path.Combine(Data, CardReaderTrust.OverrideFileName), "[\"" + Sha(Odd) + "\"]");
        if (!DevOverrides.HonoredInThisBuild)
        {
            // [2026-12-10] a Release build ignores all three override files
            Assert.Equal(new[] { IntegrityPart.Exe, IntegrityPart.Hook, IntegrityPart.Reader }, c.Evaluate(d).Problems.Select(p => p.Part));
            return;
        }
        Assert.DoesNotContain(c.Evaluate(d).Problems, p => p.Part == IntegrityPart.Hook);
        Assert.True(c.Evaluate(d).Ok);
    }

    [Fact]
    public void A_folder_without_the_game_exe_and_a_missing_folder_are_not_judged()
    {
        var c = Check();
        Assert.False(c.Evaluate(Cab("NOEXE", null, Odd, Odd)).Ok);
        Assert.True(c.Evaluate(Path.Combine(_root, "nope")).Ok);
        Assert.True(c.Evaluate(null).Ok);
        Assert.False(CabIntegrity.Judged(Path.Combine(_root, "NOEXE")));
    }

    [Fact]
    public void Checking_never_writes_anything_in_the_folder()
    {
        var d = Cab("RO", Odd, null, Odd);
        var before = Directory.GetFiles(d).OrderBy(x => x).Select(x => (x, File.ReadAllBytes(x))).ToList();
        Check().Evaluate(d); Check().Evaluate(d);
        var after = Directory.GetFiles(d).OrderBy(x => x).Select(x => (x, File.ReadAllBytes(x))).ToList();
        Assert.Equal(before.Select(x => x.x), after.Select(x => x.x));
        for (var i = 0; i < before.Count; i++) Assert.Equal(before[i].Item2, after[i].Item2);
    }

    [Fact]
    public void The_lines_are_one_plain_sentence_each_and_name_the_cab_and_the_file()
    {
        var v = Check().Evaluate(Cab("L", Odd, Odd, Odd));
        Assert.Equal(new[]
        {
            "Cab 2: game exe is modified. Online play is off for this cab.",
            "Cab 2: hook file is modified. Online play is off for this cab.",
            "Cab 2: bngrw.dll isn't a supported one. Online play is off for this cab.",
        }, v.BannerLines("Cab 2"));
        Assert.Equal("Game exe is modified; hook file is modified; bngrw.dll isn't a supported one. Online play is off for this cab. Use Local Match.", v.RowLine);
        var missing = Check().Evaluate(Cab("M", ExeB, null, null));
        Assert.Equal("Cab 3: hook file is missing. Online play is off for this cab. Press Play to install it.", missing.BannerLines("Cab 3")[0]);
        Assert.Equal("Cab 3: bngrw.dll is missing. Online play is off for this cab.", missing.BannerLines("Cab 3")[1]);
        foreach (var line in v.BannerLines("Cab 2").Concat(missing.BannerLines("Cab 3")).Append(v.RowLine!).Append(missing.RowLine!))
        {
            Assert.DoesNotContain('\n', line);
            foreach (var bad in new[] { "server", "http", "127.", "SHA", "color", "colour" }) Assert.DoesNotContain(bad, line, StringComparison.Ordinal);
        }
    }

    // ------------------------------------------------------------------ the gate

    sealed class Rig(IntegrityGateTests t, params string[] dirs)
    {
        public bool Running = true;
        public readonly List<string> Warnings = new(), Infos = new();
        public readonly GameFolderEntry[] Folders = dirs.Select((d, i) => new GameFolderEntry { Id = ("a" + i).PadRight(12, '0'), Name = "Cab " + (i + 1), Path = d }).ToArray();
        public CabIntegrityGate Gate() => new(() => Folders, t.Check(), _ => Running, _ => null, id => "Cab " + (Array.FindIndex(Folders, f => f.Id == id) + 1), Warnings.Add, Infos.Add);
    }

    [Fact]
    public void A_booting_cab_with_a_modified_file_is_cut_off_whether_or_not_a_server_is_picked()
    {
        var d = Cab("G1", Odd, HookB, ReaderB);
        var r = new Rig(this, d); var g = r.Gate();
        Assert.False(g.AllowBoot(Tag, null));   // the gate asks nothing about a server
        Assert.Equal("Cab 1: game exe is modified. Online play is off for this cab.", Assert.Single(r.Warnings));
        Assert.True(g.BlockedForPcb(Tag));
        Assert.Equal(new[] { "Cab 1: game exe is modified. Online play is off for this cab." }, g.BannerLines());
        Assert.True(g.Check(r.Folders[0]).Blocks);
    }

    [Fact]
    public void Hook_and_bngrw_failures_cut_a_cab_off_the_same_way()
    {
        var h = new Rig(this, Cab("H1", ExeB, Odd, ReaderB)); Assert.False(h.Gate().AllowBoot(Tag, null));
        var b = new Rig(this, Cab("B1", ExeB, HookB, null)); Assert.False(b.Gate().AllowBoot(Tag, null));
        Assert.Contains("Cab 1: bngrw.dll is missing.", b.Warnings.Single());
    }

    [Fact]
    public void A_cab_that_passes_boots_as_before_and_the_banner_stays_empty()
    {
        var r = new Rig(this, Good()); var g = r.Gate();
        Assert.True(g.AllowBoot(Tag, null));
        Assert.Empty(r.Warnings);
        Assert.False(g.BlockedForPcb(Tag));
        Assert.Empty(g.BannerLines());
        Assert.Empty(g.Problems());
    }

    // ------------------------------------------------------------------ what presence says (hook DLL and bngrw.dll, like the exe)

    static (bool?, bool?) Flags(bool? hook, bool? reader) => (hook, reader);

    [Fact]
    public void File_flags_say_false_for_a_failing_hook_or_bngrw_and_true_for_a_passing_one()
    {
        var good = new Rig(this, Good("FG")) { Running = false };
        Assert.Equal(Flags(true, true), good.Gate().FileFlags(good.Folders[0]));
        var hook = new Rig(this, Cab("FH", ExeB, Odd, ReaderB)) { Running = false };
        Assert.Equal(Flags(false, true), hook.Gate().FileFlags(hook.Folders[0]));
        var missingHook = new Rig(this, Cab("FM", ExeB, null, ReaderB)) { Running = false };
        Assert.Equal(Flags(false, true), missingHook.Gate().FileFlags(missingHook.Folders[0]));
        var reader = new Rig(this, Cab("FR", ExeB, HookB, Odd)) { Running = false };
        Assert.Equal(Flags(true, false), reader.Gate().FileFlags(reader.Folders[0]));
        var noReader = new Rig(this, Cab("FN", ExeB, HookB, null)) { Running = false };
        Assert.Equal(Flags(true, false), noReader.Gate().FileFlags(noReader.Folders[0]));
        var both = new Rig(this, Cab("FB", ExeB, Odd, Odd)) { Running = false };
        Assert.Equal(Flags(false, false), both.Gate().FileFlags(both.Folders[0]));
        // a bad game exe alone says nothing about the other two files
        var exe = new Rig(this, Cab("FX", Odd, HookB, ReaderB)) { Running = false };
        Assert.Equal(Flags(true, true), exe.Gate().FileFlags(exe.Folders[0]));
    }

    [Fact]
    public void File_flags_are_null_for_a_folder_that_is_not_a_game_folder()
    {
        var r = new Rig(this, Cab("FE", null, Odd, Odd)) { Running = false };
        Assert.Equal(Flags(null, null), r.Gate().FileFlags(r.Folders[0]));
    }

    [Fact]
    public void A_running_cab_keeps_its_boot_verdict_in_the_flags_and_a_later_change_does_not_flip_them()
    {
        var d = Cab("FL", ExeB, HookB, ReaderB);
        var r = new Rig(this, d); var g = r.Gate();
        Assert.True(g.AllowBoot(Tag, null));
        File.WriteAllBytes(Path.Combine(d, ExeFingerprints.HookDllName), Odd);   // swapped while the cab runs: takes effect at its next start
        Assert.Equal(Flags(true, true), g.FileFlags(r.Folders[0]));
        var bad = Cab("FW", ExeB, Odd, ReaderB);
        var r2 = new Rig(this, bad); var g2 = r2.Gate();
        Assert.False(g2.AllowBoot(Tag, null));
        File.WriteAllBytes(Path.Combine(bad, ExeFingerprints.HookDllName), HookB);   // fixed while the cab runs: still cut off until it restarts
        Assert.Equal(Flags(false, true), g2.FileFlags(r2.Folders[0]));
    }

    // ------------------------------------------------------------------ dismissing the banner

    static List<string> Keys(CabIntegrityGate g, Rig r) => g.VisibleItems(g.Problems()).Select(i => i.Key).ToList();

    [Fact]
    public void Dismiss_hides_the_banner_lines_it_was_given_and_leaves_the_problems_themselves_alone()
    {
        var d = Cab("DM", Odd, Odd, ReaderB);
        var r = new Rig(this, d) { Running = false }; var g = r.Gate();
        var items = g.VisibleItems(g.Problems());
        Assert.Equal(2, items.Count);
        Assert.Equal(2, items.Select(i => i.Key).Distinct().Count());
        Assert.All(items, i => Assert.StartsWith(r.Folders[0].Id + "|", i.Key));
        Assert.Equal(2, g.Dismiss(items.Select(i => i.Key)));
        Assert.Empty(g.VisibleItems(g.Problems()));
        // the cab is still cut off and still failing: the row, Play and the matchmaker cutoff don't depend on the banner
        Assert.Equal(2, g.Problems().Single().Verdict.Problems.Count);
        Assert.True(g.Check(r.Folders[0]).Blocks);
        Assert.NotNull(g.Check(r.Folders[0]).RowLine);
        Assert.Equal(2, g.BannerLines().Count);
    }

    [Fact]
    public void Dismissing_one_problem_leaves_the_others_showing_and_unknown_keys_do_nothing()
    {
        var r = new Rig(this, Cab("D1", Odd, Odd, ReaderB), Cab("D2", Odd, HookB, ReaderB)) { Running = false }; var g = r.Gate();
        var all = g.VisibleItems(g.Problems());
        Assert.Equal(3, all.Count);
        var first = all.First(i => i.Text.StartsWith("Cab 1:") && i.Text.Contains("game exe"));
        Assert.Equal(1, g.Dismiss(new[] { first.Key, "nope|Exe|Modified", "", r.Folders[0].Id + "|Reader|Modified" }));   // the last one isn't failing
        var left = g.VisibleItems(g.Problems());
        Assert.Equal(2, left.Count);
        Assert.DoesNotContain(left, i => i.Key == first.Key);
        Assert.Contains(left, i => i.Text.StartsWith("Cab 1:") && i.Text.Contains("hook file"));
        Assert.Contains(left, i => i.Text.StartsWith("Cab 2:") && i.Text.Contains("game exe"));
        Assert.Equal(0, g.Dismiss(null));
    }

    [Fact]
    public void A_cab_boot_shows_its_dismissed_lines_again_while_the_file_is_still_modified_and_only_that_cabs()
    {
        var r = new Rig(this, Cab("B1", Odd, HookB, ReaderB), Cab("B2", Odd, HookB, ReaderB)) { Running = false }; var g = r.Gate();
        g.Dismiss(Keys(g, r));
        Assert.Empty(Keys(g, r));
        Assert.True(g.AllowBoot(Redact.Serial("PCBOTHER"), IPAddress.Parse("192.0.2.9")));   // not one of our cabs: allowed, nothing changes
        Assert.Empty(Keys(g, r));
        Assert.False(g.AllowBoot(Tag, null));                      // Cab 1 registers (its serial is the shared test serial)
        var back = Keys(g, r);
        Assert.NotEmpty(back);
        Assert.All(back, k => Assert.StartsWith(r.Folders[0].Id + "|", k));   // Cab 2's dismissal stands
    }

    [Fact]
    public void Play_or_any_start_of_a_cab_shows_its_dismissed_lines_again_and_a_fixed_file_stays_gone()
    {
        var d = Cab("P1", Odd, HookB, ReaderB);
        var r = new Rig(this, d) { Running = false }; var g = r.Gate();
        g.Dismiss(Keys(g, r));
        Assert.Empty(Keys(g, r));
        g.Reshow(r.Folders[0]);                                    // what Play / a launch of this cab calls
        Assert.Single(Keys(g, r));
        g.Dismiss(Keys(g, r));
        File.WriteAllBytes(Path.Combine(d, GameExeTrust.CabFileName), ExeB);   // fixed
        Assert.Empty(Keys(g, r));
        File.WriteAllBytes(Path.Combine(d, GameExeTrust.CabFileName), Odd);    // broken again later: a new problem, shown at once
        Assert.Single(Keys(g, r));
    }

    [Fact]
    public void A_different_problem_in_the_same_or_another_cab_shows_at_once_even_after_a_dismissal()
    {
        var d1 = Cab("N1", Odd, HookB, ReaderB); var d2 = Cab("N2", ExeB, HookB, ReaderB);
        var r = new Rig(this, d1, d2) { Running = false }; var g = r.Gate();
        g.Dismiss(Keys(g, r));
        Assert.Empty(Keys(g, r));
        File.WriteAllBytes(Path.Combine(d1, ExeFingerprints.HookDllName), Odd);          // another file in the same cab
        var one = Assert.Single(Keys(g, r)); Assert.EndsWith("|Hook|Modified", one);
        g.Dismiss(new[] { one });
        File.WriteAllBytes(Path.Combine(d2, CardReaderTrust.FileName), Odd);             // another cab
        var two = Assert.Single(Keys(g, r)); Assert.StartsWith(r.Folders[1].Id + "|", two);
        File.Delete(Path.Combine(d1, ExeFingerprints.HookDllName));                      // same file, different state: missing, not modified
        Assert.Equal(2, Keys(g, r).Count);
    }

    [Fact]
    public void The_files_are_read_again_at_every_boot()
    {
        var d = Good();
        var r = new Rig(this, d); var g = r.Gate();
        Assert.True(g.AllowBoot(Tag, null));
        File.WriteAllBytes(Path.Combine(d, GameExeTrust.CabFileName), Odd);          // changed while the Client runs
        Assert.False(g.AllowBoot(Tag, null));                                         // next boot: cut off
        File.WriteAllBytes(Path.Combine(d, GameExeTrust.CabFileName), ExeB);
        Assert.True(g.AllowBoot(Tag, null));                                          // fixed: next boot is clean
        File.Delete(Path.Combine(d, ExeFingerprints.HookDllName));
        Assert.False(g.AllowBoot(Tag, null));
        File.WriteAllBytes(Path.Combine(d, ExeFingerprints.HookDllName), HookB);
        File.WriteAllBytes(Path.Combine(d, CardReaderTrust.FileName), Odd);
        Assert.False(g.AllowBoot(Tag, null));
        File.WriteAllBytes(Path.Combine(d, CardReaderTrust.FileName), ReaderB);
        Assert.True(g.AllowBoot(Tag, null));
        Assert.False(g.BlockedForPcb(Tag));
    }

    [Fact]
    public void A_cab_cut_off_at_boot_stays_cut_off_until_it_closes_even_if_the_file_is_fixed_meanwhile()
    {
        var d = Cab("HELD", Odd, HookB, ReaderB);
        var r = new Rig(this, d); var g = r.Gate();
        Assert.False(g.AllowBoot(Tag, null));
        File.WriteAllBytes(Path.Combine(d, GameExeTrust.CabFileName), ExeB);
        Assert.True(g.BlockedForPcb(Tag));                                            // the running game loaded the modified exe
        Assert.True(g.Check(r.Folders[0]).Blocks);
        r.Running = false;                                                            // closed: its files now decide
        Assert.True(g.Check(r.Folders[0]).Ok);
        Assert.False(g.BlockedForPcb(Tag));
    }

    [Fact]
    public void A_file_that_starts_failing_under_a_running_cab_is_shown_and_takes_effect_at_its_next_start()
    {
        var d = Good();
        var r = new Rig(this, d); var g = r.Gate();
        Assert.True(g.AllowBoot(Tag, null));
        File.WriteAllBytes(Path.Combine(d, GameExeTrust.CabFileName), Odd);
        var v = g.Check(r.Folders[0]);
        Assert.False(v.Ok); Assert.True(v.Later); Assert.False(v.Blocks);
        Assert.Equal("Cab 1: game exe is modified. Online play will be off for this cab when it restarts.", g.BannerLines().Single());
        Assert.False(g.BlockedForPcb(Tag));                                           // its boot saw good files
        Assert.False(g.AllBlocked());
    }

    [Fact]
    public void A_cab_that_booted_before_the_Client_started_is_judged_by_its_files_by_tag_only()
    {
        var r = new Rig(this, Cab("EARLY", Odd, HookB, ReaderB)); var g = r.Gate();
        Assert.True(g.BlockedForPcb(Tag));                                            // no boot verdict held: files now
        Assert.False(g.BlockedForPcb(Redact.Serial("SOMEONEELSE")));
        Assert.False(g.BlockedForPcb(null));
    }

    [Fact]
    public void A_cab_that_isnt_one_of_this_Clients_folders_is_left_alone()
    {
        var r = new Rig(this, Cab("OURS", Odd, Odd, Odd)); var g = r.Gate();
        Assert.True(g.AllowBoot(Redact.Serial("NOTOURS"), IPAddress.Parse("192.0.2.9")));
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public void Only_when_every_game_folder_fails_does_the_client_wide_check_block()
    {
        var bad = Cab("X1", Odd, HookB, ReaderB); var good = Good("X2"); var none = Cab("X3", null, null, null);
        Assert.False(new Rig(this, bad, good).Gate().AllBlocked());
        Assert.True(new Rig(this, bad, Cab("X4", ExeB, null, ReaderB)).Gate().AllBlocked());
        Assert.False(new Rig(this, none).Gate().AllBlocked());                        // no game folder at all
        var two = new Rig(this, bad, good);
        Assert.Single(two.Gate().Problems());
    }

    // ------------------------------------------------------------------ RegisterPcb and later requests

    static ServerConfig WithMatchmaker()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.MatchUrl = "http://127.0.0.1:28999/match";
        cfg.Matchmaking.StunHost = "127.0.0.1";
        return cfg;
    }

    static Request Ping(FakeCab cab) { var r = cab.R(MethodType.MthdPing); r.Ping = new Request.Types.Ping(); return r; }

    [Fact]
    public async Task RegisterPcb_gives_a_cut_off_cab_no_matchmaker_and_no_stun_and_asks_the_gate_even_with_no_server_picked()
    {
        await using var s = await TestServer.Start(WithMatchmaker());
        string? seen = null;
        s.Ctx.Game.CabIntegrityBoot = (pcb, _) => { seen = pcb; return false; };
        var cab = new FakeCab();
        var reg = await s.Send(cab.RegisterPcb());
        Assert.Equal(Error.Success, reg.Error);
        Assert.Empty(reg.RegisterPcb.ServerInfo);
        Assert.Equal(Redact.Serial(cab.Serial), seen);
        // the same cab with the files fixed gets both again at its next boot
        s.Ctx.Game.CabIntegrityBoot = (_, _) => true;
        var again = await s.Send(cab.RegisterPcb());
        Assert.Contains(again.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvMatch);
        Assert.Contains(again.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvStun);

        // no matchmaker set at all: the gate is still asked (the banner and rows don't depend on a server)
        await using var none = await TestServer.Start();
        var asked = 0;
        none.Ctx.Game.CabIntegrityBoot = (_, _) => { asked++; return false; };
        var reg2 = await none.Send(new FakeCab().RegisterPcb());
        Assert.Equal(1, asked);
        Assert.Empty(reg2.RegisterPcb.ServerInfo);
    }

    [Fact]
    public async Task A_gate_that_throws_cuts_the_cab_off_and_only_cabinets_are_asked()
    {
        await using var s = await TestServer.Start(WithMatchmaker());
        s.Ctx.Game.CabIntegrityBoot = (_, _) => throw new InvalidOperationException("broken");
        var reg = await s.Send(new FakeCab().RegisterPcb());
        Assert.DoesNotContain(reg.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvMatch);
        var asked = false;
        s.Ctx.Game.CabIntegrityBoot = (_, _) => { asked = true; return false; };
        var monitor = new FakeCab("FAKELM000009").RegisterPcb(); monitor.RegisterPcb.PcbType = PcbType.PcbLiveMonitor;
        Assert.Contains((await s.Send(monitor)).RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvMatch);
        Assert.False(asked);
    }

    [Fact]
    public async Task A_cut_off_cab_also_hears_that_there_is_no_matchmaking_server_in_every_later_reply()
    {
        await using var s = await TestServer.Start(WithMatchmaker());
        var cab = new FakeCab();
        s.Ctx.Game.CabIntegrityBoot = (_, _) => false;
        await s.Send(cab.RegisterPcb());
        Assert.False((await s.Send(Ping(cab))).Ping.MatchmakingServer);
        // another cab on the same card server is not affected
        var other = new FakeCab("FAKEPCB00002");
        s.Ctx.Game.CabIntegrityBoot = (_, _) => true;
        await s.Send(other.RegisterPcb());
        Assert.True((await s.Send(Ping(other))).Ping.MatchmakingServer);
        Assert.False((await s.Send(Ping(cab))).Ping.MatchmakingServer);              // still the verdict of its own boot
        await s.Send(cab.RegisterPcb());                                              // it boots again with good files
        Assert.True((await s.Send(Ping(cab))).Ping.MatchmakingServer);
    }

    [Fact]
    public async Task A_cab_with_no_boot_verdict_follows_the_blocked_lookup()
    {
        await using var s = await TestServer.Start(WithMatchmaker());
        var cab = new FakeCab();
        Assert.True((await s.Send(Ping(cab))).Ping.MatchmakingServer);
        string? seen = null;
        s.Ctx.Game.CabIntegrityBlocked = pcb => { seen = pcb; return true; };
        Assert.False((await s.Send(Ping(cab))).Ping.MatchmakingServer);
        Assert.Equal(Redact.Serial(cab.Serial), seen);
        s.Ctx.Game.CabIntegrityBlocked = _ => throw new InvalidOperationException("broken");
        Assert.True((await s.Send(Ping(cab))).Ping.MatchmakingServer);                // a broken lookup never takes the LM or a good cab offline
    }

    [Fact]
    public async Task A_cut_off_cab_gets_no_custom_room_and_nothing_is_asked_of_the_room_registry()
    {
        var mm = new FakeMatchmaker();
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.Label = "test-mm";
        cfg.Matchmaking.TagUrl = "http://matchmaker.invalid/tag";
        await using var s = await TestServer.Start(cfg, tagSecret: FakeMatchmaker.Secret, matchmaker: mm);
        var cab = new FakeCab();
        var card = FakeCard.Make(21);
        var (_, pilot) = await cab.Login(s, card);
        var now = DateTimeOffset.UtcNow;
        mm.Rooms[pilot] = new() { FakeMatchmaker.Room(701, "ROOMCODE7", "League", now.AddHours(-1), now.AddHours(2)) };
        mm.Selected[pilot] = 701;
        Assert.Equal(701u, (await s.Send(cab.PreLoad(card))).PreLoadCard.MatchingTag.Id);   // a good cab still gets it
        s.Ctx.Game.CabIntegrityBlocked = _ => true;
        var calls = mm.Calls.Count;
        var pre = await s.Send(cab.PreLoad(card));
        Assert.Equal(Error.Success, pre.Error);
        Assert.Null(pre.PreLoadCard.MatchingTag);
        Assert.Equal(calls, mm.Calls.Count);
    }

    // ------------------------------------------------------------------ SHA-256 found vs approved

    [Fact]
    public void A_failing_file_lists_its_found_hash_and_every_approved_hash_and_a_passing_file_does_not()
    {
        var c = Check();
        Assert.Empty(c.Evaluate(Good()).HashLines);

        var exe = c.Evaluate(Cab("HX", Odd, HookB, ReaderB));
        var line = Assert.Single(exe.HashLines);
        Assert.Equal("Game exe", line.PartLabel);
        Assert.Equal(ExactExeRunningCheck.CabExe, line.File);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Odd)), line.FoundLabel);
        Assert.Equal(new[] { Convert.ToHexString(SHA256.HashData(ExeB)) }, line.Approved);
        Assert.Equal($"{ExactExeRunningCheck.CabExe}: Found {line.FoundLabel} · Approved {line.Approved[0]}", line.Text);
        Assert.DoesNotContain(line.FoundLabel, exe.RowLine, StringComparison.OrdinalIgnoreCase);
        Assert.All(exe.BannerLines("Cab 1"), l => Assert.DoesNotContain(line.FoundLabel, l, StringComparison.OrdinalIgnoreCase)); // short boot/warn line
        var shown = Assert.Single(exe.BannerLines("Cab 1", withHashes: true));
        Assert.Equal($"Cab 1: game exe is modified ({ExactExeRunningCheck.CabExe}, found SHA-256 {line.FoundLabel}; approved {line.Approved[0]}). Online play is off for this cab.", shown);
        Assert.Null(exe.ApprovedBannerLine(exe.Problems[0]));

        var hook = Assert.Single(c.Evaluate(Cab("HH", ExeB, Odd, ReaderB)).HashLines);
        Assert.Equal("Hook file", hook.PartLabel);
        Assert.Equal(ExeFingerprints.HookDllName, hook.File);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Odd)), hook.FoundLabel);
        Assert.Contains(Convert.ToHexString(SHA256.HashData(HookB)), hook.Approved);           // the hook this Client ships
        Assert.All(ExeFingerprints.KnownHookDllSha256, a => Assert.Contains(a.ToUpperInvariant(), hook.Approved));
        Assert.StartsWith(ExeFingerprints.HookDllName + ": Found " + hook.FoundLabel + " · Approved ", hook.Text);
        Assert.Contains(", ", hook.Text);                                                       // more than one approved hash
        var hookVerdict = c.Evaluate(Cab("HH2", ExeB, Odd, ReaderB));
        var hookShown = Assert.Single(hookVerdict.BannerLines("Cab H", withHashes: true));
        Assert.Equal($"Cab H: hook file is modified ({ExeFingerprints.HookDllName}, found SHA-256 {hook.FoundLabel}). Online play is off for this cab.", hookShown);
        Assert.StartsWith("Approved SHA-256: ", hookVerdict.ApprovedBannerLine(hookVerdict.Problems[0]));
        Assert.Contains(hook.Approved[0], hookVerdict.ApprovedBannerLine(hookVerdict.Problems[0]));

        var reader = Assert.Single(c.Evaluate(Cab("HR", ExeB, HookB, Odd)).HashLines);
        Assert.Equal("bngrw.dll", reader.PartLabel);
        Assert.Equal(CardReaderCheck.ReaderFile, reader.File);
        Assert.Equal($"{CardReaderCheck.ReaderFile}: Found {Convert.ToHexString(SHA256.HashData(Odd))} · Approved {Convert.ToHexString(SHA256.HashData(ReaderB))}", reader.Text);

        var missing = c.Evaluate(Cab("HM", ExeB, null, null));
        Assert.Equal(2, missing.HashLines.Count);
        Assert.Equal(ExeFingerprints.HookDllName + ": Not found · Approved " + string.Join(", ", missing.HashLines[0].Approved), missing.HashLines[0].Text);
        Assert.Equal(CardReaderCheck.ReaderFile + ": Not found · Approved " + Convert.ToHexString(SHA256.HashData(ReaderB)), missing.HashLines[1].Text);
        Assert.Equal(IntegrityHashCompare.NotFound, missing.HashLines[0].FoundLabel);
        Assert.Equal("Game exe is modified; hook file is modified; bngrw.dll isn't a supported one. Online play is off for this cab. Use Local Match.",
            c.Evaluate(Cab("F", Odd, Odd, Odd)).RowLine);                                       // the short row line is unchanged
    }

    [Fact]
    public void Hash_lines_use_uppercase_hex_list_every_approved_hash_and_say_Not_found_when_the_file_is_missing()
    {
        var a = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var b = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        var found = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var line = IntegrityHashCompare.Of(IntegrityPart.Exe, found, new[] { a, a.ToUpperInvariant(), b, "nope", "" });
        Assert.Equal(found.ToUpperInvariant(), line.FoundLabel);
        Assert.Equal(new[] { a.ToUpperInvariant(), b.ToUpperInvariant() }, line.Approved);
        Assert.Equal($"{ExactExeRunningCheck.CabExe}: Found {found.ToUpperInvariant()} · Approved {a.ToUpperInvariant()}, {b.ToUpperInvariant()}", line.Text);
        Assert.Equal(ExeFingerprints.HookDllName + ": Not found · Approved " + a.ToUpperInvariant(), IntegrityHashCompare.Of(IntegrityPart.Hook, null, new[] { a }).Text);
        Assert.Equal(CardReaderCheck.ReaderFile + ": Couldn't be checked · Approved " + a.ToUpperInvariant(), IntegrityHashCompare.Of(IntegrityPart.Reader, "", new[] { a }).Text);
        Assert.Equal($"Cab 1: {ExactExeRunningCheck.CabExe}: found SHA-256 {found.ToUpperInvariant()}; approved SHA-256 {a.ToUpperInvariant()}, {b.ToUpperInvariant()}", line.LogLine("Cab 1"));
        Assert.Equal($"Cab 1: {ExeFingerprints.HookDllName}: Not found; approved SHA-256 {a.ToUpperInvariant()}", IntegrityHashCompare.Of(IntegrityPart.Hook, null, new[] { a }).LogLine("Cab 1"));
        foreach (var t in new[] { line.Text, IntegrityHashCompare.Of(IntegrityPart.Hook, null, new[] { a }).Text })
            foreach (var bad in new[] { "server", "http", "127.", "colour" }) Assert.DoesNotContain(bad, t, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_cut_off_boot_logs_the_hash_lines_as_well_as_the_short_warning()
    {
        var d = Cab("LG", Odd, HookB, ReaderB);
        var r = new Rig(this, d); var g = r.Gate();
        Assert.False(g.AllowBoot(Tag, null));
        Assert.Equal("Cab 1: game exe is modified. Online play is off for this cab.", Assert.Single(r.Warnings));
        var info = Assert.Single(r.Infos);
        var found = Convert.ToHexString(SHA256.HashData(Odd));
        var approved = Convert.ToHexString(SHA256.HashData(ExeB));
        Assert.Equal($"Cab 1: {ExactExeRunningCheck.CabExe}: found SHA-256 {found}; approved SHA-256 {approved}", info);
        Assert.DoesNotContain('\\', info); Assert.DoesNotContain('/', info);
        Assert.DoesNotContain(_root, info, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NoteChanges_logs_each_failing_file_once_until_the_verdict_changes()
    {
        var d = Cab("NC", Odd, HookB, ReaderB);
        var r = new Rig(this, d) { Running = false };
        var g = r.Gate();
        g.NoteChanges();
        var first = Assert.Single(r.Infos);
        Assert.Contains(ExactExeRunningCheck.CabExe, first);
        Assert.Contains("found SHA-256 ", first);
        Assert.Contains("approved SHA-256 ", first);
        Assert.DoesNotContain(_root, first, StringComparison.OrdinalIgnoreCase);
        g.NoteChanges(); g.NoteChanges();
        Assert.Equal(first, Assert.Single(r.Infos));                                          // the same verdict is not logged again
        File.WriteAllBytes(Path.Combine(d, GameExeTrust.CabFileName), Encoding.ASCII.GetBytes("a second modified exe"));
        g.NoteChanges();
        Assert.Equal(2, r.Infos.Count);
        Assert.NotEqual(r.Infos[0], r.Infos[1]);
        Assert.Contains("found SHA-256 ", r.Infos[1]);
        File.WriteAllBytes(Path.Combine(d, GameExeTrust.CabFileName), ExeB);                  // the file now passes
        g.NoteChanges();
        Assert.Equal(3, r.Infos.Count);
        Assert.Equal("Cab 1: its game exe, hook file and bngrw.dll passed the check.", r.Infos[2]);
        g.NoteChanges();
        Assert.Equal(3, r.Infos.Count);                                                      // a clean cab is not logged again
        Assert.Empty(r.Warnings);                                                            // poll logging is the hash lines, not the short warning
        foreach (var line in r.Infos)
            foreach (var bad in new[] { "server", "http", "127.", "colour" }) Assert.DoesNotContain(bad, line, StringComparison.OrdinalIgnoreCase);
    }


}
