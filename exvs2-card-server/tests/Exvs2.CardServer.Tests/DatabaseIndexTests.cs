using Exvs2.CardServer.Core.Storage;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06 perf] Hot-path indexes are created when missing, without moving the schema version (older builds still open the file).</summary>
public class DatabaseIndexTests
{
    [Fact]
    public void Match_rows_lookup_uses_an_index_and_the_schema_version_stays()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-idx-" + Guid.NewGuid().ToString("n")[..8]);
        try
        {
            var db = new Database(Path.Combine(dir, Database.FileName));
            Assert.Equal((0, Database.LatestVersion), db.Migrate());
            Assert.Equal((Database.LatestVersion, Database.LatestVersion), db.Migrate());   // again: nothing to do, no error
            using var c = db.Open();
            Assert.Equal(Database.LatestVersion, Database.UserVersion(c));
            using var cmd = c.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN SELECT result_id, card_id, played_at, payload FROM results WHERE kind = 'vsm-on' AND played_at BETWEEN 1 AND 2";
            using var r = cmd.ExecuteReader();
            var plan = "";
            while (r.Read()) plan += r.GetString(3) + "\n";
            Assert.Contains("results_kind_played", plan);
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
