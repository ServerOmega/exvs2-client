using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-23] Loading a master list adds every listed server to the browser (idempotent by address+port),
/// optionally joins hubs when a card exists, auto-picks the active server, and merges duplicate saved-server rows.
/// </summary>
public sealed class MasterListImportTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mlimp-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    static ClientMasterList.Row Row(string name, string url, string regionCode = "", ClientMasterList.HubRow? hub = null) => new()
    {
        Name = name, MatchUrl = url, RegionCode = regionCode, Region = regionCode, Hub = hub,
    };

    static ClientMasterList.HubRow Hub(string host, bool card = true) => new()
    {
        Host = host, Port = 48100, CardSignin = card,
        HubKey = card ? "abcdefghijklmnopqrstuvwxyz0123456789ABCDE-_" : null,
    };

    [Fact]
    public void Ensure_is_idempotent_and_does_not_overwrite_a_custom_name()
    {
        var book = new ServerBook(_dir);
        var a = book.Add("mm.example.net:28090", "My custom name", "NA");
        var again = book.Ensure("http://mm.example.net:28090/match", "Official Name", "EU", out var added);
        Assert.False(added);
        Assert.Equal(a.Id, again.Id);
        Assert.Equal("My custom name", again.Label);
        Assert.Equal("NA", again.Region); // existing region kept
        Assert.Single(book.List());
    }

    [Fact]
    public void Add_still_updates_the_label_when_the_address_is_already_saved()
    {
        var book = new ServerBook(_dir);
        book.Add("mm.example.net:28090", "Old");
        var e = book.Add("http://mm.example.net:28090/match", "New");
        Assert.Equal("New", e.Label);
        Assert.Single(book.List());
    }

    [Fact]
    public void Import_adds_every_listed_server_once_even_when_run_twice()
    {
        var book = new ServerBook(_dir);
        var rows = new[]
        {
            Row("Alpha", "http://a.example.net:28090/match", "NA"),
            Row("Beta", "http://b.example.net:28090/match", "EU"),
        };
        var first = MasterListImport.Run(book, rows, hasCard: false, currentMatchUrl: "", preferRegion: null);
        Assert.Equal(2, first.Added.Count);
        Assert.Empty(first.Already);
        Assert.False(first.HasCard);
        Assert.Equal(MasterListImport.PickFirst, first.Pick);
        Assert.Equal("Alpha", first.Picked?.Name);
        Assert.Null(first.Hub);

        var second = MasterListImport.Run(book, rows, hasCard: false, currentMatchUrl: "", preferRegion: null);
        Assert.Empty(second.Added);
        Assert.Equal(2, second.Already.Count);
        Assert.Equal(2, book.List().Count);
        Assert.Equal("Alpha", book.List()[0].Label);
    }

    [Fact]
    public void Import_does_not_overwrite_a_user_renamed_entry()
    {
        var book = new ServerBook(_dir);
        book.Add("a.example.net:28090", "My Alpha");
        var r = MasterListImport.Run(book, new[] { Row("Alpha", "http://a.example.net:28090/match") }, false, "", null);
        Assert.Empty(r.Added);
        Assert.Equal("My Alpha", Assert.Single(book.List()).Label);
    }

    [Fact]
    public void Import_keeps_the_current_server_and_picks_by_region_or_first()
    {
        var book = new ServerBook(_dir);
        var rows = new[]
        {
            Row("Alpha", "http://a.example.net:28090/match", "NA"),
            Row("Beta", "http://b.example.net:28090/match", "EU"),
        };
        var kept = MasterListImport.Run(book, rows, false, "http://b.example.net:28090/match", "NA");
        Assert.Equal(MasterListImport.PickKept, kept.Pick);
        Assert.Equal("Beta", kept.Picked?.Label);

        var book2 = new ServerBook(Directory.CreateTempSubdirectory("mlimp2-").FullName);
        var region = MasterListImport.Run(book2, rows, false, "", "EU");
        Assert.Equal(MasterListImport.PickRegion, region.Pick);
        Assert.Equal("EU", region.PickRegion);
        Assert.Equal("Beta", region.Picked?.Name);

        var book3 = new ServerBook(Directory.CreateTempSubdirectory("mlimp3-").FullName);
        var miss = MasterListImport.Run(book3, rows, false, "", "JP");
        Assert.Equal(MasterListImport.PickRegionFallback, miss.Pick);
        Assert.Equal("Alpha", miss.Picked?.Name);
    }

    [Fact]
    public void Import_offers_card_signin_hubs_only_when_a_card_exists()
    {
        var book = new ServerBook(_dir);
        var hub = Hub("hub.example.net");
        var rows = new[]
        {
            Row("Alpha", "https://a.example.net:28090/match", "NA", hub),
            Row("NoHub", "http://b.example.net:28090/match", "EU"),
        };
        var none = MasterListImport.Run(book, rows, hasCard: false, "", null);
        Assert.Null(none.Hub);

        var with = MasterListImport.Run(book, rows, hasCard: true, "", null);
        Assert.True(with.HasCard);
        Assert.NotNull(with.Hub);
        Assert.Equal("hub.example.net", with.Hub!.Host);
        Assert.Equal(1, with.Hub.Offered);
        Assert.Equal(1, with.Hub.Skipped);
        Assert.Equal("Alpha", with.Hub.Name);
        Assert.NotNull(with.Hub.PassUrl);
    }

    [Fact]
    public void Merge_keeps_the_cab_referenced_row_and_a_custom_name()
    {
        var book = new ServerBook(_dir);
        var keep = book.Add("mm.example.net:28090", "host.example.net"); // generic-ish host label? it's not the url host
        // inject a duplicate with a different id
        var list = book.List();
        list.Add(new ServerBook.Entry { Id = "aabbccddeeff", Label = "My custom name", MatchUrl = keep.MatchUrl });
        File.WriteAllText(Path.Combine(_dir, "servers.json"), JsonSerializer.Serialize(list, ClientSettings.Json));
        Assert.Equal(2, book.List().Count);

        var changes = book.MergeDuplicates(preferId: null, referencedIds: new[] { "aabbccddeeff" });
        var survivor = Assert.Single(book.List());
        Assert.Equal("aabbccddeeff", survivor.Id);
        Assert.Equal("My custom name", survivor.Label);
        Assert.Equal(keep.Id, Assert.Single(changes).FromId);
        Assert.Equal("aabbccddeeff", changes[0].ToId);
    }

    [Fact]
    public void Merge_moves_a_secret_to_the_survivor_and_drops_the_other_row()
    {
        var book = new ServerBook(_dir);
        var a = book.Add("mm.example.net:28090", "A");
        book.SetSecret(a.Id, "fake-secret-one");
        var list = book.List();
        list.Add(new ServerBook.Entry { Id = "aabbccddeeff", Label = "B", MatchUrl = a.MatchUrl });
        File.WriteAllText(Path.Combine(_dir, "servers.json"), JsonSerializer.Serialize(list, ClientSettings.Json));
        book.MergeDuplicates(preferId: "aabbccddeeff");
        var survivor = Assert.Single(book.List());
        Assert.Equal("aabbccddeeff", survivor.Id);
        Assert.True(book.HasSecret(survivor.Id));
        Assert.False(book.HasSecret(a.Id));
        Assert.Equal("B", survivor.Label); // both names are custom; the preferred row keeps its own
    }

    [Fact]
    public void Merge_takes_a_custom_name_when_the_survivor_only_has_the_host_name()
    {
        var book = new ServerBook(_dir);
        var a = book.Add("mm.example.net:28090", "mm.example.net");
        var list = book.List();
        list.Add(new ServerBook.Entry { Id = "aabbccddeeff", Label = "West Coast", MatchUrl = a.MatchUrl });
        File.WriteAllText(Path.Combine(_dir, "servers.json"), JsonSerializer.Serialize(list, ClientSettings.Json));
        book.MergeDuplicates(preferId: a.Id);
        var survivor = Assert.Single(book.List());
        Assert.Equal(a.Id, survivor.Id);
        Assert.Equal("West Coast", survivor.Label);
    }

    [Fact]
    public async Task Client_startup_merges_duplicates_and_repoints_cab_references()
    {
        await using var c = await TestClient.Start();
        var keep = c.Rt.Servers.Add("127.0.0.1:28091", "Client default name");
        var list = c.Rt.Servers.List();
        list.Add(new ServerBook.Entry { Id = "aabbccddeeff", Label = "Pinned name", MatchUrl = keep.MatchUrl });
        File.WriteAllText(Path.Combine(c.Data, "servers.json"), JsonSerializer.Serialize(list, ClientSettings.Json));
        var dir = ParityFixtures.GameFolder(c.Dir, "Cab1");
        var fold = c.Rt.Games.Add(dir, "Cab 1");
        c.Rt.Games.SetMatchServer(fold.Id, "aabbccddeeff");

        var changes = c.Rt.DedupSavedServers();
        Assert.Contains(changes, m => m.FromId == keep.Id && m.ToId == "aabbccddeeff");
        Assert.Single(c.Rt.Servers.List());
        Assert.Equal("aabbccddeeff", c.Rt.Games.Find(fold.Id).MatchServerId);
        Assert.Equal("Pinned name", c.Rt.Servers.List()[0].Label);
        var choices = c.Rt.Parity.Match.ServerChoices();
        Assert.Single(choices);
    }

    [Fact]
    public async Task Use_and_settings_save_do_not_create_a_second_row_for_the_same_address()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/servers/add", new { matchUrl = "mm.example.net:28090", label = "Once" });
        await c.Post("api/op/settings", new { matchUrl = "http://mm.example.net:28090/match", matchLabel = "Twice" });
        Assert.Single((await c.Get("api/op/servers"))["servers"]!.AsArray());
    }

    [Fact]
    public async Task Import_api_adds_listed_servers_and_is_idempotent()
    {
        using var master = new LoopbackMaster("""
            {"service":"exvs2-master","servers":[
              {"id":"a","name":"Server A","regionCode":"NA","matchUrl":"http://a.example.net:28090/match",
               "hub":{"host":"hub.example.net","port":48100,"cardSignin":true,"hubKey":"abcdefghijklmnopqrstuvwxyz0123456789ABCDE-_"}},
              {"id":"b","name":"Server B","regionCode":"EU","matchUrl":"http://b.example.net:28090/match"}
            ]}
            """);
        await using var c = await TestClient.Start();
        await c.Post("api/op/servers/master", new { masters = master.Url });
        var first = await c.Post("api/op/servers/master/import", new { activate = "false", preferRegion = "" });
        Assert.True(first["ok"]!.GetValue<bool>());
        Assert.False(first["hasCard"]!.GetValue<bool>());
        Assert.Equal(2, first["added"]!.AsArray().Count);
        Assert.Equal("first", first["pick"]!.GetValue<string>());
        Assert.Equal(2, (await c.Get("api/op/servers"))["servers"]!.AsArray().Count);

        var second = await c.Post("api/op/servers/master/import", new { activate = "false" });
        Assert.Empty(second["added"]!.AsArray());
        Assert.Equal(2, second["already"]!.AsArray().Count);
        Assert.Equal(2, (await c.Get("api/op/servers"))["servers"]!.AsArray().Count);
    }

    [Fact]
    public async Task Import_api_joins_hubs_when_a_card_is_present()
    {
        using var master = new LoopbackMaster("""
            {"service":"exvs2-master","servers":[
              {"id":"a","name":"Server A","matchUrl":"http://a.example.net:28090/match",
               "hub":{"host":"hub.example.net","port":48100,"cardSignin":true,"hubKey":"abcdefghijklmnopqrstuvwxyz0123456789ABCDE-_"}}
            ]}
            """);
        await using var c = await TestClient.Start();
        c.Rt.Server!.Context.Cards.Create(CardKeys.Derive(FakeCard.Make(1).AccessCode, FakeCard.Make(1).ChipId), c.Rt.Config.Config);
        Assert.Equal(1, c.Rt.Server.Context.Cards.CardCount());
        await c.Post("api/op/servers/master", new { masters = master.Url });
        var r = await c.Post("api/op/servers/master/import", new { activate = "false" });
        Assert.True(r["hasCard"]!.GetValue<bool>());
        Assert.Equal("hub.example.net", r["hub"]!["host"]!.GetValue<string>());
        Assert.Equal(1, r["hub"]!["offered"]!.GetValue<int>());
    }

    private sealed class LoopbackMaster : IDisposable
    {
        readonly HttpListener _l;
        readonly CancellationTokenSource _cts = new();
        public string Url { get; }

        public LoopbackMaster(string json)
        {
            var port = Free();
            _l = new HttpListener();
            Url = $"http://127.0.0.1:{port}";
            _l.Prefixes.Add(Url + "/");
            _l.Start();
            _ = Task.Run(() => Serve(json));
        }

        async Task Serve(string json)
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var ctx = await _l.GetContextAsync();
                    var ok = ctx.Request.Url?.AbsolutePath.TrimEnd('/') == "/api/v1/servers";
                    ctx.Response.StatusCode = ok ? 200 : 404;
                    ctx.Response.ContentType = "application/json";
                    var bytes = Encoding.UTF8.GetBytes(ok ? json : "{}");
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        }

        static int Free()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _l.Close(); } catch { }
            _cts.Dispose();
        }
    }
}
