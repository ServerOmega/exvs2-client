using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Adding a game folder whose name is already used replaces the Client entry (new path wins). Remove drops the list entry only.</summary>
public class GameFolderReplaceTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-replace-" + Guid.NewGuid().ToString("N")[..12]);
    public GameFolderReplaceTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    sealed class FakeRunning : ICabRunningCheck
    {
        public string? Path, Why;
        public string? RunningIn(string folder) =>
            Path is not null && CabRunningCheck.Norm(folder) == CabRunningCheck.Norm(Path) ? Why ?? "The cab is running." : null;
    }

    string Cab(string name, bool seat = false)
    {
        var dir = Path.Combine(_root, "games", name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "vsac29_Release.exe"), "");
        File.WriteAllText(Path.Combine(dir, "config.ini"), "[config]\nIpAddress=192.168.1.10\nServer=127.0.0.1:28080\n");
        File.WriteAllText(Path.Combine(dir, "lmnfig.ini"), "[config]\nIpAddress=192.168.1.10\n");
        if (seat) SetupMultiCabTests.WriteSeat(dir, 1);
        return dir;
    }

    GameFolderService Svc(FakeRunning? run = null) =>
        new(Path.Combine(_root, "data-" + Guid.NewGuid().ToString("N")[..8]), run ?? new FakeRunning());

    [Fact]
    public void Add_reuses_the_same_path_and_replaces_a_same_name_entry()
    {
        var smoke = Cab("smoke-Test");
        var real = Cab("Test");
        var marker = Path.Combine(smoke, "keep-me.txt");
        File.WriteAllText(marker, "must stay");
        var g = Svc();
        var first = g.Add(smoke, "Test");
        var again = g.Add(smoke, "Test");
        Assert.Equal(first.Id, again.Id);
        Assert.Null(g.LastAddMessage);
        Assert.Single(g.List());

        var replaced = g.Add(real, "Test");
        Assert.Equal(first.Id, replaced.Id);
        Assert.Equal("Test", replaced.Name);
        Assert.Equal(Path.GetFullPath(real), replaced.Path);
        Assert.Equal("Replaced the old Test entry with this folder.", g.LastAddMessage);
        Assert.Single(g.List());
        Assert.True(File.Exists(marker));
        Assert.True(Directory.Exists(smoke));
    }

    [Fact]
    public void Add_replace_backs_up_the_folder_list()
    {
        var smoke = Cab("Old");
        var real = Cab("New");
        var data = Path.Combine(_root, "data-bak");
        var g = new GameFolderService(data, new FakeRunning());
        g.Add(smoke, "Test");
        g.Add(real, "Test");
        var backups = Directory.GetFiles(data, "gamefolders.json.bak-web-*");
        Assert.NotEmpty(backups);
        var text = File.ReadAllText(backups.OrderBy(f => f, StringComparer.Ordinal).Last());
        Assert.Contains("Old", text);
    }

    [Fact]
    public void Remove_backs_up_the_list_leaves_files_and_refuses_a_running_cab()
    {
        var dir = Cab("Test");
        var marker = Path.Combine(dir, "keep-me.txt");
        File.WriteAllText(marker, "must stay");
        var run = new FakeRunning();
        var data = Path.Combine(_root, "data-rm");
        var g = new GameFolderService(data, run);
        var e = g.Add(dir, "Test");
        run.Path = dir;
        run.Why = "The cab is running.";
        var ex = Assert.Throws<GameFolderException>(() => g.Remove(e.Id));
        Assert.Contains("Stop Test first", ex.Message);
        Assert.Single(g.List());
        run.Path = null;
        g.Remove(e.Id);
        Assert.Empty(g.List());
        Assert.True(File.Exists(marker));
        Assert.True(Directory.Exists(dir));
        Assert.NotEmpty(Directory.GetFiles(data, "gamefolders.json.bak-web-*"));
    }

    [Fact]
    public void EnsureSeats_assigns_a_missing_seat_and_skips_a_running_cab()
    {
        var a = Cab("A");
        SetupMultiCabTests.WriteSeat(a, 0); // invalid / missing for 1-16? Seat 0 means networkId=-1? WriteSeat(a, 1) writes networkId 0 = seat 1.
        // Write a testmode file with no NetworkId to simulate missing seat, and one with a key we can change.
        var b = Cab("B");
        SetupMultiCabTests.WriteSeat(b, 99); // write then we'll... 99-1=98, ReadFolder would return 99 which is out of 1-16
        // WriteSeat doesn't validate. Seat 99 is out of range, EnsureSeats should try to assign.
        // But TryPatch can set networkId if the key exists. Terminal must be 1-16, Preview throws if t is out of range when writing, but we're writing a valid new seat.

        var run = new FakeRunning { Path = a, Why = "The cab is running." };
        var g = new GameFolderService(Path.Combine(_root, "data-seats"), run);
        g.Add(a, "A");
        g.Add(b, "B");
        // A has no testmode (Cab() without seat) - cannot write a missing file
        // Recreate A without seat file; B has invalid 99? WriteSeat(b, 99) - Preview Terminal 1-16 can patch 99-1=98 down to a valid seat if the key exists.

        var notes = g.EnsureSeats();
        Assert.Contains(notes, n => n.StartsWith("A:") && n.Contains("running", StringComparison.OrdinalIgnoreCase));
        Assert.Null(GameFolderDetect.ReadFolder(a, true, "A").Seat);
        var bSeat = GameFolderDetect.ReadFolder(b, true, "B").Seat;
        Assert.Equal(1, bSeat); // only free seat starting at 1; A couldn't take one
    }

    [Fact]
    public void Pages_offer_Remove_on_setup_and_the_cabs_table()
    {
        static string Asset(string n) => System.Text.Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
        var app = Asset("app.js");
        var parity = Asset("parity.js");
        Assert.Contains("Remove \" + name + \" from the Client? Game files are not touched.", app);
        Assert.Contains("paintHealth(await api(\"/api/op/lm/health\"))", app);
        Assert.Contains("Stop \" + f.name + \" first, then remove it.", app);
        Assert.Contains("text: \"Remove\"", parity);
        Assert.Contains("Stop \" + r.name + \" first, then remove it.", parity);
        Assert.Contains("c.running ? (\"Stop \" + c.name + \" first, then remove it.\")", parity);
    }
}
