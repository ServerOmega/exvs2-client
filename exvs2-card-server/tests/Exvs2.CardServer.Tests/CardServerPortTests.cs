using System.Net;
using System.Net.Sockets;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Item 24 (2026-11-19): change the card server port from the web UI / Client window.</summary>
public class CardServerPortTests
{
    private static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    [Fact]
    public void Retarget_moves_only_addresses_on_the_old_port_and_keeps_the_host()
    {
        Assert.Equal("127.0.0.1:28181", CardServerPort.Retarget("127.0.0.1:28080", 28080, 28181));
        Assert.Equal("192.168.1.5:28181", CardServerPort.Retarget("192.168.1.5", 28080, 28181));   // no port = 28080
        Assert.Null(CardServerPort.Retarget("10.0.0.9:29000", 28080, 28181));                      // another card server: left alone
        Assert.Null(CardServerPort.Retarget(null, 28080, 28181));
        Assert.Equal("http://0.0.0.0:28181", CardServerPort.WithPort("http://0.0.0.0:28080", 28181));
        Assert.Equal("Use a port from 1024 to 65535.", CardServerPort.Problem(80, 28080));
    }

    [Fact]
    public async Task Port_in_use_is_refused_and_a_free_port_moves_the_card_server_and_chosen_folders()
    {
        await using var c = await TestClient.Start();
        var cur = CardServerPort.Current(c.Rt);
        string Folder(string dir, string server)
        {
            var g = Path.Combine(c.Dir, dir); Directory.CreateDirectory(g);
            File.WriteAllBytes(Path.Combine(g, "vsac29_Release.exe"), new byte[64]);
            File.WriteAllText(Path.Combine(g, "config.ini"), $"[config]\r\nServer={server}\r\n");
            return g;
        }
        var mine = c.Rt.Games.Add(Folder("CabA", $"127.0.0.1:{cur}"), "A");
        var other = c.Rt.Games.Add(Folder("CabB", "10.0.0.9:29000"), "B");

        // in use
        var busy = new TcpListener(IPAddress.Any, 0); busy.Start();
        var taken = ((IPEndPoint)busy.LocalEndpoint).Port;
        try
        {
            var plan = await c.Get($"api/op/settings/port?port={taken}");
            Assert.False(plan["free"]!.GetValue<bool>());
            Assert.Contains("already in use", plan["problem"]!.GetValue<string>());
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await c.PostRaw("api/op/settings/port", new { port = taken })).StatusCode);
        }
        finally { busy.Stop(); }

        // free: plan lists folder A (on our port) as changing, B (another server) as left alone
        var port = FreePort();
        var p2 = await c.Get($"api/op/settings/port?port={port}");
        Assert.True(p2["free"]!.GetValue<bool>());
        var fs = p2["folders"]!.AsArray();
        Assert.True(fs.Single(f => f!["id"]!.GetValue<string>() == mine.Id)!["willChange"]!.GetValue<bool>());
        Assert.False(fs.Single(f => f!["id"]!.GetValue<string>() == other.Id)!["willChange"]!.GetValue<bool>());

        var r = await c.Post("api/op/settings/port", new { port, folders = new[] { mine.Id, other.Id } });
        Assert.Equal($"http://127.0.0.1:{port}", r["webUrl"]!.GetValue<string>());
        Assert.Contains($"Server=127.0.0.1:{port}", File.ReadAllText(Path.Combine(c.Rt.Games.Find(mine.Id).Path, "config.ini")));
        Assert.Contains("Server=10.0.0.9:29000", File.ReadAllText(Path.Combine(c.Rt.Games.Find(other.Id).Path, "config.ini")));
        Assert.True(c.Rt.Games.State(mine.Id).CanUndo);   // backed up, undoable like any Game folders save
        Assert.Contains($":{port}", File.ReadAllText(c.Rt.Config.Path!));

        // only the card server restarts, now on the new port; the web UI answers there
        for (var i = 0; i < 50 && (CardServerPort.Current(c.Rt) != port || c.Rt.WebUrl != $"http://127.0.0.1:{port}"); i++) await Task.Delay(100);
        Assert.Equal(port, CardServerPort.Current(c.Rt));
        Assert.Equal($"http://127.0.0.1:{port}", c.Rt.WebUrl);
        using var http = new HttpClient { BaseAddress = new Uri(c.Rt.WebUrl + "/") };
        Assert.True((await http.GetAsync("api/status")).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Settings_and_setup_pages_have_the_port_editor()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        Assert.Contains("id=\"portsec\"", await c.Http.GetStringAsync("settings"));
        var js = await c.Http.GetStringAsync("app.js");
        Assert.Contains("mountPortEditor($(\"#portsec .portbox\"))", js);
        Assert.DoesNotContain("data-step=port", js);   // [2026-12-03] the port is in Settings only (default 28080)
        Assert.Contains("$(\"#wizskip\").addEventListener(\"click\", skip)", js);   // [2026-11-21] the wizard's Skip
    }
}
