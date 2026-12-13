using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-25 server package] A card moved here from another card server keeps that server's leaderboard key
/// (Database migration 5), so the matchmakers' boards never get a second row for it.</summary>
public class BoardKeyCarryoverTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "boardkey-" + Guid.NewGuid().ToString("n")[..12]);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private (Database Db, CardStore Store, CardRecord Card) NewCard(int seed = 4101)
    {
        Directory.CreateDirectory(_dir);
        var db = new Database(Path.Combine(_dir, Database.FileName));
        db.Migrate();
        var store = new CardStore(db);
        var f = FakeCard.Make(seed);
        var (card, _) = store.Create(CardKeys.Derive(f.AccessCode, f.ChipId), TestServer.BaseConfig());
        return (db, store, card);
    }

    private const string Kept = "0123456789abcdef0123456789abcdef";

    [Fact]
    public void Schema_has_the_board_key_table()
    {
        var (db, _, _) = NewCard();
        Assert.True(Database.LatestVersion >= 5);
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='card_board_keys'";
        Assert.Equal(1L, (long)cmd.ExecuteScalar()!);
    }

    [Fact]
    public void Without_a_kept_key_the_card_uses_its_own_derived_key()
    {
        var (_, store, card) = NewCard();
        Assert.Null(store.BoardKeyOf(card.CardId));
        Assert.Equal(CardKeys.FromKey(card.Key).LeaderboardKey, store.LeaderboardKeyOf(card));
    }

    [Fact]
    public void A_kept_key_wins_for_claims_and_snapshots_and_is_never_replaced()
    {
        var (db, store, card) = NewCard();
        using (var c = db.Open())
        {
            Assert.True(CardStore.SetBoardKey(c, null, card.CardId, Kept, "test", DateTimeOffset.UtcNow));
            Assert.True(CardStore.SetBoardKey(c, null, card.CardId, Kept, "test", DateTimeOffset.UtcNow));      // same key again: fine
            Assert.False(CardStore.SetBoardKey(c, null, card.CardId, "ffffffffffffffffffffffffffffffff", "x", DateTimeOffset.UtcNow));
        }
        Assert.Equal(Kept, store.BoardKeyOf(card.CardId));
        Assert.Equal(Kept, store.LeaderboardKeyOf(card));

        var played = store.Update(card.CardId, r => { r.Profile.ClassSoloWin = 3; r.Profile.ClassSoloLose = 1; r.Profile.ClassIdSolo = 1; return true; });
        var entries = LeaderboardSnapshotSubmitter.Build(1, new[] { played }, null, keptKeys: store.BoardKeys());
        var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var doc = JsonDocument.Parse(json);
        Assert.Single(doc.RootElement.EnumerateArray());
        Assert.Equal(Kept, doc.RootElement[0].GetProperty("key").GetString());
        Assert.DoesNotContain(CardKeys.FromKey(card.Key).LeaderboardKey, json);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("0123456789abcdef0123456789abcdeg")]
    public void Malformed_keys_are_refused(string key)
    {
        var (db, _, card) = NewCard();
        using var c = db.Open();
        Assert.Throws<ArgumentException>(() => CardStore.SetBoardKey(c, null, card.CardId, key, "t", DateTimeOffset.UtcNow));
    }
}

/// <summary>[2026-11-25 server package] Importing an old card server's cards with its leaderboard salt keeps each card's
/// old board key (and its "hide my name" choice).</summary>
public class LegacyImportBoardKeyTests
{
    private static readonly byte[] Salt = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    [Fact]
    public void Old_board_key_matches_the_documented_formula()
    {
        // HMAC-SHA256(salt, "exvs2-leaderboard-card:" + id), first 16 bytes, lowercase hex
        using var h = new System.Security.Cryptography.HMACSHA256(Salt);
        var want = Convert.ToHexString(h.ComputeHash(System.Text.Encoding.UTF8.GetBytes("exvs2-leaderboard-card:7")), 0, 16).ToLowerInvariant();
        Assert.Equal(want, Exvs2.CardServer.Core.Migration.LegacyImport.OldBoardKey(Salt, 7));
        Assert.NotEqual(want, Exvs2.CardServer.Core.Migration.LegacyImport.OldBoardKey(Salt, 8));
    }

    [Fact]
    public async Task Import_with_the_salt_keeps_board_keys_and_hidden_names_and_is_idempotent()
    {
        using var f = new LegacyFixture();
        var a = FakeCard.Make(4301); var b = FakeCard.Make(4302);
        var idA = f.AddCard(a, "ALPHA", wins: 4, losses: 1, battles: 1);
        var idB = f.AddCard(b, "BRAVO", wins: 2, losses: 2, battles: 1);
        await using var s = await TestServer.Start();
        var o = new Exvs2.CardServer.Core.Migration.LegacyImportOptions
        {
            SourcePath = f.DbPath, ServerId = 3, Apply = true, Label = "old",
            LeaderboardSalt = Salt, HiddenOnBoards = new HashSet<int> { (int)idB },
        };
        var rep = Exvs2.CardServer.Core.Migration.LegacyImport.Run(s.Ctx.Cards, o);
        Assert.Equal((2, 2), (rep.Imported, rep.BoardKeysKept));
        var ra = s.Ctx.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!;
        var rb = s.Ctx.Cards.FindByUid(CardKeys.Derive(b.AccessCode, b.ChipId).Uid)!;
        Assert.Equal(Exvs2.CardServer.Core.Migration.LegacyImport.OldBoardKey(Salt, idA), s.Ctx.Cards.LeaderboardKeyOf(ra));
        Assert.Equal(Exvs2.CardServer.Core.Migration.LegacyImport.OldBoardKey(Salt, idB), s.Ctx.Cards.LeaderboardKeyOf(rb));
        // the kept board name choice is still stored (the card's in-game setting stays as it was), but no longer hides the name
        Assert.Equal(new Dictionary<long, bool> { [ra.CardId] = false, [rb.CardId] = true }, s.Ctx.Cards.BoardHidden());
        var snap = JsonSerializer.Serialize(LeaderboardSnapshotSubmitter.Build(1, new[] { ra, rb }, null, keptKeys: s.Ctx.Cards.BoardKeys(), keptHidden: s.Ctx.Cards.BoardHidden()),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using (var doc = JsonDocument.Parse(snap))
        {
            var rows = doc.RootElement.EnumerateArray().ToDictionary(e => e.GetProperty("key").GetString()!, e => e.GetProperty("hidden").GetBoolean());
            Assert.False(rows[Exvs2.CardServer.Core.Migration.LegacyImport.OldBoardKey(Salt, idA)]);
            Assert.False(rows[Exvs2.CardServer.Core.Migration.LegacyImport.OldBoardKey(Salt, idB)]);   // [2026-12-13 show names] a kept "hidden" choice no longer hides the name
        }

        var again = Exvs2.CardServer.Core.Migration.LegacyImport.Run(s.Ctx.Cards, o);
        Assert.Equal((0, 2), (again.Imported, again.AlreadyPresent));
        Assert.Equal(2, s.Ctx.Cards.BoardKeys().Count);
    }

    [Fact]
    public async Task Without_the_salt_nothing_is_kept()
    {
        using var f = new LegacyFixture();
        var a = FakeCard.Make(4311);
        f.AddCard(a, "ALPHA", 1, 0, battles: 0);
        await using var s = await TestServer.Start();
        var rep = Exvs2.CardServer.Core.Migration.LegacyImport.Run(s.Ctx.Cards,
            new Exvs2.CardServer.Core.Migration.LegacyImportOptions { SourcePath = f.DbPath, ServerId = 3, Apply = true });
        Assert.Equal((1, 0), (rep.Imported, rep.BoardKeysKept));
        Assert.Empty(s.Ctx.Cards.BoardKeys());
    }

    [Fact]
    public async Task The_owner_changing_show_level_clears_the_kept_board_choice()
    {
        using var f = new LegacyFixture();
        var a = FakeCard.Make(4321);
        f.AddCard(a, "ALPHA", wins: 1, losses: 0, battles: 0);
        await using var s = await TestServer.Start();
        Exvs2.CardServer.Core.Migration.LegacyImport.Run(s.Ctx.Cards, new Exvs2.CardServer.Core.Migration.LegacyImportOptions
        { SourcePath = f.DbPath, ServerId = 3, Apply = true, LeaderboardSalt = Salt, HiddenOnBoards = new HashSet<int>() });
        var card = s.Ctx.Cards.FindByUid(CardKeys.Derive(a.AccessCode, a.ChipId).Uid)!;
        Assert.False(s.Ctx.Cards.BoardHidden()[card.CardId]);
        s.Ctx.Cards.ClearBoardHidden(card.CardId);
        Assert.False(s.Ctx.Cards.BoardHidden().ContainsKey(card.CardId));
        Assert.NotNull(s.Ctx.Cards.BoardKeyOf(card.CardId));     // the key itself stays
    }
}

/// <summary>[2026-11-25 server package] Board snapshots carry the most played suit per board, like the old card server, when the
/// card server runs inside the EXVS2 Server package.</summary>
public class SnapshotTopSuitTests
{
    [Fact]
    public void Top_suit_is_sent_per_board()
    {
        var dir = Path.Combine(Path.GetTempPath(), "topsuit-" + Guid.NewGuid().ToString("n")[..12]);
        Directory.CreateDirectory(dir);
        try
        {
            var db = new Database(Path.Combine(dir, Database.FileName));
            db.Migrate();
            var store = new CardStore(db);
            var fc = FakeCard.Make(4331);
            var (card, _) = store.Create(CardKeys.Derive(fc.AccessCode, fc.ChipId), TestServer.BaseConfig());
            card = store.Update(card.CardId, r => { r.Profile.ClassSoloWin = 2; r.Profile.ClassIdSolo = 1; r.Profile.FreeWin = 1; return true; });
            var entries = LeaderboardSnapshotSubmitter.Build(1, new[] { card }, topSuits: _ => (77u, 0u, 313u));
            var json = JsonSerializer.Serialize(entries);
            using var doc = JsonDocument.Parse(json);
            var e = doc.RootElement[0];
            Assert.Equal(77u, e.GetProperty("classSolo").GetProperty("topSuitId").GetUInt32());
            Assert.Equal(313u, e.GetProperty("mix").GetProperty("topSuitId").GetUInt32());
            Assert.Equal(JsonValueKind.Null, e.GetProperty("classTeam").ValueKind);
            // no history: 0 on every board
            Assert.Equal((0u, 0u, 0u), new Exvs2.CardServer.Core.Play.CombatStats(db).TopSuitsByBoard(card.CardId));
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
