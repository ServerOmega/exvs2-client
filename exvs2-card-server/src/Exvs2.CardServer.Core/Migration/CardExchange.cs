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
/// [2026-12-07] A card line also carries what lives beside the card: its leaderboard key (so a moved card keeps its
/// board row instead of starting a new one), its CPU triad data, its class progress, the old-server extra data an
/// import kept, and its access-code sign-in hashes. The hashes are keyed per database, so they are only copied when
/// the bundle came from a database with the same key (a backup restored on the same PC); elsewhere the index fills on
/// the card's next sign-in. All of these are optional: older bundles still import, and older builds ignore them.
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

    public sealed record Header(string Format, int Version, DateTimeOffset ExportedAt, string SourceServer, int Cards, string? AccessKeyId = null);

    public sealed record ResultLine(string Kind, string IdemKey, long PlayedAt, int? Mode, bool? Win, string Matchmaker, bool Applied, string Payload, long ReceivedAt);

    public sealed record CardLine(
        string Uid, string Key, uint PilotId, string Name, string Origin, long CreatedAt, long UpdatedAt, long? LastPlayedAt, long Revision,
        string Profile, string User, string LoadCard, uint? SelectedRoomId, long? SelectedRoomAt, List<ResultLine> Results,
        BoardKeyLine? BoardKey = null, PlayDataLine? PlayData = null, string? ClassProgress = null, LegacyLine? Legacy = null,
        string? AccessHash = null, List<string>? LinkedAccessHashes = null, List<string>? BadgeReportKeys = null,
        RouteBattleLine? RouteBattle = null);

    /// <summary>The card's kept leaderboard key (card_board_keys).</summary>
    public sealed record BoardKeyLine(string Key, string Source, long CreatedAt, int? Hidden);
    /// <summary>CPU triad partner and course data (card_play_data).</summary>
    public sealed record PlayDataLine(string Triad, long UpdatedAt);
    /// <summary>The old-server data an earlier import kept with the card (legacy_cards).</summary>
    public sealed record LegacyLine(long SourceServerId, long SourceCardId, long SourcePilotId, long ImportedAt, string Extra);
    /// <summary>Route Battle sortie-option balance and on/off switch (card_route_battle). The option slots travel in LoadCard.</summary>
    public sealed record RouteBattleLine(int Points, bool OptionsEnabled, long UpdatedAt);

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
        w.WriteLine(JsonSerializer.Serialize(new Header(Format, Version, now, sourceServer, count, store.AccessIfPresent()?.KeyId), Json));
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
                rc.CommandText = "SELECT kind, idem_key, played_at, mode, win, matchmaker, applied, payload, received_at FROM results WHERE card_id=$c AND kind <> '" + CardStore.BadgeReportKind + "' ORDER BY result_id";
                rc.Parameters.AddWithValue("$c", id);
                using var rr = rc.ExecuteReader();
                while (rr.Read())
                    results.Add(new ResultLine(rr.GetString(0), rr.GetString(1), rr.GetInt64(2), rr.IsDBNull(3) ? null : rr.GetInt32(3),
                        rr.IsDBNull(4) ? null : rr.GetInt32(4) == 1, rr.GetString(5), rr.GetInt32(6) == 1, Convert.ToBase64String((byte[])rr[7]), rr.GetInt64(8)));
            }
            var rawKey = (byte[])r[2];
            try { rawKey = CardKeyAtRest.Unprotect(Path.GetDirectoryName(Path.GetFullPath(c.DataSource)) ?? ".", rawKey); } catch (Exception) { }
            var line = new CardLine(r.GetString(1), Convert.ToBase64String(rawKey), (uint)r.GetInt64(3), r.GetString(4), r.GetString(5),
                r.GetInt64(6), r.GetInt64(7), r.IsDBNull(8) ? null : r.GetInt64(8), r.GetInt64(9),
                Convert.ToBase64String((byte[])r[10]), Convert.ToBase64String((byte[])r[11]), Convert.ToBase64String((byte[])r[12]),
                r.IsDBNull(13) ? null : (uint)r.GetInt64(13), r.IsDBNull(14) ? null : r.GetInt64(14), results)
            {
                BoardKey = One(c, "SELECT board_key, source, created_at, board_hidden FROM card_board_keys WHERE card_id=$c", id,
                    x => new BoardKeyLine(x.GetString(0), x.GetString(1), x.GetInt64(2), x.IsDBNull(3) ? null : x.GetInt32(3))),
                PlayData = One(c, "SELECT triad, updated_at FROM card_play_data WHERE card_id=$c", id, x => new PlayDataLine(x.GetString(0), x.GetInt64(1))),
                ClassProgress = One(c, "SELECT value FROM meta WHERE key=$k", ClassProgression.MetaKey(id), x => x.GetString(0)),
                Legacy = One(c, "SELECT source_server_id, source_card_id, source_pilot_id, imported_at, extra FROM legacy_cards WHERE card_id=$c", id,
                    x => new LegacyLine(x.GetInt64(0), x.GetInt64(1), x.GetInt64(2), x.GetInt64(3), x.GetString(4))),
                AccessHash = One(c, "SELECT access_hash FROM card_access WHERE card_id=$c", id, x => x.GetString(0)),
                LinkedAccessHashes = Many(c, "SELECT access_hash FROM card_access_linked WHERE card_id=$c ORDER BY access_hash", id),
                BadgeReportKeys = Many(c, "SELECT idem_key FROM results WHERE card_id=$c AND kind = '" + CardStore.BadgeReportKind + "' ORDER BY result_id", id),
                RouteBattle = One(c, "SELECT points, options_enabled, updated_at FROM card_route_battle WHERE card_id=$c", id,
                    x => new RouteBattleLine(x.GetInt32(0), x.GetInt32(1) != 0, x.GetInt64(2))),
            };
            w.WriteLine(JsonSerializer.Serialize(line, Json));
            written++;
        }
        return written;
    }

    public sealed record ImportReport(int Cards, int Imported, int SkippedExisting, int PilotIdConflicts, int Invalid, int Results, bool DryRun)
    {
        public List<string> Problems { get; } = new();
    }

    public static ImportReport Import(CardStore store, TextReader reader, string originLabel, bool dryRun, IReadOnlySet<string>? onlyUids = null)
    {
        var first = reader.ReadLine() ?? throw new InvalidDataException("The bundle is empty.");
        var header = JsonSerializer.Deserialize<Header>(first, Json) ?? throw new InvalidDataException("No header line.");
        if (header.Format != Format) throw new InvalidDataException("This file is not an exvs2 card bundle.");
        if (header.Version > Version) throw new InvalidDataException($"The bundle is version {header.Version}; this build reads up to {Version}.");

        int cards = 0, imported = 0, skipped = 0, conflicts = 0, invalid = 0, results = 0;
        // access hashes only mean something under the same key (see the class summary)
        bool sameAccessKey = header.AccessKeyId is { Length: > 0 } kid && store.AccessIfPresent()?.KeyId == kid;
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

            if (onlyUids is not null && !onlyUids.Contains(rec.Uid)) { skipped++; continue; }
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
                if (res.Kind == CardStore.BadgeReportKind) continue;   // [2026-12-08 badge resend] kept as a key, see ImportSideData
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
            ImportSideData(c, tx, id, cl, sameAccessKey, problems, lineNo);
        }
        if (dryRun) tx.Dispose(); else { tx.Commit(); Cards.CardStore.Changed(c); }
        var report = new ImportReport(cards, imported, skipped, conflicts, invalid, results, dryRun);
        report.Problems.AddRange(problems.Take(100));
        return report;
    }

    private static void ImportSideData(SqliteConnection c, SqliteTransaction tx, long id, CardLine cl, bool sameAccessKey, List<string> problems, int lineNo)
    {
        if (cl.BoardKey is { } bk)
        {
            if (!CardStore.IsBoardKey(bk.Key)) problems.Add($"line {lineNo}: its leaderboard key is not valid; the card uses its own");
            else if (CardStore.SetBoardKey(c, tx, id, bk.Key, bk.Source ?? "", DateTimeOffset.FromUnixTimeSeconds(bk.CreatedAt)) && bk.Hidden is { } h)
                CardStore.SetBoardHidden(c, tx, id, h != 0);
        }
        if (cl.PlayData is { Triad.Length: > 0 } pd)
            Exec(c, tx, "INSERT OR IGNORE INTO card_play_data(card_id, triad, updated_at) VALUES($c, $a, $b)", id, pd.Triad, pd.UpdatedAt);
        if (cl.ClassProgress is { Length: > 0 } cp)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT OR IGNORE INTO meta(key, value) VALUES($k, $v)";
            cmd.Parameters.AddWithValue("$k", ClassProgression.MetaKey(id));
            cmd.Parameters.AddWithValue("$v", cp);
            cmd.ExecuteNonQuery();
        }
        if (cl.Legacy is { } lg)
        {
            // the old card may already be tied to another card here (imported twice by two routes): keep that one
            if (Exec(c, tx, "INSERT OR IGNORE INTO legacy_cards(card_id, source_server_id, source_card_id, source_pilot_id, imported_at, extra) VALUES($c, $a, $b, $d, $e, $f)",
                    id, lg.SourceServerId, lg.SourceCardId, lg.SourcePilotId, lg.ImportedAt, lg.Extra ?? "{}") == 0)
                problems.Add($"line {lineNo}: its old-server data is already kept with another card here; not copied");
        }
        // [2026-12-08 badge resend] keys of the play reports this card already took, so a report sent again after the move
        // is still recognized. A bundle from an older build may carry them as "badge" result rows instead; those are moved
        // here too. They are not battles, so they never count as results.
        foreach (var brk in (cl.BadgeReportKeys ?? new()).Concat(cl.Results.Where(x => x.Kind == CardStore.BadgeReportKind).Select(x => x.IdemKey)))
        {
            if (!IsAccessHash(brk)) continue;   // same shape: 64 lower-case hex
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO results(card_id, kind, idem_key, played_at, mode, win, matchmaker, applied, payload, received_at)
                VALUES($c, $k, $i, 0, NULL, NULL, '', 1, x'', 0) ON CONFLICT(idem_key) DO NOTHING
                """;
            cmd.Parameters.AddWithValue("$c", id);
            cmd.Parameters.AddWithValue("$k", CardStore.BadgeReportKind);
            cmd.Parameters.AddWithValue("$i", brk);
            cmd.ExecuteNonQuery();
        }
        if (cl.RouteBattle is { } rb)
            Exvs2.CardServer.Core.Cards.RouteBattle.SaveMeta(c, tx, id, Math.Clamp(rb.Points, 0, Exvs2.CardServer.Core.Cards.RouteBattle.MaxPoints), rb.OptionsEnabled, rb.UpdatedAt);
        if (!sameAccessKey) return;
        if (IsAccessHash(cl.AccessHash)) CardStore.SetAccessHash(c, tx, id, cl.AccessHash!);
        foreach (var lh in cl.LinkedAccessHashes ?? new()) if (IsAccessHash(lh)) CardStore.AddLinkedAccessHash(c, tx, id, lh);
    }

    private static bool IsAccessHash(string? h) => h is { Length: 64 } && h.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static int Exec(SqliteConnection c, SqliteTransaction tx, string sql, long cardId, params object[] values)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$c", cardId);
        string[] names = { "$a", "$b", "$d", "$e", "$f" };
        for (int i = 0; i < values.Length; i++) cmd.Parameters.AddWithValue(names[i], values[i]);
        return cmd.ExecuteNonQuery();
    }

    private static T? One<T>(SqliteConnection c, string sql, object arg, Func<SqliteDataReader, T> read) where T : class
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue(sql.Contains("$k") ? "$k" : "$c", arg);
        using var r = cmd.ExecuteReader();
        return r.Read() ? read(r) : null;
    }

    private static List<string>? Many(SqliteConnection c, string sql, long cardId)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$c", cardId);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list.Count == 0 ? null : list;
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
