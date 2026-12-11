using System.Net;
using System.Text;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-08] Which servers cross-match with each other, from the player's own master list (exvs2-server docs/MASTER-SERVER.md,
/// "crossMatch"). The Servers tab shows a colored chip per group, "Matches with ..." and "Own players only"; an older master
/// that says nothing shows nothing. All names and hosts below are made up (example.net); the Client names nothing itself.
/// </summary>
public sealed class CrossMatchLinksTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("xmatch-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class FakeMaster(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    private static string Srv(string id, string name, string host, string? crossMatch) =>
        $$"""{"id":"{{id}}","name":"{{name}}","matchUrl":"http://{{host}}.example.net:28090/match"{{(crossMatch is null ? "" : ",\"crossMatch\":" + crossMatch)}}}""";

    private static string Listing(params string[] servers) => """{"service":"exvs2-master","count":0,"servers":[""" + string.Join(",", servers) + "]}";

    // Alpha - Bravo - (Charlie) linked as a chain, Delta alone (own players only), Echo from an older master (no crossMatch)
    private static readonly string Typical = Listing(
        Srv("m-a", "Alpha", "alpha", """{"group":"m-a","with":["m-b"]}"""),
        Srv("m-b", "Bravo", "bravo", """{"group":"m-a","with":["m-a","m-c"]}"""),
        Srv("m-c", "Charlie", "charlie", """{"group":"m-a","with":["m-b"]}"""),
        Srv("m-d", "Delta", "delta", """{"group":"","with":[]}"""),
        Srv("m-e", "Echo", "echo", null));

    private async Task<IReadOnlyList<ClientMasterList.Row>> Fetch(string json = "")
    {
        var l = new ClientMasterList(_dir, new FakeMaster(json.Length > 0 ? json : Typical));
        l.SetUrl("http://master.example.net:28200");
        return (await l.FetchAsync(default)).Rows;
    }

    private static ServerBook.Entry Saved(string host, string label, string id) => new() { Id = id, Label = label, MatchUrl = $"http://{host}.example.net:28090/match" };

    private static List<ServerBook.Entry> Book() => new()
    {
        Saved("alpha", "Alpha", "s1"), Saved("bravo", "Bravo", "s2"), Saved("charlie", "Charlie", "s3"), Saved("delta", "Delta", "s4"), Saved("echo", "Echo", "s5"),
    };

    // ---- reading the master's answer ----

    [Fact]
    public async Task Ids_become_addresses_so_the_link_info_survives_merging_lists()
    {
        var rows = await Fetch();
        var a = rows.Single(r => r.Name == "Alpha").CrossMatch!;
        Assert.Equal(new[] { "bravo.example.net:28090/match" }, a.WithKeys);
        Assert.Equal("alpha.example.net:28090/match", a.GroupKey);   // the group is named by its lowest-id member
        Assert.Equal(2, rows.Single(r => r.Name == "Bravo").CrossMatch!.WithKeys.Count);
        Assert.Equal("", rows.Single(r => r.Name == "Delta").CrossMatch!.GroupKey);
        Assert.Null(rows.Single(r => r.Name == "Echo").CrossMatch);   // an older master: unknown, not "own players only"
    }

    [Fact]
    public async Task Hostile_link_data_is_cleaned_and_a_masters_own_address_keys_are_ignored()
    {
        var many = string.Join(",", Enumerable.Range(0, 200).Select(i => $"\"x{i}\""));
        var rows = await Fetch(Listing(
            Srv("m-a", "Alpha", "alpha", $$"""{"group":"m-a\u0007","with":["m-b",{{many}}],"groupKey":"https://evil.example.net","withKeys":["evil.example.net:1/match"]}"""),
            Srv("m-b", "Bravo", "bravo", """{"group":"m-a","with":["m-a"]}""")));
        var c = rows.Single(r => r.Name == "Alpha").CrossMatch!;
        Assert.True(c.With.Count <= ClientMasterList.CrossMatchRow.MaxWith);
        Assert.DoesNotContain(c.Group, ch => char.IsControl(ch));
        Assert.Equal(new[] { "bravo.example.net:28090/match" }, c.WithKeys);   // resolved from ids; the injected keys are gone
        Assert.DoesNotContain("evil", c.GroupKey);
    }

    [Fact]
    public async Task A_second_master_with_other_ids_gives_the_same_groups()
    {
        var other = Listing(
            Srv("zz-1", "Alpha", "alpha", """{"group":"zz-1","with":["zz-2"]}"""),
            Srv("zz-2", "Bravo", "bravo", """{"group":"zz-1","with":["zz-1"]}"""));
        var l = new ClientMasterList(_dir, new FakeMaster(other));
        l.SetUrl("http://master.example.net:28200");
        var rows = (await l.FetchAsync(default)).Rows;
        var first = ClientMasterList.Merge(new[] { rows.ToList(), (await Fetch()).ToList() });
        Assert.Equal(first.Single(r => r.Name == "Alpha").CrossMatch!.GroupKey, first.Single(r => r.Name == "Bravo").CrossMatch!.GroupKey);
    }

    // ---- what the page shows ----

    [Fact]
    public async Task Linked_servers_share_one_color_and_name_who_they_match_with()
    {
        var v = CrossMatchView.Build(await Fetch(), Book());
        Assert.Equal("linked", v["s1"].State);
        Assert.Equal(new[] { "Bravo" }, v["s1"].With);
        Assert.Equal(new[] { "Alpha", "Charlie" }, v["s2"].With);
        Assert.Equal(v["s1"].Group, v["s2"].Group);
        Assert.Equal(v["s2"].Group, v["s3"].Group);
    }

    [Fact]
    public async Task A_server_linked_to_nothing_says_own_players_only()
    {
        var v = CrossMatchView.Build(await Fetch(), Book());
        Assert.Equal("own", v["s4"].State);
        Assert.Empty(v["s4"].With);
    }

    [Fact]
    public async Task Unknown_data_shows_nothing()
    {
        var v = CrossMatchView.Build(await Fetch(), Book());
        Assert.False(v.ContainsKey("s5"));                                           // master said nothing about it
        Assert.Empty(CrossMatchView.Build(null, Book()));                            // no master, or a list that is too old
        var mine = new List<ServerBook.Entry> { Saved("nowhere", "Mine", "s9") };    // not on the list
        Assert.Empty(CrossMatchView.Build(await Fetch(), mine));
    }

    [Fact]
    public async Task The_players_own_name_beats_the_masters_name()
    {
        var book = Book();
        book[1].Label = "My Bravo";
        var v = CrossMatchView.Build(await Fetch(), book);
        Assert.Equal(new[] { "My Bravo" }, v["s1"].With);
    }

    [Fact]
    public async Task A_linked_server_the_player_has_not_saved_is_named_from_the_master()
    {
        var v = CrossMatchView.Build(await Fetch(), Book().Where(e => e.Id != "s2").ToList());
        Assert.Equal(new[] { "Bravo" }, v["s1"].With);
        Assert.Equal(new[] { "Bravo" }, v["s3"].With);
    }

    [Fact]
    public async Task Link_info_for_servers_the_list_does_not_show_is_left_out_not_guessed()
    {
        // Alpha says it matches with a server that isn't on the list: nothing is better than "Own players only"
        var rows = await Fetch(Listing(Srv("m-a", "Alpha", "alpha", """{"group":"m-a","with":["m-gone"]}""")));
        Assert.Empty(CrossMatchView.Build(rows, Book()));
    }

    [Fact]
    public async Task Two_groups_get_two_colors_that_stay_put()
    {
        var json = Listing(
            Srv("m-a", "Alpha", "alpha", """{"group":"m-a","with":["m-b"]}"""), Srv("m-b", "Bravo", "bravo", """{"group":"m-a","with":["m-a"]}"""),
            Srv("m-c", "Charlie", "charlie", """{"group":"m-c","with":["m-d"]}"""), Srv("m-d", "Delta", "delta", """{"group":"m-c","with":["m-c"]}"""));
        var v = CrossMatchView.Build(await Fetch(json), Book());
        Assert.Equal(v["s1"].Group, v["s2"].Group);
        Assert.Equal(v["s3"].Group, v["s4"].Group);
        Assert.NotEqual(v["s1"].Group, v["s3"].Group);
        Assert.InRange(v["s1"].Group, 0, CrossMatchView.Palette - 1);
        var again = CrossMatchView.Build(await Fetch(json), Book().AsEnumerable().Reverse().ToList());
        Assert.Equal(v["s1"].Group, again["s1"].Group);
    }

    // ---- the Open rooms notice ----

    [Fact]
    public async Task A_room_on_a_server_that_is_not_linked_to_yours_is_flagged()
    {
        var book = Book();
        var v = CrossMatchView.Build(await Fetch(), book);
        string R(string room) => CrossMatchView.Relation(v, book, "http://alpha.example.net:28090/match", room);
        Assert.Equal("active", R("s1"));
        Assert.Equal("linked", R("s2"));
        Assert.Equal("not-linked", R("s3"));   // Charlie is in Alpha's group through Bravo, but isn't linked to Alpha itself
        Assert.Equal("not-linked", R("s4"));
        Assert.Equal("unknown", R("s5"));      // the master said nothing about Echo: leave the Join button alone
        Assert.Equal("unknown", R("nope"));
        Assert.Equal("unknown", CrossMatchView.Relation(v, book, null, "s2"));
        Assert.Equal("unknown", CrossMatchView.Relation(new Dictionary<string, CrossMatchView.Item>(), book, "http://alpha.example.net:28090/match", "s2"));
    }

    // ---- recent data only ----

    [Fact]
    public async Task Recent_rows_come_from_a_good_fetch_and_not_from_nothing()
    {
        var off = new ClientMasterList(_dir, new FakeMaster(Typical));
        Assert.Null(off.RecentRows(TimeSpan.FromMinutes(10)));
        var l = new ClientMasterList(_dir, new FakeMaster(Typical));
        l.SetUrl("http://master.example.net:28200");
        Assert.Null(l.RecentRows(TimeSpan.FromMinutes(10)));          // not fetched yet
        await l.FetchAsync(default);
        Assert.NotNull(l.RecentRows(TimeSpan.FromMinutes(10)));
        Assert.Null(l.RecentRows(TimeSpan.FromTicks(-1)));            // too old: show no links rather than wrong ones
    }

    [Fact]
    public async Task The_saved_cache_keeps_the_link_info()
    {
        await Fetch();
        var fresh = new ClientMasterList(_dir, new FakeMaster("{}"));
        fresh.SetUrl("http://master.example.net:28200");
        var rows = fresh.RecentRows(TimeSpan.FromMinutes(10));
        Assert.NotNull(rows);
        Assert.Equal(2, rows!.Single(r => r.Name == "Bravo").CrossMatch!.WithKeys.Count);
    }

    // ---- through the real web app ----

    [Fact]
    public async Task The_crossmatch_endpoint_says_how_each_saved_server_relates_to_the_one_in_use()
    {
        var rows = (await Fetch()).ToList();
        await using var c = await TestClient.Start(prepare: dir =>
        {
            var data = Path.Combine(dir, "data");
            File.WriteAllText(Path.Combine(data, "master_list.json"), "{\"url\":\"http://master.example.net:28200\",\"masters\":[\"http://master.example.net:28200\"]}");
            File.WriteAllText(Path.Combine(data, "masterlist.cache.json"), System.Text.Json.JsonSerializer.Serialize(new { savedAt = DateTime.UtcNow, masters = new[] { "http://master.example.net:28200" }, servers = rows }));
        });
        var ids = new Dictionary<string, string>();
        foreach (var n in new[] { "alpha", "bravo", "charlie", "delta", "echo" })
            ids[n] = c.Rt.Servers.Add($"http://{n}.example.net:28090/match", "My " + n).Id;
        c.Rt.Config.Config.Matchmaking.MatchUrl = "http://alpha.example.net:28090/match";
        var r = (await c.Get("api/op/crossmatch"));
        Assert.True(r["known"]!.GetValue<bool>());
        string Rel(string n) => r["servers"]![ids[n]]!.GetValue<string>();
        Assert.Equal("active", Rel("alpha"));
        Assert.Equal("linked", Rel("bravo"));
        Assert.Equal("not-linked", Rel("charlie"));
        Assert.Equal("not-linked", Rel("delta"));
        Assert.Equal("unknown", Rel("echo"));   // the master said nothing about it
    }

    [Fact]
    public async Task With_no_master_the_crossmatch_endpoint_knows_nothing_and_leaves_every_room_alone()
    {
        await using var c = await TestClient.Start();
        var a = c.Rt.Servers.Add("http://alpha.example.net:28090/match", "My alpha").Id;
        var r = await c.Get("api/op/crossmatch");
        Assert.False(r["known"]!.GetValue<bool>());
        Assert.Equal("unknown", r["servers"]![a]!.GetValue<string>());
    }
}
