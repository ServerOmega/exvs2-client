using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Security;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-07] A card bundle also carries what lives beside the card: its kept leaderboard key, CPU triad
/// data, class progress, old-server extra data and (same key only) its access-code sign-in hashes. Moving a card must
/// never change its stats or give it a second leaderboard row.</summary>
public class CardExchangeSideDataTests
{
    private const string Kept = "0123456789abcdef0123456789abcdef";

    private static async Task<(CardRecord Card, string AccessCode)> CardWithSideData(TestServer a, int n)
    {
        var fc = FakeCard.Make(n);
        await new FakeCab().Login(a, fc);
        var card = a.Ctx.Cards.FindByUid(CardKeys.Derive(fc.AccessCode, fc.ChipId).Uid)!;
        using var c = a.Ctx.Db.Open();
        Assert.True(CardStore.SetBoardKey(c, null, card.CardId, Kept, "old-server", DateTimeOffset.FromUnixTimeSeconds(1_763_000_000)));
        CardStore.SetBoardHidden(c, null, card.CardId, true);
        Sql(c, "INSERT INTO meta(key, value) VALUES($k, '{\"points\":42}')", ("$k", ClassProgression.MetaKey(card.CardId)));
        Sql(c, "INSERT INTO legacy_cards(card_id, source_server_id, source_card_id, source_pilot_id, imported_at, extra) VALUES($c, 7, 70, 700, 1763000000, '{\"x\":1}')",
            ("$c", card.CardId));
        new CardPlayData(a.Ctx.Db).SetPartner(card.CardId, new CardPlayData.Partner { SuitId = 3, Name = "Partner" });
        a.Ctx.Cards.NoteAccessCode(card.CardId, fc.AccessCode);
        return (card, fc.AccessCode);
    }

    private static void Sql(Microsoft.Data.Sqlite.SqliteConnection c, string sql, params (string, object)[] ps)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in ps) cmd.Parameters.AddWithValue(k, v);
        cmd.ExecuteNonQuery();
    }

    private static string? Scalar(TestServer s, string sql, long cardId)
    {
        using var c = s.Ctx.Db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$c", cardId);
        return cmd.ExecuteScalar()?.ToString();
    }

    [Fact]
    public async Task A_moved_card_keeps_its_board_row_triad_class_progress_and_old_server_data()
    {
        await using var a = await TestServer.Start();
        await using var b = await TestServer.Start();
        var (card, code) = await CardWithSideData(a, 61);
        var w = new StringWriter();
        CardExchange.Export(a.Ctx.Cards, "a", w);

        var rep = CardExchange.Import(b.Ctx.Cards, new StringReader(w.ToString()), "a", dryRun: false);
        Assert.Equal(1, rep.Imported);
        Assert.Empty(rep.Problems);
        var moved = b.Ctx.Cards.FindByUid(card.Uid)!;
        Assert.Equal(Kept, b.Ctx.Cards.LeaderboardKeyOf(moved));
        Assert.True(b.Ctx.Cards.BoardHidden()[moved.CardId]);
        Assert.Equal("{\"points\":42}", Scalar(b, $"SELECT value FROM meta WHERE key='{ClassProgression.MetaKey(moved.CardId)}'", moved.CardId));
        Assert.Equal("70", Scalar(b, "SELECT source_card_id FROM legacy_cards WHERE card_id=$c", moved.CardId));
        Assert.Equal("Partner", new CardPlayData(b.Ctx.Db).Get(moved.CardId).Partner?.Name);
        // a different server has its own access key: the hash means nothing there, so it is not copied
        Assert.Empty(b.Ctx.Cards.FindByAccessCode(code));
        Assert.Null(Scalar(b, "SELECT access_hash FROM card_access WHERE card_id=$c", moved.CardId));
    }

    [Fact]
    public async Task Access_hashes_come_along_only_under_the_same_key()
    {
        await using var a = await TestServer.Start();
        await using var b = await TestServer.Start();
        var shared = new AccessCodeIndex(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        a.Ctx.Cards.Access = shared;
        b.Ctx.Cards.Access = new AccessCodeIndex(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var (card, code) = await CardWithSideData(a, 62);
        var w = new StringWriter();
        CardExchange.Export(a.Ctx.Cards, "a", w);
        Assert.DoesNotContain(code, w.ToString());

        CardExchange.Import(b.Ctx.Cards, new StringReader(w.ToString()), "a", dryRun: false);
        var moved = b.Ctx.Cards.FindByUid(card.Uid)!;
        Assert.Equal(new[] { moved.CardId }, b.Ctx.Cards.FindByAccessCode(code));
    }

    [Fact]
    public async Task An_older_bundle_without_the_new_fields_still_imports()
    {
        await using var a = await TestServer.Start();
        await using var b = await TestServer.Start();
        var (card, _) = await CardWithSideData(a, 63);
        var w = new StringWriter();
        CardExchange.Export(a.Ctx.Cards, "a", w);
        var lines = w.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var header = JsonNode.Parse(lines[0])!.AsObject(); header.Remove("accessKeyId");
        var line = JsonNode.Parse(lines[1])!.AsObject();
        foreach (var f in new[] { "boardKey", "playData", "classProgress", "legacy", "accessHash" }) Assert.True(line.Remove(f), f);
        line.Remove("linkedAccessHashes");   // only written when the card has any
        var old = header.ToJsonString() + "\n" + line.ToJsonString() + "\n";

        var rep = CardExchange.Import(b.Ctx.Cards, new StringReader(old), "a", dryRun: false);
        Assert.Equal(1, rep.Imported);
        var moved = b.Ctx.Cards.FindByUid(card.Uid)!;
        Assert.Equal(CardKeys.FromKey(moved.Key).LeaderboardKey, b.Ctx.Cards.LeaderboardKeyOf(moved));
        Assert.Equal(card.Profile, moved.Profile);
    }

    [Fact]
    public async Task Exporting_never_creates_an_access_key_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-exch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var db = new Core.Storage.Database(Path.Combine(dir, "cards.db"));
            db.Migrate();
            CardExchange.Export(new CardStore(db), "x", new StringWriter());
            Assert.False(File.Exists(Path.Combine(dir, AccessCodeIndex.FileName)));
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); try { Directory.Delete(dir, true); } catch (IOException) { } }
        await Task.CompletedTask;
    }
}
