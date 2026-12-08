using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2LmStandin.Replays;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[EXV-51] Watch a replay: the Replays page's Watch button makes the built-in stand-in LM offer one replay.
/// The choice is in memory only, survives a restart of the built-in LM, and never writes into a game folder.</summary>
public class ReplayWatchClientTests
{
    static string TempDir(string tag)
    {
        var d = Path.Combine(Path.GetTempPath(), $"exvs2-{tag}-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(d);
        return d;
    }

    static ushort FreeUdpPort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return (ushort)((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    static byte[] ReplayJson(string name) => JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
    {
        ["format_version"] = 1,
        ["storage"] = new Dictionary<string, object>
        {
            [".data.m_SaveTimeUTC"] = new { type = 4, value = new[] { 1795546311u, 0u } },
            [".data.m_BattleInfo.m_PlayerInfo.[0].m_Name"] = new { type = 7, value = Convert.ToBase64String(Encoding.UTF8.GetBytes(name + "\0\0")) },
        },
    });

    static LmModule NewLm(string data, string locks) => new(data, new LogFeed())
    {
        Folders = () => new[] { new LmFolderLan("127.0.0.9", "127.0.0.9") },
        LockDir = locks,
        Discovery = false,
        RelayId = "watch-test",
    };

    [Fact]
    public async Task Watch_puts_the_replay_on_the_built_in_lm_keeps_it_across_a_restart_and_stop_clears_it()
    {
        var data = TempDir("watch-data");
        var locks = Path.Combine(data, "locks");
        Directory.CreateDirectory(locks);
        try
        {
            var body = Svd1.Body(ReplayJson("WATCH-A"));
            await using var lm = NewLm(data, locks);
            var s = new LmSettings { Mode = LmMode.Local, LanIp = "127.0.0.9", DetectMs = 0, DiscoveryPort = FreeUdpPort(), SessionPort = FreeUdpPort() };
            await lm.ApplyAsync(s);
            Assert.Equal(LmState.Running, lm.Status().State);
            Assert.Null(lm.LastRelayOptions!.WatchReplayBody);

            Assert.Null(await lm.SetWatchReplayAsync(body));
            Assert.Equal(LmState.Running, lm.Status().State);
            Assert.Equal(body, lm.LastRelayOptions!.WatchReplayBody);

            // the built-in LM restarts (for example to follow the cabs' LM address): still offering
            await lm.ApplyAsync(s.Clone());
            Assert.Equal(body, lm.LastRelayOptions!.WatchReplayBody);

            Assert.Null(await lm.SetWatchReplayAsync(null));
            Assert.Null(lm.LastRelayOptions!.WatchReplayBody);
            Assert.Null(lm.WatchReplayBody);
        }
        finally { Directory.Delete(data, true); }
    }

    [Fact]
    public async Task Watch_says_why_when_the_built_in_lm_is_off()
    {
        var data = TempDir("watch-off");
        try
        {
            await using var lm = NewLm(data, data);
            await lm.ApplyAsync(new LmSettings { Mode = LmMode.Off });
            var why = await lm.SetWatchReplayAsync(Svd1.Body(ReplayJson("WATCH-B")));
            Assert.NotNull(why);
            Assert.Contains("built-in stand-in LM is off", why);
            Assert.Null(lm.WatchReplayBody);
        }
        finally { Directory.Delete(data, true); }
    }

    [Fact]
    public void Replays_page_has_one_watch_button_and_a_plain_next_step()
    {
        var js = File.ReadAllText(Path.Combine(Root(), "src", "Exvs2.CardServer", "Web", "wwwroot", "replays.js"));
        Assert.Contains("/api/op/replays/watch", js);
        Assert.Contains("text: on ? \"Stop watching\" : \"Watch\"", js);
        Assert.Contains("Replay → Local", js);
    }

    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Exvs2CardServer.sln"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
