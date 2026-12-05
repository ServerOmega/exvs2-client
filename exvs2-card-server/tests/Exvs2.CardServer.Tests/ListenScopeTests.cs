using System.Net;
using System.Net.Sockets;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Local.Lm;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24 security audit M8] The game/web port answers on 127.0.0.1 while every cab is local and LAN
/// access is off; cardserver.json keeps its 0.0.0.0 address.</summary>
public class ListenScopeTests
{
    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.0.0.1:28080", true)]
    [InlineData("127.0.0.2:28081", true)]
    [InlineData("localhost:28080", true)]
    [InlineData("http://127.0.0.1:28080/", true)]
    [InlineData("[::1]:28080", true)]
    [InlineData("::1", true)]
    [InlineData("192.168.1.20:28080", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData("0.0.0.0:28080", false)]
    [InlineData("[fe80::1]:28080", false)]
    [InlineData("cardserver.example:28080", false)]
    public void Loopback_server_addresses(string? server, bool loopback) =>
        Assert.Equal(loopback, ListenScope.IsLoopbackServer(server));

    [Fact]
    public void Loopback_only_when_lan_access_is_off_and_every_cab_is_local()
    {
        Assert.True(ListenScope.LoopbackOnly(false, new[] { "127.0.0.1:28080", "127.0.0.1:28081", null }));
        Assert.True(ListenScope.LoopbackOnly(false, Array.Empty<string?>()));
        Assert.False(ListenScope.LoopbackOnly(true, new[] { "127.0.0.1:28080" }));
        Assert.False(ListenScope.LoopbackOnly(false, new[] { "127.0.0.1:28080", "192.168.1.20:28080" }));
    }

    [Fact]
    public void Only_any_address_endpoints_are_narrowed()
    {
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 28080), ListenScope.Narrow(new IPEndPoint(IPAddress.Any, 28080), true));
        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 28080), ListenScope.Narrow(new IPEndPoint(IPAddress.IPv6Any, 28080), true));
        Assert.Equal(new IPEndPoint(IPAddress.Any, 28080), ListenScope.Narrow(new IPEndPoint(IPAddress.Any, 28080), false));
        var lan = new IPEndPoint(IPAddress.Parse("192.168.1.20"), 28080);
        Assert.Equal(lan, ListenScope.Narrow(lan, true));
    }

    static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    [Theory]
    [InlineData(true, "127.0.0.1")]
    [InlineData(false, "0.0.0.0")]
    public async Task Host_binds_the_game_ports_where_the_scope_says(bool loopbackOnly, string host)
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-scope-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var cfg = TestServer.BaseConfig();
            cfg.DataDir = dir;
            int game = FreePort(), extra = FreePort();
            cfg.Listen.Game = $"http://0.0.0.0:{game}";
            cfg.Listen.ExtraGame = new() { new ExtraGameListen { Url = $"http://0.0.0.0:{extra}", Server = "test" } };
            var h = ServerHost.Build(new LoadedConfig(cfg, null, dir), consoleLog: false, ext: new HostExtensions { GameLoopbackOnly = () => loopbackOnly });
            await h.App.StartAsync();
            try
            {
                var addrs = h.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
                Assert.Contains($"http://{host}:{game}", addrs);
                Assert.Contains($"http://{host}:{extra}", addrs);
                Assert.Equal($"http://0.0.0.0:{game}", cfg.Listen.Game);   // the saved address is untouched
            }
            finally { await h.App.StopAsync(); await h.App.DisposeAsync(); }
        }
        finally { SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void Same_hub_compares_host_case_insensitively_and_port()
    {
        var saved = new LmSettings { HubHost = "hub.example", HubPort = 48100 };
        Assert.True(LmModule.SameHub(new LmSettings { HubHost = " HUB.example ", HubPort = 48100 }, saved));
        Assert.False(LmModule.SameHub(new LmSettings { HubHost = "hub.example", HubPort = 48101 }, saved));
        Assert.False(LmModule.SameHub(new LmSettings { HubHost = "other.example", HubPort = 48100 }, saved));
    }
}
