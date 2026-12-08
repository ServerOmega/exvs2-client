using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-08] Servers on a master list the player added list themselves on the Servers page and follow the master when
/// it refreshes. Only listing: nothing is activated, no key is asked for. Dedupe by master id and by address (the HTTP and
/// HTTPS twins are one server). The player's own rows are never changed. A row only a master put there is hidden (never
/// deleted) when every master has stopped listing it. All hosts are documentation names (example.net), never a real server.
/// </summary>
public sealed class MasterAutoListTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mauto-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static readonly DateTime T0 = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Grace = MasterAutoList.Grace;
    private static ServerBook.Listed L(string url, string name, string? id = null, string? region = null) => new(url, name, region, id);
    private static bool Never(ServerBook.Entry _) => false;

    // ---- the book ----

    [Fact]
    public void Listed_servers_are_added_as_auto_listed_rows_with_the_masters_names()
    {
        var book = new ServerBook(_dir);
        var r = book.AutoList(new[] { L("http://a.example.net:28090/match", "Alpha", "id-a", "NA"), L("b.example.net:28090", "Beta", "id-b") }, true, T0, Grace, Never);
        Assert.Equal(2, r.Added);
        var rows = book.List();
        Assert.Equal(new[] { "Alpha", "Beta" }, rows.Select(x => x.Label));
        Assert.All(rows, x => { Assert.True(x.AutoListed); Assert.False(x.Unlisted); Assert.Equal(T0, x.LastListed); });
        Assert.Equal("NA", rows[0].Region);
        Assert.Equal("id-a", rows[0].ServerId);
        Assert.All(rows, x => Assert.False(book.HasSecret(x.Id)));   // listing never creates a key
    }

    [Fact]
    public void A_second_pass_adds_nothing_and_never_shows_a_server_twice()
    {
        var book = new ServerBook(_dir);
        var list = new[] { L("http://a.example.net:28090/match", "Alpha", "id-a") };
        book.AutoList(list, true, T0, Grace, Never);
        var r = book.AutoList(list, true, T0.AddMinutes(1), Grace, Never);
        Assert.False(r.Changed);
        Assert.Single(book.List());
    }

    [Fact]
    public void The_http_and_https_twins_of_one_server_are_one_row()
    {
        var book = new ServerBook(_dir);
        book.AutoList(new[] { L("http://a.example.net:28090/match", "Alpha", "id-a") }, true, T0, Grace, Never);
        var r = book.AutoList(new[] { L("https://a.example.net:28443/match", "Alpha", "id-a") }, true, T0.AddMinutes(1), Grace, Never);
        Assert.Equal(0, r.Added);
        Assert.Single(book.List());
    }

    [Fact]
    public void The_same_master_id_at_a_new_address_follows_the_master_without_a_second_row()
    {
        var book = new ServerBook(_dir);
        var first = book.AutoList(new[] { L("http://old.example.net:28090/match", "Alpha", "id-a") }, true, T0, Grace, Never);
        var id = book.List().Single().Id;
        var r = book.AutoList(new[] { L("http://new.example.net:28090/match", "Alpha", "id-a") }, true, T0.AddMinutes(1), Grace, Never);
        Assert.Equal(1, first.Added);
        Assert.Equal(1, r.Updated);
        var row = Assert.Single(book.List());
        Assert.Equal(id, row.Id);
        Assert.Equal("http://new.example.net:28090/match", row.MatchUrl);
    }

    [Fact]
    public void A_server_the_player_saved_is_never_changed_or_duplicated()
    {
        var book = new ServerBook(_dir);
        var mine = book.Add("https://a.example.net:28443/match", "My Alpha", "EU");
        book.SetSecret(mine.Id, "fake-secret-for-tests");
        var r = book.AutoList(new[] { L("http://a.example.net:28090/match", "Master's Alpha", "id-a", "NA") }, true, T0, Grace, Never);
        Assert.Equal(0, r.Added);
        var row = Assert.Single(book.List());
        Assert.Equal(mine.Id, row.Id);
        Assert.Equal("My Alpha", row.Label);
        Assert.Equal("EU", row.Region);
        Assert.Equal("https://a.example.net:28443/match", row.MatchUrl);
        Assert.False(row.AutoListed);
        Assert.Equal("id-a", row.ServerId);   // only the master id is learned, so a later address change still matches
        Assert.True(book.HasSecret(mine.Id));
    }

    [Fact]
    public void Dropped_by_the_master_a_saved_server_stays()
    {
        var book = new ServerBook(_dir);
        var mine = book.Add("http://a.example.net:28090/match", "Mine");
        var r = book.AutoList(Array.Empty<ServerBook.Listed>(), true, T0.AddDays(1), Grace, Never);
        Assert.False(r.Changed);
        Assert.Equal(mine.Id, Assert.Single(book.List()).Id);
    }

    [Fact]
    public void Dropped_by_the_master_an_auto_listed_server_is_hidden_after_the_grace_time_and_not_before()
    {
        var book = new ServerBook(_dir);
        book.AutoList(new[] { L("http://a.example.net:28090/match", "Alpha", "id-a") }, true, T0, Grace, Never);
        var id = book.List().Single().Id;
        Assert.Equal(0, book.AutoList(Array.Empty<ServerBook.Listed>(), true, T0 + Grace - TimeSpan.FromSeconds(1), Grace, Never).Hidden);
        Assert.Single(book.List());
        Assert.Equal(1, book.AutoList(Array.Empty<ServerBook.Listed>(), true, T0 + Grace + TimeSpan.FromSeconds(1), Grace, Never).Hidden);
        Assert.Empty(book.List());
        // hidden, not deleted: the row (and its id) is still in the file
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "servers.json")));
        var kept = Assert.Single(doc.RootElement.EnumerateArray().ToList());
        Assert.Equal(id, kept.GetProperty("id").GetString());
        Assert.True(kept.GetProperty("unlisted").GetBoolean());
    }

    [Fact]
    public void A_hidden_server_comes_back_with_the_same_id_when_a_master_lists_it_again()
    {
        var book = new ServerBook(_dir);
        book.AutoList(new[] { L("http://a.example.net:28090/match", "Alpha", "id-a") }, true, T0, Grace, Never);
        var id = book.List().Single().Id;
        book.AutoList(Array.Empty<ServerBook.Listed>(), true, T0.AddHours(1), Grace, Never);
        Assert.Empty(book.List());
        var r = book.AutoList(new[] { L("http://a.example.net:28090/match", "Alpha", "id-a") }, true, T0.AddHours(2), Grace, Never);
        Assert.Equal(1, r.Relisted);
        Assert.Equal(0, r.Added);
        Assert.Equal(id, Assert.Single(book.List()).Id);
    }

    [Fact]
    public void An_incomplete_fetch_hides_nothing()
    {
        var book = new ServerBook(_dir);
        book.AutoList(new[] { L("http://a.example.net:28090/match", "Alpha") }, true, T0, Grace, Never);
        var r = book.AutoList(Array.Empty<ServerBook.Listed>(), complete: false, T0.AddDays(1), Grace, Never);
        Assert.Equal(0, r.Hidden);
        Assert.Single(book.List());
    }

    [Fact]
    public void A_row_the_player_relies_on_is_never_hidden()
    {
        var book = new ServerBook(_dir);
        book.AutoList(new[] { L("http://a.example.net:28090/match", "Alpha") }, true, T0, Grace, Never);
        var r = book.AutoList(Array.Empty<ServerBook.Listed>(), true, T0.AddDays(1), Grace, _ => true);   // e.g. a key is saved, or a cab uses it
        Assert.Equal(0, r.Hidden);
        Assert.Single(book.List());
    }

    [Fact]
    public void Using_favoriting_or_editing_a_row_makes_it_the_players_own()
    {
        var book = new ServerBook(_dir);
        book.AutoList(new[] { L("http://a.example.net:28090/match", "Alpha"), L("http://b.example.net:28090/match", "Beta"), L("http://c.example.net:28090/match", "Gamma") }, true, T0, Grace, Never);
        var rows = book.List();
        Assert.True(book.MarkKept(rows[0].Id));              // Use this server / the favorite star
        book.Update(rows[1].Id, "My Beta", null);           // a name the player typed
        var r = book.AutoList(Array.Empty<ServerBook.Listed>(), true, T0.AddDays(1), Grace, Never);
        Assert.Equal(1, r.Hidden);                           // only Gamma, nobody touched it
        Assert.Equal(new[] { "Alpha", "My Beta" }, book.List().Select(x => x.Label));
    }

    [Fact]
    public void A_name_the_player_typed_is_never_replaced_by_the_masters()
    {
        var book = new ServerBook(_dir);
        book.AutoList(new[] { L("http://a.example.net:28090/match", "Alpha", "id-a") }, true, T0, Grace, Never);
        book.Update(book.List().Single().Id, "Home", null);
        book.AutoList(new[] { L("http://a.example.net:28090/match", "Renamed by master", "id-a") }, true, T0.AddMinutes(1), Grace, Never);
        Assert.Equal("Home", book.List().Single().Label);
    }

    [Fact]
    public void An_auto_listed_row_follows_a_rename_on_the_master()
    {
        var book = new ServerBook(_dir);
        book.AutoList(new[] { L("http://a.example.net:28090/match", "Alpha", "id-a") }, true, T0, Grace, Never);
        var r = book.AutoList(new[] { L("http://a.example.net:28090/match", "Alpha Prime", "id-a") }, true, T0.AddMinutes(1), Grace, Never);
        Assert.Equal(1, r.Updated);
        Assert.Equal("Alpha Prime", book.List().Single().Label);
    }

    [Fact]
    public void Removing_an_auto_listed_row_keeps_it_off_the_list_even_while_the_master_lists_it()
    {
        var book = new ServerBook(_dir);
        var list = new[] { L("http://a.example.net:28090/match", "Alpha", "id-a") };
        book.AutoList(list, true, T0, Grace, Never);
        book.Remove(book.List().Single().Id);
        Assert.Empty(book.List());
        var r = book.AutoList(list, true, T0.AddMinutes(5), Grace, Never);
        Assert.False(r.Changed);
        Assert.Empty(book.List());
        // adding it by hand brings it back as the player's own row
        var again = book.Add("http://a.example.net:28090/match", "Alpha");
        Assert.False(again.AutoListed);
        Assert.Single(book.List());
    }

    [Fact]
    public void Removing_a_saved_row_still_deletes_it()
    {
        var book = new ServerBook(_dir);
        var e = book.Add("http://a.example.net:28090/match", "Mine");
        book.Remove(e.Id);
        Assert.Empty(book.List());
        Assert.Equal("[]", File.ReadAllText(Path.Combine(_dir, "servers.json")).Replace(" ", "").Trim());
    }

    [Fact]
    public void The_list_never_grows_past_the_row_limit_and_never_pushes_out_saved_rows()
    {
        var book = new ServerBook(_dir);
        for (var i = 0; i < 3; i++) book.Add($"http://saved{i}.example.net:28090/match", $"Saved {i}");
        var many = Enumerable.Range(0, 80).Select(i => L($"http://s{i}.example.net:28090/match", $"S{i}", $"id-{i}")).ToArray();
        var r = book.AutoList(many, true, T0, Grace, Never);
        Assert.Equal(ServerBook.MaxRows, book.List().Count);
        Assert.Equal(ServerBook.MaxRows - 3, r.Added);
        Assert.Equal(80 - r.Added, r.Skipped);
        Assert.Equal(3, book.List().Count(x => !x.AutoListed));
    }

    [Fact]
    public void An_older_servers_file_without_the_new_fields_reads_as_saved_rows()
    {
        File.WriteAllText(Path.Combine(_dir, "servers.json"), """[{"id":"aaaaaaaaaaaa","label":"Old","matchUrl":"http://a.example.net:28090/match"}]""");
        var book = new ServerBook(_dir);
        var row = Assert.Single(book.List());
        Assert.False(row.AutoListed);
        Assert.False(row.Unlisted);
        Assert.Equal(0, book.AutoList(Array.Empty<ServerBook.Listed>(), true, T0.AddDays(30), Grace, Never).Hidden);
    }

    [Fact]
    public void Merging_duplicate_rows_never_hides_a_row_the_player_owns()
    {
        var book = new ServerBook(_dir);
        // an auto-listed row and the player's own row for the same server (two files from older builds, written straight in)
        File.WriteAllText(Path.Combine(_dir, "servers.json"),
            """[{"id":"aaaaaaaaaaaa","label":"Auto","matchUrl":"http://a.example.net:28090/match","autoListed":true},{"id":"bbbbbbbbbbbb","label":"Mine","matchUrl":"https://a.example.net:28443/match"}]""");
        book.MergeDuplicates();
        var row = Assert.Single(book.List());
        Assert.False(row.AutoListed);
        Assert.False(row.Unlisted);
    }

    // ---- the Client: fetch, no master, down master ----

    private sealed class Masters : HttpMessageHandler
    {
        public readonly Dictionary<string, (HttpStatusCode Code, string Json)> ByHost = new();
        public readonly List<string> Urls = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Urls.Add(r.RequestUri!.ToString());
            var (code, json) = ByHost.TryGetValue(r.RequestUri.Host, out var v) ? v : (HttpStatusCode.ServiceUnavailable, "");
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private static string Json(params (string Id, string Name, string Url)[] rows) =>
        "{\"service\":\"exvs2-master\",\"servers\":[" + string.Join(",", rows.Select(x => $"{{\"id\":\"{x.Id}\",\"name\":\"{x.Name}\",\"matchUrl\":\"{x.Url}\"}}")) + "]}";

    private static (MasterAutoList Auto, ClientMasterList List, Masters Net, Func<DateTime> Clock, Action<TimeSpan> Advance) Make(TestClient c)
    {
        var net = new Masters();
        var list = new ClientMasterList(Path.Combine(c.Dir, "data"), net);
        var now = T0;
        return (new MasterAutoList(c.Rt, list, () => now), list, net, () => now, d => now += d);
    }

    [Fact]
    public async Task With_no_master_added_nothing_is_fetched_and_nothing_changes()
    {
        await using var c = await TestClient.Start();
        var (auto, _, net, _, _) = Make(c);
        var before = c.Rt.Servers.List().Select(x => x.Id).ToList();
        Assert.Null(await auto.RunAsync(default, force: true));
        Assert.Empty(net.Urls);
        Assert.Equal(before, c.Rt.Servers.List().Select(x => x.Id));
    }

    [Fact]
    public async Task A_master_the_player_added_lists_its_servers_without_switching_or_asking_for_a_key()
    {
        await using var c = await TestClient.Start();
        var (auto, list, net, _, _) = Make(c);
        list.SetUrl("http://m1.example.net:28200");
        net.ByHost["m1.example.net"] = (HttpStatusCode.OK, Json(("id-a", "Alpha", "http://a.example.net:28090/match"), ("id-b", "Beta", "http://b.example.net:28090/match")));
        var activeBefore = c.Rt.Config.Config.Matchmaking.MatchUrl;
        var r = await auto.RunAsync(default, force: true);
        Assert.Equal(2, r!.Added);
        Assert.Equal(new[] { "Alpha", "Beta" }, c.Rt.Servers.List().Where(x => x.AutoListed).Select(x => x.Label));
        Assert.Equal(activeBefore, c.Rt.Config.Config.Matchmaking.MatchUrl);          // nothing was switched
        Assert.All(c.Rt.Servers.List(), x => Assert.False(c.Rt.Servers.HasSecret(x.Id) && x.AutoListed));   // no key asked for
        Assert.All(net.Urls, u => Assert.StartsWith("http://m1.example.net:28200/", u));   // only the player's master was contacted
    }

    [Fact]
    public async Task A_master_that_does_not_answer_changes_nothing()
    {
        await using var c = await TestClient.Start();
        var (auto, list, net, _, advance) = Make(c);
        list.SetUrl("http://m1.example.net:28200");
        net.ByHost["m1.example.net"] = (HttpStatusCode.OK, Json(("id-a", "Alpha", "http://a.example.net:28090/match")));
        await auto.RunAsync(default, force: true);
        advance(TimeSpan.FromDays(1));
        net.ByHost["m1.example.net"] = (HttpStatusCode.InternalServerError, "");
        list.InvalidateForTests();
        Assert.Null(await auto.RunAsync(default, force: true));
        Assert.Contains(c.Rt.Servers.List(), x => x.Label == "Alpha");
    }

    [Fact]
    public async Task With_two_masters_one_down_a_server_only_the_silent_one_lists_stays()
    {
        await using var c = await TestClient.Start();
        var (auto, list, net, _, advance) = Make(c);
        list.SetMasters(new[] { "http://m1.example.net:28200", "http://m2.example.net:28200" });
        net.ByHost["m1.example.net"] = (HttpStatusCode.OK, Json(("id-a", "Alpha", "http://a.example.net:28090/match")));
        net.ByHost["m2.example.net"] = (HttpStatusCode.OK, Json(("id-a", "Alpha", "http://a.example.net:28090/match"), ("id-b", "Beta", "http://b.example.net:28090/match")));
        await auto.RunAsync(default, force: true);
        Assert.Equal(2, c.Rt.Servers.List().Count(x => x.AutoListed));   // Alpha is on both masters and still one row
        advance(TimeSpan.FromDays(1));
        net.ByHost["m2.example.net"] = (HttpStatusCode.ServiceUnavailable, "");
        list.InvalidateForTests();
        await auto.RunAsync(default, force: true);
        Assert.Equal(2, c.Rt.Servers.List().Count(x => x.AutoListed));   // m2 is silent, so Beta is not hidden
    }

    [Fact]
    public async Task When_every_master_answers_and_drops_a_server_it_is_hidden_unless_the_player_uses_it()
    {
        await using var c = await TestClient.Start();
        var (auto, list, net, _, advance) = Make(c);
        list.SetUrl("http://m1.example.net:28200");
        net.ByHost["m1.example.net"] = (HttpStatusCode.OK, Json(("id-a", "Alpha", "http://a.example.net:28090/match"), ("id-b", "Beta", "http://b.example.net:28090/match"), ("id-c", "Gamma", "http://c.example.net:28090/match")));
        await auto.RunAsync(default, force: true);
        var beta = c.Rt.Servers.List().Single(x => x.Label == "Beta");
        c.Rt.Servers.SetSecret(beta.Id, "fake-secret-for-tests");   // the player has a key for Beta
        advance(MasterAutoList.Grace + TimeSpan.FromMinutes(1));
        net.ByHost["m1.example.net"] = (HttpStatusCode.OK, Json(("id-a", "Alpha", "http://a.example.net:28090/match")));
        list.InvalidateForTests();
        var r = await auto.RunAsync(default, force: true);
        Assert.Equal(1, r!.Hidden);
        var left = c.Rt.Servers.List().Select(x => x.Label).ToList();
        Assert.Contains("Alpha", left);
        Assert.Contains("Beta", left);     // keyed: kept
        Assert.DoesNotContain("Gamma", left);
    }
}
