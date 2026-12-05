using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-25] One LM per cab (Settings → Stand-in LM, off by default): one built-in LM per game folder, each on its
/// own address, answering only that folder's cab and announcing only to it, all sharing this Client's card server,
/// replay folder and LM settings. Turning it off goes back to the one shared LM with nothing left behind.
/// Loopback addresses stand in for the PC's IP aliases.
/// </summary>
public sealed class OneLmPerCabTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "exvs2-percab-" + Guid.NewGuid().ToString("n")[..10]);
    public OneLmPerCabTests() { Directory.CreateDirectory(_dir); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    static string LmIp(int i) => $"127.0.21.{i}";
    static string CabIp(int i) => $"127.0.22.{i}";
    static readonly string[] Names = { "EXVS2IB", "EXVS2IB_P2", "EXVS2IB_P3", "EXVS2IB_P4" };
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    static ushort FreePortOnAll()
    {
        for (var t = 0; t < 50; t++)
        {
            ushort p; using (var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0))) p = (ushort)((IPEndPoint)u.Client.LocalEndPoint!).Port;
            var held = new List<UdpClient>();
            try { for (var i = 1; i <= 4; i++) held.Add(new UdpClient(new IPEndPoint(IPAddress.Parse(LmIp(i)), p))); held.Add(new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.9"), p))); return p; }
            catch (SocketException) { }
            finally { foreach (var h in held) h.Dispose(); }
        }
        throw new InvalidOperationException("no free port");
    }

    (LmModule Lm, string Game, string Locks) Make(int adapters = 4)
    {
        var data = Path.Combine(_dir, "data"); var game = Path.Combine(_dir, "game"); var locks = Path.Combine(_dir, "locks");
        foreach (var d in new[] { data, game, locks }) Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(game, "lmnfig.ini"), "[config]\r\nIpAddress=192.0.2.245\r\n");
        var lm = new LmModule(data, new LogFeed())
        {
            Folders = () => Enumerable.Range(1, 4).Select(i => new LmFolderLan(CabIp(i), "192.0.2.245", Names[i - 1])).ToList(),
            Adapters = () => Enumerable.Range(1, adapters).Select(i => new LmLanCandidate("Ethernet", IPAddress.Parse(LmIp(i)), 24, true, true, false, i))
                .Append(new LmLanCandidate("Ethernet", IPAddress.Parse("127.0.0.9"), 24, true, true, false, 9)).ToList(),
            OfficialFolders = () => new[] { game },
            LockDir = locks, Discovery = false, RelayId = "GAMEPC",
            SessionPort = FreePortOnAll(),
        };
        return (lm, game, locks);
    }

    static LmSettings PerCab(int n = 4) => new()
    {
        Mode = LmMode.Local, DetectMs = 0, OneLmPerCab = true,
        BootSettings = new Exvs2LmStandin.Lm.LmBootSettings { Groups = new() { new() { TimeRental = 1 } } },
        CabLms = Enumerable.Range(1, n).Select(i => new CabLmBinding { Folder = Names[i - 1], LmIp = LmIp(i) }).ToList(),
    };

    static string LockPath(string locks, string ip) => Path.Combine(locks, Exvs2LmStandin.Cli.FriendlyText.InstanceLockName(ip) + ".lock");

    [Fact]
    public void Off_by_default_round_trips_and_old_files_stay_off()
    {
        Assert.False(new LmSettings().OneLmPerCab);
        Assert.Empty(new LmSettings().CabLms);
        Assert.False(JsonSerializer.Deserialize<LmSettings>("{\"seats\":16}", Web)!.OneLmPerCab);
        var back = JsonSerializer.Deserialize<LmSettings>(JsonSerializer.Serialize(PerCab(), Web), Web)!;
        Assert.True(back.OneLmPerCab);
        Assert.Equal(PerCab().CabLms, back.CabLms);
        // the child-only switch can't come in from client.json or the API
        Assert.DoesNotContain("isPerCabMember", JsonSerializer.Serialize(new LmSettings(), Web), StringComparison.OrdinalIgnoreCase);
        Assert.False(JsonSerializer.Deserialize<LmSettings>("{\"isPerCabMember\":true}", Web)!.IsPerCabMember);
        var src = PerCab(); var c = src.Clone(); c.CabLms[0] = c.CabLms[0] with { LmIp = "127.0.21.99" };
        Assert.Equal(LmIp(1), src.CabLms[0].LmIp);   // Clone copies the list
    }

    [Fact]
    public void Validation_needs_a_unique_address_per_cab_and_own_hub_lms_in_relay()
    {
        Assert.Null(PerCab().Validate());
        var s = PerCab(); s.CabLms[1] = s.CabLms[1] with { LmIp = LmIp(1) };
        Assert.Contains("own address", s.Validate());
        s = PerCab(); s.CabLms[1] = s.CabLms[1] with { Folder = Names[0] };
        Assert.Contains("more than one", s.Validate());
        s = PerCab(); s.CabLms[2] = s.CabLms[2] with { LmIp = "not-an-ip" };
        Assert.Contains("IPv4", s.Validate());
        s = PerCab(); s.CabLms.Clear();
        Assert.Contains("at least one", s.Validate());
        s = PerCab(); s.Mode = LmMode.Off; s.CabLms.Clear();
        Assert.Null(s.Validate());                                      // LM off: the bindings don't matter
        s = PerCab(); s.Mode = LmMode.Official;
        Assert.Contains("built-in LM only", s.Validate());
        s = PerCab(); s.Mode = LmMode.Relay; s.HubHost = "hub.example.com";
        Assert.Contains("own hub LM", s.Validate());                     // one shared hub LM would join the cabs again
        for (var i = 0; i < 4; i++) s.CabLms[i] = s.CabLms[i] with { HubLm = "same" };
        Assert.Contains("more than one cab", s.Validate());
        for (var i = 0; i < 4; i++) s.CabLms[i] = s.CabLms[i] with { HubLm = "store-" + i };
        Assert.Null(s.Validate());
        Assert.Equal("GAMEPC-EXVS2IB-P2", CabLmFleet.RelayIdFor("GAMEPC", "EXVS2IB_P2"));
        Assert.True(CabLmFleet.RelayIdFor(new string('a', 70), "x").Length <= 64);
    }

    [Fact]
    public async Task Four_cabs_get_four_lms_that_share_everything_else_and_off_returns_to_one_shared_lm()
    {
        var (lm, game, locks) = Make();
        await using var _ = lm;
        var before = Directory.GetFiles(game, "*", SearchOption.AllDirectories).Select(f => (f, File.ReadAllText(f))).ToList();

        await lm.ApplyAsync(PerCab());
        var st = lm.Status();
        Assert.Equal(LmState.Running, st.State);
        Assert.Contains("4 LMs running", st.Message);
        Assert.Equal(4, st.Instances!.Count);
        Assert.All(st.Instances, i => Assert.Equal(LmState.Running, i.State));
        var opts = lm.CabLmRelayOptions();
        Assert.Equal(4, opts.Count);
        for (var i = 0; i < 4; i++)
        {
            var o = opts[i]!;
            Assert.Equal(IPAddress.Parse(LmIp(i + 1)), o.LanIp);                              // its own address
            Assert.Equal(new[] { IPAddress.Parse(CabIp(i + 1)) }, o.AllowedCabs.Addresses);   // only its own cab
            Assert.True(o.AnnounceToAllowedCabsOnly);                                         // no cab hears another LM (21-11)
            Assert.Equal("GAMEPC-" + Names[i].Replace('_', '-'), o.RelayId);                  // a store id of its own
            Assert.Equal(Path.GetFullPath(game), o.ReplayFolder);                             // one shared replay folder
            Assert.Equal(opts[0]!.TrafficLogDir, o.TrafficLogDir);
            Assert.Equal(1, o.LmSettings!.Groups![0]!.TimeRental);                            // same operator settings (time rental)
        }
        Assert.Equal(4, opts.Select(o => o!.RelayId).Distinct().Count());
        // each LM holds its own per-address lock, so a second Client or a standalone stand-in can't take the address
        foreach (var i in Enumerable.Range(1, 4))
            Assert.Throws<IOException>(() => new FileStream(LockPath(locks, LmIp(i)), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));

        // Off: back to the one shared LM, nothing per-cab left running or locked, game files untouched
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Local, LanIp = "127.0.0.9", DetectMs = 0 });
        st = lm.Status();
        Assert.Equal(LmState.Running, st.State);
        Assert.Null(st.Instances);
        Assert.Empty(lm.CabLmRelayOptions());
        Assert.Equal(IPAddress.Parse("127.0.0.9"), lm.LastRelayOptions!.LanIp);
        Assert.True(lm.LastRelayOptions.AllowedCabs.IsEmpty);
        Assert.False(lm.LastRelayOptions.AnnounceToAllowedCabsOnly);
        foreach (var i in Enumerable.Range(1, 4))
            using (new FileStream(LockPath(locks, LmIp(i)), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
        var after = Directory.GetFiles(game, "*", SearchOption.AllDirectories).Select(f => (f, File.ReadAllText(f))).ToList();
        Assert.Equal(before, after);

        // and on again, then LM Off: everything stops
        await lm.ApplyAsync(PerCab());
        Assert.Equal(4, lm.Status().Instances!.Count(i => i.State == LmState.Running));
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Off, OneLmPerCab = true, CabLms = PerCab().CabLms });
        Assert.Equal(LmState.Off, lm.Status().State);
        Assert.Null(lm.Status().Instances);
    }

    [Fact]
    public async Task A_missing_address_stops_only_that_cabs_lm_and_says_how_to_fix_it()
    {
        var (lm, _, _) = Make(adapters: 3);   // the 4th LM address isn't on this PC yet
        await using var __ = lm;
        await lm.ApplyAsync(PerCab());
        var st = lm.Status();
        Assert.Equal(LmState.Running, st.State);
        Assert.Contains("3 of 4", st.Message);
        var bad = st.Instances!.Single(i => i.State != LmState.Running);
        Assert.Equal(Names[3], bad.Folder);
        Assert.Contains("Network IPs", bad.Message);

        var s = PerCab(); s.CabLms[0] = s.CabLms[0] with { LmIp = CabIp(2) };   // a cab's own address
        await lm.ApplyAsync(s);
        Assert.Contains("cab's own address", lm.Status().Instances!.Single(i => i.Folder == Names[0]).Message);

        s = PerCab(); s.CabLms[3] = s.CabLms[3] with { Folder = "GONE" };
        await lm.ApplyAsync(s);
        Assert.Contains("No game folder named", lm.Status().Instances!.Single(i => i.Folder == "GONE").Message);
        Assert.Contains("No LM for: " + Names[3], lm.Status().Message);
    }

    [Fact]
    public void Settings_page_and_status_show_it_in_every_locale()
    {
        string Asset(string n) => Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(n)!);
        var html = Asset("settings.html");
        Assert.Contains("id=\"onelmpercab\"", html);
        Assert.Contains("id=\"cablms\"", html);
        var js = Asset("app.js");
        Assert.Contains("oneLmPerCab: $(\"#onelmpercab\")", js);
        Assert.Contains("lm.perCab", js);
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!;
        var keys = en.Where(kv => kv.Value is "One LM per cab (experimental)" or "Give each cab its own built-in LM" or "Hub LM name" or "Add game folders first.").Select(kv => kv.Key).ToList();
        Assert.Equal(4, keys.Count);
        foreach (var loc in new[] { "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{loc}.json"))!;
            foreach (var k in keys) Assert.False(string.IsNullOrWhiteSpace(t.GetValueOrDefault(k)), loc + " " + k);
        }
    }
}
