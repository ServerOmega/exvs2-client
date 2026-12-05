using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol.Game;

namespace Exvs2.CardServer.Tests;

/// <summary>Moving cards between card servers must not change stats, pilot ids or create duplicate results.</summary>
public class MigrationTests
{
    [Fact]
    public async Task Export_then_import_keeps_identity_stats_and_dedupes_replayed_results()
    {
        await using var a = await TestServer.Start();
        await using var b = await TestServer.Start();
        var cab = new FakeCab();
        var card = FakeCard.Make(51);
        var (session, pilot) = await cab.Login(a, card);
        var r1 = cab.OnlineResult(session, pilot, true, OnlineMatchingMode.OmmClass, 1_763_400_000, afterRate: 1520);
        var r2 = cab.OnlineResult(session, pilot, false, OnlineMatchingMode.OmmFree, 1_763_400_100);
        await a.Send(r1); await a.Send(r2);
        var uid = CardKeys.Derive(card.AccessCode, card.ChipId).Uid;
        var before = a.Ctx.Cards.FindByUid(uid)!;

        var sw = new StringWriter();
        Assert.Equal(1, CardExchange.Export(a.Ctx.Cards, a.Ctx.ServerId, sw));
        var bundle = sw.ToString();
        Assert.DoesNotContain(card.AccessCode, bundle);
        Assert.DoesNotContain(card.ChipId, bundle);

        var dry = CardExchange.Import(b.Ctx.Cards, new StringReader(bundle), "server-a", dryRun: true);
        Assert.Equal(1, dry.Imported);
        Assert.Equal(0, b.Ctx.Cards.CardCount());

        var rep = CardExchange.Import(b.Ctx.Cards, new StringReader(bundle), "server-a", dryRun: false);
        Assert.Equal((1, 0, 0, 2), (rep.Imported, rep.SkippedExisting, rep.PilotIdConflicts, rep.Results));
        var after = b.Ctx.Cards.FindByUid(uid)!;
        Assert.Equal(before.PilotId, after.PilotId);
        Assert.Equal(CardOwnerServiceStats(before), CardOwnerServiceStats(after));
        Assert.Equal(2, b.Ctx.Cards.ResultCount(after.CardId));
        Assert.Equal(CardKeys.FromKey(before.Key).LeaderboardKey, CardKeys.FromKey(after.Key).LeaderboardKey);

        // Importing again changes nothing.
        var again = CardExchange.Import(b.Ctx.Cards, new StringReader(bundle), "server-a", dryRun: false);
        Assert.Equal((0, 1), (again.Imported, again.SkippedExisting));

        // The same card plays on B: it logs in as the same pilot, and a result the cab re-sends (it already counted on A) is a duplicate.
        var (sessionB, pilotB) = await cab.Login(b, card);
        Assert.Equal(pilot, pilotB);
        r1.SaveVsmOnResult.SessionId = sessionB;
        r1.RequestId = "replay";
        Assert.Equal(Error.Success, (await b.Send(r1)).Error);
        Assert.Equal(2, b.Ctx.Cards.ResultCount(after.CardId));
        Assert.Equal(CardOwnerServiceStats(before), CardOwnerServiceStats(b.Ctx.Cards.FindByUid(uid)!));
    }

    [Fact]
    public async Task A_pilot_id_clash_is_reported_not_overwritten()
    {
        await using var a = await TestServer.Start();
        await using var b = await TestServer.Start();
        var (_, pilotA) = await new FakeCab().Login(a, FakeCard.Make(52));
        // Force a different card on B to own the same pilot id.
        var other = CardKeys.Derive(FakeCard.Make(53).AccessCode, FakeCard.Make(53).ChipId);
        var (rec, _) = b.Ctx.Cards.Create(other, b.Ctx.Config.Config);
        using (var c = b.Ctx.Db.Open()) { using var cmd = c.CreateCommand(); cmd.CommandText = "UPDATE cards SET pilot_id=$p WHERE card_id=$i"; cmd.Parameters.AddWithValue("$p", (long)pilotA); cmd.Parameters.AddWithValue("$i", rec.CardId); cmd.ExecuteNonQuery(); }
        var sw = new StringWriter();
        CardExchange.Export(a.Ctx.Cards, "a", sw);
        var rep = CardExchange.Import(b.Ctx.Cards, new StringReader(sw.ToString()), "a", dryRun: false);
        Assert.Equal((0, 1), (rep.Imported, rep.PilotIdConflicts));
        Assert.Equal(1, b.Ctx.Cards.CardCount());
    }

    [Fact]
    public void A_tampered_or_foreign_bundle_is_refused()
    {
        var store = new Core.Cards.CardStore(NewDb());
        Assert.Throws<InvalidDataException>(() => CardExchange.Import(store, new StringReader("{\"format\":\"something-else\",\"version\":1}"), "", true));
        Assert.Throws<InvalidDataException>(() => CardExchange.Import(store, new StringReader("{\"format\":\"exvs2-card-bundle\",\"version\":99}"), "", true));
    }

    [Fact]
    public async Task Admin_export_and_import_use_data_dir_files_and_dry_run_by_default()
    {
        await using var a = await TestServer.Start();
        await using var b = await TestServer.Start();
        await new FakeCab().Login(a, FakeCard.Make(54));
        var ex = await a.Admin.PostAsync("admin/v1/export", null);
        var file = (string)System.Text.Json.Nodes.JsonNode.Parse(await ex.Content.ReadAsStringAsync())!["file"]!;
        Directory.CreateDirectory(b.Ctx.ImportDir);
        File.Copy(Path.Combine(a.Ctx.ExportDir, file), Path.Combine(b.Ctx.ImportDir, file));
        var dry = await b.Admin.PostAsync("admin/v1/import", new StringContent($"{{\"file\":\"{file}\"}}", System.Text.Encoding.UTF8, "application/json"));
        Assert.True(dry.IsSuccessStatusCode, await dry.Content.ReadAsStringAsync());
        Assert.Equal(0, b.Ctx.Cards.CardCount());
        var real = await b.Admin.PostAsync("admin/v1/import", new StringContent($"{{\"file\":\"{file}\",\"dryRun\":false}}", System.Text.Encoding.UTF8, "application/json"));
        Assert.True(real.IsSuccessStatusCode);
        Assert.Equal(1, b.Ctx.Cards.CardCount());
        var escape = await b.Admin.PostAsync("admin/v1/import", new StringContent("{\"file\":\"../cardserver.db\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, escape.StatusCode);
    }

    internal static Core.Storage.Database NewDb()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2cs-db-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(dir);
        var db = new Core.Storage.Database(Path.Combine(dir, "cardserver.db"));
        db.Migrate();
        return db;
    }

    private static string CardOwnerServiceStats(Core.Cards.CardRecord c) => System.Text.Json.JsonSerializer.Serialize(Http.CardOwnerService.Stats(c));
}
