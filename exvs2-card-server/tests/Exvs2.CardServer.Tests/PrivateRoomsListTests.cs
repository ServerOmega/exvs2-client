using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08 private rooms] Private custom rooms listed redacted by newer matchmakers: locked rows on the Open rooms tab
/// and a clickable "Private" pill on the Players page, both opening one shared code prompt. Fake data.</summary>
public sealed class PrivateRoomsListTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    private sealed class Recorder(string body) : HttpMessageHandler
    {
        public List<string> Urls { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Urls.Add(r.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    const string Newer = """
        {"players":[
          {"name":"Kamille","state":"searching","mode":"tag-solo","room":{"kind":"private"},
           "privateRoom":{"kind":"private","id":77,"name":"Night Owls","mode":"solo","members":2,"limit":4,"open":true,"code":"ABC123","members_list":[1,2]}},
          {"name":"Haman","state":"idle","room":{"kind":"private"}}],
         "publicRooms":[{"kind":"public","id":5,"name":"Open Lobby","members":1,"limit":8}],
         "privateRooms":[{"kind":"private","id":77,"name":"Night Owls","members":2,"limit":4,"open":true},
                         {"kind":"private","name":"no id"},
                         {"kind":"public","id":5}]}
        """;

    [Fact]
    public async Task Client_asks_for_private_rooms_and_reads_the_redacted_handle()
    {
        var h = new Recorder(Newer);
        var r = await new PlayerListClient(h).FetchAsync("http://mm.example:28090/match", default);
        Assert.Contains(h.Urls, u => u.EndsWith("/players?privateRooms=1", StringComparison.Ordinal));
        var priv = Assert.Single(r.PrivateRooms);
        Assert.Equal(77, priv.Id);
        Assert.Equal("Night Owls", priv.Name);
        Assert.Equal(PlayerRoom.Private, priv.Kind);
        Assert.Single(r.PublicRooms);
        var k = r.Players.Single(p => p.Name == "Kamille");
        Assert.Equal(PlayerRoom.Private, k.Room!.Kind);
        Assert.Null(k.Room.Id);                       // the old field stays kind only
        Assert.Equal(77, k.PrivateRoom!.Id);
        Assert.Null(r.Players.Single(p => p.Name == "Haman").PrivateRoom);   // older shape: plain pill
        var json = System.Text.Json.JsonSerializer.Serialize(k);
        Assert.DoesNotContain("ABC123", json);
        Assert.DoesNotContain("members_list", json);
    }

    [Fact]
    public async Task Older_matchmaker_without_private_rooms_adds_nothing()
    {
        var h = new Recorder("""{"players":[{"name":"Haman","state":"idle","room":{"kind":"private"}}],"publicRooms":[{"kind":"public","id":5}]}""");
        var r = await new PlayerListClient(h).FetchAsync("http://mm.example:28090/match", default);
        Assert.Empty(r.PrivateRooms);
        Assert.Null(r.Players.Single().PrivateRoom);
        Assert.Single(r.PublicRooms);
    }

    [Fact]
    public void Clean_locked_keeps_only_private_rooms_with_an_id()
    {
        Assert.Null(PlayerRoom.CleanLocked(JsonNode.Parse("""{"kind":"private"}""")));
        Assert.Null(PlayerRoom.CleanLocked(JsonNode.Parse("""{"kind":"public","id":3}""")));
        var p = PlayerRoom.CleanLocked(JsonNode.Parse("""{"kind":"private","id":9,"name":"X","limit":4,"members":4,"open":false}"""));
        Assert.Equal(9, p!.Id);
        Assert.Equal(4, p.Members);
        Assert.False(p.Open);
    }

    [Fact]
    public async Task Open_rooms_list_includes_private_rooms_after_public_ones_with_their_kind()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        // shape only: the view marks private rooms
        var lr = new ClientRooms.ListedRoom(new PlayerRoom(PlayerRoom.Private, 77, "Night Owls"), "s1", "Server one", true);
        var v = System.Text.Json.JsonSerializer.Serialize(lr.View());
        Assert.Contains("\"kind\":\"private\"", v);
        Assert.Contains("\"roomId\":77", v);
        var js = Asset("rooms.js");
        Assert.Contains("window.exvs2PrivateRoomPrompt(x", js);
        var html = await c.Http.GetStringAsync("rooms");
        Assert.Contains("Private rooms are listed with a lock", html);
        Assert.DoesNotContain("Private rooms aren't listed", html);
    }

    [Fact]
    public void Players_page_private_pill_opens_the_same_prompt_and_full_or_closed_is_a_plain_pill()
    {
        var js = Asset("parity.js");
        Assert.Contains("window.exvs2PrivateRoomPrompt({ roomId: pr.id, name: pr.name })", js);
        Assert.Contains("if (full || pr.open === false) td.append(", js);
        Assert.Contains("p.privateRoom && p.privateRoom.id ? p.privateRoom : null", js);
    }

    [Fact]
    public void Shared_code_prompt_joins_by_code_checks_the_room_and_shows_one_line_errors()
    {
        var js = Asset("app.js");
        Assert.Contains("window.exvs2PrivateRoomPrompt = (room, opts = {})", js);
        Assert.Contains("api(\"/api/card/rooms/join\", { code })", js);
        Assert.Contains("got !== room.roomId", js);
        Assert.Contains("api(\"/api/card/rooms/leave\", { roomId: got })", js);
        Assert.Contains("That code doesn't match an open room today.", js);
    }

    [Fact]
    public void Sort_puts_private_rooms_after_public_ones_inside_each_group()
    {
        var node = FindNode();
        if (node is null) return;
        var js = Asset("rooms.js");
        int a = js.IndexOf("  const joinable = x =>", StringComparison.Ordinal), b = js.IndexOf("  const lock = () =>", StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a);
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-privrooms-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var f = Path.Combine(dir, "t.js");
            File.WriteAllText(f, js[a..b] + """

                const R = (name, members, limit, open, kind) => ({ name, members, limit, open, kind });
                const rooms = [R("priv-open", 1, 4, true, "private"), R("pub-full", 4, 4, true, "public"), R("pub-open", 1, 4, true, "public"),
                  R("priv-full", 4, 4, true, "private"), R("pub-open-2", 0, 4, true, "public"), R("priv-later", 0, 4, false, "private")];
                console.log(openRoomOrder(rooms).map(x => x.name).join(","));
                """);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(f);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            Assert.Equal("pub-open,pub-open-2,priv-open,priv-later,pub-full,priv-full", o.Trim());
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append("/usr/bin").Append("/usr/local/bin"))
            foreach (var n in new[] { "node", "node.exe" })
                if (File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }
}
