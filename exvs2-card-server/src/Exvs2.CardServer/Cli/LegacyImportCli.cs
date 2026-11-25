using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Storage;

namespace Exvs2.CardServer.Cli;

/// <summary>
/// exvs2-card-server import-legacy COPY.db (--server-id N | --old-config server.json) [--apply] [--label NAME] [--json]
/// One-time import from the previous card server's database. Dry run unless --apply. docs/LEGACY-IMPORT.md.
/// </summary>
public static class LegacyImportCli
{
    public const string Usage = """
        usage: exvs2-card-server import-legacy COPY_OF_ServerInfinite.db (--server-id N | --old-config PATH/server.json) [--apply] [--label NAME] [--json] [--config FILE]
          Reads a COPY of the old card server's database (never the live file) and imports its cards into this server's
          data directory. Without --apply it is a dry run: nothing is written, and the report shows what would happen.
          --server-id N     the old server's OnlineTag.ServerId (pilot id = N x 1,000,000 + card number; 0 = no cross-server ids)
          --old-config F    read OnlineTag.ServerId (or tag_server_id.txt) from the old server.json instead
          --label NAME      origin label for imported cards and history rows (default "legacy")
        """;

    public static int Run(string[] args, string? configPath, TextWriter o, TextWriter err)
    {
        string? Opt(string n) { var i = Array.IndexOf(args, n); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var positional = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is "--server-id" or "--old-config" or "--label") { i++; continue; }
            if (args[i].StartsWith("--", StringComparison.Ordinal)) continue;
            positional.Add(args[i]);
        }
        if (positional.Count != 1) { err.WriteLine(Usage); return 2; }
        int? serverId = null;
        if (Opt("--server-id") is { } sid)
        {
            if (!int.TryParse(sid, out var v)) { err.WriteLine("--server-id must be a number."); return 2; }
            serverId = v;
        }
        try
        {
            var lc = ConfigLoader.Load(configPath);
            var db = new Database(Path.Combine(lc.DataDir, Database.FileName));
            db.Migrate();
            var store = new CardStore(db);
            // [2026-11-25 server package] --leaderboard-salt FILE (default: leaderboard_salt.txt next to the database copy)
            var (salt, hidden) = Opt("--leaderboard-salt") is { } saltPath
                ? (LegacyImport.ReadSalt(saltPath) ?? throw new LegacyImportException("--leaderboard-salt: not a readable leaderboard_salt.txt"),
                   LegacyImport.ReadHidden(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(saltPath)) ?? ".", "leaderboard_hidden.json")))
                : LegacyImport.BoardFilesNear(positional[0]);
            var rep = LegacyImport.Run(store, new LegacyImportOptions
            {
                LeaderboardSalt = salt, HiddenOnBoards = hidden,
                SourcePath = positional[0], ServerId = serverId, OldConfigPath = Opt("--old-config"),
                Apply = args.Contains("--apply"), Label = Opt("--label") ?? "legacy",
            });
            if (!rep.DryRun && rep.Imported > 0)
                store.Audit("operator", "legacy-import", null, $"{rep.Imported} card(s) imported from the previous server (server id {rep.SourceServerId}), {rep.AlreadyPresent} already here, {rep.HistoryRowsWritten} history rows");
            if (args.Contains("--json")) o.WriteLine(JsonSerializer.Serialize(rep, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            else Print(rep, o, lc.DataDir);
            return rep.ParityOk && rep.SourceUnchanged ? 0 : 1;
        }
        catch (LegacyImportException ex) { err.WriteLine("import-legacy: " + ex.Message); return 1; }
        catch (ConfigException ex) { err.WriteLine("config: " + ex.Message); return 1; }
    }

    public static void Print(LegacyImport.Report r, TextWriter o, string dataDir)
    {
        o.WriteLine(r.DryRun ? "DRY RUN: nothing was written. Add --apply to import." : $"IMPORTED into {dataDir}");
        o.WriteLine($"  old server id        : {r.SourceServerId} (from {r.ServerIdFrom}); pilot id = {r.SourceServerId} x 1,000,000 + card number");
        o.WriteLine($"  cards in the copy    : {r.CardsInSource}");
        o.WriteLine($"  {(r.DryRun ? "would import" : "imported"),-21}: {r.Imported}");
        o.WriteLine($"  already here         : {r.AlreadyPresent}");
        o.WriteLine($"  pilot id conflicts   : {r.PilotIdConflicts}");
        o.WriteLine($"  bad / duplicate cards: {r.InvalidIdentity} / {r.DuplicateIdentityInSource}");
        o.WriteLine($"  match history        : {r.Battles} battles, {r.BattleParticipants} participant rows, {r.BattleActions} action-log rows; " +
                    $"{r.HistoryRowsWritten} ledger rows {(r.DryRun ? "would be written" : "written")}, {r.HistoryRowsAlreadyPresent} already present");
        o.WriteLine($"  stats parity         : wins {r.SourceTotalWin} -> {r.ImportedTotalWin}, losses {r.SourceTotalLose} -> {r.ImportedTotalLose}: {(r.ParityOk ? "OK" : "MISMATCH")}");
        o.WriteLine($"  source file unchanged: {(r.SourceUnchanged ? "yes" : "NO")}");
        o.WriteLine($"  board rows kept      : {r.BoardKeysKept} card(s) keep the old server's leaderboard key{(r.BoardKeysKept == 0 ? " (no leaderboard_salt.txt: imported cards start new board rows)" : "")}");
        o.WriteLine("  rows per table (imported cards):");
        foreach (var (t, n) in r.RowsPerTable.Where(kv => kv.Value > 0)) o.WriteLine($"    {t,-48} {n}");
        if (r.PreservedOnly.Count > 0)
        {
            o.WriteLine("  kept but not sent to the cab yet (no field in this server's card data; stored in legacy_cards.extra):");
            foreach (var (t, cols) in r.PreservedOnly) o.WriteLine($"    {t}: {string.Join(", ", cols)}");
        }
        if (r.TablesNotPerCard.Count > 0) o.WriteLine("  not card data, skipped: " + string.Join(", ", r.TablesNotPerCard));
        if (r.MissingTables.Count > 0) o.WriteLine("  tables this copy does not have (older server version): " + string.Join(", ", r.MissingTables));
        foreach (var p in r.Problems) o.WriteLine("  problem: " + p);
        foreach (var n in r.Notes) o.WriteLine("  note: " + n);
    }
}
