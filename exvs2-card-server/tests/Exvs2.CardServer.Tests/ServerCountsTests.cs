using System.Net;
using System.Text;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-20 launcher counts] The Client window's master list lines: each server's own /status, a dash when it
/// doesn't answer, and the current matchmaker marked.</summary>
public sealed class ServerCountsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("scount-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private sealed class Net : HttpMessageHandler
    {
        public readonly List<string> Urls = new();
        public bool SecondDown;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var u = r.RequestUri!.ToString();
            lock (Urls) Urls.Add(u);
            string? body = u switch
            {
                _ when u.StartsWith("https://master.example.net/api/v1/servers") => """
                    {"service":"exvs2-master","servers":[
                      {"id":"a","name":"Server A","region":"NA","matchUrl":"http://server-a.example.net:28090/match","online":99,"searching":99,"inMatch":99},
                      {"id":"b","name":"Server B","region":"EU","matchUrl":"http://server-b.example.net:28090/match","online":7,"searching":1,"inMatch":4}]}
                    """,
                "http://server-a.example.net:28090/status" => """{"version":"0.7.0+abc","online":5,"searching":1,"inMatch":4,"matches":1}""",
                "http://server-b.example.net:28090/status" when !SecondDown => """{"version":"0.7.0+abc","online":2,"searching":0,"inMatch":0}""",
                _ => null,
            };
            if (body is null) throw new HttpRequestException("down");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    [Fact]
    public async Task Each_server_shows_its_own_live_counts_and_a_dash_when_it_is_down()
    {
        var h = new Net { SecondDown = true };
        var list = new ClientMasterList(_dir, h);
        list.SetUrl("https://master.example.net");
        var sc = new ServerCounts(list, () => "http://server-a.example.net:28090/match", h);
        var changed = 0; sc.Changed += () => changed++;
        await sc.RefreshAsync(default);

        Assert.True(sc.Configured);
        Assert.Equal(1, changed);
        Assert.Equal(new[] { "Server A", "Server B" }, sc.Lines.Select(l => l.Name));
        var serverA = sc.Lines[0];
        Assert.True(serverA.Current);
        Assert.Equal("5 online · 1 searching · 4 playing", ServerCounts.Counts(serverA.Status));   // the server's own /status, not the master's 99s
        var serverB = sc.Lines[1];
        Assert.False(serverB.Current);
        Assert.Equal(MatchState.Unreachable, serverB.Status.State);
        Assert.Equal("—", ServerCounts.Counts(serverB.Status));
        Assert.Contains("http://server-b.example.net:28090/status", h.Urls);
    }

    [Fact]
    public async Task No_master_list_means_no_lines_and_no_requests()
    {
        var h = new Net();
        var master = new ClientMasterList(_dir, h);
        master.SetUrl("");
        var sc = new ServerCounts(master, () => null, h);
        await sc.RefreshAsync(default);
        Assert.False(sc.Configured);
        Assert.Empty(sc.Lines);
        Assert.Empty(h.Urls);
    }

    [Fact]
    public void Counts_text_for_the_matchmaking_card()
    {
        Assert.Equal("2 online · 0 searching · 1 playing", ServerCounts.Counts(new MatchmakerStatus(MatchState.Online, "", 2, 0, DateTimeOffset.Now, 1)));
        // an older matchmaker without inMatch: dash for that one number only
        Assert.Equal("2 online · 0 searching · — playing", ServerCounts.Counts(new MatchmakerStatus(MatchState.Online, "", 2, 0, DateTimeOffset.Now)));
        Assert.Equal("—", ServerCounts.Counts(new MatchmakerStatus(MatchState.Unreachable, "x", null, null, DateTimeOffset.Now)));
    }
}
