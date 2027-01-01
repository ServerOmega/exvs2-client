using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Update;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Regression coverage for the 2027-01-01 audit fixes.</summary>
public class AuditFixes20270101Tests
{
    [Fact]
    public void Missing_ready_json_fails_the_staged_recheck()
    {
        var work = Path.Combine(Path.GetTempPath(), "audit-ready-" + Guid.NewGuid().ToString("n")[..10]);
        var staged = Path.Combine(work, "staged");
        Directory.CreateDirectory(staged);
        File.WriteAllText(Path.Combine(staged, "exvs2-client"), "x");
        try { Assert.Equal("ready.json", UpdateApply.StagedFilesChanged(work, staged)); }
        finally { Directory.Delete(work, true); }
    }

    [Fact]
    public void Incomplete_ready_json_fails_the_staged_recheck()
    {
        var work = Path.Combine(Path.GetTempPath(), "audit-ready2-" + Guid.NewGuid().ToString("n")[..10]);
        var staged = Path.Combine(work, "staged");
        Directory.CreateDirectory(staged);
        File.WriteAllText(Path.Combine(work, "ready.json"), "{}");
        try { Assert.Equal("ready.json", UpdateApply.StagedFilesChanged(work, staged)); }
        finally { Directory.Delete(work, true); }
    }

    [Fact]
    public void Pending_version_with_dotdot_does_not_install()
    {
        var root = Path.Combine(Path.GetTempPath(), "audit-plan-" + Guid.NewGuid().ToString("n")[..10]);
        var app = Path.Combine(root, "app");
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(app, "exvs2-client"), "old");
        UpdateApply.WritePlan(data, new UpdateApply.Plan(UpdateApply.KindInstall, "../outside", "0.1.0", DateTimeOffset.Now));
        try
        {
            var err = UpdateApply.Apply(app, data);
            Assert.NotNull(err);
            Assert.Equal("old", File.ReadAllText(Path.Combine(app, "exvs2-client")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Github_feed_drops_asset_urls_that_are_not_allowed()
    {
        var json = """[{"tag_name":"v0.1.1","prerelease":true,"assets":[{"name":"exvs2-client-linux-x64.tar.gz","browser_download_url":"http://example.invalid/a.tgz","size":1}]}]""";
        var list = ReleaseFeed.Parse(json);
        Assert.Empty(list[0].Assets);
    }

    [Fact]
    public void Corrupt_client_json_loads_the_backup_and_keeps_player_toggles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audit-settings-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(dir);
        var s = new ClientSettings { MicroDupSend = false, SharedInputDelay = true };
        s.Save(dir);
        File.Copy(Path.Combine(dir, "client.json"), Path.Combine(dir, "client.json.bak"), true);
        File.WriteAllText(Path.Combine(dir, "client.json"), "{");
        try
        {
            var loaded = ClientSettings.Load(dir);
            Assert.False(loaded.MicroDupSend);
            Assert.True(loaded.SharedInputDelay);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Two_cards_cannot_keep_the_same_board_key()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audit-board-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(dir);
        var db = new Database(Path.Combine(dir, "cardserver.db"));
        db.Migrate();
        try
        {
            var store = new CardStore(db);
            var (a, _) = store.Create(CardKeys.Derive(FakeCard.Make(11).AccessCode, FakeCard.Make(11).ChipId), TestServer.BaseConfig());
            var (b, _) = store.Create(CardKeys.Derive(FakeCard.Make(12).AccessCode, FakeCard.Make(12).ChipId), TestServer.BaseConfig());
            using var c = db.Open();
            Assert.True(CardStore.SetBoardKey(c, null, a.CardId, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "t", DateTimeOffset.UtcNow));
            Assert.False(CardStore.SetBoardKey(c, null, b.CardId, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "t", DateTimeOffset.UtcNow));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Folder_card_adopt_retries_when_the_folder_card_was_in_another_cab()
    {
        var dir = Path.Combine(Path.GetTempPath(), "audit-adopt-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(dir);
        var store = new CabCardStore(dir);
        var a = CardIdentity.Generate();
        var b = CardIdentity.Generate();
        store.Assign("cab-a", a);
        store.SetUseClientCard("cab-a", true);
        store.Assign("cab-b", b);
        store.SetUseClientCard("cab-b", true);
        var folders = new[]
        {
            new GameFolderEntry { Id = "cab-a", Name = "A", Path = Path.Combine(dir, "A") },
            new GameFolderEntry { Id = "cab-b", Name = "B", Path = Path.Combine(dir, "B") },
        };
        Directory.CreateDirectory(folders[0].Path);
        Directory.CreateDirectory(folders[1].Path);
        try
        {
            var first = FolderCardAdopt.Run(dir, folders, store, c => c.SameCard(b), _ => b);
            Assert.Contains(first, n => n.Message.Contains("another cab"));
            store.Assign("cab-b", a);
            var second = FolderCardAdopt.Run(dir, folders, store, c => c.SameCard(b), path => path.EndsWith("A") ? b : a);
            Assert.Contains(second, n => n.Message.Contains("now uses"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Previous_client_copy_skips_paths_that_leave_the_destination()
    {
        Assert.True(PreviousClientData.HasDotDot(".."));
        Assert.False(PreviousClientData.HasDotDot("ok"));
    }

    [Fact]
    public void Timeout_offline_banner_says_timed_out()
    {
        var timeout = new ModerationView(new[] { new ModerationLine("x", "card_timeout", "Griefing", "2026-12-16T18:00:00Z", "local", "card-timeout") }, DateTimeOffset.UtcNow);
        var east = TimeZoneInfo.CreateCustomTimeZone("test-east", TimeSpan.FromHours(-5), "test-east", "test-east");
        Assert.StartsWith("Timed out:", ModerationText.OfflineBanner(timeout, east));
    }

    [Fact]
    public async Task Partial_ban_check_failure_keeps_an_existing_ban()
    {
        await using var c = await TestClient.Start();
        var handler = new FlipHandler();
        c.Rt.Moderation.Handler = () => handler;
        var path = c.Rt.Config.Path!;
        var cfg = Exvs2.CardServer.Core.Config.ConfigLoader.Load(path);
        cfg.Config.Matchmaking.MatchUrl = "http://127.0.0.1:9/match";
        File.WriteAllText(path, JsonSerializer.Serialize(cfg.Config, Exvs2.CardServer.Core.Config.ServerConfig.JsonOptions));
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "serial=FAKEPCB00001\r\nIpAddress=127.0.0.1\r\n");
        c.Rt.Games.Add(dir, "CAB1");
        handler.Mode = FlipHandler.Kind.Blocked;
        await c.Rt.Moderation.OnceAsync(CancellationToken.None);
        Assert.True(c.Rt.Moderation.CabsOffline);
        handler.Mode = FlipHandler.Kind.ClearThenFail;
        await c.Rt.Moderation.OnceAsync(CancellationToken.None);
        Assert.True(c.Rt.Moderation.CabsOffline);
        handler.Mode = FlipHandler.Kind.Fail;
        await c.Rt.Moderation.OnceAsync(CancellationToken.None);
        Assert.True(c.Rt.Moderation.CabsOffline);
    }

    sealed class FlipHandler : HttpMessageHandler
    {
        public enum Kind { Blocked, ClearThenFail, Fail }
        public Kind Mode { get; set; }
        int _n;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _n++;
            if (Mode == Kind.Fail) throw new HttpRequestException("down");
            if (Mode == Kind.ClearThenFail && _n > 1) throw new HttpRequestException("down");
            var body = Mode == Kind.Blocked
                ? """{"blocked":true,"error":"card_banned","reason":"Griefing","scope":"local","kind":"card-ban"}"""
                : """{"blocked":false}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
