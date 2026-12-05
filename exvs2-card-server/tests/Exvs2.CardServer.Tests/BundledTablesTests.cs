using System.Runtime.CompilerServices;
using System.Text;
using Exvs2.CardServer.Core.Game;

namespace Exvs2.CardServer.Tests;

/// <summary>Tests never read the real tables, even when this build has them built in: switched off for the whole assembly.</summary>
internal static class NoBundledTablesInTests
{
    [ModuleInitializer]
    internal static void Init() => GameTables.Bundled = null;
}

/// <summary>[2026-11-22] Built-in tables: tablesPath > data/gamedata-defaults.json > built-in copy. Invented values only.</summary>
public class BundledTablesTests
{
    static Func<Stream?> Invented(uint suit) => () => new MemoryStream(Encoding.UTF8.GetBytes(
        "{\"loadGameData\":{\"release_ms_id\":[" + suit + "]},\"loadClassMatch\":{\"initial_rate\":7}}"));

    static string TempDir() { var d = Path.Combine(Path.GetTempPath(), "exvs2-bundled-" + Guid.NewGuid().ToString("n")[..8]); Directory.CreateDirectory(d); return d; }

    [Fact]
    public void Missing_files_fall_back_to_the_built_in_copy()
    {
        var d = TempDir();
        try
        {
            var r = GameTables.ReadForTest(Path.Combine(d, "nope.json"), Invented(901), Path.Combine(d, "also-nope.json"));
            Assert.True(r.Ok);
            Assert.Equal("bundled", r.Source);
            Assert.Equal(new uint[] { 901 }, r.GameData.ReleaseMsId);
            Assert.Equal(7u, r.ClassMatch.InitialRate);
        }
        finally { Directory.Delete(d, true); }
    }

    [Fact]
    public void A_configured_file_wins_then_the_data_file_then_the_built_in_copy()
    {
        var d = TempDir();
        try
        {
            var configured = Path.Combine(d, "configured.json");
            var data = Path.Combine(d, "data.json");
            File.WriteAllText(data, "{\"loadGameData\":{\"release_ms_id\":[902]}}");
            var r = GameTables.ReadForTest(configured, Invented(901), data);
            Assert.Equal("file", r.Source);
            Assert.Equal(new uint[] { 902 }, r.GameData.ReleaseMsId);
            File.WriteAllText(configured, "{\"loadGameData\":{\"release_ms_id\":[903]}}");
            r = GameTables.ReadForTest(configured, Invented(901), data);
            Assert.Equal(new uint[] { 903 }, r.GameData.ReleaseMsId);
            // an unreadable file is skipped, not fatal
            File.WriteAllText(configured, "{broken"); File.Delete(data);
            r = GameTables.ReadForTest(configured, Invented(901), data);
            Assert.Equal("bundled", r.Source);
        }
        finally { Directory.Delete(d, true); }
    }

    [Fact]
    public void No_file_and_no_built_in_copy_is_none()
    {
        var d = TempDir();
        try
        {
            var r = GameTables.ReadForTest(Path.Combine(d, "x.json"), null, Path.Combine(d, "y.json"));
            Assert.False(r.Ok);
            Assert.Equal("none", r.Source);
            r = GameTables.ReadForTest(Path.Combine(d, "x.json"), () => null, null);
            Assert.False(r.Ok);
        }
        finally { Directory.Delete(d, true); }
    }

    [Fact]
    public void Repository_holds_no_table_values_and_the_notice_ships()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var csproj = File.ReadAllText(Path.Combine(root, "src", "Exvs2.CardServer.Core", "Exvs2.CardServer.Core.csproj"));
        Assert.Contains("Exvs2.GameTables.Bundled.json", csproj);
        Assert.Contains("<Warning Text=", csproj);
        var notice = File.ReadAllText(Path.Combine(root, "notices", "GAME-TABLES-NOTICE.txt"));
        Assert.Contains("Chiang-17/EXVS2-IB-Server", notice);
        Assert.Contains("distributor's", notice);
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "GAME-TABLES-NOTICE.txt")));
        foreach (var f in Directory.EnumerateFiles(root, GameTables.FileName, SearchOption.AllDirectories))
            Assert.True(f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") || f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"), f);
        Assert.Contains("GAME-TABLES-NOTICE.txt", File.ReadAllText(Path.Combine(root, "tools", "release", "make-release.sh")));
    }
}
