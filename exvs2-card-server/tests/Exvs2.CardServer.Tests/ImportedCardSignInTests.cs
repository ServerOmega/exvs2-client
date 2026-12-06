using System.Net;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06] A card an import put on a new identity still signs in with the access code it had before; a closed cab
/// that holds the old card file gets the imported card; "link again" repairs cards an earlier build imported. Synthetic data only.</summary>
public class ImportedCardSignInTests
{
    sealed class FakeRunning : ICabRunningCheck
    {
        public HashSet<string> Open = new();
        public string? RunningIn(string folder) => Open.Contains(CabRunningCheck.Norm(folder)) ? "running" : null;
    }

    static string CardIni(FakeCard a) => $"[card]\r\naccessCode={a.AccessCode}\r\nchipId={a.ChipId}\r\n";

    /// <summary>A cab folder whose card.ini holds the old card, added to the Client. Returns (folder path, folder id).</summary>
    static async Task<(string Path, string Id)> AddCab(TestClient c, string name, FakeCard? card)
    {
        var path = ParityFixtures.GameFolder(Path.Combine(c.Dir, "Games"), name);
        if (card is not null) File.WriteAllText(Path.Combine(path, "card.ini"), CardIni(card));
        await c.Post("api/op/games/add", new { path, name });
        return (path, c.Rt.Games.List().First(f => f.Name == name).Id);
    }

    static long Count(TestClient c, string sql)
    {
        using var con = new SqliteConnection($"Data Source={Path.Combine(c.Data, "cardserver.db")};Pooling=false");
        con.Open();
        using var cmd = con.CreateCommand(); cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    static void Exec(TestClient c, string sql)
    {
        using var con = new SqliteConnection($"Data Source={Path.Combine(c.Data, "cardserver.db")};Pooling=false");
        con.Open();
        using var cmd = con.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery();
    }

    // ---- (1) the old code is a second sign-in key; identity, pilot id and board key stay new ----
    [Fact]
    public async Task Import_links_the_old_code_to_the_new_card_and_keeps_every_new_key()
    {
        using var f = new LegacyFixture();
        var a = FakeCard.Make(801);
        f.AddCard(a, "LINKED", wins: 4, losses: 1, battles: 2);
        await using var s = await TestServer.Start();
        var linked = new List<(string Old, string Uid)>();
        LegacyImportOptions Opt(bool apply) => new()
        {
            SourcePath = f.DbPath, ServerId = 1, Apply = apply, Label = "old", FreshIdentity = true,
            SaveFreshCard = (_, _, _) => { }, OnLinked = (o, u) => linked.Add((o, u)),
        };

        LegacyImport.Run(s.Ctx.Cards, Opt(false));
        Assert.Empty(linked);                                                       // a preview links nothing
        Assert.Empty(s.Ctx.Cards.FindByAccessCode(a.AccessCode));

        var rep = LegacyImport.Run(s.Ctx.Cards, Opt(true));
        Assert.Equal((1, 1), (rep.Imported, rep.LinkedOldCodes));
        var (oldCode, uid) = Assert.Single(linked);
        Assert.Equal(a.AccessCode, oldCode);
        var neu = s.Ctx.Cards.FindByUid(uid)!;
        Assert.Equal(new[] { neu.CardId }, s.Ctx.Cards.FindByAccessCode(a.AccessCode));
        Assert.Equal(new[] { neu.CardId }, s.Ctx.Cards.FindByAccessCode(" " + a.AccessCode.ToLowerInvariant() + " "));   // same trim / case rule as before
        Assert.Null(s.Ctx.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid));                              // the old id is still not a card here
        Assert.NotEqual(1_000_001u, neu.PilotId);
        Assert.Equal((4u, 1u), (neu.Profile.TotalWin, neu.Profile.TotalLose));                                         // stats copied once

        var again = LegacyImport.Run(s.Ctx.Cards, Opt(true));
        Assert.Equal((0, 0), (again.Imported, again.LinkedOldCodes));
        Assert.Equal(1, s.Ctx.Cards.CardCount());
    }

    [Fact]
    public async Task A_blank_card_a_cab_made_from_the_same_old_file_never_hides_the_imported_card()
    {
        await using var c = await TestClient.Start(freshImport: true);
        using var f = new LegacyFixture();
        var a = FakeCard.Make(802);
        f.AddCard(a, "REAL", wins: 2, losses: 2, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        var ctx = c.Rt.Server!.Context;
        var real = Assert.Single(ctx.Cards.FindByAccessCode(a.AccessCode));
        // a cab with the old card.ini later registers a blank card with the old identity and notes the same code
        var (blank, _) = ctx.Cards.Create(CardKeys.Derive(a.AccessCode, a.ChipId), ctx.Config.Config);
        ctx.Cards.NoteAccessCode(blank.CardId, a.AccessCode);
        Assert.Equal(new[] { real }, ctx.Cards.FindByAccessCode(a.AccessCode));          // still the imported card, not "shared code"
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = a.AccessCode })).IsSuccessStatusCode);
        Assert.Equal("REAL", (await c.Get("api/card/me"))["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_wrong_code_still_fails_and_nobody_gains_another_players_card()
    {
        await using var c = await TestClient.Start(freshImport: true);
        using var f = new LegacyFixture();
        var a = FakeCard.Make(803); var b = FakeCard.Make(804);
        f.AddCard(a, "ONE", 1, 0, 0); f.AddCard(b, "TWO", 5, 5, 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostRaw("api/card/login", new { accessCode = FakeCard.Make(899).AccessCode })).StatusCode);
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = b.AccessCode })).IsSuccessStatusCode);
        Assert.Equal("TWO", (await c.Get("api/card/me"))["name"]!.GetValue<string>());
        Assert.Equal(2, Count(c, "SELECT COUNT(*) FROM card_access_linked"));
    }

    // ---- (2) a closed cab that holds the old card file gets the imported card ----
    [Fact]
    public async Task Import_hands_the_imported_card_to_a_closed_cab_with_the_old_card_file_and_leaves_card_ini_alone()
    {
        await using var c = await TestClient.Start(freshImport: true);
        var running = new FakeRunning(); c.Rt.CabRunning = running;
        var a = FakeCard.Make(805);
        var (mine, mineId) = await AddCab(c, "Cab 1", a);
        var (other, otherId) = await AddCab(c, "Cab 2", FakeCard.Make(890));      // a card nobody imported
        var iniBefore = File.ReadAllText(Path.Combine(mine, "card.ini"));
        var otherBefore = File.ReadAllText(Path.Combine(other, "card.ini"));
        var otherCardBefore = c.Rt.Games.CabCards.Identity(otherId);
        using var f = new LegacyFixture();
        f.AddCard(a, "HANDED", wins: 3, losses: 3, battles: 0);

        var r = await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        Assert.Equal(new[] { "Cab 1" }, r["swappedCabs"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());

        var got = c.Rt.Games.CabCards.Identity(mineId)!;
        var neu = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(got.AccessCode, got.ChipId).Uid)!;
        Assert.Equal("HANDED", neu.Name);                                                       // the cab now uses the imported card
        Assert.True(c.Rt.Games.CabCards.Get(mineId)!.UseClientCard);
        Assert.Equal(iniBefore, File.ReadAllText(Path.Combine(mine, "card.ini")));              // card.ini untouched
        Assert.Equal(otherBefore, File.ReadAllText(Path.Combine(other, "card.ini")));
        Assert.Equal(otherCardBefore, c.Rt.Games.CabCards.Identity(otherId));                    // a cab with another card is not touched
        var login = await c.PostRaw("api/card/login", new { folder = mineId });                // "Use the card in …" signs in without typing
        Assert.True(login.IsSuccessStatusCode, await login.Content.ReadAsStringAsync());
        Assert.Equal("HANDED", (await c.Get("api/card/me"))["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_running_cab_is_never_touched_and_the_next_press_of_link_again_gives_it_the_card()
    {
        await using var c = await TestClient.Start(freshImport: true);
        var running = new FakeRunning(); c.Rt.CabRunning = running;
        var a = FakeCard.Make(806);
        var (path, id) = await AddCab(c, "Cab 1", a);
        var before = c.Rt.Games.CabCards.Identity(id);
        running.Open.Add(CabRunningCheck.Norm(path));
        using var f = new LegacyFixture();
        f.AddCard(a, "LATER", 1, 1, 0);

        var r = await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        Assert.Empty(r["swappedCabs"]!.AsArray());
        Assert.Equal(before, c.Rt.Games.CabCards.Identity(id));                                 // the running cab kept its card

        running.Open.Clear();                                                                    // the player closes the game
        var link = await c.Post("api/op/import/link", new { serverId = 1 });                     // no path: the remembered old folder
        Assert.Equal(new[] { "Cab 1" }, link["swapped"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.NotEqual(before, c.Rt.Games.CabCards.Identity(id));
    }

    [Fact]
    public async Task A_cab_whose_client_card_has_already_played_keeps_it()
    {
        await using var c = await TestClient.Start(freshImport: true);
        c.Rt.CabRunning = new FakeRunning();
        var a = FakeCard.Make(807);
        var (_, id) = await AddCab(c, "Cab 1", a);
        var mine = c.Rt.Games.CabCards.Identity(id)!;
        var ctx = c.Rt.Server!.Context;
        // the cab's own Client card has a profile that has played
        var keys = CardKeys.Derive(CardIdentity.Norm(mine.AccessCode), CardIdentity.Norm(mine.ChipId));
        var (vet, _) = ctx.Cards.Create(keys, ctx.Config.Config);
        ctx.Cards.Update(vet.CardId, r => { r.LastPlayedAt = DateTimeOffset.FromUnixTimeSeconds(1763300000); return true; });
        using var f = new LegacyFixture();
        f.AddCard(a, "NEWER", 1, 1, 0);

        var r = await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        Assert.Empty(r["swappedCabs"]!.AsArray());
        Assert.Equal(mine, c.Rt.Games.CabCards.Identity(id));
    }

    // ---- (4) link again: cards imported before this fix ----
    [Fact]
    public async Task Link_again_repairs_a_card_imported_without_the_old_code_and_changes_nothing_else()
    {
        await using var c = await TestClient.Start(freshImport: true);
        c.Rt.CabRunning = new FakeRunning();
        var a = FakeCard.Make(808);
        using var f = new LegacyFixture();
        f.AddCard(a, "OLDIMPORT", wins: 6, losses: 2, battles: 2);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        Exec(c, "DELETE FROM card_access_linked");                                               // what an earlier build left behind
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostRaw("api/card/login", new { accessCode = a.AccessCode })).StatusCode);
        var (path, id) = await AddCab(c, "Cab 1", a);
        var iniBefore = File.ReadAllText(Path.Combine(path, "card.ini"));
        var cardsBefore = Count(c, "SELECT COUNT(*) FROM cards");
        var statsBefore = Count(c, "SELECT SUM(revision) FROM cards");
        var keyBefore = Count(c, "SELECT COUNT(*) FROM card_board_keys");
        var resultsBefore = Count(c, "SELECT COUNT(*) FROM results");

        var r = await c.Post("api/op/import/link", new { path = f.DbPath, serverId = 1 });
        Assert.Equal((1, 0, 0), (r["linked"]!.GetValue<int>(), r["unmatched"]!.GetValue<int>(), r["notImported"]!.GetValue<int>()));
        Assert.Equal(new[] { "Cab 1" }, r["swapped"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = a.AccessCode })).IsSuccessStatusCode);
        Assert.Equal("OLDIMPORT", (await c.Get("api/card/me"))["name"]!.GetValue<string>());
        Assert.Equal(iniBefore, File.ReadAllText(Path.Combine(path, "card.ini")));
        Assert.Equal(cardsBefore, Count(c, "SELECT COUNT(*) FROM cards"));                      // no duplicate card
        Assert.Equal(statsBefore, Count(c, "SELECT SUM(revision) FROM cards"));                 // nothing was edited
        Assert.Equal(keyBefore, Count(c, "SELECT COUNT(*) FROM card_board_keys"));
        Assert.Equal(resultsBefore, Count(c, "SELECT COUNT(*) FROM results"));

        var twice = await c.Post("api/op/import/link", new { path = f.DbPath, serverId = 1 });
        Assert.Equal(0, twice["linked"]!.GetValue<int>());                                       // one-shot: a second press adds nothing
        Assert.Equal(1, Count(c, "SELECT COUNT(*) FROM card_access_linked"));
    }

    [Fact]
    public async Task Link_again_refuses_old_data_that_is_not_the_card_that_was_imported()
    {
        await using var c = await TestClient.Start(freshImport: true);
        c.Rt.CabRunning = new FakeRunning();
        using var real = new LegacyFixture();
        real.AddCard(FakeCard.Make(809), "REALONE", 2, 2, battles: 2);
        real.AddCard(FakeCard.Make(810), "NOHISTORY", 1, 1, battles: 0);
        await c.Post("api/op/import", new { path = real.DbPath, serverId = 1, apply = true });
        Exec(c, "DELETE FROM card_access_linked");

        // another old server that happens to use the same ServerId and card numbers, but other players and other codes
        using var other = new LegacyFixture();
        other.AddCard(FakeCard.Make(851), "STRANGER", 2, 2, battles: 2);
        other.AddCard(FakeCard.Make(852), "SOMEONE", 1, 1, battles: 0);
        var r = await c.Post("api/op/import/link", new { path = other.DbPath, serverId = 1 });
        Assert.Equal((0, 2), (r["linked"]!.GetValue<int>(), r["unmatched"]!.GetValue<int>()));
        Assert.Equal(0, Count(c, "SELECT COUNT(*) FROM card_access_linked"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostRaw("api/card/login", new { accessCode = FakeCard.Make(851).AccessCode })).StatusCode);

        // the real old data, one card renamed since: the one with history still matches by its battles, the other by name only
        real.Exec("UPDATE exvs2ob_card_profile SET UserName = 'RENAMED' WHERE Id = 2");
        var fix = await c.Post("api/op/import/link", new { path = real.DbPath, serverId = 1 });
        Assert.Equal((1, 1), (fix["linked"]!.GetValue<int>(), fix["unmatched"]!.GetValue<int>()));
    }

    [Fact]
    public async Task Link_again_without_a_folder_gives_a_plain_one_line_error()
    {
        await using var c = await TestClient.Start(freshImport: true);
        var r = await c.PostRaw("api/op/import/link", new { });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("folder first", await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public void The_note_the_link_button_and_every_new_line_exist_in_all_five_languages()
    {
        string Asset(string n) => System.Text.Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
        var js = Asset("app.js");
        Assert.Contains("Your usual access code still signs you in to it.", js);
        Assert.Contains("A closed cab with your old card file now uses it.", js);
        Assert.Contains("id=\"implink\"", Asset("settings.html"));
        foreach (var loc in ClientI18n.Locales)
        {
            var t = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{loc}.json"))!;
            foreach (var k in new[] { "linkcard.still_signs_in", "linkcard.cab_now_uses_it", "linkcard.press_swap", "linkcard.linked_x", "linkcard.none_match", "linkcard.none_imported",
                "linkcard.nothing_new", "linkcard.x_unmatched", "linkcard.cab_open", "linkcard.button", "linkcard.import_note", "linkcard.pick_folder_first" })
                Assert.False(string.IsNullOrWhiteSpace(t[k]), $"{loc}: {k}");
        }
    }
}
