using System.Security.Cryptography;
using System.Text;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;

namespace Exvs2.CardServer.Tests;

public class IdentityTests
{
    [Fact]
    public void Card_key_matches_the_documented_formula_and_normalizes_input()
    {
        var c = FakeCard.Make(61);
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(c.AccessCode), Encoding.UTF8.GetBytes("exvs2-card-owner-key-v1|" + c.ChipId.ToUpperInvariant()));
        var k = CardKeys.Derive(" " + c.AccessCode + " ", c.ChipId.ToLowerInvariant());
        Assert.Equal(expected, k.Key);
        var uid = Convert.ToBase64String(HMACSHA256.HashData(expected, Encoding.UTF8.GetBytes("exvs2-card-lookup-v1")).AsSpan(0, 16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(uid, k.Uid);
        Assert.Equal(k.Uid, CardKeys.FromKey(k.Key).Uid);
        Assert.NotEqual(k.Uid, CardKeys.Derive(FakeCard.Make(62).AccessCode, c.ChipId).Uid);
    }

    [Fact]
    public void Pilot_id_candidates_are_stable_and_in_range()
    {
        var k = CardKeys.Derive(FakeCard.Make(63).AccessCode, FakeCard.Make(63).ChipId);
        for (int i = 0; i < 20; i++)
        {
            var p = k.PilotIdCandidate(2_000_000_000, 2_147_483_647, i);
            Assert.InRange(p, 2_000_000_000u, 2_147_483_647u);
            Assert.Equal(p, k.PilotIdCandidate(2_000_000_000, 2_147_483_647, i));
        }
        Assert.NotEqual(k.PilotIdCandidate(2_000_000_000, 2_147_483_647, 0), k.PilotIdCandidate(2_000_000_000, 2_147_483_647, 1));
    }

    [Fact]
    public void Result_idempotency_key_depends_on_card_and_exact_bytes_only()
    {
        var a = Core.Cards.CardStore.IdempotencyKey("uidA", "vsm-on", new byte[] { 1, 2, 3 });
        Assert.Equal(a, Core.Cards.CardStore.IdempotencyKey("uidA", "vsm-on", new byte[] { 1, 2, 3 }));
        Assert.NotEqual(a, Core.Cards.CardStore.IdempotencyKey("uidB", "vsm-on", new byte[] { 1, 2, 3 }));
        Assert.NotEqual(a, Core.Cards.CardStore.IdempotencyKey("uidA", "vsm-on", new byte[] { 1, 2, 4 }));
        Assert.NotEqual(a, Core.Cards.CardStore.IdempotencyKey("uidA", "vsm", new byte[] { 1, 2, 3 }));
    }
}

public class RedactionTests
{
    [Fact]
    public void Text_masks_ips_long_hex_and_long_digit_runs()
    {
        var s = Redact.Text("from 203.0.113.9 code 12345678901234567890 chip 0123456789abcdef0123456789abcdef ok 1234");
        Assert.DoesNotContain("203.0.113.9", s);
        Assert.DoesNotContain("12345678901234567890", s);
        Assert.DoesNotContain("0123456789abcdef0123456789abcdef", s);
        Assert.Contains("ok 1234", s);
        Assert.Equal("RO*******", Redact.RoomCode("ROOMCODE1"));
        Assert.StartsWith("pcb#", Redact.Serial("FAKEPCB00001"));
        Assert.DoesNotContain("FAKEPCB00001", Redact.Serial("FAKEPCB00001"));
        Assert.Equal(Redact.Tag("x"), Redact.Tag("x"));
    }

    [Fact]
    public void Proto_redactor_hides_secret_fields_but_keeps_shape()
    {
        var cab = new FakeCab();
        var c = FakeCard.Make(64);
        var json = ProtoRedactor.ToJson(cab.PreLoad(c)).ToJsonString();
        Assert.DoesNotContain(c.AccessCode, json);
        Assert.DoesNotContain(c.ChipId, json);
        Assert.DoesNotContain(cab.Serial, json);
        Assert.Contains("is_card", json);
        Assert.Contains("access_code", json); // the field is shown, its value is not
    }

    [Fact]
    public void Fill_sets_every_required_field()
    {
        var r = ProtoRequired.Fill(new Response { Type = MethodType.MthdLoadCard, LoadCard = new Response.Types.LoadCard() });
        Assert.Empty(ProtoRequired.Missing(r));
    }
}

public class StorageTests
{
    [Fact]
    public void Migrate_is_idempotent_and_refuses_a_newer_schema()
    {
        var db = MigrationTests.NewDb();
        Assert.Equal((Database.LatestVersion, Database.LatestVersion), db.Migrate());
        using (var c = db.Open()) { using var cmd = c.CreateCommand(); cmd.CommandText = $"PRAGMA user_version = {Database.LatestVersion + 1}"; cmd.ExecuteNonQuery(); }
        Assert.ThrowsAny<Exception>(() => db.Migrate());
    }

    [Fact]
    public void Card_key_is_stored_raw_values_are_not()
    {
        var db = MigrationTests.NewDb();
        var store = new Core.Cards.CardStore(db);
        var c = FakeCard.Make(65);
        var (rec, created) = store.Create(CardKeys.Derive(c.AccessCode, c.ChipId), new ServerConfig());
        Assert.True(created);
        Assert.False(store.Create(CardKeys.Derive(c.AccessCode, c.ChipId), new ServerConfig()).Created);
        var raw = File.ReadAllBytes(db.Path).Concat(File.Exists(db.Path + "-wal") ? File.ReadAllBytes(db.Path + "-wal") : Array.Empty<byte>()).ToArray();
        var text = Encoding.Latin1.GetString(raw);
        Assert.DoesNotContain(c.AccessCode, text);
        Assert.DoesNotContain(c.ChipId, text);
    }

    [Fact]
    public void Backup_produces_an_openable_copy()
    {
        var db = MigrationTests.NewDb();
        db.SetMeta("server_id", "test");
        var dest = db.Path + ".bak";
        db.BackupTo(dest);
        Assert.Equal("test", new Database(dest).GetMeta("server_id"));
    }
}

public class ConfigTests
{
    private static string Tmp(string name, string text)
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2cs-cfg-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(dir);
        var p = Path.Combine(dir, name);
        File.WriteAllText(p, text);
        return p;
    }

    [Fact]
    public void Loads_json_with_comments_and_relative_data_dir()
    {
        var p = Tmp("cardserver.json", "{\n // comment\n \"listen\": { \"game\": \"http://0.0.0.0:28100\" },\n \"dataDir\": \"d\",\n}");
        var lc = ConfigLoader.Load(p);
        Assert.Equal("http://0.0.0.0:28100", lc.Config.Listen.Game);
        Assert.Equal(Path.Combine(Path.GetDirectoryName(p)!, "d"), lc.DataDir);
    }

    [Fact]
    public void The_example_config_loads()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "Exvs2CardServer.sln"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        var lc = ConfigLoader.Load(Path.Combine(root!, "config", "cardserver.example.json"));
        Assert.Equal("http://127.0.0.1:28105", lc.Config.Listen.Admin);
    }

    [Theory]
    [InlineData("{\"listen\":{\"admin\":\"http://0.0.0.0:28105\"}}")]
    [InlineData("{\"listen\":{\"game\":\"not a url\"}}")]
    [InlineData("{\"cards\":{\"pilotIdMin\":10,\"pilotIdMax\":5}}")]
    public void Bad_configs_are_refused_with_a_message(string json)
    {
        var ex = Assert.Throws<ConfigException>(() => ConfigLoader.Load(Tmp("cardserver.json", json)));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
    }

    [Fact]
    public void Legacy_import_takes_only_documented_keys_and_moves_the_secret_out()
    {
        var p = Tmp("server.json", """
            { "OnlineMatching": { "MatchUrl": "http://mm.example.invalid/match", "StunHost": "stun.example.invalid", "StunPort": 3479 },
              "OnlineTag": { "InviteUrl": "http://mm.example.invalid/tag", "TagSecret": "legacy-secret-not-real" },
              "GameConfigurations": { "Anything": 1 } }
            """);
        var cfg = new ServerConfig();
        string? secret = null;
        var notes = ConfigLoader.ImportLegacy(p, cfg, s => secret = s);
        Assert.Equal("http://mm.example.invalid/match", cfg.Matchmaking.MatchUrl);
        Assert.Equal(3479, cfg.Matchmaking.StunPort);
        Assert.Equal("legacy-secret-not-real", secret);
        Assert.DoesNotContain("legacy-secret-not-real", System.Text.Json.JsonSerializer.Serialize(cfg, ServerConfig.JsonOptions));
        Assert.DoesNotContain(notes, n => n.Contains("legacy-secret-not-real"));
    }

    [Fact]
    public void LoadOrCreate_WritesStarter_WhenFileIsMissing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2cs-cfg-" + Guid.NewGuid().ToString("n")[..10]);
        var path = Path.Combine(dir, "cardserver.json");
        try
        {
            Assert.False(File.Exists(path));
            var lc = ConfigLoader.LoadOrCreate(path);
            Assert.True(File.Exists(path));
            Assert.Equal(path, lc.Path);
            Assert.Equal(dir, lc.BaseDir);
            Assert.True(Directory.Exists(lc.DataDir) || lc.Config.DataDir == "data");
            Assert.Contains("listen", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);
            Assert.False(string.IsNullOrWhiteSpace(lc.Config.TimeZone));
            Assert.Null(lc.TimeZoneWarning);
            var zone = ConfigLoader.ResolveTimeZone(lc.Config.TimeZone, out var warn);
            Assert.Null(warn);
            Assert.Equal(zone.BaseUtcOffset, ConfigLoader.ResolveTimeZone(ConfigLoader.LocalTimeZoneId(), out _).BaseUtcOffset);
            // Second load does not overwrite the file.
            var first = File.ReadAllText(path);
            var lc2 = ConfigLoader.LoadOrCreate(path);
            Assert.Equal(first, File.ReadAllText(path));
            Assert.Equal(lc.Config.Listen.Game, lc2.Config.Listen.Game);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void TimeZone_AcceptsIanaAndWindowsIds_UnknownFallsBackToLocal()
    {
        Assert.Equal(TimeZoneInfo.Local.Id, ConfigLoader.ResolveTimeZone("", out var emptyWarn).Id);
        Assert.Null(emptyWarn);
        Assert.Equal(TimeZoneInfo.Local.Id, ConfigLoader.ResolveTimeZone(null, out var missingWarn).Id);
        Assert.Null(missingWarn);

        var iana = ConfigLoader.ResolveTimeZone("America/Los_Angeles", out var ianaWarn);
        Assert.Null(ianaWarn);
        var windows = ConfigLoader.ResolveTimeZone("Pacific Standard Time", out var winWarn);
        Assert.Null(winWarn);
        Assert.Equal(iana.BaseUtcOffset, windows.BaseUtcOffset);

        var utc = ConfigLoader.ResolveTimeZone("UTC", out var utcWarn);
        Assert.Null(utcWarn);
        Assert.Equal(TimeSpan.Zero, utc.BaseUtcOffset);

        var fallback = ConfigLoader.ResolveTimeZone("Mars/Olympus", out var badWarn);
        Assert.Equal(TimeZoneInfo.Local.Id, fallback.Id);
        Assert.Contains("Mars/Olympus", badWarn);
        Assert.Contains("local", badWarn, StringComparison.OrdinalIgnoreCase);

        // A bad timeZone in the file must not fail startup.
        var p = Tmp("cardserver.json", """{ "timeZone": "Mars/Olympus" }""");
        var lc = ConfigLoader.Load(p);
        Assert.Equal("Mars/Olympus", lc.Config.TimeZone);
        Assert.Contains("Mars/Olympus", lc.TimeZoneWarning);
    }

    [Fact]
    public void StarterJson_SetsLocalTimeZone_AndLoads()
    {
        var json = ConfigLoader.StarterJson();
        Assert.DoesNotContain("Mars", json);
        var dir = Path.Combine(Path.GetTempPath(), "exvs2cs-cfg-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "cardserver.json");
        try
        {
            File.WriteAllText(path, json);
            var lc = ConfigLoader.Load(path);
            Assert.Null(lc.TimeZoneWarning);
            Assert.False(string.IsNullOrWhiteSpace(lc.Config.TimeZone));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

}
