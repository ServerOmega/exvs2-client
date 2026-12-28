using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Net;
using Exvs2LmStandin.Discovery;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Settings → LM → Keep the built-in LM on even if another LM is on this network.
/// Off by default: another LM still blocks start and still stops a running built-in LM.
/// On: Local, Relay, and one-LM-per-cab start and stay up while another LM is announcing.
/// Uses this PC's real LAN addresses: on Linux a loopback bind does not hear broadcasts.
/// </summary>
public sealed class IgnoreOtherLmsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "exvs2-ignorelm-" + Guid.NewGuid().ToString("n")[..10]);
    public IgnoreOtherLmsTests() { Directory.CreateDirectory(_dir); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    static ushort FreeUdpPort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return (ushort)((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    static (string Lan, string Other) LanPair()
    {
        var ips = LmLanPick.Enumerate().Where(LmLanPick.Usable).Select(c => c.Address.ToString()).Distinct().ToList();
        if (ips.Count == 0) throw new InvalidOperationException("This test needs a LAN IPv4 on this PC.");
        var lan = ips[0];
        var other = ips.Skip(1).FirstOrDefault() ?? "127.0.0.1";
        if (other == lan) other = "127.0.0.1";
        return (lan, other);
    }

    LmModule Make(string lan, string cab, ushort disc, ushort sess)
    {
        var data = Path.Combine(_dir, "data-" + lan.Replace('.', '-'));
        var locks = Path.Combine(_dir, "locks");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(locks);
        return new LmModule(data, new LogFeed())
        {
            Folders = () => new[] { new LmFolderLan(cab, lan) },
            LockDir = locks,
            Discovery = true,
            DiscoveryPort = disc,
            SessionPort = sess,
            RelayId = "ignore-lm",
            HubLister = (_, _) => Task.FromResult<IReadOnlyList<Exvs2LmStandin.Relay.LmListing>>(Array.Empty<Exvs2LmStandin.Relay.LmListing>()),
        };
    }

    static LmSettings Local(string lan, bool ignore, int detectMs) => new()
    {
        Mode = LmMode.Local, LanIp = lan, DetectMs = detectMs, IgnoreOtherLms = ignore, AnnounceIntervalMs = 200,
    };

    [Fact]
    public void Off_by_default_and_old_client_json_stays_off()
    {
        Assert.False(new LmSettings().IgnoreOtherLms);
        Assert.False(JsonSerializer.Deserialize<LmSettings>("{\"detectMs\":800}", Web)!.IgnoreOtherLms);
        var on = JsonSerializer.Deserialize<LmSettings>(JsonSerializer.Serialize(new LmSettings { IgnoreOtherLms = true }, Web), Web)!;
        Assert.True(on.IgnoreOtherLms);
        Assert.Contains("ignoreOtherLms", JsonSerializer.Serialize(new LmSettings { IgnoreOtherLms = true }, Exvs2.CardServer.Web.ClientSettings.Json), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Off_another_lm_still_blocks_start()
    {
        var (lan, other) = LanPair();
        var disc = FreeUdpPort();
        var sess = FreeUdpPort();
        using var fake = FakeOtherLm.Start(other, disc);
        await using var lm = Make(lan, other, disc, sess);
        await lm.ApplyAsync(Local(lan, ignore: false, detectMs: 1500));
        Assert.Equal(LmState.Blocked, lm.Status().State);
        Assert.Contains("Another LM answered", lm.Status().Message);
        Assert.Contains("21-11", lm.Status().Message);
    }

    [Fact]
    public async Task On_local_lm_starts_while_another_lm_is_announcing()
    {
        var (lan, other) = LanPair();
        var disc = FreeUdpPort();
        var sess = FreeUdpPort();
        using var fake = FakeOtherLm.Start(other, disc);
        await using var lm = Make(lan, other, disc, sess);
        await lm.ApplyAsync(Local(lan, ignore: true, detectMs: 1500));
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Contains("Other LMs on this network are ignored", lm.Status().Message);
        Assert.DoesNotContain("Another LM answered", lm.Status().Message);
    }

    [Fact]
    public async Task On_relay_lm_starts_while_another_lm_is_announcing()
    {
        var (lan, other) = LanPair();
        var disc = FreeUdpPort();
        var sess = FreeUdpPort();
        using var fake = FakeOtherLm.Start(other, disc);
        await using var lm = Make(lan, other, disc, sess);
        lm.SetRelayToken(new string('t', 40));
        await lm.ApplyAsync(new LmSettings
        {
            Mode = LmMode.Relay, LanIp = lan, DetectMs = 1500, IgnoreOtherLms = true,
            HubHost = "127.0.0.1", HubPort = FreeUdpPort(), AnnounceIntervalMs = 200,
        });
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Contains("relaying to the hub", lm.Status().Message);
        Assert.Contains("Other LMs on this network are ignored", lm.Status().Message);
    }

    [Fact]
    public async Task Off_another_lm_appearing_asks_the_client_to_stop_the_built_in_lm()
    {
        var (lan, other) = LanPair();
        var disc = FreeUdpPort();
        var sess = FreeUdpPort();
        await using var lm = Make(lan, other, disc, sess);
        await lm.ApplyAsync(Local(lan, ignore: false, detectMs: 0));
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.False(lm.OtherLmSeenWhileRunning);
        using var fake = FakeOtherLm.Start(other, disc);
        Assert.True(await WaitSeenAsync(lm), "the running LM never saw the other LM");
        Assert.True(lm.ShouldStopForOtherLm);
        Assert.Equal(LmState.Running, lm.Status().State);
    }

    [Fact]
    public async Task On_another_lm_appearing_does_not_ask_the_client_to_stop()
    {
        var (lan, other) = LanPair();
        var disc = FreeUdpPort();
        var sess = FreeUdpPort();
        await using var lm = Make(lan, other, disc, sess);
        await lm.ApplyAsync(Local(lan, ignore: true, detectMs: 0));
        Assert.Equal(LmState.Running, lm.Status().State);
        using var fake = FakeOtherLm.Start(other, disc);
        Assert.True(await WaitSeenAsync(lm), "the running LM never saw the other LM");
        Assert.False(lm.ShouldStopForOtherLm);
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Contains("Other LMs on this network are ignored", lm.Status().Message);
    }

    [Fact]
    public async Task Off_one_lm_per_cab_still_blocks_when_another_lm_answers()
    {
        var (lan, other) = LanPair();
        var disc = FreeUdpPort();
        var sess = FreeUdpPort();
        using var fake = FakeOtherLm.Start(other, disc);
        await using var lm = MakeFleet(lan, other, disc, sess);
        await lm.ApplyAsync(Fleet(lan, ignore: false, detectMs: 1500));
        Assert.Equal(LmState.Blocked, lm.Status().State);
        Assert.Contains("per-cab LMs stay off", lm.Status().Message);
    }

    [Fact]
    public async Task On_one_lm_per_cab_starts_when_another_lm_answers()
    {
        var (lan, other) = LanPair();
        var disc = FreeUdpPort();
        var sess = FreeUdpPort();
        using var fake = FakeOtherLm.Start(other, disc);
        await using var lm = MakeFleet(lan, other, disc, sess);
        await lm.ApplyAsync(Fleet(lan, ignore: true, detectMs: 1500));
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Contains("Other LMs on this network are ignored", lm.Status().Message);
    }

    [Fact]
    public void Health_check_does_not_block_when_ignore_other_lms_is_on()
    {
        var folders = new[] { new LmHealthFolder("Cab1", "127.0.41.9", "127.0.41.9", "127.0.0.1:28080", 1, true) };
        var adapters = new[] { new LmLanCandidate("lo", IPAddress.Parse("127.0.41.9"), 8, true, true, true, 1) };
        var blocked = LmHealthCheck.Run(folders, adapters, Snap(other: true, state: LmState.Blocked, ignore: false), thisPcOnly: true);
        Assert.Contains(blocked.Items, i => i.Id == "other_lm" && i.Level == LmHealthLevel.Bad);
        var kept = LmHealthCheck.Run(folders, adapters, Snap(other: false, state: LmState.Running, ignore: true, heard: 1), thisPcOnly: true);
        Assert.DoesNotContain(kept.Items, i => i.Id == "other_lm" && i.Level == LmHealthLevel.Bad);
        Assert.Contains(kept.Items, i => i.Id == "other_lm" && i.Level == LmHealthLevel.Ok && i.Message.Contains("ignored", StringComparison.Ordinal));
        Assert.Contains(kept.Items, i => i.Id == "lm_running" && i.Level == LmHealthLevel.Ok);
    }

    [Fact]
    public void Settings_page_has_the_switch_off_by_default()
    {
        string Asset(string n) => Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(n)!);
        var html = Asset("settings.html");
        Assert.Contains("id=\"ignoreotherlms\"", html);
        Assert.Contains("Keep the built-in LM on even if another LM is on this network", html);
        Assert.Contains("id=\"ignoreotherlmsnow\"", html);
        Assert.Contains("This setting is on.", html);
        var js = Asset("app.js");
        Assert.Contains("ignoreOtherLms: $(\"#ignoreotherlms\")", js);
        Assert.Contains("s.lm.ignoreOtherLms", js);
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!;
        Assert.Contains(en.Values, v => v == "Keep the built-in LM on even if another LM is on this network");
        Assert.Contains(en.Values, v => v.StartsWith("This setting is on.", StringComparison.Ordinal));
    }

    LmModule MakeFleet(string lan, string cab, ushort disc, ushort sess)
    {
        var data = Path.Combine(_dir, "fleet-data");
        var locks = Path.Combine(_dir, "locks");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(locks);
        return new LmModule(data, new LogFeed())
        {
            Folders = () => new[] { new LmFolderLan(cab, lan, "CabA") },
            LockDir = locks, Discovery = true, DiscoveryPort = disc, SessionPort = sess, RelayId = "fleet",
        };
    }

    static LmSettings Fleet(string lan, bool ignore, int detectMs) => new()
    {
        Mode = LmMode.Local, DetectMs = detectMs, IgnoreOtherLms = ignore, OneLmPerCab = true, AnnounceIntervalMs = 200,
        CabLms = { new CabLmBinding { Folder = "CabA", LmIp = lan } },
    };

    static LmHealthSnapshot Snap(bool other, LmState state, bool ignore, int heard = 0) =>
        new(true, "127.0.0.1:28080", LmMode.Local, state, "127.0.41.9", other, heard, false, null, DateTimeOffset.UnixEpoch,
            IgnoreOtherLms: ignore);

    static async Task<bool> WaitSeenAsync(LmModule lm)
    {
        for (var i = 0; i < 40; i++)
        {
            if (lm.OtherLmSeenWhileRunning) return true;
            await Task.Delay(50);
        }
        return lm.OtherLmSeenWhileRunning;
    }

    /// <summary>A second LM on another address: periodic role-2 announces, and a direct reply to a cab probe.</summary>
    sealed class FakeOtherLm : IDisposable
    {
        readonly UdpClient _sock;
        readonly CancellationTokenSource _cts = new();
        readonly IPAddress _ip;
        readonly ushort _port;

        FakeOtherLm(string ip, ushort port)
        {
            _ip = IPAddress.Parse(ip);
            _port = port;
            _sock = new UdpClient(AddressFamily.InterNetwork);
            _sock.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _sock.Client.Bind(new IPEndPoint(_ip, port));
            _sock.EnableBroadcast = true;
            _ = Task.Run(ReceiveLoop);
            _ = Task.Run(AnnounceLoop);
        }

        public static FakeOtherLm Start(string ip, ushort port) => new(ip, port);

        byte[] Packet(uint flag) => new DiscoveryPacket
        {
            Address = _ip, Port = _port, Role = DiscoveryPacket.RoleLm, Flag = flag, SessionPort = 48000, Group = 2,
        }.ToBytes();

        async Task ReceiveLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await _sock.ReceiveAsync(_cts.Token); } catch { return; }
                if (!DiscoveryPacket.TryParse(r.Buffer, out var pkt) || !pkt.IsClient) continue;
                try { await _sock.SendAsync(Packet(1), new IPEndPoint(r.RemoteEndPoint.Address, _port)); } catch { }
            }
        }

        async Task AnnounceLoop()
        {
            var payload = Packet(0);
            while (!_cts.IsCancellationRequested)
            {
                try { await _sock.SendAsync(payload, new IPEndPoint(IPAddress.Broadcast, _port)); } catch { }
                try { await Task.Delay(200, _cts.Token); } catch { return; }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _sock.Dispose();
            _cts.Dispose();
        }
    }
}
