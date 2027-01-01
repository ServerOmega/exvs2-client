using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Core.Storage;

/// <summary>
/// SQLite database in the data directory. Schema changes are numbered migrations in this file, applied in order on
/// startup inside one transaction each, tracked with PRAGMA user_version. An older data directory moves forward; a
/// newer one (written by a later build) is refused instead of being damaged.
/// </summary>
public sealed class Database
{
    public const string FileName = "cardserver.db";

    private readonly string _connectionString;

    public Database(string path)
    {
        Path = path;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private, Pooling = true,
        }.ToString();
    }

    public string Path { get; }

    public SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        cmd.ExecuteNonQuery();
        return c;
    }

    /// <summary>Migrations, in order. Never edit one that has shipped: add a new one.</summary>
    internal static readonly string[] Migrations =
    {
        // 1: cards, sessions, result ledger, cabinets, audit, meta.
        """
        CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE cards (
            card_id        INTEGER PRIMARY KEY AUTOINCREMENT,
            card_uid       TEXT NOT NULL UNIQUE,
            card_key       BLOB NOT NULL,
            pilot_id       INTEGER NOT NULL UNIQUE,
            name           TEXT NOT NULL,
            origin         TEXT NOT NULL,
            created_at     INTEGER NOT NULL,
            updated_at     INTEGER NOT NULL,
            last_played_at INTEGER,
            revision       INTEGER NOT NULL DEFAULT 1,
            profile        BLOB NOT NULL,
            user_data      BLOB NOT NULL,
            load_card      BLOB NOT NULL,
            selected_room_id INTEGER,
            selected_room_at INTEGER
        );
        CREATE TABLE card_sessions (
            session_id   TEXT PRIMARY KEY,
            card_id      INTEGER REFERENCES cards(card_id) ON DELETE CASCADE,
            pending_key  BLOB,
            pcb          TEXT NOT NULL,
            created_at   INTEGER NOT NULL,
            expires_at   INTEGER NOT NULL
        );
        CREATE INDEX card_sessions_card ON card_sessions(card_id);
        CREATE TABLE results (
            result_id    INTEGER PRIMARY KEY AUTOINCREMENT,
            card_id      INTEGER NOT NULL REFERENCES cards(card_id) ON DELETE CASCADE,
            kind         TEXT NOT NULL,
            idem_key     TEXT NOT NULL UNIQUE,
            played_at    INTEGER NOT NULL,
            mode         INTEGER,
            win          INTEGER,
            matchmaker   TEXT NOT NULL,
            applied      INTEGER NOT NULL,
            payload      BLOB NOT NULL,
            received_at  INTEGER NOT NULL
        );
        CREATE INDEX results_card ON results(card_id, played_at);
        CREATE TABLE cabinets (
            pcb          TEXT PRIMARY KEY,
            pcb_type     INTEGER NOT NULL,
            first_seen   INTEGER NOT NULL,
            last_seen    INTEGER NOT NULL,
            boots        INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE audit (
            audit_id INTEGER PRIMARY KEY AUTOINCREMENT,
            at       INTEGER NOT NULL,
            actor    TEXT NOT NULL,
            action   TEXT NOT NULL,
            card_id  INTEGER,
            detail   TEXT NOT NULL
        );
        CREATE INDEX audit_card ON audit(card_id, at);
        """,
        // 2: cards imported from the previous card server's database (docs/LEGACY-IMPORT.md). One row per imported card:
        // where it came from (so a re-run never imports it twice) and the old data that has no field here yet.
        """
        CREATE TABLE legacy_cards (
            card_id          INTEGER PRIMARY KEY REFERENCES cards(card_id) ON DELETE CASCADE,
            source_server_id INTEGER NOT NULL,
            source_card_id   INTEGER NOT NULL,
            source_pilot_id  INTEGER NOT NULL,
            imported_at      INTEGER NOT NULL,
            extra            TEXT NOT NULL,
            UNIQUE(source_server_id, source_card_id)
        );
        """,
        // 3: [2026-11-19] keyed hash of each card's access code, for access-code-only sign-in (Security/AccessCodeIndex).
        // Not unique: two cards may share a code, and sign-in refuses that case.
        """
        CREATE TABLE card_access (
            card_id     INTEGER PRIMARY KEY REFERENCES cards(card_id) ON DELETE CASCADE,
            access_hash TEXT NOT NULL
        );
        CREATE INDEX card_access_hash ON card_access(access_hash);
        """,
        // 4: CPU triad partner and triad course scores (no dedicated IB LoadCard field).
        """
        CREATE TABLE card_play_data (
            card_id    INTEGER PRIMARY KEY REFERENCES cards(card_id) ON DELETE CASCADE,
            triad      TEXT NOT NULL,
            updated_at INTEGER NOT NULL
        );
        """,
        // 5: [2026-11-25 server package] a card's leaderboard key kept from the card server it came from (the old card
        // server keyed board rows with its own salted hash of the local card id). With a row here the card keeps that
        // key on the matchmakers' boards, so moving a card server's cards here never makes a second board row.
        """
        CREATE TABLE card_board_keys (
            card_id    INTEGER PRIMARY KEY REFERENCES cards(card_id) ON DELETE CASCADE,
            board_key  TEXT NOT NULL,
            source     TEXT NOT NULL,
            created_at INTEGER NOT NULL,
            -- the name-on-the-boards choice made on that card server (1 hidden, 0 shown); NULL = follow the card's
            -- own "show player level" setting. Cleared when the owner changes that setting here.
            board_hidden INTEGER
        );
        """,
        // 6: a card that an import put on a new identity also signs in with the access code it had before (keyed hash, like
        // card_access). Several rows per card; the same hash may sit on two cards, and sign-in then refuses it as shared.
        """
        CREATE TABLE card_access_linked (
            card_id     INTEGER NOT NULL REFERENCES cards(card_id) ON DELETE CASCADE,
            access_hash TEXT NOT NULL,
            PRIMARY KEY (card_id, access_hash)
        );
        CREATE INDEX card_access_linked_hash ON card_access_linked(access_hash);
        """,
        // 7: Route Battle sortie-option balance and the on/off choice. The game schema has no field for either
        // (game_server_nue.proto, revision 141). The CPU partner suit, burst and the three option slots live on LoadCard.
        """
        CREATE TABLE card_route_battle (
            card_id          INTEGER PRIMARY KEY REFERENCES cards(card_id) ON DELETE CASCADE,
            points           INTEGER NOT NULL,
            options_enabled  INTEGER NOT NULL,
            updated_at       INTEGER NOT NULL
        );
        """,
        // 8: one leaderboard key belongs to one card. Older duplicates keep the lowest card_id.
        """
        DELETE FROM card_board_keys WHERE card_id NOT IN (
            SELECT MIN(card_id) FROM card_board_keys GROUP BY board_key
        );
        CREATE UNIQUE INDEX IF NOT EXISTS card_board_keys_key ON card_board_keys(board_key);
        """,
    };

    public static int LatestVersion => Migrations.Length;

    /// <summary>Creates or upgrades the schema. Returns (from, to).</summary>
    public (int From, int To) Migrate()
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!);
        using var c = Open();
        using (var wal = c.CreateCommand()) { wal.CommandText = "PRAGMA journal_mode = WAL;"; wal.ExecuteNonQuery(); }
        int from = UserVersion(c);
        if (from > LatestVersion)
            throw new InvalidOperationException($"The database was written by a newer build (schema {from}, this build knows {LatestVersion}). Use that build or restore a backup.");
        for (int v = from; v < LatestVersion; v++)
        {
            using var tx = c.BeginTransaction();
            using (var cmd = c.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = Migrations[v] + $"\nPRAGMA user_version = {v + 1};";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        using (var idx = c.CreateCommand()) { idx.CommandText = string.Join("\n", Indexes); idx.ExecuteNonQuery(); }
        return (from, LatestVersion);
    }

    /// <summary>
    /// [2026-12-06 perf] Extra indexes for lookups on hot paths, created when missing. They are not a numbered migration on
    /// purpose: an index changes no data, and keeping user_version where it is means a Client that goes back to an older
    /// build still opens the database (older builds simply don't use the index). Only CREATE INDEX IF NOT EXISTS here.
    /// </summary>
    internal static readonly string[] Indexes =
    {
        // A match's rows from every card (MatchNetStore.Siblings: the Current room after a match and a match history row's
        // summary) looked through the whole results table, payloads included, on every ask.
        "CREATE INDEX IF NOT EXISTS results_kind_played ON results(kind, played_at);",
    };

    public static int UserVersion(SqliteConnection c)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>Consistent online copy of the database (SQLite backup API), safe while the server runs.</summary>
    public void BackupTo(string destination)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(destination))!);
        using var src = Open();
        using var dst = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = destination, Pooling = false }.ToString());
        dst.Open();
        src.BackupDatabase(dst);
    }

    public string? GetMeta(string key)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key = $k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetMeta(string key, string value)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "INSERT INTO meta(key, value) VALUES($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value";
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }
}
