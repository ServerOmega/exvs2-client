using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Stats;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-22 profiles] Read-only player profiles. Since 2026-12-08 every profile is always shared.</summary>
public sealed class ProfileTests
{
    private const string RemoteKey = "abcdefabcdefabcdefabcdefabcdef01";

    /// <summary>A matchmaker that lists players (one sharing a profile) and serves that profile. Records calls.</summary>
    private sealed class ProfileMm(string playersJson) : HttpMessageHandler
    {
        public List<(string Path, string? Secret, string Body)> Calls { get; } = new();
        public List<(string Path, string? Secret, string Body)> Snapshot() { lock (Calls) return Calls.ToList(); }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
            var path = r.RequestUri!.AbsolutePath;
            var secret = r.Headers.TryGetValues("X-Tag-Secret", out var v) ? v.Single() : null;
            lock (Calls) Calls.Add((path, secret, body));
            HttpResponseMessage J(string s, HttpStatusCode code = HttpStatusCode.OK) => new(code) { Content = new StringContent(s, Encoding.UTF8, "application/json") };
            if (path.EndsWith("/players")) return J(playersJson);
            if (path == "/tag/profile/" + RemoteKey && secret is not null)
                return J($$$"""
                {"ok":true,"home":"peer","profile":{"key":"{{{RemoteKey}}}","level":321,"prestige":3,"classSolo":{"classId":4,"grade":2,"rate":2100.5},
                "topSuits":[{"id":1001,"uses":40},{"id":-5,"uses":3}],"modes":[{"mode":"class-solo","wins":7,"losses":3},{"mode":"<b>","wins":1,"losses":1}],
                "title":"Ace","recent":[{"mode":"class-solo","win":true,"suitId":1001}],"cardId":12345,"ip":"10.9.8.7"}}
                """);
            if (path.StartsWith("/tag/profile/")) return J("""{"ok":false}""", HttpStatusCode.NotFound);
            return J("""{"ok":true}""");
        }
    }

    [Fact]
    public void Profile_key_is_opaque_stable_and_not_the_leaderboard_key()
    {
        var a = CardKeys.Derive("99990000000000000001", "FAKECHIP00000001DEADBEEFCAFE0000");
        var b = CardKeys.Derive("99990000000000000001", "FAKECHIP00000001DEADBEEFCAFE0000");
        Assert.Equal(a.ProfileKey, b.ProfileKey);
        Assert.Matches("^[0-9a-f]{32}$", a.ProfileKey);
        Assert.NotEqual(a.LeaderboardKey, a.ProfileKey);
        Assert.NotEqual(a.Uid, a.ProfileKey);
        Assert.True(PlayerProfiles.ValidKey(a.ProfileKey));
        Assert.Null(PlayerProfiles.CleanKey("../" + a.ProfileKey));
    }

    [Fact]
    public void Old_share_off_file_is_retired_and_everyone_is_shared()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pfshare-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, ProfileShareStore.FileName);
            File.WriteAllText(file, "[5]");   // card 5 had turned sharing off in an older Client
            var s = new ProfileShareStore(dir);
            Assert.True(ProfileShareStore.Default);
            Assert.True(s.IsSharing(5));
            Assert.True(s.IsSharing(6));
            Assert.False(File.Exists(file));
            Assert.NotNull(s.BackupPath);
            Assert.Equal("[5]", File.ReadAllText(s.BackupPath!));
            s.Set(6, false);   // ignored: nobody can stop sharing
            Assert.True(new ProfileShareStore(dir).IsSharing(6));
            Assert.False(File.Exists(file));
            // a damaged leftover file is retired the same way
            File.WriteAllText(file, "{not json");
            Assert.True(new ProfileShareStore(dir).IsSharing(5));
            Assert.False(File.Exists(file));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Remote_profiles_are_rechecked()
    {
        var n = JsonNode.Parse($$"""
                {"key":"{{RemoteKey}}","level":100000,"prestige":3,"classSolo":{"classId":9},"classTeam":{"classId":2,"grade":99,"rate":"NaN"},
                "favorites":[1,1,2,3,4,5,6,7],"modes":[{"mode":"class-team","wins":2,"losses":0}],"title":"\u202Ex\u0000y","recent":[{"mode":"weird","win":true}]}
                """);
        var p = ProfileWire.FromRemote(n, RemoteKey, "R")!;
        Assert.Equal(0u, p.Level);
        Assert.Equal(3u, p.Prestige);
        Assert.Null(p.Solo);
        Assert.Equal(0u, p.Team!.Grade);
        Assert.Equal(ProfileWire.MaxFavorites, p.Favorites.Count);
        Assert.Single(p.Modes);
        Assert.Equal("xy", p.TitleText);
        Assert.Empty(p.Recent);
        Assert.Null(ProfileWire.FromRemote(n, "00000000000000000000000000000000", "R"));   // key must match the one asked for
    }

    private static HttpClient Session(TestClient c)
    {
        var h = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = c.Http.BaseAddress };
        h.DefaultRequestHeaders.Add("X-Requested-With", "exvs2");
        return h;
    }

    private static async Task<JsonNode> GetJson(HttpClient h, string url)
    {
        var r = await h.GetAsync(url);
        var s = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{url}: {(int)r.StatusCode} {s}");
        return JsonNode.Parse(s)!;
    }

    [Fact]
    public async Task Profiles_follow_the_share_switch_here_and_in_presence_and_never_carry_ids()
    {
        var mm = new ProfileMm($$"""
                {"players":[{"name":"Remote","state":"idle","connection":"wired","quality":"stable","classId":3,"grade":5,"profileKey":"{{RemoteKey}}"},
                {"name":"Plain","state":"idle","connection":"wifi","quality":"stable","classId":2,"grade":7,"favMsId":1003,"profileKey":"NOT-A-KEY"}]}
                """);
        var (c, _) = await ParityWebTests.Start();
        await using var _c = c;
        c.Rt.Parity.Remote = new PlayerListClient(mm);
        c.Rt.Parity.AnswerProbes = false;
        var cardA = FakeCard.Make(81);
        var cardB = FakeCard.Make(82);
        await ParityWebTests.CardIn(c, cardA);
        await ParityWebTests.CardIn(c, cardB);

        using var a = Session(c);
        using var b = Session(c);
        Assert.True((await a.PostAsJsonAsync("api/card/login", new { accessCode = cardA.AccessCode, chipId = cardA.ChipId })).IsSuccessStatusCode);
        Assert.True((await b.PostAsJsonAsync("api/card/login", new { accessCode = cardB.AccessCode, chipId = cardB.ChipId })).IsSuccessStatusCode);

        var share = await GetJson(a, "api/card/profile-share");
        Assert.True(share["share"]!.GetValue<bool>());   // default on
        var keyA = share["key"]!.GetValue<string>();
        Assert.Matches("^[0-9a-f]{32}$", keyA);

        // the owner's own profile
        var mine = await GetJson(a, "api/profile?key=" + keyA);
        Assert.True(mine["found"]!.GetValue<bool>());
        Assert.Equal("local", mine["source"]!.GetValue<string>());
        Assert.True(mine["mine"]!.GetValue<bool>());
        Assert.True(mine["shared"]!.GetValue<bool>());
        var nameA = mine["name"]!.GetValue<string>();
        var pilotA = c.Rt.Server!.Context.Cards.FindById(c.Rt.Server.Context.Cards.FindByAccessCode(cardA.AccessCode).Single())!.PilotId;
        Assert.Equal(pilotA, mine["pilotId"]!.GetValue<uint>());
        foreach (var bad in new[] { cardA.AccessCode, cardA.ChipId, "cardId", "serial", "127.0.0.1" })
            Assert.DoesNotContain(bad, mine.ToJsonString(), StringComparison.OrdinalIgnoreCase);

        // another card on this Client sees the extras while A shares (by key and by name)
        var seen = await GetJson(b, "api/profile?key=" + keyA);
        Assert.False(seen["mine"]!.GetValue<bool>());
        Assert.True(seen["shared"]!.GetValue<bool>());
        Assert.Equal(pilotA, seen["pilotId"]!.GetValue<uint>());
        var byName = await GetJson(b, "api/profile?name=" + Uri.EscapeDataString(nameA));
        // both test cards carry the default name: a name that isn't unique never guesses a card
        Assert.False(byName["found"]!.GetValue<bool>());

        // presence carries the summary while sharing
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        var sentOn = mm.Snapshot().Where(x => x.Path == "/tag/presence" && x.Body.Contains(keyA)).ToList();
        Assert.NotEmpty(sentOn);
        Assert.Contains("\"shareProfile\":true", sentOn.Last().Body);
        foreach (var bad in new[] { cardA.AccessCode, cardA.ChipId }) Assert.DoesNotContain(bad, sentOn.Last().Body);

        // [2026-12-08 profiles] there is no route left that turns sharing off: POST is gone
        Assert.Equal(HttpStatusCode.NotFound, (await a.PostAsJsonAsync("api/card/profile-share", new { share = false })).StatusCode);
        Assert.True((await GetJson(a, "api/card/profile-share"))["share"]!.GetValue<bool>());

        // a leftover old share-off file (or a call that tries to turn sharing off) changes nothing: every card is shared
        File.WriteAllText(Path.Combine(c.Rt.Config.DataDir, ProfileShareStore.FileName), "[" + string.Join(",", Enumerable.Range(1, 50)) + "]");
        c.Rt.Parity.Share.Set(1, false);
        var off = await GetJson(b, "api/profile?key=" + keyA);
        Assert.True(off["shared"]!.GetValue<bool>());
        Assert.False(off["privateToYou"]!.GetValue<bool>());
        var op = await c.Get("api/profile?key=" + keyA);
        Assert.True(op["shared"]!.GetValue<bool>());
        Assert.False(op["privateToYou"]!.GetValue<bool>());

        // ...and presence always says shared and carries the summary
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        var lastA = mm.Snapshot().Last(x => x.Path == "/tag/presence" && x.Body.Contains("\"name\":\"" + nameA + "\""));
        Assert.Contains("\"shareProfile\":true", lastA.Body);
        Assert.Contains(keyA, lastA.Body);

        // another Client's player: the matchmaker's shared profile, re-checked (by key, or by a listed name)
        var remote = await GetJson(b, "api/profile?key=" + RemoteKey + "&name=Remote");
        Assert.Equal("server", remote["source"]!.GetValue<string>());
        Assert.Equal(321, remote["level"]!.GetValue<int>());
        Assert.Single(remote["topSuits"]!.AsArray());
        Assert.Single(remote["modes"]!.AsArray());
        Assert.DoesNotContain("10.9.8.7", remote.ToJsonString());
        Assert.DoesNotContain("12345", remote.ToJsonString());
        Assert.Null(remote["pilotId"]);
        Assert.Contains(mm.Snapshot(), x => x.Path == "/tag/profile/" + RemoteKey && x.Secret == "fake-tag-secret-for-tests");
        Assert.Equal(RemoteKey, (await GetJson(b, "api/profile?name=Remote"))["key"]!.GetValue<string>());

        // a listed player who doesn't share: the list's basics only
        var plain = await GetJson(b, "api/profile?name=Plain");
        Assert.Equal("list", plain["source"]!.GetValue<string>());
        Assert.False(plain["shared"]!.GetValue<bool>());
        Assert.Null(plain["pilotId"]);
        Assert.Equal(2, plain["classSolo"]!["classId"]!.GetValue<int>());

        // nobody by that name
        Assert.False((await GetJson(b, "api/profile?name=Nobody"))["found"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.BadRequest, (await b.GetAsync("api/profile")).StatusCode);

        // the players list rows carry profile keys (here: the card's own; remote: only a valid one)
        var players = await c.Get("api/players");
        Assert.Contains(players["here"]!.AsArray(), r => r!["profileKey"]?.GetValue<string>() == keyA);
        var rows = players["server"]!["players"]!.AsArray();
        Assert.Equal(RemoteKey, rows.Single(r => r!["name"]!.GetValue<string>() == "Remote")!["profileKey"]!.GetValue<string>());
        Assert.Null(rows.Single(r => r!["name"]!.GetValue<string>() == "Plain")!["profileKey"]);
    }

    [Fact]
    public async Task Sharing_players_send_a_visible_profile()
    {
        var mm = new ProfileMm("""{"players":[]}""");
        var (c, _) = await ParityWebTests.Start();
        await using var _c = c;
        c.Rt.Parity.Remote = new PlayerListClient(mm);
        c.Rt.Parity.AnswerProbes = false;
        var card = FakeCard.Make(83);
        await ParityWebTests.CardIn(c, card);
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId })).IsSuccessStatusCode);
        var share = await c.Get("api/card/profile-share");
        var key = share["key"]!.GetValue<string>();
        Assert.Null(share["hiddenFromList"]);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostRaw("api/card/playerlist", new { hidden = true })).StatusCode);
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        var last = mm.Snapshot().Last(x => x.Path == "/tag/presence");
        Assert.Contains("\"hidden\":false", last.Body);
        Assert.Contains("\"shareProfile\":true", last.Body);
        Assert.Contains(key, last.Body);
    }

    [Fact]
    public void Ui_marks_every_player_name_list_and_opens_a_read_only_panel()
    {
        string Asset(string f) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Exvs2.CardServer", "Web", "wwwroot", f));
        var app = Asset("app.js");
        Assert.Contains("async function openProfile(", app);
        Assert.Contains("\"/api/profile?\"", app);
        Assert.DoesNotContain("style=", app[app.IndexOf("async function openProfile(", StringComparison.Ordinal)..app.IndexOf("window.exvs2OpenProfile", StringComparison.Ordinal)]);
        Assert.Contains("\"data-pkey\": p.name ? p.profileKey", Asset("parity.js"));
        Assert.Contains("\"data-pkey\": !s.hidden && s.profileKey", Asset("room.js"));
        Assert.Contains("\"data-profile\": human ? f.name : null", Asset("cardplay.js"));   // [2026-11-23] not on CPU / hidden / unnamed seats
        Assert.Contains("\"data-profile\": p.human && p.name", Asset("replays.js"));
        Assert.Contains("\"data-profile\": r.hidden ? null : r.name", Asset("stats.js"));
        Assert.Contains("\"data-pname\"", Asset("leaderboard.js"));
        Assert.Contains("\"data-pname\"", Asset("social.js"));
        var ed = Asset("cardedit.js");
        Assert.Contains("\"Region\", \"Profile\", \"Connection\"", ed);
        Assert.DoesNotContain("Share my profile with other players", ed);
        Assert.DoesNotContain("pfshare", ed);
        // [2026-12-13 inline profile] the Profile page shows the profile inline instead of the old button
        Assert.DoesNotContain("View my profile", ed);
        Assert.Contains("window.exvs2RenderProfile?.(box, { mine: true", ed);
    }
}
