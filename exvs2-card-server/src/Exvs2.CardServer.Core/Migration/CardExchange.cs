using System.Text.Json;
using System.Text.Json.Serialization;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Core.Migration;

/// <summary>
/// Moves cards between servers running this software without changing stats (docs/MIGRATION.md).
/// The bundle is JSON lines: one header line, then one line per card with its game data, pilot id and result ledger.
/// It contains each card's derived key (not the access code or chip id), so treat the file like a database backup.
/// Import is copy-only and idempotent: a card that already exists (same uid) is skipped, and result rows keep their
/// idempotency keys, so importing the same bundle twice, or importing a card that was already played here, never
/// double-counts anything.
/// </summary>
public static class CardExchange
{
    public const string Format = "exvs2-card-bundle";
    public const int Version = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public sealed record Header(string Format, int Version, DateTimeOffset ExportedAt, string SourceServer, int Cards);

    public sealed record ResultLine(string Kind, string IdemKey, long PlayedAt, int? Mode, bool? Win, string Matchmaker, bool Applied, string Payload, long ReceivedAt);

    public sealed record CardLine(
        string Uid, string Key, uint PilotId, string Name, string Origin, long CreatedAt, long UpdatedAt, long? LastPlayedAt, long Revision,
        string Profile, string User, string LoadCard, uint? SelectedRoomId, long? SelectedRoomAt, List<ResultLine> Results);

    /// <param name="includeUid">[2026-12-05] Only cards whose uid this returns true for (a player's card backup); null = every card.</param>
    public static int Export(CardStore store, string sourceServer, TextWriter w, TimeProvider? time = null, Func<string, bool>? includeUid = null)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        using var c = store.Database.Open();
        int count = 0;
        if (includeUid is null)
        {
            using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT COUNT(*) FROM cards"; count = Convert.ToInt32(cmd.ExecuteScalar());
        }
        else
        {
            using var cmd = c.CreateCommand(); cmd.CommandText = "SELECT card_uid FROM cards";
            using var ur = cmd.ExecuteReader();
            while (ur.Read()) if (includeUid(ur.GetString(0))) count++;
        }
        w.WriteLine(JsonSerializer.Serialize(new Header(Format, Version, now, sourceServer, count), Json));
        using var cards = c.CreateCommand();
        cards.CommandText = "SELECT card_id, card_uid, card_key, pilot_id, name, origin, created_at, updated_at, last_played_at, revision, profile, user_data, load_card, selected_room_id, selected_room_at FROM cards ORDER BY card_id";
        using var r = cards.ExecuteReader();
        int written = 0;
        while (r.Read())
        {
            long id = r.GetInt64(0);
            if (includeUid is not null && !includeUid(r.GetString(1))) continue;
            var results = new List<ResultLine>();
            using (var rc = c.CreateCommand())
            {
                rc.CommandText = "SELECT kind, idem_key, played_at, mode, win, matchmaker, applied, payload, received_at FROM results WHERE card_id=$c ORDER BY result_id";
                rc.Parameters.AddWithValue("$c", id);
                using var rr = rc.ExecuteReader();
                while (rr.Read())
                    results.Add(new ResultLine(rr.GetString(0), rr.GetString(1), rr.GetInt64(2), rr.IsDBNull(3) ? null : rr.GetInt32(3),
                        rr.IsDBNull(4) ? null : rr.GetInt32(4) == 1, rr.GetString(5), rr.GetInt32(6) == 1, Convert.ToBase64String((byte[])rr[7]), rr.GetInt64(8)));
            }
            var line = new CardLine(r.GetString(1), Convert.ToBase64String((byte[])r[2]), (uint)r.GetInt64(3), r.GetString(4), r.GetString(5),
                r.GetInt64(6), r.GetInt64(7), r.IsDBNull(8) ? null : r.GetInt64(8), r.GetInt64(9),
                Convert.ToBase64String((byte[])r[10]), Convert.ToBase64String((byte[])r[11]), Convert.ToBase64String((byte[])r[12]),
                r.IsDBNull(13) ? null : (uint)r.GetInt64(13), r.IsDBNull(14) ? null : r.GetInt64(14), results);
            w.WriteLine(JsonSerializer.Serialize(line, Json));
            written++;
        }
        return written;
    }

    public sealed record ImportReport(int Cards, int Imported, int SkippedExisting, int PilotIdConflicts, int Invalid, int Results, bool DryRun)
    {
        public List<string> Problems { get; } = new();
    }

    public static ImportReport Import(CardStore store, TextReader reader, string originLabel, bool dryRun)
    {
        var first = reader.ReadLine() ?? throw new InvalidDataException("The bundle is empty.");
        var header = JsonSerializer.Deserialize<Header>(first, Json) ?? throw new InvalidDataException("No header line.");
        if (header.Format != Format) throw new InvalidDataException("This file is not an exvs2 card bundle.");
        if (header.Version > Version) throw new InvalidDataException($"The bundle is version {header.Version}; this build reads up to {Version}.");

        int cards = 0, imported = 0, skipped = 0, conflicts = 0, invalid = 0, results = 0;
        var problems = new List<string>();
        using var c = store.Database.Open();
        using var tx = c.BeginTransaction();
        string? line;
        int lineNo = 1;
        while ((line = reader.ReadLine()) is not null)
        {
            lineNo++;
            if (line.Length == 0) continue;
            cards++;
            CardLine? cl;
            try { cl = JsonSerializer.Deserialize<CardLine>(line, Json); }
            catch (JsonException) { invalid++; problems.Add($"line {lineNo}: not valid JSON"); continue; }
            if (cl is null) { invalid++; continue; }
            CardRecord rec;
            try
            {
                var key = Convert.FromBase64String(cl.Key);
                var keys = CardKeys.FromKey(key);
                if (keys.Uid != cl.Uid) { invalid++; problems.Add($"line {lineNo}: uid does not match its key"); continue; }
                rec = new CardRecord
                {
                    Uid = cl.Uid, Key = key, PilotId = cl.PilotId, Name = NewCardFactory.Sanitize(cl.Name),
                    Origin = string.IsNullOrWhiteSpace(originLabel) ? cl.Origin : $"import:{originLabel}",
                    CreatedAt = DateTimeOffset.FromUnixTimeSeconds(cl.CreatedAt), UpdatedAt = DateTimeOffset.FromUnixTimeSeconds(cl.UpdatedAt),
                    LastPlayedAt = cl.LastPlayedAt is { } lp ? DateTimeOffset.FromUnixTimeSeconds(lp) : null, Revision = Math.Max(1, cl.Revision),
                    Profile = Response.Types.PreLoadCard.Types.LoadPlayer.Parser.ParseFrom(Convert.FromBase64String(cl.Profile)),
                    User = Response.Types.PreLoadCard.Types.MobileUserGroup.Parser.ParseFrom(Convert.FromBase64String(cl.User)),
                    LoadCard = Response.Types.LoadCard.Parser.ParseFrom(Convert.FromBase64String(cl.LoadCard)),
                    SelectedRoomId = cl.SelectedRoomId,
                    SelectedRoomAt = cl.SelectedRoomAt is { } sa ? DateTimeOffset.FromUnixTimeSeconds(sa) : null,
                };
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidProtocolBufferException)
            { invalid++; problems.Add($"line {lineNo}: {ex.GetType().Name}"); continue; }

            if (Exists(c, tx, "card_uid", rec.Uid)) { skipped++; continue; }
            if (Exists(c, tx, "pilot_id", (long)rec.PilotId))
            { conflicts++; problems.Add($"line {lineNo}: pilot id {rec.PilotId} already belongs to another card here; not imported"); continue; }

            imported++;
            results += cl.Results.Count;
            if (dryRun) continue;
            rec.SyncColumns();
            rec.Name = NewCardFactory.Sanitize(rec.Name);
            var id = CardStore.Insert(c, tx, rec);
            foreach (var res in cl.Results)
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO results(card_id, kind, idem_key, played_at, mode, win, matchmaker, applied, payload, received_at)
                    VALUES($c, $k, $i, $p, $m, $w, $mm, $a, $b, $r) ON CONFLICT(idem_key) DO NOTHING
                    """;
                cmd.Parameters.AddWithValue("$c", id);
                cmd.Parameters.AddWithValue("$k", res.Kind);
                cmd.Parameters.AddWithValue("$i", res.IdemKey);
                cmd.Parameters.AddWithValue("$p", res.PlayedAt);
                cmd.Parameters.AddWithValue("$m", res.Mode is { } m ? m : DBNull.Value);
                cmd.Parameters.AddWithValue("$w", res.Win is { } w ? (w ? 1 : 0) : DBNull.Value);
                cmd.Parameters.AddWithValue("$mm", res.Matchmaker);
                cmd.Parameters.AddWithValue("$a", res.Applied ? 1 : 0);
                cmd.Parameters.AddWithValue("$b", Convert.FromBase64String(res.Payload));
                cmd.Parameters.AddWithValue("$r", res.ReceivedAt);
                cmd.ExecuteNonQuery();
            }
        }
        if (dryRun) tx.Rollback(); else { tx.Commit(); Cards.CardStore.Changed(c); }
        var report = new ImportReport(cards, imported, skipped, conflicts, invalid, results, dryRun);
        report.Problems.AddRange(problems.Take(100));
        return report;
    }

    private static bool Exists(SqliteConnection c, SqliteTransaction tx, string column, object value)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT 1 FROM cards WHERE {column} = $v";
        cmd.Parameters.AddWithValue("$v", value);
        return cmd.ExecuteScalar() is not null;
    }
}
