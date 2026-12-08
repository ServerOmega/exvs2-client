using System.Collections.Concurrent;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-08] The game's own class plates (Not set, Pilot, Valiant, Ace, Extreme) for the Players page, made at
/// runtime from the player's own game files and kept in a local cache: &lt;data&gt;/game-art/grades/class_&lt;n&gt;.png.
/// The game draws the grade number on top of the plate itself, so the page overlays the number. Nothing is bundled,
/// committed or uploaded; when the game files aren't there or can't be read, the page keeps its drawn chip.
/// </summary>
public sealed class ClassPlates
{
    public const int Count = 5;                       // 0 = not set, 1 Pilot, 2 Valiant, 3 Ace, 4 Extreme
    private const string KnownPack = "0x9FE3087D.fhm2d"; // where the current game version keeps them; others are searched
    private const long ScanMaxBytes = 1L << 20;
    private static readonly ConcurrentDictionary<string, ClassPlates> ByDir = new(StringComparer.Ordinal);

    private readonly string _dir;
    private readonly object _gate = new();
    private Task? _job;

    private ClassPlates(string dataDir) => _dir = Path.Combine(dataDir, "game-art", "grades");
    public static ClassPlates For(string dataDir) => ByDir.GetOrAdd(dataDir, d => new ClassPlates(d));

    public string Folder => _dir;
    public static string FileName(int cls) => $"class_{cls}.png";
    public string? PathOf(int cls)
    {
        if (cls < 0 || cls >= Count) return null;
        var f = Path.Combine(_dir, FileName(cls));
        return File.Exists(f) ? f : null;
    }
    public bool Ready => Enumerable.Range(0, Count).All(c => PathOf(c) is not null);
    public bool Busy { get { lock (_gate) return _job is { IsCompleted: false }; } }
    public string? LastError { get; private set; }

    /// <summary>The texture names inside the pack, by class number.</summary>
    public static string TextureName(int cls) => $"rank_class_{cls + 1:00}";

    /// <summary>Starts (once) a background extract when the cache is missing or its source pack changed.</summary>
    public void Ensure(Func<IEnumerable<string>> gameFolders)
    {
        lock (_gate)
        {
            if (_job is { IsCompleted: false }) return;
            if (Ready && StampStillMatches()) return;
            if (_job is { IsCompleted: true } && LastError is not null && !Ready) return;   // one try per run
            _job = Task.Run(() => { try { LastError = Extract(gameFolders()) ? null : "not found"; } catch (Exception e) { LastError = e.GetType().Name; } });
        }
    }

    /// <summary>For tests: run the extract now, from these game folders.</summary>
    public bool ExtractNow(IEnumerable<string> gameFolders) => Extract(gameFolders);

    private string StampFile => Path.Combine(_dir, "source.txt");
    private bool StampStillMatches()
    {
        try
        {
            var parts = File.ReadAllText(StampFile).Split('|');
            if (parts.Length != 3) return false;
            var fi = new FileInfo(parts[0]);
            return !fi.Exists || (fi.Length.ToString() == parts[1] && fi.LastWriteTimeUtc.Ticks.ToString() == parts[2]);   // gone: keep the cache
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static IEnumerable<string> PackDirs(string gameFolder)
    {
        foreach (var root in new[] { gameFolder, Path.GetDirectoryName(gameFolder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) })
        {
            if (string.IsNullOrEmpty(root)) continue;
            var d = Path.Combine(root, "data", "x64", "dplcache_release");
            if (Directory.Exists(d)) yield return d;
        }
    }

    private bool Extract(IEnumerable<string> gameFolders)
    {
        foreach (var gf in gameFolders.Where(g => !string.IsNullOrWhiteSpace(g)).Distinct())
            foreach (var dir in PackDirs(gf))
            {
                var known = Path.Combine(dir, KnownPack);
                if (File.Exists(known) && TryPack(known)) return true;
                IEnumerable<FileInfo> files;
                try { files = new DirectoryInfo(dir).EnumerateFiles("*.fhm2d").Where(f => f.Length <= ScanMaxBytes && !f.Name.Equals(KnownPack, StringComparison.OrdinalIgnoreCase)).ToList(); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                foreach (var f in files)
                    if (TryPack(f.FullName)) return true;
            }
        return false;
    }

    private bool TryPack(string file)
    {
        byte[] b;
        try
        {
            using (var fs = File.OpenRead(file))
            {
                var head = new byte[12];
                if (fs.Read(head, 0, 12) != 12 || !Fhm2Pack.LooksLikePack(head)) return false;
            }
            b = File.ReadAllBytes(file);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        var items = Fhm2Pack.Items(b);
        if (items is null) return false;
        var found = new Fhm2Pack.Texture?[Count];
        foreach (var it in items)
            foreach (var t in Fhm2Pack.Textures(it))
                for (int c = 0; c < Count; c++)
                    if (t.Name == TextureName(c) && t.Format == Fhm2Pack.FormatBgra8 && t.Pixels.Length >= t.Width * t.Height * 4) found[c] = t;
        if (found.Any(t => t is null)) return false;
        Directory.CreateDirectory(_dir);
        for (int c = 0; c < Count; c++)
        {
            var t = found[c]!;
            var tmp = Path.Combine(_dir, FileName(c) + ".tmp");
            File.WriteAllBytes(tmp, PngWriter.FromBgra(t.Width, t.Height, t.Pixels));
            File.Move(tmp, Path.Combine(_dir, FileName(c)), overwrite: true);
        }
        var fi = new FileInfo(file);
        File.WriteAllText(StampFile, $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}");
        return true;
    }
}
