using System.Net;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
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
    [InlineData("ｱｲｳ", true)]
    [InlineData("ＡＣＥ★", true)]
    [InlineData("あいうえおかきくけこさし", true)]       // 12 full-width characters
    [InlineData("TWELVE CHARS", true)]
    [InlineData("THIRTEENCHARS", false)]
    [InlineData("あいうえおかきくけこさしす", false)]     // 13
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("A\tB", false)]
    [InlineData("漢字", false)]
    [InlineData("A\"B", false)]
    [InlineData("😀", false)]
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
        Assert.StartsWith("That name has a character the game can't show.", Assert.Throws<ApiException>(() => ClientCardNames.Check("a\u0007b")).Message);
    }

    [Fact]
    public void Names_that_arrive_from_elsewhere_are_fitted_not_refused()
    {
        Assert.Equal("PILOT", NewCardFactory.Sanitize(null));
        Assert.Equal("PILOT", NewCardFactory.Sanitize("\u0007  "));
        Assert.Equal("ABCDEFGHIJKL", NewCardFactory.Sanitize("ABCDEFGHIJKLMNOP"));
        Assert.Equal("漢字の名前", NewCardFactory.Sanitize("漢字の名前"));
        Assert.Equal("a😀b", NewCardFactory.Sanitize("a😀b\u0007"));
        Assert.Equal("😀😀😀😀😀😀😀😀😀😀😀😀", NewCardFactory.Sanitize(string.Concat(Enumerable.Repeat("😀", 20))));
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
    [InlineData("漢字")]                 // not a name the game can show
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
        var bad = await c.PostRaw("api/op/vault/rename", new { id, name = "漢字" });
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

    [Fact]
    public async Task An_older_card_shows_its_in_game_name_and_falls_back_to_the_old_label_only_without_one()
    {
        await using var c = await TestClient.Start();
        var ctx = c.Rt.Server!.Context;
        var vault = c.Rt.Games.Vault;

        // 1. named in the game: the in-game name wins over an older, different label
        var named = CardIdentity.Generate();
        vault.Remember(named, CardVault.Sources.NewRandom, label: "Old label");
        var k1 = CardKeys.Derive(named.AccessCode, named.ChipId);
        ctx.Cards.Create(k1, ctx.Config.Config, playerName: "Amuro");

        // 2. the card server has it with the default name, the player had named it only in the Client: the label shows
        //    and one tap offers to use it in the game
        var legacy = CardIdentity.Generate();
        vault.Remember(legacy, CardVault.Sources.NewRandom, label: "Nice Nature");
        ctx.Cards.Create(CardKeys.Derive(legacy.AccessCode, legacy.ChipId), ctx.Config.Config);

        // 3. not on the card server yet: the label stands in
        var pending = CardIdentity.Generate();
        vault.Remember(pending, CardVault.Sources.NewRandom, label: "Kamille");

        var rows = (await c.Get("api/op/vault"))["cards"]!.AsArray().ToDictionary(x => x!["masked"]!.GetValue<string>(), x => x!);
        Assert.Equal("Amuro", rows[named.Masked]["label"]!.GetValue<string>());
        Assert.Null(rows[named.Masked]["useInGame"]);
        Assert.Equal("Nice Nature", rows[legacy.Masked]["label"]!.GetValue<string>());
        Assert.Equal("Nice Nature", rows[legacy.Masked]["useInGame"]!.GetValue<string>());
        Assert.Equal("Kamille", rows[pending.Masked]["label"]!.GetValue<string>());
        Assert.Null(rows[pending.Masked]["useInGame"]);
        Assert.Equal("", rows[pending.Masked]["profile"]!.GetValue<string>());

        // nothing was renamed or created behind the player's back
        Assert.Equal("PILOT", ctx.Cards.FindByUid(CardKeys.Derive(legacy.AccessCode, legacy.ChipId).Uid)!.Name);
        Assert.Null(ctx.Cards.FindByUid(CardKeys.Derive(pending.AccessCode, pending.ChipId).Uid));

        // the one tap makes the game's name match, and the offer goes away
        var legacyId = vault.Find(legacy)!.Id;
        var done = await c.Post("api/op/vault/rename", new { id = legacyId, name = "Nice Nature" });
        Assert.Equal("Nice Nature", ctx.Cards.FindByUid(CardKeys.Derive(legacy.AccessCode, legacy.ChipId).Uid)!.Name);
        Assert.All(done["cards"]!.AsArray(), x => Assert.Null(x!["useInGame"]));

        // 4. a card the server doesn't have: renaming only changes the list name, and the game registers it under that name
        await c.Post("api/op/vault/rename", new { id = vault.Find(pending)!.Id, name = "Kamille B" });
        Assert.Null(ctx.Cards.FindByUid(CardKeys.Derive(pending.AccessCode, pending.ChipId).Uid));
        Assert.Equal("Kamille B", vault.PendingName(CardVault.UidOf(pending)));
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
}
