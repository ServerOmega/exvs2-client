using System.Net;
using System.Net.Sockets;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-19] The relay built into the Client: optional (off unless Relay is picked), one per LAN IP with the
/// standalone relay / stand-in (same per-IP lock, both ways), and the token never in the log. No hub needed.
/// </summary>
public class EmbeddedRelayTests
{
    static ushort FreeUdpPort() { using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); return (ushort)((IPEndPoint)u.Client.LocalEndPoint!).Port; }

    private static (LmModule Lm, LogFeed Log, string LockDir) Make()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2relay-" + Guid.NewGuid().ToString("n")[..8]);
        var lockDir = Path.Combine(dir, "locks"); Directory.CreateDirectory(lockDir);
        var log = new LogFeed();
        var lm = new LmModule(dir, log)
        {
            Folders = () => new[] { new LmFolderLan("127.0.0.9", "127.0.0.9") },
            LockDir = lockDir, SessionPort = FreeUdpPort(), DiscoveryPort = FreeUdpPort(), Discovery = false,
            HubLister = (s, ct) => Task.FromResult<IReadOnlyList<Exvs2LmStandin.Relay.LmListing>>(Array.Empty<Exvs2LmStandin.Relay.LmListing>()),
        };
        return (lm, log, lockDir);
    }

    [Fact]
    public void Relay_is_off_unless_picked()
    {
        Assert.Equal(LmMode.Local, new LmSettings().Mode);   // built-in LM only; relaying to a hub is opt-in
        Assert.Equal(48100, new LmSettings().HubPort);
    }

    [Fact]
    public async Task A_standalone_relay_holding_this_IP_keeps_the_embedded_one_off_and_vice_versa()
    {
        var (lm, _, lockDir) = Make();
        await using var _lm = lm;
        lm.SetRelayToken(new string('t', 40));
        var lockName = Path.Combine(lockDir, Exvs2LmStandin.Cli.FriendlyText.InstanceLockName("127.0.0.9") + ".lock");
        using (new FileStream(lockName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))   // the standalone relay's lock
        {
            await lm.ApplyAsync(new LmSettings { Mode = LmMode.Relay, LanIp = "127.0.0.9", DetectMs = 0, HubHost = "127.0.0.1", HubPort = FreeUdpPort() });
            Assert.Equal(LmState.Blocked, lm.Status().State);
        }
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Relay, LanIp = "127.0.0.9", DetectMs = 0, HubHost = "127.0.0.1", HubPort = FreeUdpPort() });
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Throws<IOException>(() => new FileStream(lockName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));   // a standalone start now fails
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Off });
        Assert.Equal(LmState.Off, lm.Status().State);
        using (new FileStream(lockName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }   // released when turned off
    }

    [Fact]
    public async Task The_relay_token_is_never_logged()
    {
        var (lm, log, _) = Make();
        await using var _lm = lm;
        const string token = "fake-relay-token-0123456789abcdef";
        lm.SetRelayToken(token);
        Assert.True(lm.RelayTokenSet);
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Relay, LanIp = "127.0.0.9", DetectMs = 0, HubHost = "127.0.0.1", HubPort = FreeUdpPort() });
        await lm.SeatMapAsync();
        await lm.StopAsync();
        var lines = log.Since(0, LogFeed.Capacity);
        Assert.NotEmpty(lines);
        Assert.DoesNotContain(lines, l => l.Text.Contains(token, StringComparison.Ordinal));
        Assert.DoesNotContain(token, lm.Status().Message);
    }
}
