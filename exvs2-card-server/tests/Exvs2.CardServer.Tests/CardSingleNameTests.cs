using System.Net;
using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Exvs2.CardServer.Hosting;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-07] One name per card: the name typed in the Client is the in-game name, and a new card is registered on the
/// card server when it is made, so the game goes straight to the normal login instead of its new-card screens.
/// </summary>
public class CardSingleNameTests
{
    // ---------- the name rule ----------

    [Theory]
    [InlineData("John", true)]
    [InlineData("ジョン", true)]
    [InlineData("ｱｲｳ", false)]                          // half-width katakana: the game's font has no glyph for it
    [InlineData("ＡＣＥ★", true)]
    [InlineData("漢字の名前", true)]                     // kanji are drawn by the game's font
    [InlineData("Ünï Ωμ", true)]
    [InlineData("あいうえおかきくけこさし", true)]       // 12 full-width characters
    [InlineData("TWELVE CHARS", true)]
    [InlineData("a　b", true)]                           // the ideographic space is a space the game knows
    [InlineData("THIRTEENCHARS", false)]
    [InlineData("あいうえおかきくけこさしす", false)]     // 13
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("A\tB", false)]
    [InlineData("A\u200BB", false)]                      // zero-width space: no glyph
    [InlineData("A\u2003B", false)]                      // em space: not one of the game's spaces
    [InlineData("e\u0301", false)]                       // a combining mark would be drawn as its own letter
    [InlineData("A\uE000", false)]                       // private use
    [InlineData("😀", false)]                            // above U+FFFF: the game's font table can't hold it
    [InlineData("a👍b", false)]
    public void The_player_name_rule(string typed, bool ok)
    {
        Assert.Equal(ok, PlayerNames.TryClean(typed, out var clean, out var problem));
        Assert.Equal(ok, problem is null);
        if (!ok) Assert.DoesNotContain('\n', problem!);
        if (ok) Assert.Equal(typed.Trim(), clean);
    }

    [Fact]
    public void Edge_spaces_are_trimmed_and_the_error_lines_are_plain()
    {
        Assert.True(PlayerNames.TryClean("  John  ", out var clean, out _));
        Assert.Equal("John", clean);
        Assert.Equal("Type a name (1 to 12 characters).", Assert.Throws<ApiException>(() => ClientCardNames.Check(" ")).Message);
        Assert.Equal("That name is too long. Use 12 characters or fewer.", Assert.Throws<ApiException>(() => ClientCardNames.Check("ABCDEFGHIJKLM")).Message);
        Assert.Equal("That name has a character the game can't show.", Assert.Throws<ApiException>(() => ClientCardNames.Check("a\u0007b")).Message);
        Assert.Equal("The game can't show emoji. Use letters, kana, kanji or common symbols.", Assert.Throws<ApiException>(() => ClientCardNames.Check("a😀")).Message);
    }

    [Fact]
    public void Names_that_arrive_from_elsewhere_are_fitted_not_refused()
    {
        Assert.Equal("PILOT", NewCardFactory.Sanitize(null));
        Assert.Equal("PILOT", NewCardFactory.Sanitize("\u0007  "));
        Assert.Equal("ABCDEFGHIJKL", NewCardFactory.Sanitize("ABCDEFGHIJKLMNOP"));
        Assert.Equal("漢字の名前", NewCardFactory.Sanitize("漢字の名前"));
        Assert.Equal("ab", NewCardFactory.Sanitize("a😀b\u0007"));
        Assert.Equal("PILOT", NewCardFactory.Sanitize(string.Concat(Enumerable.Repeat("😀", 20))));
        Assert.Equal("アイウ", PlayerNames.Fit("アイウ"));
        Assert.Equal("ABC", PlayerNames.Fit("AｱBｲCｳ"));                   // half-width katakana dropped
    }

    // ---------- the card server record ----------

    [Fact]
    public async Task A_card_made_with_a_name_has_it_as_its_in_game_name_and_the_default_identity()
    {
        await using var s = await TestServer.Start();
        var a = FakeCard.Make(301);
        var keys = CardKeys.Derive(a.AccessCode, a.ChipId);
        var (rec, created) = s.Ctx.Cards.Create(keys, s.Ctx.Config.Config, playerName: "John");
        Assert.True(created);
        Assert.Equal("John", rec.Name);
        Assert.Equal("John", rec.User.PlayerName);
        // the same pilot id the game's own registration would pick for this card
        Assert.Equal(keys.PilotIdCandidate(s.Ctx.Config.Config.Cards.PilotIdMin, s.Ctx.Config.Config.Cards.PilotIdMax, 0), rec.PilotId);

        // a card that is already there is never renamed or reset by a second create
        var (again, createdAgain) = s.Ctx.Cards.Create(keys, s.Ctx.Config.Config, playerName: "Other");
        Assert.False(createdAgain);
        Assert.Equal("John", again.Name);
        Assert.Equal(rec.CardId, again.CardId);

        // no name given: the server's default, as before
        var b = FakeCard.Make(302);
        Assert.Equal("PILOT", s.Ctx.Cards.Create(CardKeys.Derive(b.AccessCode, b.ChipId), s.Ctx.Config.Config).Card.Name);
    }

    [Fact]
    public async Task A_registered_card_goes_straight_to_the_normal_login_with_its_name()
    {
        await using var s = await TestServer.Start();
        var cab = new FakeCab();
        var a = FakeCard.Make(303);
        var id = new CardIdentity(a.AccessCode, a.ChipId);
        Assert.True(ClientCardNames.Register(s.Ctx, id, "John"));

        var pre = await s.Send(cab.PreLoad(a));
        Assert.Equal(Error.Success, pre.Error);
        Assert.False(pre.PreLoadCard.IsNewCard);            // no "new card" screen
        Assert.NotNull(pre.PreLoadCard.LoadPlayer);          // the game's "is this a known card" signal
        Assert.Equal("John", pre.PreLoadCard.User.PlayerName);
        Assert.NotEqual(0u, pre.PreLoadCard.AmId);

        // the card the game registers itself would have had the same pilot id
        var rec = s.Ctx.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!;
        Assert.Equal(rec.PilotId, pre.PreLoadCard.AmId);
        Assert.Equal("client", rec.Origin);

        // making it twice changes nothing
        Assert.True(ClientCardNames.Register(s.Ctx, id, "Someone"));
        Assert.Equal("John", s.Ctx.Cards.FindByUid(rec.Uid)!.Name);
        Assert.Equal(1, s.Ctx.Cards.CardCount());
    }

    [Fact]
    public async Task A_card_server_that_is_not_taking_new_cards_is_not_given_one()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Cards.AllowRegistration = false;
        await using var s = await TestServer.Start(cfg);
        var a = FakeCard.Make(304);
        Assert.False(ClientCardNames.Register(s.Ctx, new CardIdentity(a.AccessCode, a.ChipId), "John"));
        Assert.Equal(0, s.Ctx.Cards.CardCount());
    }

    [Fact]
    public async Task A_card_the_game_registers_gets_the_name_the_player_gave_it_in_the_Client()
    {
        await using var s = await TestServer.Start();
        s.Ctx.Game.NewCardNameFor = uid => "Nice Nature";
        var cab = new FakeCab();
        var a = FakeCard.Make(305);
        var pre = await s.Send(cab.PreLoad(a));
        Assert.True(pre.PreLoadCard.IsNewCard);
        Assert.Equal(Error.Success, (await s.Send(cab.Register(a, pre.PreLoadCard.SessionId))).Error);
        Assert.Equal("Nice Nature", s.Ctx.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!.Name);
    }

    [Theory]
    [InlineData("😀")]                   // not a name the game can show
    [InlineData("ABCDEFGHIJKLMNOP")]     // too long
    [InlineData(null)]
    public async Task A_name_the_rule_refuses_never_reaches_the_card(string? offered)
    {
        await using var s = await TestServer.Start();
        s.Ctx.Game.NewCardNameFor = _ => offered;
        var cab = new FakeCab();
        var a = FakeCard.Make(306);
        var pre = await s.Send(cab.PreLoad(a));
        await s.Send(cab.Register(a, pre.PreLoadCard.SessionId));
        Assert.Equal("PILOT", s.Ctx.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!.Name);
    }

    [Fact]
    public async Task A_name_lookup_that_fails_never_stops_a_registration()
    {
        await using var s = await TestServer.Start();
        s.Ctx.Game.NewCardNameFor = _ => throw new IOException("list is busy");
        var cab = new FakeCab();
        var a = FakeCard.Make(307);
        var pre = await s.Send(cab.PreLoad(a));
        Assert.Equal(Error.Success, (await s.Send(cab.Register(a, pre.PreLoadCard.SessionId))).Error);
    }

    // ---------- the Client ----------

    static string Text(JsonNode n) => n.ToJsonString();

    [Fact]
    public async Task Making_a_card_in_the_Client_names_and_registers_it_and_hides_every_secret()
    {
        await using var c = await TestClient.Start();
        var ctx = c.Rt.Server!.Context;
        var r = await c.Post("api/op/cards/add-random", new { name = "John" });
        Assert.True(r["registered"]!.GetValue<bool>());
        Assert.Equal("“John” is ready. Use it in a cab to play.", r["message"]!.GetValue<string>());
        var card = Assert.Single(r["cards"]!.AsArray())!;
        Assert.Equal("John", card["label"]!.GetValue<string>());

        // it exists on the card server under that name, with a pilot id
        var access = c.Rt.Games.Vault.All().Single().Card;
        var rec = ctx.Cards.FindByUid(CardVault.UidOf(access)) ?? throw new InvalidOperationException("not registered");
        Assert.Equal("John", rec.Name);

        // Your cards shows the same single name and no "not set up" mark
        var vault = await c.Get("api/op/vault");
        var row = Assert.Single(vault["cards"]!.AsArray())!;
        Assert.Equal("John", row["label"]!.GetValue<string>());
        Assert.Equal("John", row["profile"]!.GetValue<string>());
        Assert.Null(row["useInGame"]);

        // no secret or id leaves the Client
        var all = Text(r) + Text(vault);
        Assert.DoesNotContain(access.AccessCode, all);
        Assert.DoesNotContain(access.ChipId, all);
        Assert.DoesNotContain(ctx.Cards.FindById(rec.CardId)!.PilotId.ToString(), all);
        Assert.DoesNotContain(access.AccessCode, string.Join("\n", c.Rt.Log.Since(0, 5000).Select(l => l.Text)));
    }

    [Theory]
    [InlineData("", "Type a name (1 to 12 characters).")]
    [InlineData("ABCDEFGHIJKLM", "That name is too long. Use 12 characters or fewer.")]
    public async Task A_bad_name_for_a_new_card_is_refused_in_one_plain_line_and_makes_nothing(string name, string expected)
    {
        await using var c = await TestClient.Start();
        var r = await c.PostRaw("api/op/cards/add-random", new { name });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains(expected, await r.Content.ReadAsStringAsync());
        Assert.Empty((await c.Get("api/op/cards/saved"))["cards"]!.AsArray());
        Assert.Equal(0, c.Rt.Server!.Context.Cards.CardCount());
    }

    [Fact]
    public async Task Renaming_in_the_Client_changes_the_in_game_name_and_the_list_name_together()
    {
        await using var c = await TestClient.Start();
        var ctx = c.Rt.Server!.Context;
        await c.Post("api/op/cards/add-random", new { name = "John" });
        var id = (await c.Get("api/op/vault"))["cards"]![0]!["id"]!.GetValue<string>();
        var before = ctx.Cards.FindByUid(CardVault.UidOf(c.Rt.Games.Vault.Identity(id)!))!;

        var after = await c.Post("api/op/vault/rename", new { id, name = "Johnny" });
        Assert.Equal("Johnny", after["cards"]![0]!["label"]!.GetValue<string>());
        var rec = ctx.Cards.FindByUid(before.Uid)!;
        Assert.Equal("Johnny", rec.Name);
        Assert.Equal("Johnny", rec.User.PlayerName);
        // identity and records are untouched
        Assert.Equal(before.PilotId, rec.PilotId);
        Assert.Equal(before.CardId, rec.CardId);
        Assert.Equal(before.Profile.TotalWin, rec.Profile.TotalWin);
        Assert.Equal("Johnny", (await c.Get("api/op/cards/saved"))["cards"]![0]!["label"]!.GetValue<string>());

        // a bad name is refused and nothing changes
        var bad = await c.PostRaw("api/op/vault/rename", new { id, name = "Jo😀" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("Johnny", ctx.Cards.FindByUid(before.Uid)!.Name);
    }

    [Fact]
    public async Task A_card_in_a_cab_session_is_not_renamed()
    {
        await using var c = await TestClient.Start();
        var ctx = c.Rt.Server!.Context;
        await c.Post("api/op/cards/add-random", new { name = "John" });
        var id = (await c.Get("api/op/vault"))["cards"]![0]!["id"]!.GetValue<string>();
        var rec = ctx.Cards.FindByUid(CardVault.UidOf(c.Rt.Games.Vault.Identity(id)!))!;
        ctx.Cards.OpenSession(rec.CardId, null, "pcb-1", TimeSpan.FromMinutes(30));
        var r = await c.PostRaw("api/op/vault/rename", new { id, name = "Johnny" });
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        Assert.Equal("John", ctx.Cards.FindById(rec.CardId)!.Name);
    }

    [Fact]
    public async Task A_name_changed_anywhere_else_shows_in_the_Client_list()
    {
        await using var c = await TestClient.Start();
        var ctx = c.Rt.Server!.Context;
        await c.Post("api/op/cards/add-random", new { name = "John" });
        var id = (await c.Get("api/op/vault"))["cards"]![0]!["id"]!.GetValue<string>();
        var uid = CardVault.UidOf(c.Rt.Games.Vault.Identity(id)!);
        // the web card editor (owner) renames the pilot
        ctx.Cards.Update(ctx.Cards.FindByUid(uid)!.CardId, x => { x.User.PlayerName = "Amuro"; return true; });
        var row = (await c.Get("api/op/vault"))["cards"]![0]!;
        Assert.Equal("Amuro", row["label"]!.GetValue<string>());
        Assert.Equal("Amuro", c.Rt.Games.Vault.Get(id)!.Label);   // and the stored list name followed
        Assert.Equal("Amuro", (await c.Get("api/op/cards/saved"))["cards"]![0]!["label"]!.GetValue<string>());
    }

    // ---------- cards that existed before ----------

    static CardRecord Rec(ServerContext ctx, CardIdentity c) => ctx.Cards.FindByUid(CardKeys.Derive(c.AccessCode, c.ChipId).Uid)!;

    [Fact]
    public async Task An_older_card_named_only_in_the_Client_gets_that_name_in_game_once_and_nothing_else_changes()
    {
        await using var c = await TestClient.Start();
        var ctx = c.Rt.Server!.Context;
        var vault = c.Rt.Games.Vault;

        // 1. already named in the game: never touched, even though the list label differs
        var named = CardIdentity.Generate();
        vault.Remember(named, CardVault.Sources.NewRandom, label: "Old label");
        ctx.Cards.Create(CardKeys.Derive(named.AccessCode, named.ChipId), ctx.Config.Config, playerName: "Amuro");

        // 2. in game still PILOT, named only in the Client: set once
        var legacy = CardIdentity.Generate();
        vault.Remember(legacy, CardVault.Sources.NewRandom, label: "Nice Nature");
        ctx.Cards.Create(CardKeys.Derive(legacy.AccessCode, legacy.ChipId), ctx.Config.Config);
        var before = Rec(ctx, legacy);

        // 3. in a cab session: skipped now, done later
        var busy = CardIdentity.Generate();
        vault.Remember(busy, CardVault.Sources.NewRandom, label: "Kamille");
        var busyRec = ctx.Cards.Create(CardKeys.Derive(busy.AccessCode, busy.ChipId), ctx.Config.Config).Card;
        ctx.Cards.OpenSession(busyRec.CardId, null, "pcb-1", TimeSpan.FromMinutes(30));

        // 4. not on the card server yet: nothing created, the label stands in
        var pending = CardIdentity.Generate();
        vault.Remember(pending, CardVault.Sources.NewRandom, label: "Judau");

        // 5. a default label, and a label the rule refuses: nothing to set
        var generic = CardIdentity.Generate();
        vault.Remember(generic, CardVault.Sources.NewRandom, label: "Cab 1 card");
        ctx.Cards.Create(CardKeys.Derive(generic.AccessCode, generic.ChipId), ctx.Config.Config);
        var tooLong = CardIdentity.Generate();
        vault.Remember(tooLong, CardVault.Sources.NewRandom, label: "A label that is far too long");
        ctx.Cards.Create(CardKeys.Derive(tooLong.AccessCode, tooLong.ChipId), ctx.Config.Config);

        c.Rt.SettleCardNames(force: true);

        Assert.Equal("Amuro", Rec(ctx, named).Name);
        Assert.True(vault.Find(named)!.NameChecked);
        var after = Rec(ctx, legacy);
        Assert.Equal("Nice Nature", after.Name);
        Assert.Equal("Nice Nature", after.User.PlayerName);
        Assert.True(vault.Find(legacy)!.NameChecked);
        // identity, keys and records are exactly as they were
        Assert.Equal(before.CardId, after.CardId); Assert.Equal(before.Uid, after.Uid); Assert.Equal(before.PilotId, after.PilotId);
        Assert.Equal(before.Key, after.Key);
        Assert.Equal(before.Profile.TotalWin, after.Profile.TotalWin); Assert.Equal(before.Profile.TotalLose, after.Profile.TotalLose);
        Assert.Equal("PILOT", Rec(ctx, busy).Name);
        Assert.False(vault.Find(busy)!.NameChecked);
        Assert.Null(ctx.Cards.FindByUid(CardKeys.Derive(pending.AccessCode, pending.ChipId).Uid));
        Assert.False(vault.Find(pending)!.NameChecked);
        Assert.Equal("PILOT", Rec(ctx, generic).Name); Assert.True(vault.Find(generic)!.NameChecked);   // a made-up label is not a name
        Assert.Equal("A label that", Rec(ctx, tooLong).Name); Assert.True(vault.Find(tooLong)!.NameChecked);   // cut to 12

        // the list shows one name each, and no "use it in the game" button exists any more
        var rows = (await c.Get("api/op/vault"))["cards"]!.AsArray().ToDictionary(x => x!["masked"]!.GetValue<string>(), x => x!);
        Assert.Equal("Amuro", rows[named.Masked]["label"]!.GetValue<string>());
        Assert.Equal("Nice Nature", rows[legacy.Masked]["label"]!.GetValue<string>());
        Assert.Equal("Nice Nature", rows[legacy.Masked]["profile"]!.GetValue<string>());
        Assert.Equal("Judau", rows[pending.Masked]["label"]!.GetValue<string>());
        Assert.Equal("", rows[pending.Masked]["profile"]!.GetValue<string>());
        Assert.DoesNotContain("useInGame", (await c.Http.GetStringAsync("api/op/vault")));
        Assert.DoesNotContain("in the game\"", Asset("cardvault.js"));

        // once and idempotent: a player who later sets the name back to PILOT is not overridden again
        ctx.Cards.Update(after.CardId, x => { x.User.PlayerName = "PILOT"; return true; });
        c.Rt.SettleCardNames(force: true);
        Assert.Equal("PILOT", Rec(ctx, legacy).Name);
        var rev = Rec(ctx, named).Revision;
        c.Rt.SettleCardNames(force: true);
        Assert.Equal(rev, Rec(ctx, named).Revision);

        // the session ends: the busy card is done on the next pass, once
        ctx.Cards.EndSessions(busyRec.CardId);
        c.Rt.SettleCardNames(force: true);
        Assert.Equal("Kamille", Rec(ctx, busy).Name);
        Assert.True(vault.Find(busy)!.NameChecked);

        // a card the server has now gets the pending name from the game's own registration as before
        await c.Post("api/op/vault/rename", new { id = vault.Find(pending)!.Id, name = "Judau B" });
        Assert.Null(ctx.Cards.FindByUid(CardKeys.Derive(pending.AccessCode, pending.ChipId).Uid));
        Assert.Equal("Judau B", vault.PendingName(CardVault.UidOf(pending)));
    }

    [Fact]
    public async Task A_Client_card_on_a_cab_that_uses_this_card_server_is_registered_even_with_no_name()
    {
        await using var c = await TestClient.Start();
        var ctx = c.Rt.Server!.Context;
        var mine = ParityFixtures.GameFolder(c.Dir, "CabMine");
        var other = ParityFixtures.GameFolder(c.Dir, "CabOther");
        var a = c.Rt.Games.Add(mine, "CabMine");
        var b = c.Rt.Games.Add(other, "CabOther");
        File.WriteAllText(Path.Combine(mine, "config.ini"), $"[config]\r\nServer=127.0.0.1:{CardServerPort.Current(c.Rt)}\r\n");
        File.WriteAllText(Path.Combine(other, "config.ini"), "[config]\r\nServer=203.0.113.9:28080\r\n");
        var cardA = c.Rt.Games.CabCards.Identity(a.Id) ?? throw new InvalidOperationException("no card minted");
        var cardB = c.Rt.Games.CabCards.Identity(b.Id) ?? throw new InvalidOperationException("no card minted");
        Assert.Null(ctx.Cards.FindByUid(CardVault.UidOf(cardA)));

        c.Rt.SettleCardNames(force: true);

        var rec = Rec(ctx, cardA);
        Assert.Equal("PILOT", rec.Name);   // no name typed: registered with the default name
        Assert.Equal(CardKeys.Derive(cardA.AccessCode, cardA.ChipId).PilotIdCandidate(ctx.Config.Config.Cards.PilotIdMin, ctx.Config.Config.Cards.PilotIdMax, 0), rec.PilotId);
        // a cab that points at another card server is left alone
        Assert.Null(ctx.Cards.FindByUid(CardVault.UidOf(cardB)));
        // running it again changes nothing
        c.Rt.SettleCardNames(force: true);
        Assert.Equal(rec.Revision, Rec(ctx, cardA).Revision);
        Assert.Equal(1, ctx.Cards.CardCount());

        // a name typed in Setup is the in-game name, not PILOT
        var c2 = await TestClient.Start();
        await using var _ = c2;
        var ctx2 = c2.Rt.Server!.Context;
        var f2 = ParityFixtures.GameFolder(c2.Dir, "CabSetup");
        File.WriteAllText(Path.Combine(f2, "config.ini"), $"[config]\r\nServer=127.0.0.1:{CardServerPort.Current(c2.Rt)}\r\n");
        c2.Rt.Games.ApplySetupCardName("ジョン");
        var e2 = c2.Rt.Games.Add(f2, "CabSetup");
        c2.Rt.SettleCardNames(force: true);
        Assert.Equal("ジョン", Rec(ctx2, c2.Rt.Games.CabCards.Identity(e2.Id)!).Name);
    }

    [Fact]
    public void The_default_labels_and_names_the_rule_refuses_are_never_offered_as_a_card_name()
    {
        var dir = Path.Combine(Path.GetTempPath(), "single-name-" + Guid.NewGuid().ToString("N"));
        try
        {
            var vault = new CardVault(dir);
            var a = CardIdentity.Generate(); var b = CardIdentity.Generate(); var d = CardIdentity.Generate();
            vault.Remember(a, CardVault.Sources.NewRandom, label: "Cab 1 card");
            vault.Remember(b, CardVault.Sources.NewRandom, label: "A name that is far too long");
            vault.Remember(d, CardVault.Sources.NewRandom, label: "Amuro");
            Assert.Null(vault.PendingName(CardVault.UidOf(a)));
            Assert.Null(vault.PendingName(CardVault.UidOf(b)));
            Assert.Equal("Amuro", vault.PendingName(CardVault.UidOf(d)));
            Assert.Null(vault.PendingName(null));
            Assert.Null(vault.PendingName("nope"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void The_list_shows_one_name_a_real_in_game_name_wins_the_default_gives_way()
    {
        Assert.Equal("Amuro", CardVault.DisplayLabel("Old label", "Amuro", new[] { CardVault.Sources.NewRandom }));
        Assert.Equal("Old label", CardVault.DisplayLabel("Old label", "PILOT", new[] { CardVault.Sources.NewRandom }));
        Assert.Equal("Old label", CardVault.DisplayLabel("Old label", "", null));
        Assert.Equal("Card", CardVault.DisplayLabel("", "(no name)", null));
    }

    // ---------- Setup and pages ----------

    static string Asset(string n) => System.Text.Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void The_pages_ask_for_one_player_name_up_to_twelve_characters()
    {
        var cabs = Asset("cabs.html");
        var i = cabs.IndexOf("id=\"mc-newlabel\"", StringComparison.Ordinal);
        Assert.True(i > 0);
        Assert.Contains("maxlength=\"12\"", cabs.Substring(i, 160));
        Assert.DoesNotContain("Card name (optional)", cabs);
        var setup = Asset("setup.html");
        Assert.Contains("id=\"s-cardname\" maxlength=\"12\"", setup);
        Assert.DoesNotContain("<label>Card name", setup);
        Assert.Contains("Type a name (1 to 12 characters).", Asset("multicab.js"));
    }

    [Fact]
    public void The_allowed_set_is_the_glyph_table_of_the_games_normal_font()
    {
        Assert.Equal(7084, PlayerNames.SupportedCount);
        Assert.True(PlayerNames.IsAllowedChar('\u00AD'));            // soft hyphen: the game's font has a glyph for it
        foreach (var ch in "Az09 !?&@#-・★☆♪∞ーあア漢字Ａ１") Assert.True(PlayerNames.IsAllowedChar(ch), ch.ToString());
        foreach (var ch in "ｱｲｳ\u00A0\u200B\u0301\uE000") Assert.False(PlayerNames.IsAllowedChar(ch), ((int)ch).ToString("X4"));
    }

    [Fact]
    public async Task An_older_card_uses_its_in_game_name_first_and_the_list_name_only_when_the_in_game_name_is_missing()
    {
        await using var c = await TestClient.Start();
        var ctx = c.Rt.Server!.Context;
        var vault = c.Rt.Games.Vault;

        // in-game name chosen (differs from the list label): kept, but characters the font can't draw are dropped
        var chosen = CardIdentity.Generate();
        vault.Remember(chosen, CardVault.Sources.NewRandom, label: "List label");
        ctx.Cards.Create(CardKeys.Derive(chosen.AccessCode, chosen.ChipId), ctx.Config.Config, playerName: "Amuro😀");

        // in-game name chosen and fully drawable: untouched
        var fine = CardIdentity.Generate();
        vault.Remember(fine, CardVault.Sources.NewRandom, label: "Other");
        ctx.Cards.Create(CardKeys.Derive(fine.AccessCode, fine.ChipId), ctx.Config.Config, playerName: "Sayla");

        // in-game still PILOT, list name has half-width katakana and is long
        var legacy = CardIdentity.Generate();
        vault.Remember(legacy, CardVault.Sources.NewRandom, label: "ｶﾞﾝﾀﾞﾑPilot Name");
        ctx.Cards.Create(CardKeys.Derive(legacy.AccessCode, legacy.ChipId), ctx.Config.Config);

        c.Rt.SettleCardNames(force: true);

        Assert.Equal("Amuro", Rec(ctx, chosen).Name);
        Assert.Equal("Sayla", Rec(ctx, fine).Name);
        Assert.Equal("Pilot Name", Rec(ctx, legacy).Name);   // "ｶﾞﾝﾀﾞﾑ" dropped (half-width), then trimmed
        foreach (var x in new[] { chosen, fine, legacy }) Assert.True(vault.Find(x)!.NameChecked);

        // a backup of the card database was saved before the first change
        var backups = Directory.GetFiles(ctx.BackupDir, "before-card-names-*.db");
        Assert.Single(backups);
        Assert.True(new FileInfo(backups[0]).Length > 0);

        // once: running again changes nothing and makes no second backup
        var rev = Rec(ctx, chosen).Revision;
        c.Rt.SettleCardNames(force: true);
        Assert.Equal(rev, Rec(ctx, chosen).Revision);
        Assert.Single(Directory.GetFiles(ctx.BackupDir, "before-card-names-*.db"));
    }

    [Fact]
    public async Task A_card_whose_owner_key_is_not_the_one_this_Client_holds_is_left_alone()
    {
        await using var c = await TestClient.Start();
        var ctx = c.Rt.Server!.Context;
        var vault = c.Rt.Games.Vault;
        var mine = CardIdentity.Generate();
        vault.Remember(mine, CardVault.Sources.NewRandom, label: "Mine");
        var keys = CardKeys.Derive(mine.AccessCode, mine.ChipId);
        var rec = ctx.Cards.Create(keys, ctx.Config.Config).Card;
        // pretend the stored key belongs to someone else
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = ctx.Db.Path, Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE cards SET card_key = zeroblob(32) WHERE card_id = " + rec.CardId;
            cmd.ExecuteNonQuery();
        }
        c.Rt.SettleCardNames(force: true);
        Assert.Equal("PILOT", Rec(ctx, mine).Name);
    }
}
