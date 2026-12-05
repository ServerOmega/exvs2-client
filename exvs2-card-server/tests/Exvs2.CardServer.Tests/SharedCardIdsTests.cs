using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-30] Classify folder card.ini (read only); Client-owned cards; 403 help text. Never writes card.ini.</summary>
public class SharedCardIdsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "shared-card-" + Guid.NewGuid().ToString("N"));
    private readonly Closed _closed = new();
    private readonly Busy _busy = new();
    public SharedCardIdsTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private sealed class Closed : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private sealed class Busy : ICabRunningCheck { public string? RunningIn(string folder) => "the game is running from this folder; close it first"; }

    private string Folder(string name)
    {
        var p = Path.Combine(_root, name);
        Directory.CreateDirectory(p);
        return p;
    }

    private static void WriteIni(string folder, string access, string chip) =>
        File.WriteAllText(Path.Combine(folder, CardIdentity.FileName), $"[card]\r\naccessCode={access}\r\nchipId={chip}\r\n");

    [Fact]
    public void Classifies_missing_invalid_known_default_and_unique()
    {
        var missing = Folder("missing");
        Assert.Equal(SharedCardIds.Kind.Missing, SharedCardIds.InspectFolder(missing).Kind);
        Assert.False(SharedCardIds.InspectFolder(missing).OfferReplace);

        var empty = Folder("empty");
        File.WriteAllText(Path.Combine(empty, CardIdentity.FileName), "[card]\r\naccessCode=\r\nchipId=\r\n");
        var emptySt = SharedCardIds.InspectFolder(empty);
        Assert.Equal(SharedCardIds.Kind.Invalid, emptySt.Kind);
        Assert.True(emptySt.OfferReplace);

        var shortIni = Folder("short");
        WriteIni(shortIni, "1", "2");
        var shortSt = SharedCardIds.InspectFolder(shortIni);
        Assert.Equal(SharedCardIds.Kind.Invalid, shortSt.Kind);
        Assert.True(shortSt.OfferReplace);

        var def = Folder("default");
        WriteIni(def, "0000", "Player1");
        var defSt = SharedCardIds.InspectFolder(def);
        Assert.Equal(SharedCardIds.Kind.KnownDefault, defSt.Kind);
        Assert.True(defSt.OfferReplace);
        Assert.True(SharedCardIds.IsKnownDefault("0000", "Player1_P2"));
        Assert.True(SharedCardIds.IsKnownDefault("0000", "anything"));
        Assert.True(SharedCardIds.IsKnownDefault("00000000000000000000", "ABCDEF0123456789ABCDEF0123456789"));

        var unique = Folder("unique");
        CardIdentity.Generate().WriteFolder(unique);
        var u = SharedCardIds.InspectFolder(unique);
        Assert.Equal(SharedCardIds.Kind.Unique, u.Kind);
        Assert.False(u.OfferReplace);
        Assert.DoesNotContain("0000", u.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void EnsureMissing_never_writes_card_ini()
    {
        var dir = Folder("new");
        Assert.Null(SharedCardIds.EnsureMissing(dir, _closed));
        Assert.False(File.Exists(Path.Combine(dir, CardIdentity.FileName)));
        var def = Folder("keep-default");
        WriteIni(def, "0000", "Player1");
        var before = File.ReadAllText(Path.Combine(def, CardIdentity.FileName));
        Assert.Null(SharedCardIds.EnsureMissing(def, _closed));
        Assert.Equal(before, File.ReadAllText(Path.Combine(def, CardIdentity.FileName)));
        Assert.Null(SharedCardIds.EnsureMissing(Folder("running"), _busy));
    }

    [Fact]
    public void Replace_refuses_and_does_not_touch_the_folder_file()
    {
        var dir = Folder("migrate");
        WriteIni(dir, "0000", "Player1");
        var before = File.ReadAllText(Path.Combine(dir, CardIdentity.FileName));
        var r = SharedCardIds.Replace(dir, _closed);
        Assert.False(r.Ok);
        Assert.Equal(before, File.ReadAllText(Path.Combine(dir, CardIdentity.FileName)));
        Assert.Empty(Directory.EnumerateFiles(dir, "card.ini.bak-shared-*"));
    }

    [Fact]
    public void GameFolderService_Add_mints_a_client_card_and_never_writes_card_ini()
    {
        var data = Path.Combine(_root, "data");
        var svc = new GameFolderService(data, _closed);
        var bare = ParityFixtures.GameFolder(_root, "BareCab");
        var added = svc.Add(bare, "Bare");
        Assert.False(File.Exists(Path.Combine(added.Path, CardIdentity.FileName)));
        Assert.NotNull(svc.LastCardNote);
        Assert.Contains("Client card", svc.LastCardNote, StringComparison.OrdinalIgnoreCase);
        var st = svc.State(added.Id);
        Assert.False(st.HasCard);
        Assert.True(st.HasClientCard);
        Assert.True(st.UseClientCard);
        Assert.False(string.IsNullOrEmpty(st.ClientCardMasked));
        Assert.DoesNotContain("-", st.ClientCardMasked); // masked, not empty placeholder only — "•••• abcd"
        Assert.False(st.OfferReplace);
        Assert.NotNull(svc.CabCards.Identity(added.Id));

        var invalid = ParityFixtures.GameFolder(_root, "BadCab");
        WriteIni(invalid, "1", "2");
        var before = File.ReadAllText(Path.Combine(invalid, CardIdentity.FileName));
        var bad = svc.Add(invalid, "Bad");
        Assert.Equal(before, File.ReadAllText(Path.Combine(bad.Path, CardIdentity.FileName)));
        var badSt = svc.State(bad.Id);
        Assert.False(badSt.OfferReplace);
        Assert.Equal("invalid", badSt.CardKind);
        Assert.True(badSt.HasClientCard);
    }

    [Fact]
    public async Task Web_api_mints_a_client_card_without_writing_card_ini_and_shows_a_claim_notice()
    {
        await using var c = await TestClient.Start();
        var bare = ParityFixtures.GameFolder(c.Dir, "WebBare");
        var add = await c.Post("api/op/games/add", new { path = bare, name = "WebBare", devMenu = "0", hook = "0" });
        Assert.Contains("Client card", add["cardNote"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(Path.Combine(bare, "card.ini")));
        var games = await c.Get("api/op/games");
        var row = games["folders"]!.AsArray().Single(f => f!["name"]!.GetValue<string>() == "WebBare")!;
        Assert.False(row["hasCard"]!.GetValue<bool>());
        Assert.True(row["hasClientCard"]!.GetValue<bool>());
        Assert.True(row["useClientCard"]!.GetValue<bool>());
        Assert.False(string.IsNullOrEmpty(row["clientCardMasked"]!.GetValue<string>()));
        Assert.False(row["offerReplace"]!.GetValue<bool>());
        Assert.Null(row["accessCode"]);
        Assert.Null(row["chipId"]);

        var def = ParityFixtures.GameFolder(c.Dir, "WebDefault");
        WriteIni(def, "0000", "Player1_P3");
        var before = File.ReadAllText(Path.Combine(def, "card.ini"));
        await c.Post("api/op/games/add", new { path = def, name = "WebDefault", devMenu = "0", hook = "0" });
        games = await c.Get("api/op/games");
        var defRow = games["folders"]!.AsArray().Single(f => f!["name"]!.GetValue<string>() == "WebDefault")!;
        Assert.False(defRow["offerReplace"]!.GetValue<bool>());
        Assert.Equal("knownDefault", defRow["cardKind"]!.GetValue<string>());
        Assert.True(defRow["hasClientCard"]!.GetValue<bool>());

        var copied = await c.Post("api/op/games/copy-card-stats", new { name = "WebDefault" });
        Assert.True(copied["ok"]!.GetValue<bool>());
        Assert.Equal(before, File.ReadAllText(Path.Combine(def, "card.ini")));
        Assert.DoesNotContain("0000", copied.ToJsonString());
        Assert.DoesNotContain("Player1", copied.ToJsonString(), StringComparison.OrdinalIgnoreCase);

        var toggled = await c.Post("api/op/games/client-card", new { name = "WebDefault", useClientCard = "0" });
        Assert.True(toggled["ok"]!.GetValue<bool>());
        Assert.False(toggled["useClientCard"]!.GetValue<bool>());
        Assert.Equal(before, File.ReadAllText(Path.Combine(def, "card.ini")));

        Assert.Null((await c.Get("api/op/nocard"))["pilotClaim"]);
        c.Rt.NotePilotClaim("legacy");
        var nocard = await c.Get("api/op/nocard");
        Assert.Equal("legacy", nocard["pilotClaim"]!["holder"]!.GetValue<string>());
        Assert.Contains("older shared", nocard["pilotClaim"]!["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        var status = await c.Get("api/status");
        Assert.Equal("legacy", status["pilotClaim"]!["holder"]!.GetValue<string>());
        c.Rt.NotePilotClaim("other-key");
        Assert.Contains("another Client", (await c.Get("api/op/nocard"))["pilotClaim"]!["message"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Locales_all_have_the_new_shared_card_strings()
    {
        static Dictionary<string, string> Table(string loc) =>
            JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!;
        var keys = new[]
        {
            "extra.card_default", "extra.card_invalid", "extra.card_make_unique", "extra.card_make_unique_confirm",
            "extra.card_client", "extra.card_copy_stats", "extra.card_copy_stats_confirm", "extra.card_copy_stats_default_warn",
            "extra.card_folder", "extra.card_use_client", "extra.card_use_folder", "extra.card_use_help",
            "extra.pilot_claim_title", "extra.pilot_claim_legacy", "extra.pilot_claim_other", "extra.shared_card_help",
        };
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hant", "zh-Hans" })
        {
            var t = Table(loc);
            foreach (var k in keys)
            {
                Assert.True(t.ContainsKey(k), loc + " missing " + k);
                Assert.False(string.IsNullOrWhiteSpace(t[k]));
            }
        }
        Assert.Contains("leaderboard", Table("en")["extra.card_copy_stats_confirm"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("card.ini", Table("en")["extra.card_use_help"], StringComparison.OrdinalIgnoreCase);
    }
}
