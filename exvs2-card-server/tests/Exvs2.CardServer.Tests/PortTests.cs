using System.Net;
using System.Net.Sockets;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Hosting;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Tests;

/// <summary>Drop-in replacement: the game port is 28080 by default, and a busy port gives a readable message.</summary>
public class PortTests
{
    [Fact]
    public void Default_game_port_is_the_old_servers_28080_and_admin_owner_stay_off_it()
    {
        var cfg = new ServerConfig();
        Assert.Equal("http://0.0.0.0:28080", cfg.Listen.Game);
        Assert.Equal(28080, ListenConfig.DefaultGamePort);
        Assert.EndsWith(":28105", cfg.Listen.Admin);
        Assert.EndsWith(":28106", cfg.Listen.Owner);
        ConfigLoader.Validate(cfg);
    }

    [Fact]
    public void A_port_in_use_is_found_before_start_with_a_close_the_old_server_message()
    {
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        try
        {
            int port = ((IPEndPoint)blocker.LocalEndpoint).Port;
            var cfg = TestServer.BaseConfig();
            cfg.Listen.Game = $"http://127.0.0.1:{port}";
            var clashes = PortCheck.FindInUse(cfg);
            var game = Assert.Single(clashes);
            Assert.Equal(("game", port), (game.Listener, game.Port));
            var msg = PortCheck.Message(game);
            Assert.Contains("Close the old card server first", msg);
            Assert.Contains("listen.game", msg);

            cfg.Listen.Game = "http://127.0.0.1:0";
            cfg.Listen.Owner = $"http://127.0.0.1:{port}";
            var owner = Assert.Single(PortCheck.FindInUse(cfg));
            Assert.Contains("listen.owner", PortCheck.Message(owner));
            cfg.Listen.OwnerEnabled = false;
            Assert.Empty(PortCheck.FindInUse(cfg));
        }
        finally { blocker.Stop(); }
    }

    [Fact]
    public async Task Kestrel_failing_on_a_busy_port_is_recognised()
    {
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-port-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var cfg = TestServer.BaseConfig();
            cfg.DataDir = dir;
            cfg.Listen.Game = $"http://127.0.0.1:{((IPEndPoint)blocker.LocalEndpoint).Port}";
            var h = ServerHost.Build(new LoadedConfig(cfg, null, dir), consoleLog: false);
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => h.App.StartAsync());
            Assert.True(PortCheck.IsAddressInUse(ex), ex.GetType().FullName);
            Assert.Contains("close the old card server first", PortCheck.GenericMessage(cfg));
            await h.App.DisposeAsync();
        }
        finally { blocker.Stop(); SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
