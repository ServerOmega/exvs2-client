using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-21] Copies pictures and name lists from an old card server wwwroot into the Client's data folder
/// (data/pictures), so Current room, the post-match summary and the card editor keep working if the old folder
/// is moved. Only image files under images/ and JSON under data/ are copied; nothing executable. Re-import updates
/// changed files. The import lives only on this PC and is never shipped.
/// [2026-12-08] The source can also be a .zip (the server's release zip, its pictures pack zip, or a repository
/// download), and a folder or zip that holds only pictures or only name lists is accepted, so a server and its
/// separate pictures pack can be imported one after the other. A picture that is already in the local copy is never
/// overwritten and never added twice: only the missing ones are added, and the result counts both
/// (<see cref="ImportResult.PicturesAdded"/> and <see cref="ImportResult.PicturesSkipped"/>). Name lists (JSON) are
/// still refreshed when their content differs.
/// </summary>
public static class CardImageImport
{
    public const string FolderName = "pictures", ManifestName = "import.json";
    private static readonly ConcurrentDictionary<string, ImportJob> Jobs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    public static string PathOf(string dataDir) => Path.Combine(dataDir, FolderName);
    public static string? Root(ClientRuntime rt) => CardImages.Normalize(PathOf(rt.Config.DataDir));

    public static ImportManifest? ReadManifest(string dataDir)
    {
        var f = Path.Combine(PathOf(dataDir), ManifestName);
        if (!File.Exists(f)) return null;
        try { return JsonSerializer.Deserialize<ImportManifest>(File.ReadAllText(f), Json); }
        catch (JsonException) { return null; }
    }

    public const int MaxZipEntries = 200_000;
    public const long MaxZipBytes = 6L << 30;

    private static string Clean(string? path) => (path ?? "").Trim().Trim('"');

    /// <summary>True when the path is an existing file that ends in .zip.</summary>
    public static bool IsZip(string? path)
    {
        var p = Clean(path);
        return p.Length > 0 && p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(p);
    }

    /// <summary>Null when the source is usable: a wwwroot-style folder (images/ and/or data/, the server's folder, its
    /// wwwroot, a repository checkout, or just a pictures folder) or a .zip that holds such files.</summary>
    public static string? Validate(string? path, out string? root)
    {
        var p = Clean(path);
        if (p.Length > 0 && File.Exists(p))
        {
            root = null;
            if (!p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return "Pick a folder, or a .zip of the server or its pictures pack.";
            var full = Path.GetFullPath(p);
            try
            {
                using var z = ZipFile.OpenRead(full);
                if (!z.Entries.Any(e => MapZipName(e.FullName) is not null))
                    return "That zip has no pictures or name lists (an images or data folder). Use the server's zip, its pictures pack zip, or a download of its repository.";
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { return "That zip can't be read."; }
            root = full;
            return null;
        }
        root = CardImages.Normalize(path);
        if (root is null) return "No images or data folder there. Pick the old card server's folder, its wwwroot, its images folder, or a .zip.";
        if (CardImages.HasArea(root, "data") && CardImages.Resolve(root, "data", "MobileSuits.json", new[] { ".json" }) is null)
            return "There's no data/MobileSuits.json there, so it doesn't look like a card server wwwroot.";
        return null;
    }

    public static IReadOnlyList<object> CandidateList(ClientRuntime rt)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<object>();
        foreach (var raw in CardImages.Candidates(rt))
        {
            if (Validate(raw, out var n) is not null || n is null || !seen.Add(n)) continue;
            list.Add(new { path = n, label = n });
        }
        return list;
    }

    /// <summary>What an import would do: how many pictures are new and how many the local copy already has. Writes nothing.
    /// <paramref name="rt"/> is the Client (to compare with its local copy); without it every file counts as new.</summary>
    public static ImportResult Preview(string? folder, ClientRuntime? rt = null)
    {
        var err = Validate(folder, out var src);
        if (err is not null || src is null) throw new ApiException(400, "path", err ?? "Pick a wwwroot folder.");
        var dest = rt is null ? null : PathOf(rt.Config.DataDir);
        using var set = Open(src);
        var categories = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new ImportResult { Source = src, Total = set.Files.Count, Finished = true, Kind = set.Zip is null ? "folder" : "zip" };
        foreach (var f in set.Files)
        {
            var to = dest is null ? null : DestPath(dest, f.Area, f.RelUnderArea);
            var kind = Classify(f, to);
            Tally(result, f, kind, categories, f.Rel);
        }
        result.Categories = categories;
        result.DoneFiles = result.Copied + result.Updated + result.Unchanged + result.Skipped;
        return result;
    }

    private static void Tally(ImportResult result, Found f, string kind, Dictionary<string, int> categories, string rel)
    {
        var picture = f.Area.Equals("images", StringComparison.OrdinalIgnoreCase);
        if (kind == "skipped")
        {
            result.Skipped++;
            if (result.SkipReasons.Count < 20) result.SkipReasons.Add(rel + ": skipped (unreadable, too large, a link out, or not a regular file)");
            return;
        }
        if (kind == "copied") { result.Copied++; if (picture) result.PicturesAdded++; }
        else if (kind == "updated") result.Updated++;
        else { result.Unchanged++; if (picture) result.PicturesSkipped++; }
        categories[f.Category] = categories.GetValueOrDefault(f.Category) + 1;
    }

    public static ImportResult Run(ClientRuntime rt, string? folder, IProgress<ImportResult>? progress = null)
    {
        var err = Validate(folder, out var src);
        if (err is not null || src is null) throw new ApiException(400, "path", err ?? "Pick a wwwroot folder.");
        var dest = PathOf(rt.Config.DataDir);
        if (SamePath(src, dest)) throw new ApiException(400, "path", "That is already this Client's imported pictures folder.");
        Directory.CreateDirectory(dest);
        using var set = Open(src);
        var result = new ImportResult { Running = true, Source = src, Destination = dest, Total = set.Files.Count, Kind = set.Zip is null ? "folder" : "zip" };
        progress?.Report(result.Copy());
        var categories = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in set.Files)
        {
            var to = DestPath(dest, f.Area, f.RelUnderArea);
            try
            {
                var kind = to is null ? "skipped" : CopyOne(f, to);
                Tally(result, f, kind, categories, f.Rel);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                result.Skipped++;
                if (result.SkipReasons.Count < 20) result.SkipReasons.Add(f.Rel + ": " + ex.Message);
            }
            result.DoneFiles = result.Copied + result.Updated + result.Unchanged + result.Skipped;
            if (result.DoneFiles % 25 == 0 || result.DoneFiles == result.Total) progress?.Report(result.Copy());
        }
        result.Categories = categories;
        result.Running = false;
        result.Finished = true;
        result.ImportedAt = DateTimeOffset.UtcNow;
        // The manifest describes the whole local copy: every source imported so far (each once) and a fresh count of
        // what is on disk, so importing a second source or importing again never double counts.
        var prior = ReadManifest(rt.Config.DataDir);
        var sources = new List<string>(prior?.Sources ?? (prior?.Source is { Length: > 0 } one ? new List<string> { one } : new List<string>()));
        if (!sources.Contains(src, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)) sources.Add(src);
        if (sources.Count > 20) sources.RemoveRange(0, sources.Count - 20);
        var man = new ImportManifest
        {
            Source = src, Sources = sources, ImportedAt = result.ImportedAt.Value, Copied = result.Copied, Updated = result.Updated,
            Unchanged = result.Unchanged, Skipped = result.Skipped, PicturesAdded = result.PicturesAdded, PicturesSkipped = result.PicturesSkipped,
            Categories = Recount(dest),
        };
        AtomicSettings.Write(Path.Combine(dest, ManifestName), JsonSerializer.Serialize(man, Json), backup: false);
        CardImages.Invalidate();
        progress?.Report(result.Copy());
        rt.Log.Info("images", $"Imported pictures from {Path.GetFileName(src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}: {result.PicturesAdded} pictures added, {result.PicturesSkipped} already here and kept, {result.Copied - result.PicturesAdded} lists added, {result.Updated} lists updated, {result.Skipped} skipped.");
        return result;
    }

    /// <summary>What is on disk in the local copy, by category (the first folder under images, or "data").</summary>
    private static Dictionary<string, int> Recount(string dest)
    {
        var cats = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        void Walk(string area)
        {
            var dir = Path.Combine(dest, area);
            if (!Directory.Exists(dir)) return;
            var baseLen = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length + 1;
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (f.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
                var rel = Path.GetFullPath(f)[baseLen..].Replace('\\', '/');
                var k = Category(area, rel);
                cats[k] = cats.GetValueOrDefault(k) + 1;
            }
        }
        Walk("images"); Walk("data");
        return cats;
    }

    public static ImportResult Remove(ClientRuntime rt)
    {
        var dest = PathOf(rt.Config.DataDir);
        if (Directory.Exists(dest))
        {
            try { Directory.Delete(dest, true); }
            catch (IOException ex) { throw new ApiException(500, "images", "Couldn't remove the imported pictures: " + ex.Message); }
        }
        if (CardImages.Normalize(rt.Settings.ImageFolder) is { } set && SamePath(set, dest))
        {
            rt.Settings.ImageFolder = "";
            rt.Settings.Save(rt.Config.DataDir);
        }
        CardImages.Invalidate();
        rt.Log.Info("images", "Removed imported pictures.");
        return new ImportResult { Finished = true, Removed = true };
    }

    public static ImportResult? Job(ClientRuntime rt) => Jobs.TryGetValue(rt.Config.DataDir, out var j) ? j.Snapshot : null;

    public static ImportResult Start(ClientRuntime rt, string? folder)
    {
        var err = Validate(folder, out _);
        if (err is not null) throw new ApiException(400, "path", err);
        if (folder is { Length: > 0 } && !Path.IsPathFullyQualified(folder.Trim().Trim('"')))
            throw new ApiException(400, "path", "Use the full path of the old card server's folder, its wwwroot, its images folder, or a .zip.");
        var key = rt.Config.DataDir;
        var job = new ImportJob();
        if (Jobs.TryGetValue(key, out var cur) && cur.Snapshot.Running)
            throw new ApiException(409, "busy", "An import is already running.");
        Jobs[key] = job;
        job.Task = Task.Run(() =>
        {
            try { job.Update(Run(rt, folder, new Progress<ImportResult>(job.Update))); }
            catch (Exception ex)
            {
                var snap = job.Snapshot;
                snap.Running = false; snap.Finished = true;
                snap.Error = ex is ApiException a ? a.Message : "Import failed: " + ex.Message;
                job.Update(snap);
            }
        });
        return job.Snapshot;
    }

    internal static async Task Wait(ClientRuntime rt, TimeSpan? timeout = null)
    {
        if (!Jobs.TryGetValue(rt.Config.DataDir, out var j) || j.Task is null) return;
        var t = timeout ?? TimeSpan.FromSeconds(60);
        if (await Task.WhenAny(j.Task, Task.Delay(t)) != j.Task) throw new TimeoutException("Picture import did not finish in time.");
        await j.Task;
    }

    private readonly record struct Found(string Rel, string Area, string RelUnderArea, string Full, string AreaDir, string Category, long Max, ZipArchiveEntry? Entry = null);

    private sealed class SourceSet : IDisposable
    {
        public List<Found> Files { get; } = new();
        public ZipArchive? Zip { get; set; }
        public void Dispose() => Zip?.Dispose();
    }

    private static SourceSet Open(string src)
    {
        var set = new SourceSet();
        if (File.Exists(src))
        {
            ZipArchive z;
            try { z = ZipFile.OpenRead(src); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { throw new ApiException(400, "path", "That zip can't be read."); }
            set.Zip = z;
            long total = 0;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in z.Entries)
            {
                if (MapZipName(e.FullName) is not { } m) continue;
                var max = m.Area == "images" ? CardImages.MaxImageBytes : CardImages.MaxJsonBytes;
                // A name that appears twice in the zip, or a file too big to be a picture, is not read twice / at all.
                if (!seen.Add(m.Area + "/" + m.Rel)) continue;
                total += Math.Max(0, e.Length);
                if (set.Files.Count >= MaxZipEntries || total > MaxZipBytes)
                {
                    z.Dispose();
                    throw new ApiException(400, "path", "That zip is too large to import. Use the server's pictures pack zip or its repository download.");
                }
                set.Files.Add(new Found(m.Area + "/" + m.Rel, m.Area, m.Rel, e.FullName, "", Category(m.Area, m.Rel), max, e));
            }
            return set;
        }
        Add(src, "images", CardImages.ImageExt, CardImages.MaxImageBytes, set.Files);
        Add(src, "data", new[] { ".json" }, CardImages.MaxJsonBytes, set.Files);
        return set;
    }

    /// <summary>Maps a zip entry name to (area, path under it) when it is a picture under an images folder or a name
    /// list under a data folder at the root of the zip, under its single top folder, or under a wwwroot folder (so a
    /// server's release zip, its pictures pack and a repository download all work). Anything else, including the
    /// server's own program files, is ignored.</summary>
    internal static (string Area, string Rel)? MapZipName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.EndsWith('/') || name.EndsWith('\\')) return null;
        var parts = name.Replace('\\', '/').Split('/');
        if (parts.Any(p => p.Length == 0 || p is "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.Contains(':'))) return null;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            string? area = parts[i].Equals("images", StringComparison.OrdinalIgnoreCase) ? "images" : parts[i].Equals("data", StringComparison.OrdinalIgnoreCase) ? "data" : null;
            if (area is null) continue;
            // Only the first images/data folder counts, and only at a sensible place.
            var okPrefix = i == 0 || i == 1 || parts[i - 1].Equals("wwwroot", StringComparison.OrdinalIgnoreCase);
            if (!okPrefix) return null;
            var rel = string.Join('/', parts[(i + 1)..]);
            var ext = Path.GetExtension(rel);
            var allowed = area == "images" ? CardImages.ImageExt : new[] { ".json" };
            return allowed.Contains(ext, StringComparer.OrdinalIgnoreCase) ? (area, rel) : null;
        }
        return null;
    }

    private static void Add(string srcRoot, string area, string[] ext, long max, List<Found> files)
    {
        var fromDir = Path.Combine(srcRoot, area);
        if (!Directory.Exists(fromDir)) return;
        var baseDir = Path.GetFullPath(fromDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint };
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var file in Directory.EnumerateFiles(fromDir, "*", opts))
        {
            string full;
            try { full = Path.GetFullPath(file); } catch { continue; }
            if (!full.StartsWith(baseDir, cmp)) continue;
            var relUnder = full[baseDir.Length..].Replace('\\', '/');
            if (relUnder.Split('/').Any(p => p is "." or ".." || p.Length == 0 || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) continue;
            if (!ext.Contains(Path.GetExtension(full), StringComparer.OrdinalIgnoreCase)) continue;
            files.Add(new Found(area + "/" + relUnder, area, relUnder, full, fromDir, Category(area, relUnder), max));
        }
    }

    private static string Category(string area, string rel)
    {
        if (!string.Equals(area, "images", StringComparison.OrdinalIgnoreCase)) return "data";
        var slash = rel.IndexOf('/');
        return slash <= 0 ? "other" : rel[..slash];
    }

    private static string? DestPath(string destRoot, string area, string relUnder)
    {
        var destArea = Path.GetFullPath(Path.Combine(destRoot, area));
        var dest = Path.GetFullPath(Path.Combine(destArea, relUnder.Replace('/', Path.DirectorySeparatorChar)));
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var baseDir = destArea.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return dest.StartsWith(baseDir, cmp) ? dest : null;
    }

    private static bool IsPicture(Found f) => f.Area.Equals("images", StringComparison.OrdinalIgnoreCase);

    /// <summary>What copying would do, without writing: "copied" (new), "updated" (a name list that differs),
    /// "unchanged" (already here; a picture is never replaced) or "skipped".</summary>
    private static string Classify(Found f, string? to)
    {
        if (!TryLength(f, out var len, out _, out _) || len > f.Max) return "skipped";
        if (to is not null && File.Exists(to))
        {
            if (IsPicture(f)) return "unchanged";
            return new FileInfo(to).Length == len ? "unchanged" : "updated";
        }
        return "copied";
    }

    private static string CopyOne(Found f, string to)
    {
        if (!TryLength(f, out var len, out var mtime, out var from) || len > f.Max) return "skipped";
        var picture = IsPicture(f);
        var exists = File.Exists(to);
        if (exists && picture) return "unchanged";   // never overwrite or duplicate a picture
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        if (exists && new FileInfo(to).Length == len && (f.Entry is not null ? SameContent(f, to) : SameContent(from!, to))) return "unchanged";
        var part = to + "." + Guid.NewGuid().ToString("n")[..8] + ".part";
        try
        {
            using (var input = f.Entry is not null ? f.Entry.Open() : new FileStream(from!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buf = new byte[81920];
                long n = 0; int r;
                while ((r = input.Read(buf, 0, buf.Length)) > 0)
                {
                    n += r;
                    if (n > f.Max) { output.Dispose(); File.Delete(part); return "skipped"; }
                    output.Write(buf, 0, r);
                }
            }
            if (picture)
            {
                // CreateNew semantics: a picture another import just wrote wins, ours is dropped.
                try { File.Move(part, to, overwrite: false); }
                catch (IOException) when (File.Exists(to)) { File.Delete(part); return "unchanged"; }
                return "copied";
            }
            File.Move(part, to, overwrite: true);
            return exists ? "updated" : "copied";
        }
        finally { if (File.Exists(part)) { try { File.Delete(part); } catch (IOException) { } } }
    }

    private static bool SameContent(string a, string b)
    {
        try { return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b)); }
        catch (IOException) { return false; }
    }

    private static bool SameContent(Found f, string to)
    {
        try
        {
            using var s = f.Entry!.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray().AsSpan().SequenceEqual(File.ReadAllBytes(to));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { return false; }
    }

    /// <summary>Length (and time) of the source file; for a folder source it also resolves a link and refuses one that
    /// leads outside the folder, a directory, or a missing file.</summary>
    private static bool TryLength(Found f, out long length, out DateTime mtime, out string? from)
    {
        length = 0; mtime = DateTime.UtcNow; from = null;
        if (f.Entry is not null) { length = f.Entry.Length; mtime = f.Entry.LastWriteTime.UtcDateTime; return true; }
        FileInfo fi;
        try { fi = new FileInfo(f.Full); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var areaBase = Path.GetFullPath(f.AreaDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = f.Full;
        try
        {
            if (fi.LinkTarget is not null)
            {
                var target = fi.ResolveLinkTarget(true)?.FullName;
                if (target is null || !Path.GetFullPath(target).StartsWith(areaBase, cmp)) return false;
                path = target;
                fi = new FileInfo(path);
            }
        }
        catch (IOException) { return false; }
        if (!fi.Exists || (fi.Attributes & FileAttributes.Directory) != 0) return false;
        length = fi.Length; mtime = fi.LastWriteTimeUtc; from = path;
        return true;
    }

    private static bool SamePath(string a, string b)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(
            Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), cmp);
    }

    private sealed class ImportJob
    {
        private readonly object Gate = new();
        public ImportResult Snapshot { get; private set; } = new() { Running = true };
        public Task? Task { get; set; }
        public void Update(ImportResult r) { lock (Gate) Snapshot = r.Copy(); }
    }
}

public sealed class ImportManifest
{
    public string? Source { get; set; }
    /// <summary>Every source imported into this copy, each listed once.</summary>
    public List<string> Sources { get; set; } = new();
    public DateTimeOffset ImportedAt { get; set; }
    public int PicturesAdded { get; set; }
    public int PicturesSkipped { get; set; }
    public int Copied { get; set; }
    public int Updated { get; set; }
    public int Unchanged { get; set; }
    public int Skipped { get; set; }
    public Dictionary<string, int> Categories { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ImportResult
{
    public bool Running { get; set; }
    public bool Finished { get; set; }
    public bool Removed { get; set; }
    public string? Error { get; set; }
    public string? Source { get; set; }
    public string? Destination { get; set; }
    public int Total { get; set; }
    public int DoneFiles { get; set; }
    public int Copied { get; set; }
    public int Updated { get; set; }
    public int Unchanged { get; set; }
    public int Skipped { get; set; }
    /// <summary>Pictures this run added (they were missing here).</summary>
    public int PicturesAdded { get; set; }
    /// <summary>Pictures this run skipped because the local copy already has them (never replaced, never added twice).</summary>
    public int PicturesSkipped { get; set; }
    /// <summary>"folder" or "zip".</summary>
    public string? Kind { get; set; }
    public DateTimeOffset? ImportedAt { get; set; }
    public Dictionary<string, int> Categories { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> SkipReasons { get; set; } = new();
    public ImportResult Copy() => new()
    {
        Running = Running, Finished = Finished, Removed = Removed, Error = Error, Source = Source, Destination = Destination,
        Total = Total, DoneFiles = DoneFiles, Copied = Copied, Updated = Updated, Unchanged = Unchanged, Skipped = Skipped,
        PicturesAdded = PicturesAdded, PicturesSkipped = PicturesSkipped, Kind = Kind,
        ImportedAt = ImportedAt, Categories = new Dictionary<string, int>(Categories, StringComparer.OrdinalIgnoreCase),
        SkipReasons = new List<string>(SkipReasons),
    };
}
