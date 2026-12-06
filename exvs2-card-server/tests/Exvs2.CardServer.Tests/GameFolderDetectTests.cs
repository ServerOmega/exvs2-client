using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;
using Xunit;

namespace Exvs2.CardServer.Tests;

public class GameFolderDetectTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-detect-" + Guid.NewGuid().ToString("N"));
    public GameFolderDetectTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    string Cab(string name, string? ini = "IpAddress=192.168.1.69\nServer=127.0.0.1:28080\n", string? lm = "IpAddress=192.168.1.245\n")
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "vsac29_Release.exe"), "");
        if (ini is not null)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "config.ini"), "[config]\n" + ini);
        }
        if (lm is not null) File.WriteAllText(Path.Combine(dir, "lmnfig.ini"), "[config]\n" + lm);
        return dir;
    }

    [Fact]
    public void Find_lists_cabs_under_a_root_and_marks_already_listed_ones()
    {
        var a = Cab("EXVS2IB_V29");
        var b = Cab("OtherGame");
        var listed = new[] { a };
        var found = GameFolderDetect.Find(listed, defaultRoots: new[] { _root }, previousClientDirs: Array.Empty<string>());
        Assert.Contains(found, f => f.Path == a && f.Listed);
        Assert.Contains(found, f => f.Path == b && !f.Listed);
        Assert.DoesNotContain(found, f => f.Path == _root);
    }

    [Fact]
    public void Find_skips_a_folder_it_may_not_read_instead_of_failing()
    {
        // [2026-12-01] /api/op/lm/quick/detect failed with "Access to the path 'C:\Users\<you>\Templates' is denied".
        var a = Cab("EXVS2IB_V29");
        var denied = Path.Combine(_root, "Templates");
        Directory.CreateDirectory(Path.Combine(denied, "inner"));
        string? Problem(string p)
        {
            if (p.StartsWith(denied, StringComparison.OrdinalIgnoreCase)) throw new UnauthorizedAccessException($"Access to the path '{p}' is denied.");
            return File.Exists(Path.Combine(p, "vsac29_Release.exe")) ? null : "no game";
        }
        var found = GameFolderDetect.Find(Array.Empty<string>(), defaultRoots: new[] { _root }, previousClientDirs: Array.Empty<string>(), folderProblem: Problem);
        Assert.Contains(found, f => f.Path == a);
        Assert.DoesNotContain(found, f => f.Path.StartsWith(denied, StringComparison.OrdinalIgnoreCase));
        Assert.True(GameFolderDetect.SkipLinks.IgnoreInaccessible);
        var src = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Exvs2.CardServer.Local", "GameFiles", "GameFolderDetect.cs"));
        Assert.Contains("Directory.EnumerateDirectories(dir, \"*\", SkipLinks).ToList()", src);   // listed inside the try, not lazily in the foreach
    }

    [Fact]
    public void Find_picks_up_previous_client_gamefolders_and_skips_folders_without_the_game()
    {
        var cab = Cab("FromOldClient");
        var junk = Path.Combine(_root, "NotAGame");
        Directory.CreateDirectory(junk);
        File.WriteAllText(Path.Combine(junk, "readme.txt"), "no");
        var prev = Path.Combine(_root, "old-client");
        Directory.CreateDirectory(Path.Combine(prev, "data"));
        File.WriteAllText(Path.Combine(prev, "data", "gamefolders.json"), JsonSerializer.Serialize(new[] { new { path = cab }, new { path = junk } }));
        var found = GameFolderDetect.Find(Array.Empty<string>(), defaultRoots: Array.Empty<string>(), previousClientDirs: new[] { prev });
        Assert.Contains(found, f => f.Path == cab && f.Reason.Contains("previous", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(found, f => f.Path == junk);
    }

    [Fact]
    public void Find_skips_client_build_and_smoke_test_folders()
    {
        var real = Cab(Path.Combine("Games", "EXVS2IB_V29"));
        var smokeDir = Path.Combine(_root, "exvs2-build", "smoke-cfdab7c7", "folders", "Test");
        Directory.CreateDirectory(smokeDir);
        File.WriteAllText(Path.Combine(smokeDir, "vsac29_Release.exe"), "");
        File.WriteAllText(Path.Combine(smokeDir, "config.ini"), "[config]\nIpAddress=192.168.1.10\n");
        var underBin = Path.Combine(_root, "src", "Exvs2.Client", "bin", "Release", "net8.0", "EXVS2IB_V29");
        Directory.CreateDirectory(underBin);
        File.WriteAllText(Path.Combine(underBin, "vsac29_Release.exe"), "");
        File.WriteAllText(Path.Combine(underBin, "config.ini"), "[config]\nIpAddress=192.168.1.10\n");

        Assert.True(GameFolderDetect.IsHarnessOrBuildPath(smokeDir));
        Assert.True(GameFolderDetect.IsHarnessOrBuildPath(underBin));
        Assert.False(GameFolderDetect.IsHarnessOrBuildPath(real));

        var found = GameFolderDetect.Find(Array.Empty<string>(), defaultRoots: new[] { _root }, previousClientDirs: Array.Empty<string>());
        Assert.Contains(found, f => f.Path == real);
        Assert.DoesNotContain(found, f => f.Path == smokeDir);
        Assert.DoesNotContain(found, f => f.Path == underBin);
    }

    [Fact]
    public void ReadFolder_peeks_ips_and_seat_without_exposing_card_values()
    {
        var dir = Cab("V29", "IpAddress=10.0.0.8\nServer=127.0.0.1:28080\n", "IpAddress=10.0.0.9\n");
        SetupMultiCabTests.WriteSeat(dir, 3);
        var f = GameFolderDetect.ReadFolder(dir, listed: true, "V29");
        Assert.Equal("10.0.0.8", f.PcbIp);
        Assert.Equal("10.0.0.9", f.LmIp);
        Assert.Equal("127.0.0.1:28080", f.Server);
        Assert.Equal(3, f.Seat);
        Assert.True(f.Listed);
        Assert.DoesNotContain("card", f.Name, StringComparison.OrdinalIgnoreCase);
        var text = dir + f.Name + f.PcbIp + f.LmIp + f.Server;
        Assert.DoesNotContain("AccessCode", text, StringComparison.OrdinalIgnoreCase);
    }

    // ---- [2026-12-06 EXV-90] auto-detect existing cab folders ----

    [Fact]
    public void Describe_reads_the_cab_and_lm_addresses_and_masks_the_card_to_the_last_4()
    {
        var cab = Cab("EXVS2IB_V29_P2", ini: "IpAddress=192.168.1.70\nServer=127.0.0.1:28080\n", lm: "IpAddress=192.168.1.69\n");
        var card = CardIdentity.Generate();
        card.WriteFolder(cab);
        var info = GameFolderDetect.Describe(cab);
        Assert.Equal("192.168.1.70", info.CabIp);
        Assert.Equal("192.168.1.69", info.LmIp);
        Assert.Equal("•••• " + card.AccessCode[^4..], info.Card);
        var json = JsonSerializer.Serialize(Exvs2.CardServer.Web.ClientLmQuickStart.DetectDto(new DetectedGameFolder(cab, "EXVS2IB_V29_P2", GameFolderDetect.ReasonNextTo, false)));
        Assert.DoesNotContain(card.AccessCode, json);
        Assert.DoesNotContain(card.ChipId, json);
        Assert.DoesNotContain(card.AccessCode[..8], json);

        var bare = Cab("NoCardYet", ini: null, lm: null);
        var none = GameFolderDetect.Describe(bare);
        Assert.Null(none.CabIp); Assert.Null(none.LmIp); Assert.Null(none.Card);
    }

    [Fact]
    public void Find_looks_next_to_the_folders_already_added_and_says_so()
    {
        var games = Path.Combine(_root, "MyStuff");
        var main = Cab(Path.Combine("MyStuff", "Cab One"));
        var copy = Cab(Path.Combine("MyStuff", "Cab Two copy"));
        Assert.Equal(new[] { games }, GameFolderDetect.ParentsOf(new[] { main, main + Path.DirectorySeparatorChar }));
        var found = GameFolderDetect.Find(new[] { main }, defaultRoots: Array.Empty<string>(), previousClientDirs: Array.Empty<string>(),
            nextToRoots: GameFolderDetect.ParentsOf(new[] { main }));
        Assert.Contains(found, f => f.Path == copy && !f.Listed && f.Reason == GameFolderDetect.ReasonNextTo);
        Assert.Contains(found, f => f.Path == main && f.Listed);
    }

    [Fact]
    public void A_folder_from_a_previous_client_says_so_even_when_it_is_also_in_a_usual_place()
    {
        var cab = Cab(Path.Combine("Games", "EXVS2IB_V29"));
        var prev = Path.Combine(_root, "old-client");
        Directory.CreateDirectory(Path.Combine(prev, "data"));
        File.WriteAllText(Path.Combine(prev, "data", "gamefolders.json"), JsonSerializer.Serialize(new[] { new { path = cab } }));
        var found = GameFolderDetect.Find(Array.Empty<string>(), defaultRoots: new[] { _root }, previousClientDirs: new[] { prev });
        Assert.Contains(found, f => f.Path == cab && f.Reason == GameFolderDetect.ReasonPrevious);
    }

    [Fact]
    public void The_scan_only_reads()
    {
        var cab = Cab("EXVS2IB_V29");
        CardIdentity.Generate().WriteFolder(cab);
        var before = Directory.GetFiles(cab, "*", SearchOption.AllDirectories).Select(f => f + "|" + File.ReadAllText(f)).OrderBy(x => x).ToList();
        GameFolderDetect.Find(Array.Empty<string>(), defaultRoots: new[] { _root }, previousClientDirs: Array.Empty<string>(), nextToRoots: new[] { _root });
        GameFolderDetect.Describe(cab);
        Assert.Equal(before, Directory.GetFiles(cab, "*", SearchOption.AllDirectories).Select(f => f + "|" + File.ReadAllText(f)).OrderBy(x => x).ToList());
    }

    [Fact]
    public void DefaultTickPath_ticks_only_the_one_found_folder()
    {
        var main = Cab("EXVS2IB_V29");
        var found = GameFolderDetect.Find(Array.Empty<string>(), defaultRoots: new[] { _root }, previousClientDirs: Array.Empty<string>());
        Assert.Equal(main, GameFolderDetect.DefaultTickPath(found));
        Assert.True(GameFolderDetect.TickByDefault(found.Single(), found));
    }

    [Fact]
    public void DefaultTickPath_leaves_sibling_Pn_folders_unticked()
    {
        var main = Cab("EXVS2IB_V29");
        var p2 = Cab("EXVS2IB_V29_P2");
        var p3 = Cab("EXVS2IB_V29_P3");
        var found = GameFolderDetect.Find(Array.Empty<string>(), defaultRoots: new[] { _root }, previousClientDirs: Array.Empty<string>());
        Assert.Equal(3, found.Count);
        Assert.Equal(main, GameFolderDetect.DefaultTickPath(found));
        Assert.True(GameFolderDetect.TickByDefault(found.Single(f => f.Path == main), found));
        Assert.False(GameFolderDetect.TickByDefault(found.Single(f => f.Path == p2), found));
        Assert.False(GameFolderDetect.TickByDefault(found.Single(f => f.Path == p3), found));
        Assert.Equal(LmNetworkMode.SingleIp, LmQuickStart.DefaultMode(Array.Empty<LmLanCandidate>(), found.Count(f => GameFolderDetect.TickByDefault(f, found))));
    }

    [Fact]
    public void DefaultTickPath_prefers_a_listed_main_folder_over_another_game()
    {
        var main = Cab("EXVS2IB_V29");
        Cab("EXVS2IB_V29_P2");
        var other = Cab("OtherGame");
        var found = GameFolderDetect.Find(new[] { other }, defaultRoots: new[] { _root }, previousClientDirs: Array.Empty<string>());
        Assert.Equal(other, GameFolderDetect.DefaultTickPath(found));
        Assert.False(GameFolderDetect.TickByDefault(found.Single(f => f.Path == main), found));
    }
}
