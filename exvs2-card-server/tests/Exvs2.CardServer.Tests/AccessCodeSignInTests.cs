using System.Net;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Web;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Item 30 (2026-11-19): card sign-in with only the access code, like the previous card server. Synthetic cards only.</summary>
public class AccessCodeSignInTests
{
    private static async Task<(TestClient C, LegacyFixture F)> WithCards(params FakeCard[] cards)
    {
        var c = await TestClient.Start();
        var f = new LegacyFixture();
        var n = 0;
        foreach (var a in cards) f.AddCard(a, "P" + ++n, 1, 0, battles: 0);
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        return (c, f);
    }

    [Fact]
    public async Task Access_code_alone_signs_in_and_chip_id_is_ignored()
    {
        var a = FakeCard.Make(3001);
        var (c, f) = await WithCards(a);
        await using var _c = c; using var _f = f;
        var r = await c.PostRaw("api/card/login", new { accessCode = a.AccessCode });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await c.Http.GetAsync("api/card/me")).StatusCode);
        // a wrong chip id sent by an old page changes nothing
        var r2 = await c.PostRaw("api/card/login", new { accessCode = a.AccessCode, chipId = "nonsense" });
        Assert.True(r2.IsSuccessStatusCode);
    }

    [Fact]
    public async Task Access_codes_are_stored_only_as_keyed_hashes()
    {
        var a = FakeCard.Make(3002);
        var (c, f) = await WithCards(a);
        await using var _c = c; using var _f = f;
        var db = Path.Combine(c.Data, Database.FileName);
        using var con = new SqliteConnection($"Data Source={db};Pooling=false");
        con.Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT access_hash FROM card_access";
        var hash = (string)cmd.ExecuteScalar()!;
        Assert.DoesNotContain(a.AccessCode, hash);
        Assert.NotEqual(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(a.AccessCode))), hash, StringComparer.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(c.Data, AccessCodeIndex.FileName)));
        Assert.Equal(0, c.Rt.Server!.Context.Cards.CardsWithoutAccessIndex());
    }

    [Fact]
    public async Task Wrong_codes_get_one_generic_message_then_back_off_per_address()
    {
        var a = FakeCard.Make(3003);
        var (c, f) = await WithCards(a);
        await using var _c = c; using var _f = f;
        var now = DateTimeOffset.UtcNow;
        c.Rt.Security.Clock = () => now;
        for (var i = 0; i < WebSecurity.FreeTries; i++)
        {
            var bad = await c.PostRaw("api/card/login", new { accessCode = "0000" + i });
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
            Assert.Contains("Card sign-in failed", await bad.Content.ReadAsStringAsync());
        }
        // 6th wrong try starts a wait; even the right code waits it out
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostRaw("api/card/login", new { accessCode = "nope" })).StatusCode);
        var wait = await c.PostRaw("api/card/login", new { accessCode = a.AccessCode });
        Assert.Equal((HttpStatusCode)429, wait.StatusCode);
        Assert.Contains("Too many wrong tries", await wait.Content.ReadAsStringAsync());
        Assert.NotNull(wait.Headers.RetryAfter);
        now = now.AddSeconds(3);
        var ok = await c.PostRaw("api/card/login", new { accessCode = a.AccessCode });
        Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());
        // success clears the count
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostRaw("api/card/login", new { accessCode = "nope" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostRaw("api/card/login", new { accessCode = "nope" })).StatusCode);
    }

    [Fact]
    public async Task Two_cards_sharing_an_access_code_are_refused_with_a_clear_message()
    {
        var a = FakeCard.Make(3004); var b = FakeCard.Make(3005);
        var (c, f) = await WithCards(a, b);
        await using var _c = c; using var _f = f;
        var cards = c.Rt.Server!.Context.Cards;
        var bId = cards.FindByUid(CardKeys.Derive(b.AccessCode, b.ChipId).Uid)!.CardId;
        cards.NoteAccessCode(bId, a.AccessCode);   // simulate two cards with one code
        var r = await c.PostRaw("api/card/login", new { accessCode = a.AccessCode });
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
        var body = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        Assert.Equal("shared_code", body["error"]!.GetValue<string>());
        Assert.Contains("can't tell which one is yours", body["message"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.Http.GetAsync("api/card/me")).StatusCode);
    }

    [Fact]
    public async Task Card_from_before_the_index_is_found_after_folder_sign_in_or_reimport()
    {
        var a = FakeCard.Make(3006);
        var (c, f) = await WithCards(a);
        await using var _c = c; using var _f = f;
        void Forget()
        {
            using var con = new SqliteConnection($"Data Source={Path.Combine(c.Data, Database.FileName)};Pooling=false");
            con.Open(); using var cmd = con.CreateCommand(); cmd.CommandText = "DELETE FROM card_access"; cmd.ExecuteNonQuery();
        }
        Forget();
        Assert.Equal(1, c.Rt.Server!.Context.Cards.CardsWithoutAccessIndex());
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostRaw("api/card/login", new { accessCode = a.AccessCode })).StatusCode);

        // re-import of the same old database indexes the card that's already here
        await c.Post("api/op/import", new { path = f.DbPath, serverId = 1, apply = true });
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = a.AccessCode })).IsSuccessStatusCode);

        // or one "Use the card in …" on this PC
        Forget();
        var game = Path.Combine(c.Dir, "EXVS2IB_V29");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, "vsac29_Release.exe"), new byte[64]);
        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\nServer=127.0.0.1:28080\n");
        File.WriteAllText(Path.Combine(game, "card.ini"), $"[card]\r\naccessCode={a.AccessCode}\r\nchipId={a.ChipId}\r\n");
        { var added = c.Rt.Games.Add(game, "V29"); c.Rt.Games.SetUseClientCard(added.Id, false); }   // this test covers the card.ini path; Client card is on by default since 0.1.0-pre.4
        Assert.True((await c.PostRaw("api/card/login", new { folder = c.Rt.Games.List().Single().Name })).IsSuccessStatusCode);
        Assert.Equal(0, c.Rt.Server!.Context.Cards.CardsWithoutAccessIndex());
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = a.AccessCode })).IsSuccessStatusCode);
    }

    [Fact]
    public async Task Card_page_asks_only_for_the_access_code()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var html = await c.Http.GetStringAsync("card");
        Assert.Contains("id=\"ac\"", html);
        Assert.DoesNotContain("id=\"chip\"", html);
        Assert.DoesNotContain("chipId: chip", await c.Http.GetStringAsync("app.js"));
    }
}
