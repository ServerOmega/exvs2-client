using System.Text;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Stats;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-23] The profile card index is cached (no table scan + HMAC per card on every /api/profile call),
/// shared per database, and rebuilt after any card insert / update and after a short time limit. Profile nits:
/// "1 battle" and the badge in the header.</summary>
public class ProfileCacheTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    private sealed class Clock : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    [Fact]
    public async Task Lookups_hit_the_cache_and_a_new_card_or_rename_rebuilds_it()
    {
        await using var c = await TestClient.Start();
        var ctx = c.Rt.Server!.Context;
        var a = await CurrentRoomTests.MakeCard(c, 851, "ALPHA");
        var clock = new Clock();
        var pp = new PlayerProfiles(ctx.Db, clock);
        var keyA = CardKeys.FromKey(ctx.Cards.FindById(a.Id)!.Key).ProfileKey;

        Assert.Equal(a.Id, pp.CardOfKey(keyA));
        Assert.Equal(new[] { a.Id }, pp.CardsNamed("ALPHA"));
        Assert.Equal(keyA, pp.KeyOfCard(a.Id));
        Assert.Equal((a.Id, "ALPHA"), pp.CardOfPilot(a.Pilot));
        Assert.Equal(1, pp.Rebuilds);   // four lookups, one pass over the table

        // a new card: the next lookup sees it
        var b = await CurrentRoomTests.MakeCard(c, 852, "BRAVO");
        Assert.Equal(new[] { b.Id }, pp.CardsNamed("BRAVO"));
        var n = pp.Rebuilds;
        Assert.Equal(new[] { b.Id }, pp.CardsNamed("BRAVO"));
        Assert.Equal(n, pp.Rebuilds);

        // a rename through the card store: old name gone, new name found, at once
        ctx.Cards.Update(a.Id, x => { x.User.PlayerName = "AMURO"; x.Name = "AMURO"; return true; });
        Assert.Empty(pp.CardsNamed("ALPHA"));
        Assert.Equal(new[] { a.Id }, pp.CardsNamed("AMURO"));
        Assert.Equal("AMURO", pp.CardOfPilot(a.Pilot)!.Value.Name);

        // a change the card store can't see (another process writing the file) shows up after the time limit
        using (var db = ctx.Db.Open()) { using var cmd = db.CreateCommand(); cmd.CommandText = $"UPDATE cards SET name = 'OUTSIDE' WHERE card_id = {b.Id}"; cmd.ExecuteNonQuery(); }
        Assert.Equal(new[] { b.Id }, pp.CardsNamed("BRAVO"));   // still cached
        clock.Ticks += (long)(PlayerProfiles.CacheTtl.TotalSeconds + 1) * TimeSpan.TicksPerSecond;
        Assert.Empty(pp.CardsNamed("BRAVO"));
        Assert.Equal(new[] { b.Id }, pp.CardsNamed("OUTSIDE"));
    }

    [Fact]
    public void One_shared_instance_per_database_used_by_profiles_and_match_history()
    {
        var db = new Core.Storage.Database(Path.Combine(Path.GetTempPath(), "pp-" + Guid.NewGuid().ToString("N") + ".db"));
        Assert.Same(PlayerProfiles.For(db), PlayerProfiles.For(db));
        // imports bump by their connection's file name, the store by the database path: the same key
        db.Migrate();
        var before = CardStore.Version(db.Path);
        using (var conn = db.Open()) CardStore.Changed(conn);
        Assert.Equal(before + 1, CardStore.Version(db.Path));
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "Exvs2.Client"))) root = root.Parent;
        var web = Path.Combine(root!.FullName, "src", "Exvs2.CardServer", "Web");
        Assert.Contains("PlayerProfiles.For(ctx.Db)", File.ReadAllText(Path.Combine(web, "ClientProfiles.cs")));
        Assert.DoesNotContain("new PlayerProfiles(", File.ReadAllText(Path.Combine(web, "ClientProfiles.cs")));
        var play = File.ReadAllText(Path.Combine(web, "ClientCardPlay.cs"));
        Assert.Contains("PlayerProfiles.For(ctx.Db).CardOfPilot(pilot)", play);
        Assert.DoesNotContain("ctx.Cards.FindByPilot(pilot)", play);
    }

    [Fact]
    public async Task Profile_reply_carries_the_badge_and_the_panel_draws_it()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var ctx = c.Rt.Server!.Context;
        var a = await CurrentRoomTests.MakeCard(c, 861, "BADGED");
        ctx.Cards.Update(a.Id, x => { x.User.BadgeId = 42; return true; });
        var key = CardKeys.FromKey(ctx.Cards.FindById(a.Id)!.Key).ProfileKey;
        var p = await c.Get("api/profile?key=" + key);   // the operator on this PC
        Assert.True(p["found"]!.GetValue<bool>());
        Assert.Equal(42u, p["badgeId"]!.GetValue<uint>());

        var app = Asset("app.js");
        var view = app[app.IndexOf("function profileView(p, asked)", StringComparison.Ordinal)..];
        Assert.Contains("profileBadge(p)", view[..view.IndexOf("if (!p.found)", StringComparison.Ordinal)]);
        // [2026-12-08 profile] the imported Badge/<id>.png is tried first, the older badges/<id>.webp next, then the label alone
        var badge = app[app.IndexOf("function profileBadge(", StringComparison.Ordinal)..];
        Assert.Contains("pfPaths.badge(id)", badge);   // card-pics.js paths: Badge/<id>.png, then badges/<id>.webp
        Assert.Contains("\"/api/img/Badge/\" + Number(id) + \".png\", \"/api/img/badges/\" + Number(id) + \".webp\"", app);
        Assert.Contains("p.badgeName || `Badge #${id}`", app);
        Assert.Contains(".pf-badge{", Asset("app.css"));
    }

    [Fact]
    public void One_battle_is_singular_in_every_language_table()
    {
        var app = Asset("app.js");
        Assert.Contains("const battlesText = (n) => `${n} battle${Number(n) === 1 ? \"\" : \"s\"}`;", app);
        Assert.DoesNotContain("s.uses + \" battles\"", app);
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hans", "zh-Hant" })
            Assert.Contains("\"app.x_battle_x\"", Asset($"i18n.{loc}.json"));
        Assert.Contains("\"app.x_battle_x\": \"{0} battle{1}\"", Asset("i18n.en.json"));
    }
}
