using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Storage;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Core.Migration;

/// <summary>
/// "Import from old card server" for the web UI's first-run setup and operator settings (docs/OLD-DB-IMPORT.md).
/// <list type="number">
/// <item>Locate: the operator gives the old database file or the old server's folder.</item>
/// <item>Copy: the file (and its -wal, if any) is copied byte for byte, opened for reading with full sharing, into a
/// private temp folder. Nothing ever opens the original with SQLite, so it is never locked or written; its SHA-256 is
/// compared before and after. A -wal in the COPY is folded into the copy, never into the original.</item>
/// <item>Preview: the real import runs against this server's database inside a transaction that is undone.</item>
/// <item>Import: this server's database is backed up first (data/backups/before-import-*.db), then the import commits.</item>
/// <item>Undo: the last import's backup is restored (and the state just before the undo is backed up too).</item>
/// </list>
/// Two source formats: the previous card server's database (LegacyImport; docs/LEGACY-IMPORT.md) and a cardserver.db
/// from an earlier build of this server (copied card by card through CardExchange). Outputs never contain access codes,
/// chip ids, card numbers, pilot ids, serials or addresses.
/// </summary>
public sealed partial class OldDbImport
{
    public const string BackupPrefix = "before-import-";
    public const string UndoBackupPrefix = "before-undo-";
    private const string MetaBackup = "import.last_backup";
    private const string MetaAt = "import.last_at";
    private const string MetaSummary = "import.last_summary";

    private readonly CardStore _store;
    private readonly string _backupDir;
    private readonly Action<string, string> _log;
    private static readonly object _gate = new();

    /// <param name="log">(level "info"/"warn", text). Text is already masked.</param>
    /// <summary>[2026-12-02 item 3] When set, every card from an old server is imported onto a NEW card identity
    /// (see <see cref="LegacyImportOptions.FreshIdentity"/>). The Client sets this with its saved-card list.</summary>
    public FreshCards? Fresh { get; init; }
    public sealed record FreshCards(Func<string, string, bool>? Taken, Action<string, string, string> Save, uint PilotIdMin, uint PilotIdMax, Action<string, string>? Linked = null);

    public OldDbImport(CardStore store, string backupDir, Action<string, string>? log = null)
    {
        _store = store;
        _backupDir = backupDir;
        _log = log ?? ((_, _) => { });
    }

    public enum SourceKind { OldServer, ThisServer }

    public sealed class Request
    {
        public string? Path { get; set; }
        public int? ServerId { get; set; }
        public string? OldConfig { get; set; }
        public bool Overwrite { get; set; }
    }

    public sealed record Category(string Name, string Status, int Rows, string? Detail);

    public sealed class Summary
    {
        public bool DryRun { get; set; } = true;
        public string Kind { get; set; } = "";
        public string SourceFile { get; set; } = "";
        public bool OriginalUnchanged { get; set; }
        public int? ServerId { get; set; }
        public string? ServerIdFrom { get; set; }
        public long Cards { get; set; }
        public int Players { get; set; }
        public int Import { get; set; }
        public int AlreadyHere { get; set; }
        /// <summary>[2026-12-02] How many cards got a new card id on this Client (count only).</summary>
        public int FreshCards { get; set; }
        /// <summary>Old access codes now linked to a card here (a count only).</summary>
        public int LinkedOldCodes { get; set; }
        /// <summary>Link again: old cards with no imported card here, and old cards that could not be proven to be the imported one.</summary>
        public int LinkNotImported { get; set; }
        public int LinkUnmatched { get; set; }
        /// <summary>Cab names whose closed cab was given the imported card (set by the Client, names only).</summary>
        public List<string> SwappedCabs { get; set; } = new();
        public int Overwrite { get; set; }
        public int OverwriteRefused { get; set; }
        public int Invalid { get; set; }
        public int PilotIdConflicts { get; set; }
        public int Battles { get; set; }
        public int TagTeams { get; set; }
        public bool ParityOk { get; set; }
        public bool OverwriteAnyCard { get; set; }
        public List<ImportConflictInfo> Conflicts { get; set; } = new();
        public List<Category> Categories { get; set; } = new();
        public List<string> NotCarried { get; set; } = new();
        public List<string> Warnings { get; set; } = new();
        /// <summary>Columns of imported tables that this server has no field for yet: stored with the card (legacy extra data). Names only.</summary>
        public List<string> KeptNotUsed { get; set; } = new();
        public int KeptColumnCount { get; set; }
        public string? Backup { get; set; }
        /// <summary>[2026-11-20] Which old server wrote the database (from its migration names).</summary>
        public string Format { get; set; } = "";
        /// <summary>[2026-11-20] Each card: name and access code masked to the last 4 (at most <see cref="MaxCardRows"/>).</summary>
        public List<CardRow> CardList { get; set; } = new();
        public List<CabCard> CabCards { get; set; } = new();
        public List<OtherFolder> OtherFolders { get; set; } = new();
        /// <summary>SHA-256 of each normalized access code in the source; in memory only, never sent.</summary>
        [System.Text.Json.Serialization.JsonIgnore] public HashSet<string> CodeHashes { get; set; } = new(StringComparer.Ordinal);
    }

    public sealed record Located(string DbPath, string? ConfigPath);

    public sealed record UndoInfo(string Backup, DateTimeOffset ImportedAt, int CardsChangedSince, string? LastSummary);

    // ------------------------------------------------------------------ locate

    /// <summary>The database file to read: the given file, or the most likely one in the given folder (and the old server.json next to it).</summary>
    public Located Locate(string? input)
    {
        var p = (input ?? "").Trim().Trim('"').Trim();
        if (p.Length == 0) throw new LegacyImportException("Give the old card server's folder or its database file.");
        if (!System.IO.Path.IsPathFullyQualified(p)) throw new LegacyImportException("Give the full path of the old card server's folder or of its ServerInfinite.db file.");
        string db;
        if (Directory.Exists(p))
        {
            var own = System.IO.Path.GetFullPath(_store.Database.Path);
            var found = new List<string>();
            foreach (var dir in new[] { p, System.IO.Path.Combine(p, "data"), System.IO.Path.Combine(p, "Data") }.Distinct(StringComparer.OrdinalIgnoreCase))
                if (Directory.Exists(dir))
                    found.AddRange(Directory.GetFiles(dir, "*.db").Where(f => !SamePath(f, own)));
            db = found.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(f => System.IO.Path.GetFileName(f).Equals("ServerInfinite.db", StringComparison.OrdinalIgnoreCase) ? 0
                    : System.IO.Path.GetFileName(f).Equals(Database.FileName, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                .ThenByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
                ?? throw new LegacyImportException("No database file (*.db) was found in that folder.");
        }
        else if (File.Exists(p)) db = System.IO.Path.GetFullPath(p);
        else throw new LegacyImportException("That file or folder was not found.");
        if (SamePath(db, _store.Database.Path)) throw new LegacyImportException("That is this server's own database, not the old one.");

        string? cfg = null;
        var dbDir = System.IO.Path.GetDirectoryName(db)!;
        foreach (var dir in new[] { dbDir, System.IO.Path.GetDirectoryName(dbDir) })
        {
            if (dir is null) continue;
            var f = System.IO.Path.Combine(dir, "Configurations", "server.json");
            if (File.Exists(f)) { cfg = f; break; }
        }
        return new Located(db, cfg);
    }

    // ------------------------------------------------------------------ preview / import / undo

    /// <summary>Everything the import would do, with nothing written. <paramref name="setupMode"/>: first-run setup (Overwrite may replace any card).</summary>
    public Summary Preview(Request r, bool setupMode) => Run(r, setupMode, apply: false);

    public Summary Import(Request r, bool setupMode) => Run(r, setupMode, apply: true);

    /// <summary>
    /// "Link again": for cards that an earlier import already moved to a new identity. Reads the same old server data (a private
    /// copy, read only), and links each old access code to the card it became, only when the two are verifiably the same card.
    /// It adds sign-in codes only: no new cards, no stats, no keys, no board rows. Safe to run more than once.
    /// </summary>
    public Summary Link(Request r)
    {
        lock (_gate)
        {
            var loc = Locate(r.Path);
            using var copy = PrivateCopy.Take(loc.DbPath);
            var sum = new Summary { DryRun = false, SourceFile = System.IO.Path.GetFileName(loc.DbPath) };
            sum.Warnings.AddRange(copy.Warnings);
            if (DetectKind(copy.Path) != SourceKind.OldServer)
                throw new LegacyImportException("That is not the old card server's data.");
            sum.Kind = "old-server";
            var cfg = r.OldConfig is { Length: > 0 } c0 ? c0.Trim().Trim('"') : loc.ConfigPath;
            if (r.ServerId is null && cfg is null)
                throw new LegacyImportException("The old server's Configurations\\server.json wasn't found next to the database, so its ServerId is unknown. " + LegacyImport.WebServerIdHint);
            var rep = LegacyImport.Run(_store, new LegacyImportOptions
            {
                SourcePath = copy.Path, ServerId = r.ServerId, OldConfigPath = r.ServerId is null ? cfg : null, Apply = true, Label = "legacy",
                WebUi = true, LinkOnly = true, OnLinked = Fresh?.Linked,
            });
            sum.ServerId = rep.SourceServerId; sum.ServerIdFrom = rep.ServerIdFrom;
            sum.Cards = rep.CardsInSource; sum.ParityOk = rep.ParityOk;
            sum.LinkedOldCodes = rep.LinkedOldCodes; sum.LinkNotImported = rep.LinkNotImported; sum.LinkUnmatched = rep.LinkUnmatched;
            sum.OriginalUnchanged = copy.OriginalUnchanged();
            if (rep.LinkedOldCodes > 0) _store.Audit("operator", "legacy-link", null, $"{rep.LinkedOldCodes} old access code(s) linked to imported card(s)");
            _log("info", $"link again: {rep.CardsInSource} card(s) in the old database, linked {rep.LinkedOldCodes}, not imported here {rep.LinkNotImported}, not matched {rep.LinkUnmatched}");
            return sum;
        }
    }

    private Summary Run(Request r, bool setupMode, bool apply)
    {
        lock (_gate)
        {
            var loc = Locate(r.Path);
            using var copy = PrivateCopy.Take(loc.DbPath);
            var sum = new Summary { DryRun = !apply, SourceFile = System.IO.Path.GetFileName(loc.DbPath), OverwriteAnyCard = setupMode };
            sum.Warnings.AddRange(copy.Warnings);
            var kind = DetectKind(copy.Path);
            sum.Kind = kind == SourceKind.OldServer ? "old-server" : "this-server";

            string? backup = null;
            if (apply)
            {
                backup = BackupNow(BackupPrefix);
                sum.Backup = backup;
                _log("info", $"import: backed up this server's database to {backup} before importing");
            }

            if (kind == SourceKind.OldServer)
            {
                var (rows, hashes, _, format) = ReadCards(copy.Path);
                sum.CardList = rows; sum.CodeHashes = hashes; sum.Format = format;
                var cfg = r.OldConfig is { Length: > 0 } c0 ? c0.Trim().Trim('"') : loc.ConfigPath;
                if (r.ServerId is null && cfg is null)
                    throw new LegacyImportException("The old server's Configurations\\server.json wasn't found next to the database, so its ServerId is unknown. " +
                        LegacyImport.WebServerIdHint + " Or give the path of its server.json there.");
                // [2026-11-25 server package] the old server's board salt next to its database keeps each card's board row
                var (salt, hidden) = LegacyImport.BoardFilesNear(loc.DbPath);
                if (salt is not null) _log("info", "import: the old server's leaderboard key file was found; imported cards keep their board rows");
                var rep = LegacyImport.Run(_store, new LegacyImportOptions
                {
                    LeaderboardSalt = salt, HiddenOnBoards = hidden,
                    SourcePath = copy.Path, ServerId = r.ServerId, OldConfigPath = r.ServerId is null ? cfg : null, Apply = apply, Label = "legacy",
                    Conflict = r.Overwrite ? ImportConflict.Overwrite : ImportConflict.Skip, OverwriteAnyCard = setupMode,
                    WebUi = true,
                    FreshIdentity = Fresh is not null, IdentityTaken = Fresh?.Taken, SaveFreshCard = Fresh?.Save, OnLinked = Fresh?.Linked,
                    PilotIdMin = Fresh?.PilotIdMin ?? new Config.CardConfig().PilotIdMin, PilotIdMax = Fresh?.PilotIdMax ?? new Config.CardConfig().PilotIdMax,
                });
                FromLegacy(sum, rep);
            }
            else { sum.Format = "an earlier build of this Client"; FromThisServer(sum, copy.Path, apply, r.Overwrite, loc.DbPath); }

            sum.OriginalUnchanged = copy.OriginalUnchanged();
            if (!sum.OriginalUnchanged) sum.Warnings.Add("The old database changed while it was being read (the old server is probably running). Close it and try again for a complete copy.");
            for (int i = 0; i < sum.Warnings.Count; i++) sum.Warnings[i] = Mask(sum.Warnings[i]);
            foreach (var w in sum.Warnings) _log("warn", "import: " + w);
            // [2026-11-19] One summary line instead of a WARN per table: these have no field in the game's card data.
            if (sum.KeptNotUsed.Count > 0)
                _log("info", $"import: {sum.KeptColumnCount} extra column(s) in {sum.KeptNotUsed.Count} table(s) have no field in the game's card data; they're kept with the card (listed in the preview).");

            bool wrote = apply && sum.ParityOk && (sum.Import + sum.Overwrite) > 0;
            if (apply)
            {
                if (wrote)
                {
                    _store.Database.SetMeta(MetaBackup, backup!);
                    _store.Database.SetMeta(MetaAt, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
                    _store.Database.SetMeta(MetaSummary, $"{sum.Import} imported, {sum.Overwrite} overwritten from {sum.SourceFile}");
                    _store.Audit("operator", "legacy-import", null, $"{sum.Import} card(s) imported, {sum.Overwrite} overwritten from the previous server ({sum.Kind}); backup {backup}");
                }
                else { TryDelete(System.IO.Path.Combine(_backupDir, backup!)); sum.Backup = null; }
            }
            _log("info", $"import {(apply ? (wrote ? "done" : "wrote nothing") : "preview")}: {sum.Cards} card(s) in the old database, " +
                $"{(apply ? "imported" : "would import")} {sum.Import}, {(apply ? "overwrote" : "would overwrite")} {sum.Overwrite}, already here {sum.AlreadyHere}, " +
                $"history {sum.Battles}, parity {(sum.ParityOk ? "OK" : "MISMATCH")}, original unchanged {(sum.OriginalUnchanged ? "yes" : "NO")}");
            return sum;
        }
    }

    /// <summary>The last import that can be undone, or null.</summary>
    public UndoInfo? LastImport()
    {
        var b = _store.Database.GetMeta(MetaBackup);
        if (string.IsNullOrEmpty(b) || !File.Exists(System.IO.Path.Combine(_backupDir, b))) return null;
        var at = long.TryParse(_store.Database.GetMeta(MetaAt), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : 0;
        using var c = _store.Database.Open();
        using var cmd = c.CreateCommand();
        // Cards a cab saved after the import (imports themselves write updated_at <= the import time).
        cmd.CommandText = "SELECT COUNT(*) FROM cards WHERE updated_at > $t";
        cmd.Parameters.AddWithValue("$t", at);
        var changed = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        return new UndoInfo(b, DateTimeOffset.FromUnixTimeSeconds(at), changed, _store.Database.GetMeta(MetaSummary));
    }

    /// <summary>
    /// Puts this server's database back to how it was before the last import. The current state is backed up first,
    /// so the undo itself can be reversed by hand. Refuses when cabs played since the import unless <paramref name="force"/>.
    /// </summary>
    public (string Restored, string SavedCurrentAs) Undo(bool force)
    {
        lock (_gate)
        {
            var info = LastImport() ?? throw new LegacyImportException("There is no import to undo.");
            if (info.CardsChangedSince > 0 && !force)
                throw new LegacyImportException($"{info.CardsChangedSince} card(s) were played after the import. Undoing puts them back to how they were before it; confirm to go ahead.");
            var saved = BackupNow(UndoBackupPrefix);
            var src = System.IO.Path.Combine(_backupDir, info.Backup);
            using (var from = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = src, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            using (var to = _store.Database.Open())
            {
                from.Open();
                from.BackupDatabase(to);
            }
            // The restored database is the pre-import one: it has no import record, so this import can't be undone twice.
            _store.Database.SetMeta("import.undone", info.Backup);
            _store.Audit("operator", "legacy-import-undo", null, $"restored {info.Backup}; state before the undo saved as {saved}");
            _log("info", $"import undone: restored {info.Backup}; the state before the undo is saved as {saved}");
            return (info.Backup, saved);
        }
    }

    /// <summary>Backups made by imports and undos (file names only), newest first.</summary>
    public IReadOnlyList<(string Name, DateTimeOffset At, long Bytes)> Backups() =>
        !Directory.Exists(_backupDir) ? Array.Empty<(string, DateTimeOffset, long)>() :
        Directory.GetFiles(_backupDir, "*.db")
            .Where(f => System.IO.Path.GetFileName(f).StartsWith(BackupPrefix, StringComparison.Ordinal) || System.IO.Path.GetFileName(f).StartsWith(UndoBackupPrefix, StringComparison.Ordinal))
            .Select(f => (System.IO.Path.GetFileName(f), (DateTimeOffset)File.GetLastWriteTimeUtc(f), new FileInfo(f).Length))
            .OrderByDescending(x => x.Item2).ToList();

    private string BackupNow(string prefix)
    {
        Directory.CreateDirectory(_backupDir);
        var name = $"{prefix}{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("n")[..6]}.db";
        var path = System.IO.Path.Combine(_backupDir, name);
        _store.Database.BackupTo(path);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return name;
    }

    // ------------------------------------------------------------------ formats

    private static SourceKind DetectKind(string copy)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var r = cmd.ExecuteReader()) while (r.Read()) tables.Add(r.GetString(0));
        if (tables.Contains(LegacySource.CardTable)) return SourceKind.OldServer;
        if (tables.Contains("cards") && tables.Contains("meta") && tables.Contains("results")) return SourceKind.ThisServer;
        throw new LegacyImportException("That database is not from an EXVS2 card server (no card table was found).");
    }

    private static void FromLegacy(Summary s, LegacyImport.Report rep)
    {
        s.ServerId = rep.SourceServerId; s.ServerIdFrom = rep.ServerIdFrom;
        s.Cards = rep.CardsInSource; s.Players = rep.NamedPlayers;
        s.Import = rep.Imported; s.Overwrite = rep.Overwritten; s.AlreadyHere = rep.AlreadyPresent; s.OverwriteRefused = rep.OverwriteRefused;
        s.Invalid = rep.InvalidIdentity + rep.DuplicateIdentityInSource; s.PilotIdConflicts = rep.PilotIdConflicts;
        s.Battles = rep.Battles; s.TagTeams = rep.TagTeams; s.ParityOk = rep.ParityOk;
        s.Conflicts = rep.Conflicts.ToList();
        s.DryRun = rep.DryRun;
        s.FreshCards = rep.FreshCards;
        s.LinkedOldCodes = rep.LinkedOldCodes; s.LinkNotImported = rep.LinkNotImported; s.LinkUnmatched = rep.LinkUnmatched;

        int Rows(params string[] t) => t.Sum(x => rep.RowsPerTable.GetValueOrDefault("exvs2ob_" + x));
        bool Missing(params string[] t) => t.All(x => rep.MissingTables.Contains("exvs2ob_" + x));
        void Cat(string name, string? detail, params string[] t) => s.Categories.Add(new Category(name, Missing(t) ? "missing" : "imported", Rows(t), Missing(t) ? "not in the old database" : detail));
        Cat("Cards, player names, GP and last played", null, "card_profile");
        Cat("Win / loss counts (all modes)", null, "battle_win_loss_record");
        Cat("Player level and badge", null, "battle_player_level");
        Cat("Class and rank (solo and team)", null, "battle_solo_class_record", "battle_team_class_record");
        Cat("Profile visibility (record, level, skill points)", null, "player_profile");
        Cat("Controls (gamepad buttons)", null, "gamepad_setting");
        Cat("Default title", "other titles are kept, see below", "user_default_title");
        Cat("Navigators and their settings", null, "navi", "navi_setting", "boost_setting");
        Cat("Quick start", null, "quick_start_setting");
        Cat("Favorite suits (with BGM and burst), suit usage, costumes and skins", null, "favourite_ms", "ms_usage");
        Cat("Training settings", null, "training_profile");
        Cat("Arcade route high scores", null, "route_battle_high_score");
        Cat("Customize (gauge, default BGM, BGM safe mode, radar, marker, message position)", null, "customize_profile", "general_setting", "message_setting");
        Cat("Command messages", null, "command_message_data");
        Cat("Stickers", null, "ms_sticker");
        Cat("Stage save data", "the save-data URL is dropped", "stage_save_data");
        Cat("Tag teams", null, "tag_team_data");
        Cat("Match history", "stored as history; not counted again", "battle_history");
        // [2026-11-19] Tables the game's LoadCard / PreLoadCard have no field for: listed as "not carried over" (their rows
        // are still kept with the card, so a later build can use them without a re-import).
        foreach (var (t, cols) in rep.PreservedOnly)
            if (!LegacyImport.Mapped.ContainsKey(t))
                s.Categories.Add(new Category(Friendly(t), "not-carried", rep.RowsPerTable.GetValueOrDefault(t),
                    (LegacyImport.NoGameField.TryGetValue(t, out var what) ? what + ": " : "") + "the game's card data has no field for it, so it doesn't show in-game; kept with the card and " + LegacyImport.UsedIn(t)));
        var partly = rep.PreservedOnly.Where(kv => LegacyImport.Mapped.ContainsKey(kv.Key)).Sum(kv => kv.Value.Count);
        if (partly > 0) s.NotCarried.Add($"{partly} extra column(s) in imported tables (for example prestige, weekly counts) are stored with the card but not used by this server yet (listed below).");

        foreach (var t in rep.TablesNotPerCard) s.NotCarried.Add($"{Friendly(t)}: not linked to a card, not imported.");
        s.NotCarried.Add("Access code and chip id: used only to recognise each card; never stored or shown.");
        s.NotCarried.Add("Sessions, upload tokens, the last cabinet, visit tokens and addresses, save-data URLs: dropped on purpose.");
        s.NotCarried.Add("Replay and picture files: only their lists are kept; the files themselves are not copied.");
        s.NotCarried.Add("Friends: not in the old database. The matchmaker keeps them by pilot id, which is kept, so they carry over.");
        s.NotCarried.Add("Old leaderboard key: not carried; boards are keyed on the kept pilot id.");

        foreach (var t in rep.MissingTables) s.Warnings.Add($"The old database has no {Friendly(t)} table; those fields start at new-card defaults.");
        foreach (var (t, cols) in rep.MissingColumns) s.Warnings.Add($"{Friendly(t)}: column(s) {string.Join(", ", cols)} are missing in the old database; they start at new-card defaults.");
        foreach (var (t, cols) in rep.PreservedOnly)
            if (LegacyImport.Mapped.ContainsKey(t)) { s.KeptNotUsed.Add($"{Friendly(t)}: {string.Join(", ", cols)}"); s.KeptColumnCount += cols.Count; }
        if (rep.OverwriteRefused > 0) s.Warnings.Add($"{rep.OverwriteRefused} card(s) were not overwritten: after setup, Overwrite only refreshes cards an earlier import made that nobody has played here since.");
        foreach (var p in rep.Problems) s.Warnings.Add(p);
        foreach (var n in rep.Notes) s.Warnings.Add(n);
    }

    private void FromThisServer(Summary s, string copy, bool apply, bool overwrite, string? originalDbPath = null)
    {
        // An earlier build's cardserver.db: bring the copy's schema forward (it is our private copy), export it to a
        // bundle in memory and import that. Cards already here are always left alone for this format.
        var src = new Database(copy);
        int v;
        using (var c = src.Open()) v = Database.UserVersion(c);
        if (v > Database.LatestVersion) throw new LegacyImportException("That database is from a newer build of this server. Update this one first.");
        src.Migrate();
        var srcStore = new CardStore(src);
        // the access-code key file sits beside the original database, not our copy; read it (never create it) so the
        // sign-in index can come along when it is the same key as this server's
        if (originalDbPath is not null && AccessCodeIndex.IfPresent(Path.GetDirectoryName(Path.GetFullPath(originalDbPath)) ?? ".") is { } srcAccess)
            srcStore.Access = srcAccess;
        var w = new StringWriter();
        CardExchange.Export(srcStore, "earlier-build", w);
        using var cc = src.Open();
        using var q = cc.CreateCommand();
        q.CommandText = "SELECT (SELECT COUNT(*) FROM cards WHERE name <> ''), (SELECT COUNT(*) FROM results), (SELECT COUNT(*) FROM legacy_cards)";
        int named, results, legacyRows;
        using (var r = q.ExecuteReader()) { r.Read(); named = r.GetInt32(0); results = r.GetInt32(1); legacyRows = r.GetInt32(2); }
        cc.Close();
        SqliteConnection.ClearAllPools();

        var rep = CardExchange.Import(_store, new StringReader(w.ToString()), "", dryRun: !apply);
        s.Cards = rep.Cards; s.Players = named; s.Import = rep.Imported; s.AlreadyHere = rep.SkippedExisting; s.PilotIdConflicts = rep.PilotIdConflicts;
        s.Invalid = rep.Invalid; s.Battles = rep.Results; s.ParityOk = true; s.DryRun = rep.DryRun;
        if (overwrite && rep.SkippedExisting > 0)
        {
            s.OverwriteRefused = rep.SkippedExisting;
            s.Warnings.Add("Overwrite only applies to the previous card server's database. Cards from an earlier build of this server that are already here are left alone.");
        }
        s.Categories.Add(new Category("Cards with all their game data (stats, settings, unlocks)", "imported", rep.Cards, "same format as this server"));
        s.Categories.Add(new Category("Match history", "imported", results, null));
        if (legacyRows > 0) s.Categories.Add(new Category("Old-server extra data kept with imported cards", "imported", legacyRows, null));
        s.NotCarried.Add("Sessions, cabinets list and audit log of the earlier build: not copied.");
        foreach (var p in rep.Problems) s.Warnings.Add(p);
    }

    private static string Friendly(string table)
    {
        var t = table.StartsWith("exvs2ob_", StringComparison.OrdinalIgnoreCase) ? table[8..] : table;
        return t.Replace('_', ' ');
    }

    // ------------------------------------------------------------------ masking

    [GeneratedRegex(@"#\d+")]
    private static partial Regex CardNumber();
    [GeneratedRegex(@"\bpilot id \d+")]
    private static partial Regex PilotNumber();
    [GeneratedRegex(@"\bline \d+")]
    private static partial Regex LineNumber();

    /// <summary>Masks old card numbers and pilot ids in free text, then the generic secret patterns.</summary>
    public static string Mask(string s)
    {
        s = CardNumber().Replace(s, "#…");
        s = PilotNumber().Replace(s, "pilot id …");
        s = LineNumber().Replace(s, "a card");
        return Security.Redact.Text(s);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(System.IO.Path.GetFullPath(a), System.IO.Path.GetFullPath(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static void TryDelete(string f) { try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    /// <summary>A private, temporary byte copy of the old database. The original is only ever opened for reading with full sharing.</summary>
    private sealed class PrivateCopy : IDisposable
    {
        private readonly string _dir;
        private readonly string _original;
        private readonly string _hashBefore;
        public string Path { get; }
        public List<string> Warnings { get; } = new();

        private PrivateCopy(string original, string dir, string path, string hash) { _original = original; _dir = dir; Path = path; _hashBefore = hash; }

        public static PrivateCopy Take(string original)
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "exvs2-oldimport-" + Guid.NewGuid().ToString("n"));
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
            else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var path = System.IO.Path.Combine(dir, "old-copy.db");
            try
            {
                var before = Hash(original);
                CopyShared(original, path);
                var hasWal = File.Exists(original + "-wal") && new FileInfo(original + "-wal").Length > 0;
                if (hasWal) CopyShared(original + "-wal", path + "-wal");
                var keySrc = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(original)) ?? ".", CardKeyAtRest.KeyFileName);
                if (File.Exists(keySrc)) CopyShared(keySrc, System.IO.Path.Combine(dir, CardKeyAtRest.KeyFileName));
                var pc = new PrivateCopy(original, dir, path, before);
                using (var fs = File.OpenRead(path))
                {
                    var header = new byte[16];
                    if (fs.Read(header, 0, 16) != 16 || System.Text.Encoding.ASCII.GetString(header, 0, 15) != "SQLite format 3")
                        throw new LegacyImportException("That file is not a SQLite database.");
                }
                if (hasWal)
                {
                    // Fold the copied -wal into OUR copy so it holds the latest writes. The original is not touched.
                    pc.Warnings.Add("The old server's database had unsaved changes in its -wal file (it is probably still running). They were read from a copy; close the old server first for a guaranteed-complete import.");
                    using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
                    {
                        c.Open();
                        using var cmd = c.CreateCommand();
                        cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode = DELETE;";
                        cmd.ExecuteNonQuery();
                    }
                    TryDelete(path + "-wal"); TryDelete(path + "-shm");
                }
                using (var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
                {
                    c.Open();
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = "PRAGMA quick_check;";
                    if (cmd.ExecuteScalar() as string != "ok") throw new LegacyImportException("The copy of the old database is damaged (it was probably being written). Close the old server and try again.");
                }
                return pc;
            }
            catch (SqliteException ex) { Cleanup(dir); throw new LegacyImportException("That file could not be read as a SQLite database (" + ex.SqliteErrorCode.ToString(CultureInfo.InvariantCulture) + ")."); }
            catch { Cleanup(dir); throw; }
        }

        public bool OriginalUnchanged() { try { return Hash(_original) == _hashBefore; } catch (IOException) { return false; } }

        private static void CopyShared(string from, string to)
        {
            using var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(to, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            input.CopyTo(output);
        }

        private static string Hash(string f)
        {
            using var input = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(input));
        }

        private static void Cleanup(string dir)
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        public void Dispose() => Cleanup(_dir);
    }
}
