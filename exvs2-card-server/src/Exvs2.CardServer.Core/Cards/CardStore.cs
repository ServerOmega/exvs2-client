using System.Security.Cryptography;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// Card persistence. All writes to a card go through <see cref="Update"/> (optimistic revision check inside one
/// transaction) or <see cref="RecordResult"/> (ledger insert plus card update in one transaction), so a retried or
/// duplicated save never counts twice.
/// </summary>
public sealed class CardStore
{
    /// <summary>
    /// [2026-12-08 badge resend] Ledger kind for the cab's play report (SaveUserPlayResearchData), kept only so a report
    /// sent again is recognized. Not a battle: left out of result counts, the results lists and the result rows of card
    /// bundles (bundles carry only the rows' keys, as badgeReportKeys).
    /// </summary>
    public const string BadgeReportKind = "badge";

    private readonly Database _db;
    private readonly TimeProvider _time;

    public CardStore(Database db, TimeProvider? time = null)
    {
        _db = db;
        _time = time ?? TimeProvider.System;
        try { MigratePlainKeys(); } catch (Exception) { }
    }

    string DataDir => Path.GetDirectoryName(Path.GetFullPath(_db.Path)) ?? ".";

    byte[] WrapKey(byte[] plain) => CardKeyAtRest.Protect(DataDir, plain);
    byte[] UnwrapKey(byte[] stored) => CardKeyAtRest.Unprotect(DataDir, stored);

    void MigratePlainKeys()
    {
        using var c = _db.Open();
        using var sel = c.CreateCommand();
        sel.CommandText = "SELECT card_id, card_key FROM cards";
        var rows = new List<(long Id, byte[] Key)>();
        using (var r = sel.ExecuteReader())
            while (r.Read()) rows.Add((r.GetInt64(0), (byte[])r[1]));
        foreach (var (id, key) in rows)
        {
            if (!CardKeyAtRest.IsLegacy(key)) continue;
            using var up = c.CreateCommand();
            up.CommandText = "UPDATE cards SET card_key = $k WHERE card_id = $i";
            up.Parameters.AddWithValue("$k", WrapKey(key));
            up.Parameters.AddWithValue("$i", id);
            up.ExecuteNonQuery();
        }
    }

    public Database Database => _db;

    /// <summary>After a committed update: the card's server uid and current player name (may be unchanged).</summary>
    public Action<string, string>? NameSaved { get; set; }

    // ---- [2026-11-23] change counter for caches of card names / keys (Stats/PlayerProfiles) ----
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> Versions = new(StringComparer.OrdinalIgnoreCase);
    private static string VKey(string? path) => string.IsNullOrEmpty(path) ? "" : System.IO.Path.GetFullPath(path);
    /// <summary>Goes up after every committed card insert or update of the database file at <paramref name="dbPath"/>
    /// in this process. Readers take it BEFORE they read, so a change that commits mid-read is never cached as current.
    /// Changes made by another process (the offline import CLI) are caught by the reader's short time limit.</summary>
    public static long Version(string dbPath) => Versions.GetValueOrDefault(VKey(dbPath));
    internal static void Changed(string? dbPath) => Versions.AddOrUpdate(VKey(dbPath), 1, (_, v) => v + 1);
    internal static void Changed(SqliteConnection c) => Changed(c.DataSource);
    private void Changed() => Changed(_db.Path);

    // ---- [2026-11-19] access code index (access-code-only sign-in) ----
    private AccessCodeIndex? _access;
    /// <summary>The keyed index for this database (key file beside it). Tests may set their own.</summary>
    public AccessCodeIndex Access
    {
        get => _access ??= AccessCodeIndex.ForDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_db.Path)) ?? ".");
        set => _access = value;
    }

    /// <summary>The index if one is set or its key file already exists (an export never creates a key file).</summary>
    public AccessCodeIndex? AccessIfPresent() =>
        _access ?? AccessCodeIndex.IfPresent(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(_db.Path)) ?? ".");

    /// <summary>Remembers (the keyed hash of) the card's access code. The code itself is never stored.</summary>
    public void NoteAccessCode(long cardId, string? accessCode)
    {
        if (Access.Hash(accessCode) is not { } h) return;
        using var c = _db.Open();
        SetAccessHash(c, null, cardId, h);
    }

    internal static void SetAccessHash(SqliteConnection c, SqliteTransaction? tx, long cardId, string hash)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO card_access(card_id, access_hash) VALUES($c, $h) ON CONFLICT(card_id) DO UPDATE SET access_hash = excluded.access_hash WHERE access_hash <> excluded.access_hash";
        cmd.Parameters.AddWithValue("$c", cardId);
        cmd.Parameters.AddWithValue("$h", hash);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Also lets a card sign in with an access code it had before an import moved it to a new identity.
    /// Adds a row only; never changes the card, its keys or its stats. Same hash twice is a no-op.</summary>
    internal static void AddLinkedAccessHash(SqliteConnection c, SqliteTransaction? tx, long cardId, string hash)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO card_access_linked(card_id, access_hash) VALUES($c, $h)";
        cmd.Parameters.AddWithValue("$c", cardId);
        cmd.Parameters.AddWithValue("$h", hash);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Cards whose access code matches (normally 0 or 1; more means two cards share a code). A card that an
    /// import moved to a new identity keeps answering to its older code: when such a card has this code linked, it is the
    /// one found (a blank card a cab made from the same old card file never hides it).</summary>
    public IReadOnlyList<long> FindByAccessCode(string? accessCode)
    {
        if (Access.Hash(accessCode) is not { } h) return Array.Empty<long>();
        using var c = _db.Open();
        var linked = Ids(c, "SELECT card_id FROM card_access_linked WHERE access_hash = $h ORDER BY card_id LIMIT 5", h);
        return linked.Count > 0 ? linked : Ids(c, "SELECT card_id FROM card_access WHERE access_hash = $h ORDER BY card_id LIMIT 5", h);
    }

    private static List<long> Ids(SqliteConnection c, string sql, string hash)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$h", hash);
        var ids = new List<long>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) ids.Add(r.GetInt64(0));
        return ids;
    }

    /// <summary>How many cards have no access code on file yet (made before this index existed; filled on the next insert).</summary>
    public int CardsWithoutAccessIndex()
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM cards WHERE card_id NOT IN (SELECT card_id FROM card_access)";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }
    private DateTimeOffset Now => _time.GetUtcNow();
    private static long U(DateTimeOffset t) => t.ToUnixTimeSeconds();
    private static DateTimeOffset T(long s) => DateTimeOffset.FromUnixTimeSeconds(s);

    private const string Cols = "card_id, card_uid, card_key, pilot_id, name, origin, created_at, updated_at, last_played_at, revision, profile, user_data, load_card, selected_room_id, selected_room_at";

    private CardRecord Read(SqliteDataReader r) => new()
    {
        CardId = r.GetInt64(0),
        Uid = r.GetString(1),
        Key = UnwrapKey((byte[])r[2]),
        PilotId = (uint)r.GetInt64(3),
        Name = r.GetString(4),
        Origin = r.GetString(5),
        CreatedAt = T(r.GetInt64(6)),
        UpdatedAt = T(r.GetInt64(7)),
        LastPlayedAt = r.IsDBNull(8) ? null : T(r.GetInt64(8)),
        Revision = r.GetInt64(9),
        Profile = Response.Types.PreLoadCard.Types.LoadPlayer.Parser.ParseFrom((byte[])r[10]),
        User = Response.Types.PreLoadCard.Types.MobileUserGroup.Parser.ParseFrom((byte[])r[11]),
        LoadCard = Response.Types.LoadCard.Parser.ParseFrom((byte[])r[12]),
        SelectedRoomId = r.IsDBNull(13) ? null : (uint)r.GetInt64(13),
        SelectedRoomAt = r.IsDBNull(14) ? null : T(r.GetInt64(14)),
    };

    private CardRecord? One(SqliteConnection c, SqliteTransaction? tx, string where, params (string, object)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT {Cols} FROM cards WHERE {where}";
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v);
        using var r = cmd.ExecuteReader();
        return r.Read() ? Read(r) : null;
    }

    public CardRecord? FindByUid(string uid) { using var c = _db.Open(); return One(c, null, "card_uid = $u", ("$u", uid)); }
    public CardRecord? FindById(long id) { using var c = _db.Open(); return One(c, null, "card_id = $i", ("$i", id)); }
    public CardRecord? FindByPilot(uint pilot) { using var c = _db.Open(); return One(c, null, "pilot_id = $p", ("$p", (long)pilot)); }

    /// <summary>
    /// [2026-12-17] Navigator ids stored on cards (the ones the editor or a match added). The game only accepts a
    /// navigator that is also in the boot unlock list. Callers add any id that list is missing.
    /// </summary>
    public IReadOnlyList<uint> GuestNavigatorIds()
    {
        var ids = new List<uint>();
        var seen = new HashSet<uint>();
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT user_data FROM cards";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            Response.Types.PreLoadCard.Types.MobileUserGroup user;
            try { user = Response.Types.PreLoadCard.Types.MobileUserGroup.Parser.ParseFrom((byte[])r[0]); }
            catch (InvalidProtocolBufferException) { continue; }
            foreach (var n in user.GuestNavs)
                if (n.GuestNavId != 0 && seen.Add(n.GuestNavId)) ids.Add(n.GuestNavId);
        }
        return ids;
    }

    /// <summary>Creates a card for these keys (or returns the existing one: registering twice is harmless).</summary>
    /// <param name="playerName">The name to register the card with (already checked with <see cref="PlayerNames"/>); null = the
    /// server's default name. Ignored when the card already exists: a registered card's name is never replaced here.</param>
    public (CardRecord Card, bool Created) Create(CardKeys keys, ServerConfig cfg, string origin = "local", string? playerName = null)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var existing = One(c, tx, "card_uid = $u", ("$u", keys.Uid));
        if (existing is not null) return (existing, false);
        uint pilot = 0;
        for (int attempt = 0; attempt < 64; attempt++)
        {
            var cand = keys.PilotIdCandidate(cfg.Cards.PilotIdMin, cfg.Cards.PilotIdMax, attempt);
            if (One(c, tx, "pilot_id = $p", ("$p", (long)cand)) is null) { pilot = cand; break; }
        }
        if (pilot == 0) throw new InvalidOperationException("No free pilot id in the configured range.");
        var now = Now;
        var card = new CardRecord { Uid = keys.Uid, Key = keys.Key, PilotId = pilot, Origin = origin, CreatedAt = now, UpdatedAt = now };
        NewCardFactory.Initialise(card, cfg, playerName);
        card.SyncColumns();
        card.CardId = Insert(c, tx, card);
        tx.Commit();
        Changed();
        return (card, true);
    }

    /// <summary>
    /// [2026-11-30] Copies a card's game data (name, profile, user, load card, last played) onto a newly created
    /// identity. The new card keeps its own uid, key, pilot id and leaderboard key, so a public leaderboard row is
    /// never taken over or duplicated by this call. The source card is left unchanged.
    /// </summary>
    public CardRecord CopyGameDataToNewIdentity(CardKeys newKeys, CardRecord source, ServerConfig cfg)
    {
        var (neu, _) = Create(newKeys, cfg, origin: "shared-card-migrate");
        return Update(neu.CardId, c =>
        {
            c.Name = source.Name;
            c.Profile = source.Profile.Clone();
            c.User = source.User.Clone();
            c.LoadCard = source.LoadCard.Clone();
            c.LastPlayedAt = source.LastPlayedAt;
            c.PilotId = neu.PilotId;
            c.SyncColumns();
            return true;
        });
    }

    internal static long Insert(SqliteConnection c, SqliteTransaction tx, CardRecord card)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO cards(card_uid, card_key, pilot_id, name, origin, created_at, updated_at, last_played_at, revision, profile, user_data, load_card, selected_room_id, selected_room_at)
            VALUES($uid, $key, $pilot, $name, $origin, $c, $u, $lp, $rev, $p, $ud, $lc, $sr, $sa);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$uid", card.Uid);
        var dir = Path.GetDirectoryName(Path.GetFullPath(c.DataSource)) ?? ".";
        cmd.Parameters.AddWithValue("$key", CardKeyAtRest.Protect(dir, card.Key));
        cmd.Parameters.AddWithValue("$pilot", (long)card.PilotId);
        cmd.Parameters.AddWithValue("$name", card.Name);
        cmd.Parameters.AddWithValue("$origin", card.Origin);
        cmd.Parameters.AddWithValue("$c", U(card.CreatedAt));
        cmd.Parameters.AddWithValue("$u", U(card.UpdatedAt));
        cmd.Parameters.AddWithValue("$lp", card.LastPlayedAt is { } lp ? U(lp) : DBNull.Value);
        cmd.Parameters.AddWithValue("$rev", card.Revision);
        cmd.Parameters.AddWithValue("$p", card.Profile.ToByteArray());
        cmd.Parameters.AddWithValue("$ud", card.User.ToByteArray());
        cmd.Parameters.AddWithValue("$lc", card.LoadCard.ToByteArray());
        cmd.Parameters.AddWithValue("$sr", card.SelectedRoomId is { } sr ? (long)sr : DBNull.Value);
        cmd.Parameters.AddWithValue("$sa", card.SelectedRoomAt is { } sa ? U(sa) : DBNull.Value);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    /// <summary>
    /// Import only (Migration/LegacyImport, Overwrite chosen by the operator for a card that is already here): replaces
    /// the card's game data with the imported data inside the import's transaction. The card keeps its row, uid and key.
    /// Not reachable from any web or admin card-edit route.
    /// </summary>
    internal static void Overwrite(SqliteConnection c, SqliteTransaction tx, long cardId, CardRecord card)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE cards SET pilot_id=$pilot, name=$name, origin=$origin, updated_at=$u, last_played_at=$lp, revision=revision+1,
                profile=$p, user_data=$ud, load_card=$lc WHERE card_id=$id
            """;
        cmd.Parameters.AddWithValue("$pilot", (long)card.PilotId);
        cmd.Parameters.AddWithValue("$name", card.Name);
        cmd.Parameters.AddWithValue("$origin", card.Origin);
        cmd.Parameters.AddWithValue("$u", U(card.UpdatedAt));
        cmd.Parameters.AddWithValue("$lp", card.LastPlayedAt is { } lp ? U(lp) : DBNull.Value);
        cmd.Parameters.AddWithValue("$p", card.Profile.ToByteArray());
        cmd.Parameters.AddWithValue("$ud", card.User.ToByteArray());
        cmd.Parameters.AddWithValue("$lc", card.LoadCard.ToByteArray());
        cmd.Parameters.AddWithValue("$id", cardId);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("The card to overwrite is gone.");
        card.CardId = cardId;
    }

    private void Write(SqliteConnection c, SqliteTransaction tx, CardRecord card, long expectedRevision)
    {
        card.SyncColumns();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE cards SET name=$name, updated_at=$u, last_played_at=$lp, revision=revision+1, profile=$p, user_data=$ud, load_card=$lc,
                selected_room_id=$sr, selected_room_at=$sa
            WHERE card_id=$id AND revision=$rev
            """;
        cmd.Parameters.AddWithValue("$name", card.Name);
        cmd.Parameters.AddWithValue("$u", U(Now));
        cmd.Parameters.AddWithValue("$lp", card.LastPlayedAt is { } lp ? U(lp) : DBNull.Value);
        cmd.Parameters.AddWithValue("$p", card.Profile.ToByteArray());
        cmd.Parameters.AddWithValue("$ud", card.User.ToByteArray());
        cmd.Parameters.AddWithValue("$lc", card.LoadCard.ToByteArray());
        cmd.Parameters.AddWithValue("$sr", card.SelectedRoomId is { } sr ? (long)sr : DBNull.Value);
        cmd.Parameters.AddWithValue("$sa", card.SelectedRoomAt is { } sa ? U(sa) : DBNull.Value);
        cmd.Parameters.AddWithValue("$id", card.CardId);
        cmd.Parameters.AddWithValue("$rev", expectedRevision);
        if (cmd.ExecuteNonQuery() != 1) throw new ConcurrencyException();
        card.Revision = expectedRevision + 1;
    }

    /// <summary>Loads, changes and saves one card atomically. The callback returns false to make no change.</summary>
    public CardRecord Update(long cardId, Func<CardRecord, bool> change)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var c = _db.Open();
            using var tx = c.BeginTransaction();
            var card = One(c, tx, "card_id = $i", ("$i", cardId)) ?? throw new KeyNotFoundException("No such card.");
            if (!change(card)) return card;
            try { Write(c, tx, card, card.Revision); tx.Commit(); Changed();
                try { NameSaved?.Invoke(card.Uid, card.Name); } catch (Exception) { }
                return card; }
            catch (ConcurrencyException) when (attempt < 3) { }
        }
    }

    /// <summary>
    /// Stores one result in the ledger and, when it is new, applies it to the card in the same transaction.
    /// The idempotency key is derived from the card and the exact bytes the cab sent, so a resend is a no-op.
    /// [2026-12-07] Like <see cref="Update"/>, a write that lost a race with another change to the card (or found the
    /// database busy) is tried again from the start, up to 3 more times; nothing of a failed try is kept, so the result
    /// still counts once. After the last try the error goes to the caller.
    /// </summary>
    public ResultOutcome RecordResult(long cardId, string cardUid, string kind, ReadOnlySpan<byte> payload, DateTimeOffset playedAt, int? mode, bool? win,
        string matchmaker, Func<CardRecord, bool>? apply)
    {
        var idem = IdempotencyKey(cardUid, kind, payload);
        var bytes = payload.ToArray();
        for (int attempt = 0; ; attempt++)
        {
            try { return RecordResultOnce(cardId, kind, idem, bytes, playedAt, mode, win, matchmaker, apply); }
            catch (Exception ex) when (IsRetryable(ex) && attempt < 3) { Thread.Sleep(15 * (attempt + 1)); }
        }
    }

    /// <summary>A lost revision race, or SQLite busy/locked: worth trying again.</summary>
    public static bool IsRetryable(Exception ex) =>
        ex is ConcurrencyException || ex is SqliteException { SqliteErrorCode: 5 or 6 };

    private ResultOutcome RecordResultOnce(long cardId, string kind, string idem, byte[] bytes, DateTimeOffset playedAt, int? mode, bool? win,
        string matchmaker, Func<CardRecord, bool>? apply)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO results(card_id, kind, idem_key, played_at, mode, win, matchmaker, applied, payload, received_at)
                VALUES($c, $k, $i, $p, $m, $w, $mm, $a, $b, $r) ON CONFLICT(idem_key) DO NOTHING
                """;
            cmd.Parameters.AddWithValue("$c", cardId);
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$i", idem);
            cmd.Parameters.AddWithValue("$p", U(playedAt));
            cmd.Parameters.AddWithValue("$m", mode is { } m ? m : DBNull.Value);
            cmd.Parameters.AddWithValue("$w", win is { } w ? (w ? 1 : 0) : DBNull.Value);
            cmd.Parameters.AddWithValue("$mm", matchmaker);
            cmd.Parameters.AddWithValue("$a", apply is null ? 0 : 1);
            cmd.Parameters.AddWithValue("$b", bytes);
            cmd.Parameters.AddWithValue("$r", U(Now));
            if (cmd.ExecuteNonQuery() == 0) return ResultOutcome.Duplicate;
        }
        if (apply is null) { tx.Commit(); return ResultOutcome.StoredOnly; }
        var card = One(c, tx, "card_id = $i", ("$i", cardId)) ?? throw new KeyNotFoundException("No such card.");
        // [2026-11-25 class-rank] class progression state lives in meta (no schema change, so older builds still open the db)
        var progressKey = ClassProgression.MetaKey(cardId);
        card.ClassProgress = MetaIn(c, tx, progressKey);
        var progressBefore = card.ClassProgress;
        var wrote = apply(card);
        if (wrote) Write(c, tx, card, card.Revision);
        if (wrote && card.ClassProgress is { } progress && progress != progressBefore) MetaIn(c, tx, progressKey, progress);
        tx.Commit();
        if (wrote) Changed();
        return ResultOutcome.Applied;
    }

    /// <summary>
    /// [2026-12-08] A one-time data fix that is all or nothing: in ONE transaction, when <paramref name="markerKey"/> is not
    /// in the meta table yet, runs each change on its card and then writes the marker, so a crash half way leaves nothing
    /// changed and no marker, and a finished fix can never run again. Returns the number of cards that changed, or -1 when
    /// the marker was already set. Card ids, pilot ids, keys and the result ledger are never touched.
    /// </summary>
    internal int ApplyOnce(string markerKey, IReadOnlyDictionary<long, Func<CardRecord, bool>> changes, Func<int, string> markerValue)
    {
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        if (MetaIn(c, tx, markerKey) is not null) return -1;
        int changed = 0;
        foreach (var (id, change) in changes)
        {
            var card = One(c, tx, "card_id = $i", ("$i", id));
            if (card is null || !change(card)) continue;
            Write(c, tx, card, card.Revision);
            changed++;
        }
        MetaIn(c, tx, markerKey, markerValue(changed));
        tx.Commit();
        if (changed > 0) Changed();
        return changed;
    }

    private static string? MetaIn(SqliteConnection c, SqliteTransaction tx, string key)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    private static void MetaIn(SqliteConnection c, SqliteTransaction tx, string key, string value)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>[2026-11-25 class-rank] A card's class progression state (null = none yet). Read-only.</summary>
    public string? ClassProgressOf(long cardId) => _db.GetMeta(ClassProgression.MetaKey(cardId));

    /// <summary>
    /// Bound to the card's uid (the same on every server), the kind and the exact bytes, so a result that was already
    /// counted on another card server and then imported here is still recognised as a duplicate.
    /// </summary>
    public static string IdempotencyKey(string cardUid, string kind, ReadOnlySpan<byte> payload)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        h.AppendData(System.Text.Encoding.UTF8.GetBytes($"exvs2-result-v1|{cardUid}|{kind}|"));
        h.AppendData(payload);
        return Convert.ToHexString(h.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>Applies result rows that were only ledgered (applied=0), once, in the same transaction as the card
    /// write. Used when a later build learns how to apply a kind that an earlier build only stored.</summary>
    public int ReplayUnapplied(Func<CardRecord, string, byte[], DateTimeOffset, bool> apply)
    {
        using var c = _db.Open();
        var ids = new List<(long ResultId, long CardId, string Kind, byte[] Payload, long Played)>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT result_id, card_id, kind, payload, played_at FROM results WHERE applied = 0 AND kind IN ('vsc','vst','vsm-to','practice','stage') ORDER BY played_at, result_id";
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add((r.GetInt64(0), r.GetInt64(1), r.GetString(2), (byte[])r[3], r.GetInt64(4)));
        }
        int n = 0;
        foreach (var row in ids)
        {
            using var tx = c.BeginTransaction();
            var card = One(c, tx, "card_id = $i", ("$i", row.CardId));
            if (card is null) { tx.Dispose(); continue; }
            bool changed = false;
            try { changed = apply(card, row.Kind, row.Payload, T(row.Played)); }
            catch { tx.Dispose(); continue; }
            if (changed) Write(c, tx, card, card.Revision);
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE results SET applied = 1 WHERE result_id = $i AND applied = 0";
                cmd.Parameters.AddWithValue("$i", row.ResultId);
                if (cmd.ExecuteNonQuery() == 1) n++;
            }
            tx.Commit();
            if (changed) Changed();
        }
        return n;
    }

    public int ResultCount(long cardId)

    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM results WHERE card_id=$c AND kind <> '" + BadgeReportKind + "'";
        cmd.Parameters.AddWithValue("$c", cardId);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public sealed record ResultRow(long ResultId, string Kind, DateTimeOffset PlayedAt, int? Mode, bool? Win, string Matchmaker, bool Applied);

    public IReadOnlyList<ResultRow> Results(long cardId, int limit)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT result_id, kind, played_at, mode, win, matchmaker, applied FROM results WHERE card_id=$c AND kind <> '" + BadgeReportKind + "' ORDER BY played_at DESC, result_id DESC LIMIT $l";
        cmd.Parameters.AddWithValue("$c", cardId);
        cmd.Parameters.AddWithValue("$l", Math.Clamp(limit, 1, 500));
        using var r = cmd.ExecuteReader();
        var list = new List<ResultRow>();
        while (r.Read())
            list.Add(new ResultRow(r.GetInt64(0), r.GetString(1), T(r.GetInt64(2)), r.IsDBNull(3) ? null : r.GetInt32(3),
                r.IsDBNull(4) ? null : r.GetInt32(4) == 1, r.GetString(5), r.GetInt32(6) == 1));
        return list;
    }

    // ------------------------------------------------------------------ sessions (cab card sessions, not owner API)

    public string OpenSession(long? cardId, byte[]? pendingKey, string pcb, TimeSpan ttl)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var now = Now;
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM card_sessions WHERE expires_at <= $n";
            del.Parameters.AddWithValue("$n", U(now));
            del.ExecuteNonQuery();
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO card_sessions(session_id, card_id, pending_key, pcb, created_at, expires_at) VALUES($s, $c, $k, $p, $n, $e)";
            cmd.Parameters.AddWithValue("$s", id);
            cmd.Parameters.AddWithValue("$c", cardId is { } ci ? ci : DBNull.Value);
            cmd.Parameters.AddWithValue("$k", pendingKey is { } pk ? pk : DBNull.Value);
            cmd.Parameters.AddWithValue("$p", pcb);
            cmd.Parameters.AddWithValue("$n", U(now));
            cmd.Parameters.AddWithValue("$e", U(now + ttl));
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return id;
    }

    /// <summary>
    /// The open session for this id. [2026-12-05] The id is trimmed and compared in lower case (ids are lower-case hex), so a cab
    /// that sends it with stray spaces or upper-case letters still finds its session.
    /// </summary>
    public SessionInfo? GetSession(string? sessionId)
    {
        var id = NormalizeSessionId(sessionId);
        if (id is null) return null;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT session_id, card_id, pending_key, pcb, expires_at FROM card_sessions WHERE session_id=$s AND expires_at > $n";
        cmd.Parameters.AddWithValue("$s", id);
        cmd.Parameters.AddWithValue("$n", U(Now));
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new SessionInfo(r.GetString(0), r.IsDBNull(1) ? null : r.GetInt64(1), r.IsDBNull(2) ? null : (byte[])r[2], r.GetString(3), T(r.GetInt64(4)));
    }

    /// <summary>Trimmed, lower-case session id, or null when it is empty or too long to be one of ours.</summary>
    internal static string? NormalizeSessionId(string? sessionId)
    {
        var id = (sessionId ?? "").Trim();
        return id.Length is 0 or > 64 ? null : id.ToLowerInvariant();
    }

    /// <summary>
    /// [2026-12-05] The still-open session this cab (redacted PCB tag) holds for a new card with exactly this key, if any. A repeat
    /// card read of the same card then keeps the session the create-card screen is waiting on.
    /// </summary>
    public SessionInfo? FindPendingSession(string pcb, byte[] key)
    {
        if (string.IsNullOrEmpty(pcb) || key is not { Length: > 0 }) return null;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT session_id, card_id, pending_key, pcb, expires_at FROM card_sessions WHERE pcb=$p AND pending_key IS NOT NULL AND expires_at > $n ORDER BY created_at DESC";
        cmd.Parameters.AddWithValue("$p", pcb);
        cmd.Parameters.AddWithValue("$n", U(Now));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var k = (byte[])r[2];
            if (k.AsSpan().SequenceEqual(key))
                return new SessionInfo(r.GetString(0), r.IsDBNull(1) ? null : r.GetInt64(1), k, r.GetString(3), T(r.GetInt64(4)));
        }
        return null;
    }

    /// <summary>True when this cab holds any open session still waiting for its card to be registered.</summary>
    public bool HasPendingSession(string pcb)
    {
        if (string.IsNullOrEmpty(pcb)) return false;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM card_sessions WHERE pcb=$p AND pending_key IS NOT NULL AND expires_at > $n LIMIT 1";
        cmd.Parameters.AddWithValue("$p", pcb);
        cmd.Parameters.AddWithValue("$n", U(Now));
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>Keeps one session open a full time limit longer.</summary>
    public void ExtendSession(string sessionId, TimeSpan ttl)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE card_sessions SET expires_at=$e WHERE session_id=$s";
        cmd.Parameters.AddWithValue("$e", U(Now + ttl));
        cmd.Parameters.AddWithValue("$s", sessionId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Ends every open session on this cab except one (the one being kept).</summary>
    public int EndSessionsByPcbExcept(string pcb, string keepSessionId)
    {
        if (string.IsNullOrEmpty(pcb)) return 0;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM card_sessions WHERE pcb=$p AND session_id<>$s";
        cmd.Parameters.AddWithValue("$p", pcb);
        cmd.Parameters.AddWithValue("$s", keepSessionId);
        return cmd.ExecuteNonQuery();
    }

    public void BindSession(string sessionId, long cardId, TimeSpan ttl)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE card_sessions SET card_id=$c, pending_key=NULL, expires_at=$e WHERE session_id=$s";
        cmd.Parameters.AddWithValue("$c", cardId);
        cmd.Parameters.AddWithValue("$e", U(Now + ttl));
        cmd.Parameters.AddWithValue("$s", sessionId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// [2026-12-10] Sliding expiry: an open session that belongs to a card (not a pending one) lives <paramref name="ttl"/> from this
    /// use. Only ever moves the expiry later, never revives a session that already expired, never binds or changes a card, and
    /// never extends a session that is still waiting to be registered. Returns true when the session was open and bound.
    /// </summary>
    public bool RenewSession(string? sessionId, TimeSpan ttl)
    {
        if (string.IsNullOrEmpty(sessionId) || sessionId.Length > 64) return false;
        var now = Now;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE card_sessions SET expires_at=MAX(expires_at, $e) WHERE session_id=$s AND card_id IS NOT NULL AND expires_at > $n";
        cmd.Parameters.AddWithValue("$e", U(now + ttl));
        cmd.Parameters.AddWithValue("$s", sessionId);
        cmd.Parameters.AddWithValue("$n", U(now));
        return cmd.ExecuteNonQuery() > 0;
    }

    /// <summary>The cabinet (redacted tag) currently holding this card, if any session is open on another cabinet.</summary>
    public string? ActiveCabinet(long cardId)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT pcb FROM card_sessions WHERE card_id=$c AND expires_at > $n ORDER BY created_at DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$c", cardId);
        cmd.Parameters.AddWithValue("$n", U(Now));
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>Ends every open session of a card (operator/owner "unlock", or the card was used again on the same cab).</summary>
    public int EndSessions(long cardId)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM card_sessions WHERE card_id=$c";
        cmd.Parameters.AddWithValue("$c", cardId);
        return cmd.ExecuteNonQuery();
    }

    // ---- [2026-12-13 badge after charge] sessions ended by the end-of-play charge, remembered for a short time ----
    // The cab sends the end-of-play charge (SaveCharge, which ends this cab's card session) and right after it the play
    // report (SaveUserPlayResearchData) with the badge the game decided on, for the session that just ended. Remembering
    // which card an ended session belonged to lets that report still reach its card. Only the badge report reads this;
    // card_sessions and every "in use" / active-session check are unchanged. In memory only: the report follows the
    // charge within a second, so a restart in between loses nothing that matters.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long CardId, DateTimeOffset Until)> _endedSessions = new(StringComparer.Ordinal);

    /// <summary>How long a session ended by the charge is remembered for the play report.</summary>
    public static readonly TimeSpan EndedSessionGrace = TimeSpan.FromMinutes(2);

    /// <summary>Ends every open session on this cabinet, as <see cref="EndSessionsByPcb"/>, and remembers for
    /// <paramref name="grace"/> which card each ended session belonged to (<see cref="GetEndedSession"/>).</summary>
    public int EndSessionsByPcbRemembering(string pcb, TimeSpan grace)
    {
        if (string.IsNullOrEmpty(pcb)) return 0;
        using var c = _db.Open();
        using var tx = c.BeginTransaction();
        var now = Now;
        using (var sel = c.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT session_id, card_id FROM card_sessions WHERE pcb=$p AND card_id IS NOT NULL";
            sel.Parameters.AddWithValue("$p", pcb);
            using var r = sel.ExecuteReader();
            while (r.Read()) _endedSessions[r.GetString(0)] = (r.GetInt64(1), now + grace);
        }
        int n;
        using (var del = c.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM card_sessions WHERE pcb=$p";
            del.Parameters.AddWithValue("$p", pcb);
            n = del.ExecuteNonQuery();
        }
        tx.Commit();
        foreach (var kv in _endedSessions)
            if (kv.Value.Until <= now) _endedSessions.TryRemove(kv.Key, out _);
        return n;
    }

    /// <summary>The card a session ended by the charge belonged to, while it is still remembered; otherwise null.</summary>
    public long? GetEndedSession(string? sessionId)
    {
        var id = NormalizeSessionId(sessionId);
        if (id is null || !_endedSessions.TryGetValue(id, out var e)) return null;
        if (e.Until <= Now) { _endedSessions.TryRemove(id, out _); return null; }
        return e.CardId;
    }

    /// <summary>An open cab session (pcb is the redacted cabinet tag, never the raw serial).</summary>
    public sealed record OpenSessionRow(long? CardId, string Pcb);

    /// <summary>Every session that has not expired. pcb values are redacted tags.</summary>
    public IReadOnlyList<OpenSessionRow> OpenSessions()
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT card_id, pcb FROM card_sessions WHERE expires_at > $n";
        cmd.Parameters.AddWithValue("$n", U(Now));
        using var r = cmd.ExecuteReader();
        var list = new List<OpenSessionRow>();
        while (r.Read()) list.Add(new OpenSessionRow(r.IsDBNull(0) ? null : r.GetInt64(0), r.GetString(1)));
        return list;
    }

    /// <summary>Ends every open session on this cabinet (redacted pcb tag).</summary>
    public int EndSessionsByPcb(string pcb)
    {
        if (string.IsNullOrEmpty(pcb)) return 0;
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM card_sessions WHERE pcb=$p";
        cmd.Parameters.AddWithValue("$p", pcb);
        return cmd.ExecuteNonQuery();
    }

    // ------------------------------------------------------------------ lists for the operator (masked)

    public (IReadOnlyList<CardSummary> Items, int Total) List(string? search, int page, int pageSize)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 200);
        using var c = _db.Open();
        string where = string.IsNullOrWhiteSpace(search) ? "1=1" : "name LIKE $q ESCAPE '\\'";
        using var count = c.CreateCommand();
        count.CommandText = $"SELECT COUNT(*) FROM cards WHERE {where}";
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT {Cols}, EXISTS(SELECT 1 FROM card_sessions s WHERE s.card_id = cards.card_id AND s.expires_at > $n)
            FROM cards WHERE {where} ORDER BY COALESCE(last_played_at, created_at) DESC, card_id LIMIT $l OFFSET $o
            """;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var q = "%" + search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            count.Parameters.AddWithValue("$q", q);
            cmd.Parameters.AddWithValue("$q", q);
        }
        cmd.Parameters.AddWithValue("$n", U(Now));
        cmd.Parameters.AddWithValue("$l", pageSize);
        cmd.Parameters.AddWithValue("$o", (page - 1) * pageSize);
        int total = Convert.ToInt32(count.ExecuteScalar());
        var list = new List<CardSummary>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var card = Read(r);
            list.Add(Summary(card, r.GetInt64(15) == 1));
        }
        return (list, total);
    }

    public CardSummary Summary(CardRecord card, bool? inUse = null) => new(
        card.CardId, card.Name, card.Uid[..6], card.PilotId, inUse ?? ActiveCabinet(card.CardId) is not null, card.LastPlayedAt, card.Origin,
        card.Profile.TotalWin, card.Profile.TotalLose);

    // ---- [2026-11-25 server package] leaderboard keys kept from another card server (Database migration 5) ----
    private (long Version, Dictionary<long, string> Keys)? _boardKeys;
    private (long Version, Dictionary<long, bool> Hidden)? _boardHidden;

    /// <summary>Board name choices kept from the card server a card came from (card id → hidden). A card not listed
    /// follows its own "show player level" setting.</summary>
    public IReadOnlyDictionary<long, bool> BoardHidden()
    {
        var v = Version(_db.Path);
        if (_boardHidden is { } bh && bh.Version == v) return bh.Hidden;
        var map = new Dictionary<long, bool>();
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT card_id, board_hidden FROM card_board_keys WHERE board_hidden IS NOT NULL";
        using (var r = cmd.ExecuteReader())
            while (r.Read()) map[r.GetInt64(0)] = r.GetInt64(1) != 0;
        _boardHidden = (v, map);
        return map;
    }

    /// <summary>Set (or with null clear) the kept board name choice of a card that has a kept board key.</summary>
    public static void SetBoardHidden(SqliteConnection c, SqliteTransaction? tx, long cardId, bool? hidden)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE card_board_keys SET board_hidden = $h WHERE card_id = $c";
        cmd.Parameters.AddWithValue("$c", cardId);
        cmd.Parameters.AddWithValue("$h", hidden is null ? DBNull.Value : hidden.Value ? 1L : 0L);
        if (cmd.ExecuteNonQuery() > 0) Changed(c);
    }

    /// <summary>The owner changed the card's own "show player level" setting: from now on it decides the boards too.</summary>
    public void ClearBoardHidden(long cardId)
    {
        using var c = _db.Open();
        SetBoardHidden(c, null, cardId, null);
    }

    /// <summary>True when <paramref name="key"/> is 32 lowercase hex digits (the form every board key has).</summary>
    public static bool IsBoardKey(string? key) =>
        key is { Length: 32 } && key.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>The board key a card keeps from the card server it came from, or null (then its own CardKeys key is used).</summary>
    public string? BoardKeyOf(long cardId) => BoardKeys().GetValueOrDefault(cardId);

    /// <summary>Every kept board key (card id → key). Cached until the next card change in this process.</summary>
    public IReadOnlyDictionary<long, string> BoardKeys()
    {
        var v = Version(_db.Path);
        if (_boardKeys is { } bk && bk.Version == v) return bk.Keys;
        var map = new Dictionary<long, string>();
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT card_id, board_key FROM card_board_keys";
        using (var r = cmd.ExecuteReader())
            while (r.Read()) map[r.GetInt64(0)] = r.GetString(1);
        _boardKeys = (v, map);
        return map;
    }

    /// <summary>Keep <paramref name="key"/> as this card's board key (an import from another card server). An existing
    /// kept key is never replaced by a different one: returns false and leaves it.</summary>
    public static bool SetBoardKey(SqliteConnection c, SqliteTransaction? tx, long cardId, string key, string source, DateTimeOffset now)
    {
        if (!IsBoardKey(key)) throw new ArgumentException("board key must be 32 lowercase hex digits", nameof(key));
        using (var q = c.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT board_key FROM card_board_keys WHERE card_id = $c";
            q.Parameters.AddWithValue("$c", cardId);
            if (q.ExecuteScalar() is string existing) return existing == key;
        }
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO card_board_keys(card_id, board_key, source, created_at) VALUES($c, $k, $s, $t)";
        cmd.Parameters.AddWithValue("$c", cardId);
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$s", source);
        cmd.Parameters.AddWithValue("$t", now.ToUnixTimeSeconds());
        try { cmd.ExecuteNonQuery(); }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19) { return false; }
        Changed(c);
        return true;
    }

    // ---- [2026-12-07] top-class point rank (PreLoadCard top_point_rank_solo/team) ----
    private (long Version, Dictionary<long, (uint Solo, uint Team)> Ranks)? _topRanks;
    /// <summary>The highest class whose cards get a point rank.</summary>
    public const uint TopClass = 4;
    /// <summary>Ranks shown to the game only up to this place.</summary>
    public const uint TopRankLimit = 1000;

    /// <summary>Each top-class card's place on this server by rate (dense: equal rates share a place), solo and team; 0 =
    /// not in the top class or past <see cref="TopRankLimit"/>. Like the previous card server. Cached until the next card change.</summary>
    public (uint Solo, uint Team) TopClassRank(long cardId)
    {
        var v = Version(_db.Path);
        if (_topRanks is not { } tr || tr.Version != v)
        {
            var solo = new List<(long Id, float Rate)>();
            var team = new List<(long Id, float Rate)>();
            using (var c = _db.Open())
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT card_id, profile FROM cards";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    Response.Types.PreLoadCard.Types.LoadPlayer p;
                    try { p = Response.Types.PreLoadCard.Types.LoadPlayer.Parser.ParseFrom((byte[])r[1]); }
                    catch (Google.Protobuf.InvalidProtocolBufferException) { continue; }
                    if (p.ClassIdSolo == TopClass) solo.Add((r.GetInt64(0), p.RateSolo));
                    if (p.ClassIdTeam == TopClass) team.Add((r.GetInt64(0), p.RateTeam));
                }
            }
            var map = new Dictionary<long, (uint Solo, uint Team)>();
            foreach (var (id, rank) in Dense(solo)) map[id] = (rank, 0);
            foreach (var (id, rank) in Dense(team)) map[id] = (map.GetValueOrDefault(id).Solo, rank);
            _topRanks = tr = (v, map);
        }
        return tr.Ranks.GetValueOrDefault(cardId);

        static IEnumerable<(long, uint)> Dense(List<(long Id, float Rate)> list)
        {
            uint rank = 0; float? last = null;
            foreach (var e in list.OrderByDescending(x => x.Rate).ThenBy(x => x.Id))
            {
                if (last != e.Rate) { rank++; last = e.Rate; }
                if (rank > TopRankLimit) yield break;
                yield return (e.Id, rank);
            }
        }
    }

    /// <summary>The card's key on the matchmakers' boards: the kept one, else the one derived from its card key.</summary>
    public string? LeaderboardKeyOf(CardRecord card) =>
        BoardKeyOf(card.CardId) ?? (card.Key is { Length: 32 } ? CardKeys.FromKey(card.Key).LeaderboardKey : null);

    public int CardCount()
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM cards";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // ------------------------------------------------------------------ cabinets

    public void TouchCabinet(string pcbTag, int pcbType, bool boot)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO cabinets(pcb, pcb_type, first_seen, last_seen, boots) VALUES($p, $t, $n, $n, $b)
            ON CONFLICT(pcb) DO UPDATE SET last_seen = excluded.last_seen, pcb_type = excluded.pcb_type, boots = boots + excluded.boots
            """;
        cmd.Parameters.AddWithValue("$p", pcbTag);
        cmd.Parameters.AddWithValue("$t", pcbType);
        cmd.Parameters.AddWithValue("$n", U(Now));
        cmd.Parameters.AddWithValue("$b", boot ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    public sealed record CabinetRow(string Pcb, int PcbType, DateTimeOffset FirstSeen, DateTimeOffset LastSeen, int Boots);

    public IReadOnlyList<CabinetRow> Cabinets()
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT pcb, pcb_type, first_seen, last_seen, boots FROM cabinets ORDER BY last_seen DESC LIMIT 200";
        using var r = cmd.ExecuteReader();
        var list = new List<CabinetRow>();
        while (r.Read()) list.Add(new CabinetRow(r.GetString(0), r.GetInt32(1), T(r.GetInt64(2)), T(r.GetInt64(3)), r.GetInt32(4)));
        return list;
    }

    // ------------------------------------------------------------------ audit

    public void Audit(string actor, string action, long? cardId, string detail)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO audit(at, actor, action, card_id, detail) VALUES($a, $ac, $act, $c, $d)";
        cmd.Parameters.AddWithValue("$a", U(Now));
        cmd.Parameters.AddWithValue("$ac", actor);
        cmd.Parameters.AddWithValue("$act", action);
        cmd.Parameters.AddWithValue("$c", cardId is { } id ? id : DBNull.Value);
        cmd.Parameters.AddWithValue("$d", detail);
        cmd.ExecuteNonQuery();
    }

    public sealed record AuditRow(long Id, DateTimeOffset At, string Actor, string Action, long? CardId, string Detail);

    public IReadOnlyList<AuditRow> AuditLog(long? cardId, int limit)
    {
        using var c = _db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT audit_id, at, actor, action, card_id, detail FROM audit " + (cardId is null ? "" : "WHERE card_id=$c ") + "ORDER BY audit_id DESC LIMIT $l";
        if (cardId is { } id) cmd.Parameters.AddWithValue("$c", id);
        cmd.Parameters.AddWithValue("$l", Math.Clamp(limit, 1, 500));
        using var r = cmd.ExecuteReader();
        var list = new List<AuditRow>();
        while (r.Read()) list.Add(new AuditRow(r.GetInt64(0), T(r.GetInt64(1)), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetInt64(4), r.GetString(5)));
        return list;
    }
}

public sealed class ConcurrencyException : Exception
{
    public ConcurrencyException() : base("The card changed while it was being saved.") { }
}
