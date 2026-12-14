using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Exvs2.CardServer.Core.Security;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Core.Migration;

/// <summary>
/// [2026-11-20] What the preview shows about the cards themselves, so an operator can see whether their card is in the
/// folder they picked: each card's name and its access code masked to the last 4 characters, the source format, and a
/// check of this PC's cabs' cards (card.ini) against it, with other old server folders nearby that do have them.
/// Full access codes never leave this class: only "…" + last 4, and in memory a SHA-256 of the normalized code.
/// </summary>
public sealed partial class OldDbImport
{
    public sealed record CardRow(string Name, string Code);
    /// <summary>A cab's card (from its card.ini): is it in the chosen database?</summary>
    public sealed record CabCard(string Cab, string Code, bool Found);
    /// <summary>Another old server folder that has one or more of the cab cards the chosen one lacks.</summary>
    public sealed record OtherFolder(string Path, int? ServerId, int Cards, List<string> Has);

    public const int MaxCardRows = 200;

    /// <summary>"…" + the last 4 characters (or "…" alone for a short or empty code).</summary>
    public static string MaskCode(string? code)
    {
        var c = CardKeys.Normalize(code);
        return c.Length >= 8 ? "…" + c[^4..] : "…";
    }

    internal static string CodeHash(string? code) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CardKeys.Normalize(code))));

    /// <summary>Card names, masked codes, code hashes and the format, from a private copy of an old-server database.</summary>
    private static (List<CardRow> Rows, HashSet<string> Hashes, long Count, string Format) ReadCards(string copy)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        c.Open();
        var rows = new List<CardRow>();
        var hashes = new HashSet<string>(StringComparer.Ordinal);
        long n = 0;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"SELECT * FROM \"{LegacySource.CardTable}\" ORDER BY rowid";
            using var r = cmd.ExecuteReader();
            int Col(string name) { for (int i = 0; i < r.FieldCount; i++) if (string.Equals(r.GetName(i), name, StringComparison.OrdinalIgnoreCase)) return i; return -1; }
            int nameCol = Col("UserName"), codeCol = Col("AccessCode");
            while (r.Read())
            {
                n++;
                var code = codeCol >= 0 && !r.IsDBNull(codeCol) ? Convert.ToString(r.GetValue(codeCol)) : null;
                if (!string.IsNullOrWhiteSpace(code)) hashes.Add(CodeHash(code));
                if (rows.Count < MaxCardRows)
                {
                    var name = nameCol >= 0 && !r.IsDBNull(nameCol) ? Convert.ToString(r.GetValue(nameCol)) : null;
                    rows.Add(new CardRow(string.IsNullOrWhiteSpace(name) ? "(no name)" : Cards.NewCardFactory.Sanitize(name), MaskCode(code)));
                }
            }
        }
        return (rows, hashes, n, FormatOf(c));
    }

    /// <summary>Migration names only the MMMIYon build writes, from its 1.13.4 release (Dec 9, 2026) on.</summary>
    private static readonly string[] MmmiyonLater =
    {
        "AddClassGrade", "AddNewsArticle", "AddPortalSocial", "AddBattlePersonChipId", "AddBattlePersonDownCounters",
        "AddPortalProfileAndPractice", "AddBattleHistoryOutcomeFlags", "AddBattlePlayerSlots", "AddPlayingStampFlag",
        "AddCommandMessageSets", "AddMsStickerBasePanelId", "AddPracticeRecords", "AddRouteBattleSetting", "AddRouteBattleOptions",
        "AddRouteBattleCounters", "AddReplayConfig", "AddProfilePrivacyDisplayFields", "AddPortalFriend",
    };

    /// <summary>Which old server wrote it, from its migration history (names only).</summary>
    private static string FormatOf(SqliteConnection c)
    {
        var ids = new List<string>();
        try
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT MigrationId FROM \"__EFMigrationsHistory\"";
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
        }
        catch (SqliteException) { }
        bool Has(string part) => ids.Any(i => i.Contains(part, StringComparison.OrdinalIgnoreCase));
        if (Has("CrossServerTag") || Has("ClassMatchGrade")) return "Server-Infinite (exvs2-lobbies build, with online tags)";
        // [2026-12-13] From 1.13.4 the MMMIYon build's history also has UpgradeToVersion120, and from its Dec 11 release the old
        // history (AddRouteBattleData) is gone. Its own later migrations (AddClassGrade and after) tell it apart from 1.2.0.
        if (MmmiyonLater.Any(Has)) return "Server-Infinite 1.13 (MMMIYon build)";
        if (Has("UpgradeToVersion120")) return "Server-Infinite 1.2.0 (EXVS2-IB-Server)";
        // [2026-12-08] The 1.13 line (its own migration history: InitDatabase ... AddRouteBattleData, with the Route Battle
        // tables and badge columns). Read by column name like the others, so unknown columns are kept with the card.
        if (Has("AddRouteBattleData")) return "Server-Infinite 1.13 (MMMIYon build)";
        if (ids.Count > 0) return "Server-Infinite (before 1.2.0)";
        return "previous card server";
    }

    /// <summary>
    /// Checks each cab's card against the previewed database and, for the ones it lacks, looks at the other folders next to
    /// the chosen one (and one level into each) for old server databases that have them. Reads private copies only.
    /// </summary>
    /// <param name="cabs">(cab name, access code from its card.ini). The codes are only hashed here.</param>
    public void CheckCabCards(Summary s, string? chosenPath, IEnumerable<(string Cab, string? AccessCode)> cabs, int maxFolders = 8)
    {
        var want = new List<(string Cab, string Masked, string Hash)>();
        foreach (var (cab, code) in cabs)
        {
            if (string.IsNullOrWhiteSpace(code)) continue;
            var h = CodeHash(code);
            if (want.Any(w => w.Hash == h)) continue;
            want.Add((cab, MaskCode(code), h));
            s.CabCards.Add(new CabCard(cab, MaskCode(code), s.CodeHashes.Contains(h)));
        }
        var missing = want.Where(w => !s.CodeHashes.Contains(w.Hash)).ToList();
        if (missing.Count == 0 || string.IsNullOrWhiteSpace(chosenPath)) return;
        string chosenDb;
        try { chosenDb = Locate(chosenPath).DbPath; } catch (LegacyImportException) { return; }
        var root = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(chosenDb)!);
        if (root is null || !Directory.Exists(root)) return;
        int looked = 0;
        foreach (var dir in SafeDirs(root).Take(400))
        {
            if (looked >= maxFolders) break;
            string db;
            try { db = Locate(dir).DbPath; } catch (Exception ex) when (ex is LegacyImportException or IOException or UnauthorizedAccessException) { continue; }
            if (SamePath(db, chosenDb) || !System.IO.Path.GetFileName(db).Equals("ServerInfinite.db", StringComparison.OrdinalIgnoreCase)) continue;
            try { if (new FileInfo(db).Length > 512L * 1024 * 1024) continue; } catch (IOException) { continue; }
            looked++;
            try
            {
                using var copy = PrivateCopy.Take(db);
                if (DetectKind(copy.Path) != SourceKind.OldServer) continue;
                var (_, hashes, count, _) = ReadCards(copy.Path);
                var has = missing.Where(m => hashes.Contains(m.Hash)).Select(m => $"{m.Masked} ({m.Cab})").ToList();
                if (has.Count == 0) continue;
                int? sid = null;
                try { if (Locate(dir).ConfigPath is { } cfg) sid = LegacyImport.ResolveServerId(new LegacyImportOptions { SourcePath = db, OldConfigPath = cfg, WebUi = true }).Id; }
                catch (LegacyImportException) { }
                s.OtherFolders.Add(new OtherFolder(System.IO.Path.GetDirectoryName(db)!, sid, (int)count, has));
            }
            catch (Exception ex) when (ex is LegacyImportException or SqliteException or IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The folders next to the chosen one first, then one level into each.</summary>
    private static IEnumerable<string> SafeDirs(string root)
    {
        string[] top;
        try { top = Directory.GetDirectories(root).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Take(100).ToArray(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { yield break; }
        foreach (var d in top) yield return d;
        foreach (var d in top)
        {
            string[] sub;
            try { sub = Directory.GetDirectories(d); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var x in sub.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).Take(20)) yield return x;
        }
    }
}
