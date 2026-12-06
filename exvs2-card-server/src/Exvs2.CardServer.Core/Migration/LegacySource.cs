using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Core.Migration;

public sealed class LegacyImportException(string message) : Exception(message);

/// <summary>
/// Read-only view of a COPY of the previous card server's SQLite database (docs/LEGACY-IMPORT.md).
/// The file the operator points at is opened once, read-only with sharing, and copied byte for byte into a private
/// temporary snapshot; every query runs against that snapshot in SQLite read-only mode. The original is never opened
/// for writing, and its SHA-256 is taken before and after so the report can show it did not change.
/// Tables are read generically (column names as observed in the operator's own copy); nothing here comes from the
/// previous server's source code.
/// </summary>
public sealed class LegacySource : IDisposable
{
    public const string CardTable = "exvs2ob_card_profile";

    private readonly string _snapshot;
    private readonly SqliteConnection _c;
    private readonly Dictionary<string, List<string>> _columns = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Child, string ChildCol, string Parent, string ParentCol)> _fks = new();

    public string SourcePath { get; }
    public string SourceSha256Before { get; }
    public IReadOnlyDictionary<string, List<string>> Columns => _columns;
    public IReadOnlyList<(string Child, string ChildCol, string Parent, string ParentCol)> ForeignKeys => _fks;

    private LegacySource(string source, string snapshot, string sha)
    {
        SourcePath = source;
        _snapshot = snapshot;
        SourceSha256Before = sha;
        _c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = snapshot, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        _c.Open();
        using (var q = _c.CreateCommand())
        {
            q.CommandText = "PRAGMA query_only = ON;";
            q.ExecuteNonQuery();
        }
        foreach (var t in Query("SELECT name FROM sqlite_master WHERE type='table'").Select(r => (string)r["name"]!))
        {
            _columns[t] = Query($"PRAGMA table_info(\"{Esc(t)}\")").Select(r => (string)r["name"]!).ToList();
            foreach (var fk in Query($"PRAGMA foreign_key_list(\"{Esc(t)}\")"))
                _fks.Add((t, (string)fk["from"]!, (string)fk["table"]!, fk["to"] as string ?? "Id"));
        }
        if (!_columns.ContainsKey(CardTable))
            throw new LegacyImportException("That file is a SQLite database, but not one from the previous EXVS2 card server (no card table).");
    }

    /// <summary>Checks the path, refuses anything that looks like a live database, and opens a private snapshot.</summary>
    public static LegacySource Open(string sourcePath, string? destinationDb = null)
    {
        var full = Path.GetFullPath(sourcePath);
        Guard(full, destinationDb);
        var snapshot = Path.Combine(Path.GetTempPath(), "exvs2-legacy-" + Guid.NewGuid().ToString("n") + ".db");
        string sha;
        using (var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var header = new byte[16];
            if (input.Read(header, 0, 16) != 16 || System.Text.Encoding.ASCII.GetString(header, 0, 15) != "SQLite format 3")
                throw new LegacyImportException("That file is not a SQLite database.");
            input.Position = 0;
            using (var output = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(snapshot, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                input.CopyTo(output);
                // The snapshot is ours: mark it as a non-WAL (delete-journal) database (header bytes 18-19) so opening it
                // read-only creates no -wal/-shm files. WAL content is never lost here: a non-empty -wal is refused above.
                if (output.Length > 20)
                {
                    var mode = new byte[2];
                    input.Position = 18;
                    if (input.Read(mode, 0, 2) == 2 && mode[0] == 2 && mode[1] == 2)
                    {
                        output.Position = 18;
                        output.Write(new byte[] { 1, 1 });
                    }
                }
            }
            input.Position = 0;
            sha = Convert.ToHexString(SHA256.HashData(input));
        }
        try { return new LegacySource(full, snapshot, sha); }
        catch { TryDelete(snapshot); throw; }
    }

    /// <summary>
    /// The importer must only ever see a copy. A file sitting next to the old server's program or its Configurations
    /// folder is the live database; a non-empty -wal file means a server still has it open (and the copy would be
    /// missing recent writes). Neither can be overridden.
    /// </summary>
    public static void Guard(string full, string? destinationDb)
    {
        if (Directory.Exists(full)) throw new LegacyImportException("Point the import at the copied database file, not a folder.");
        if (!File.Exists(full)) throw new LegacyImportException("The database copy was not found.");
        if (destinationDb is not null && string.Equals(Path.GetFullPath(destinationDb), full, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new LegacyImportException("That is this server's own database, not a copy of the old one.");
        var dir = Path.GetDirectoryName(full)!;
        bool live = File.Exists(Path.Combine(dir, "Server.exe")) || File.Exists(Path.Combine(dir, "Server"))
            || File.Exists(Path.Combine(dir, "Server.dll")) || Directory.Exists(Path.Combine(dir, "Configurations"));
        if (live)
            throw new LegacyImportException("This looks like the old card server's LIVE database (it sits next to Server.exe / Configurations). " +
                "Close the old card server, copy the database file to another folder, and point the import at the copy. The live file is never read by the importer.");
        var wal = full + "-wal";
        if (File.Exists(wal) && new FileInfo(wal).Length > 0)
            throw new LegacyImportException("The database has a non-empty -wal file next to it, so a server still has it open or the copy is incomplete. " +
                "Close the old card server first, then copy the database again (it is complete once the -wal file is empty or gone).");
    }

    public string HashSourceNow()
    {
        using var input = new FileStream(SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    public bool HasTable(string t) => _columns.ContainsKey(t);

    public long Count(string table) => HasTable(table) ? Convert.ToInt64(Scalar($"SELECT COUNT(*) FROM \"{Esc(table)}\"")) : 0;

    public List<Dictionary<string, object?>> Rows(string table, string? whereCol = null, object? value = null)
    {
        if (!HasTable(table)) return new();
        if (whereCol is not null && !_columns[table].Contains(whereCol, StringComparer.OrdinalIgnoreCase)) return new();
        var sql = $"SELECT * FROM \"{Esc(table)}\"" + (whereCol is null ? "" : $" WHERE \"{Esc(whereCol)}\" = $v") + " ORDER BY rowid";
        return Query(sql, whereCol is null ? null : ("$v", value));
    }

    public List<Dictionary<string, object?>> Query(string sql, (string, object?)? p = null)
    {
        using var cmd = _c.CreateCommand();
        cmd.CommandText = sql;
        if (p is { } pp) cmd.Parameters.AddWithValue(pp.Item1, pp.Item2 ?? DBNull.Value);
        using var r = cmd.ExecuteReader();
        var list = new List<Dictionary<string, object?>>();
        while (r.Read())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < r.FieldCount; i++) row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            list.Add(row);
        }
        return list;
    }

    private object? Scalar(string sql)
    {
        using var cmd = _c.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static string Esc(string s) => s.Replace("\"", "\"\"");

    private static void TryDelete(string f)
    {
        try { File.Delete(f); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public void Dispose()
    {
        _c.Dispose();
        SqliteConnection.ClearAllPools();
        TryDelete(_snapshot);
        TryDelete(_snapshot + "-wal");
        TryDelete(_snapshot + "-shm");
        TryDelete(_snapshot + "-journal");
    }
}
