using System.Collections.Concurrent;
using System.Text.Json;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-19, updated 2026-11-21] Pictures and name lists for the card editor, Current room, the post-match summary,
/// Friends, Teams and seat pages, read at runtime from the user's own files. Preferred source is a copy imported into
/// the Client's data/pictures folder; if a file isn't there, the Client falls back to the folder in Settings (Image
/// source) or a detected one (the old card server's wwwroot next to a game folder, the old server folder the operator
/// imported cards from, or a folder holding "images"). Nothing is bundled. The Client only serves image files under
/// &lt;root&gt;/images and JSON files under &lt;root&gt;/data, read-only, to a signed-in card owner or the operator. Paths are
/// resolved and must stay inside the root (no "..", no absolute parts, no links out); only .webp/.png/.jpg/.jpeg/.gif
/// and .json are served. Missing files are a plain 404 and the page shows a text tile instead.
/// </summary>
public static class CardImages
{
    public static readonly string[] ImageExt = { ".webp", ".png", ".jpg", ".jpeg", ".gif" };
    public const long MaxImageBytes = 16L << 20, MaxJsonBytes = 8L << 20;
    private static readonly ConcurrentDictionary<string, Dictionary<string, string>> DirIndex = new(StringComparer.Ordinal);

    /// <summary>The folder that holds images/ (and usually data/), from a path the operator typed: the old server
    /// folder, its wwwroot, or the images folder itself. Null when none of those has an images or data folder.</summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string full;
        try { full = Path.GetFullPath(path.Trim().Trim('"')); } catch { return null; }
        if (!Directory.Exists(full)) return null;
        if (Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Equals("images", StringComparison.OrdinalIgnoreCase))
            full = Path.GetDirectoryName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))!;
        foreach (var c in new[] { full, Path.Combine(full, "wwwroot"), Path.Combine(full, "WebUIInfinite", "Client", "wwwroot") })
            if (HasDir(c, "images") || HasDir(c, "data")) return c;
        return null;
    }

    private static bool HasDir(string root, string name) => Find(root, name, dir: true) is not null;
    internal static bool HasArea(string root, string name) => HasDir(root, name);
    public static void Invalidate() => DirIndex.Clear();

    /// <summary>Places to look when no folder is set: next to each game folder (its _re\mm-server, the old server
    /// layout) and the old server folder of the last import (meta recorded by the import page).</summary>
    public static IEnumerable<string> Candidates(ClientRuntime rt)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<string> Raw()
        {
            foreach (var f in SafeFolders(rt))
            {
                yield return Path.Combine(f, "_re", "mm-server");
                yield return Path.Combine(f, "mm-server");
                var parent = Path.GetDirectoryName(f.TrimEnd(Path.DirectorySeparatorChar));
                if (parent is not null) { yield return Path.Combine(parent, "_re", "mm-server"); yield return Path.Combine(parent, "mm-server"); }
            }
            if (rt.Settings.OldServerFolder is { Length: > 0 } old) yield return old;
        }
        foreach (var r in Raw()) if (seen.Add(r)) yield return r;
    }

    private static IEnumerable<string> SafeFolders(ClientRuntime rt)
    {
        try { return rt.Games.List().Select(g => g.Path).Where(p => !string.IsNullOrWhiteSpace(p)).ToList(); }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>The live folder (Settings, or the first detected one). Does not include an imported copy.</summary>
    public static (string? Root, bool Detected) LiveRoot(ClientRuntime rt)
    {
        if (Normalize(rt.Settings.ImageFolder) is { } set) return (set, false);
        foreach (var c in Candidates(rt)) if (Normalize(c) is { } d) return (d, true);
        return (null, false);
    }

    /// <summary>The preferred root: an imported copy in data/pictures, else the live folder.</summary>
    public static (string? Root, bool Detected) Root(ClientRuntime rt)
    {
        if (CardImageImport.Root(rt) is { } imp) return (imp, false);
        return LiveRoot(rt);
    }

    /// <summary>Finds a file in the imported copy first, then in the live folder. Null if neither has it.
    /// [2026-12-13 picture packs] A picture missing under the path the pages ask for is looked up again under the
    /// other picture pack layout (see <see cref="PicturePackAliases"/>), in the imported copy and then the live folder.</summary>
    public static string? ResolveServed(ClientRuntime rt, string area, string rel, string[] ext)
    {
        var imp = CardImageImport.Root(rt);
        if (imp is not null)
        {
            var hit = Resolve(imp, area, rel, ext);
            if (hit is not null) return hit;
        }
        var (live, _) = LiveRoot(rt);
        var direct = live is null ? null : Resolve(live, area, rel, ext);
        if (direct is not null || !area.Equals("images", StringComparison.OrdinalIgnoreCase)) return direct;
        foreach (var alt in PicturePackAliases.For(rel))
        {
            if (imp is not null && Resolve(imp, area, alt, ext) is { } a) return a;
            if (live is not null && Resolve(live, area, alt, ext) is { } b) return b;
        }
        return null;
    }

    /// <summary>A child of <paramref name="dir"/> by name, ignoring case (old files mix 100_0.webp and 100_0.WEBP).</summary>
    private static string? Find(string parent, string name, bool dir = false)
    {
        var wantDir = dir;
        var exact = Path.Combine(parent, name);
        if (wantDir ? Directory.Exists(exact) : File.Exists(exact)) return exact;
        if (!Directory.Exists(parent)) return null;
        var idx = DirIndex.GetOrAdd(parent + (wantDir ? "|d" : "|f"), _ =>
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var e in wantDir ? Directory.EnumerateDirectories(parent) : Directory.EnumerateFiles(parent))
                    d.TryAdd(Path.GetFileName(e), e);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return d;
        });
        return idx.TryGetValue(name, out var hit) ? hit : null;
    }

    /// <summary>Resolves "mobile_suits/1.webp" under root/&lt;area&gt;. Null for anything unsafe or missing.</summary>
    public static string? Resolve(string root, string area, string rel, string[] allowedExt)
    {
        if (string.IsNullOrWhiteSpace(rel) || rel.Length > 260) return null;
        rel = rel.Replace('\\', '/');
        if (rel.StartsWith('/') || rel.Contains(':') || rel.Contains('\0')) return null;
        var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p is "." or ".." || p.Any(char.IsControl))) return null;
        if (!allowedExt.Contains(Path.GetExtension(parts[^1]), StringComparer.OrdinalIgnoreCase)) return null;
        var cur = Find(root, area, dir: true);
        if (cur is null) return null;
        for (var i = 0; i < parts.Length - 1; i++) { cur = Find(cur, parts[i], dir: true); if (cur is null) return null; }
        var file = Find(cur, parts[^1]);
        if (file is null) return null;
        // must stay inside root/area, also after following links
        var baseDir = Path.GetFullPath(Path.Combine(root, area)).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(file);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var areaDir = Path.GetFullPath(Find(root, area, dir: true)!).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(baseDir, cmp) && !full.StartsWith(areaDir, cmp)) return null;
        try
        {
            var fi = new FileInfo(full);
            if (fi.LinkTarget is not null)
            {
                var target = fi.ResolveLinkTarget(true)?.FullName;
                if (target is null || !(target.StartsWith(baseDir, cmp) || target.StartsWith(areaDir, cmp))) return null;
            }
        }
        catch (IOException) { return null; }
        return full;
    }

    private static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".webp" => "image/webp", ".png" => "image/png", ".gif" => "image/gif", ".json" => "application/json; charset=utf-8", _ => "image/jpeg",
    };

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        var sec = rt.Security;
        void Reader(HttpContext h)
        {
            if (sec.OwnerSession(h) is null && !sec.Operator(h)) throw new ApiException(401, "signed_out", "Sign in with your card first.");
        }
        IResult Serve(HttpContext h, string area, string? rel, string[] ext, long max)
        {
            Reader(h);
            var file = ResolveServed(rt, area, rel ?? "", ext);
            if (file is null) return Results.NotFound();
            var fi = new FileInfo(file);
            if (fi.Length > max) return Results.NotFound();
            h.Response.Headers.CacheControl = "private, max-age=86400";
            h.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.File(file, Mime(file), enableRangeProcessing: false);
        }
        app.MapGet("/cardedit.css", () => ClientWeb.Static(ClientWeb.Asset("cardedit.css"), "text/css; charset=utf-8"));
        app.MapGet("/api/img/{**path}", (HttpContext h, string? path) => Serve(h, "images", path, ImageExt, MaxImageBytes));
        app.MapGet("/api/catalog/{**path}", (HttpContext h, string? path) => Serve(h, "data", path, new[] { ".json" }, MaxJsonBytes));
        // [2026-12-08] the game's class plates, made from this PC's own game files into the local cache (Local/GameFiles/ClassPlates)
        IEnumerable<string> GameDirs() => SafeFolders(rt);
        app.MapGet("/api/classplates", (HttpContext h) =>
        {
            Reader(h);
            var cp = Exvs2.CardServer.Local.GameFiles.ClassPlates.For(rt.Config.DataDir);
            cp.Ensure(GameDirs);
            h.Response.Headers.CacheControl = "no-store";
            return Results.Json(new { ready = cp.Ready, busy = cp.Busy });
        });
        app.MapGet("/api/classplate/{cls:int}", (HttpContext h, int cls) =>
        {
            Reader(h);
            var file = Exvs2.CardServer.Local.GameFiles.ClassPlates.For(rt.Config.DataDir).PathOf(cls);
            if (file is null) return Results.NotFound();
            h.Response.Headers.CacheControl = "private, max-age=86400";
            h.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.File(file, "image/png", enableRangeProcessing: false);
        });
        // [2026-12-06 room data] every suit name this Client knows (image folder, own labels, learned from its servers)
        app.MapGet("/api/suit-names", (HttpContext h) =>
        {
            Reader(h);
            h.Response.Headers.CacheControl = "private, max-age=300";
            return Results.Json(new { suits = SuitNames.All(rt) });
        });
        app.MapGet("/api/imagesource", (HttpContext h) =>
        {
            Reader(h);
            var (live, liveDetected) = LiveRoot(rt);
            var importedRoot = CardImageImport.Root(rt);
            var (root, detected) = Root(rt);
            var op = sec.Operator(h);
            var man = CardImageImport.ReadManifest(rt.Config.DataDir);
            var job = CardImageImport.Job(rt);
            return Results.Json(new
            {
                available = root is not null,
                images = root is not null && HasDir(root, "images"),
                data = root is not null && HasDir(root, "data"),
                detected,
                source = importedRoot is not null ? "imported" : live is null ? "none" : liveDetected ? "detected" : "setting",
                folder = op ? root : null,
                setting = op ? rt.Settings.ImageFolder : null,
                liveFolder = op ? live : null,
                imported = importedRoot is not null,
                importedFolder = op ? importedRoot : null,
                importedFrom = op ? man?.Source : null,
                importedAt = man?.ImportedAt,
                categories = man?.Categories,
                copied = man?.Copied,
                updated = man?.Updated,
                unchanged = man?.Unchanged,
                skipped = man?.Skipped,
                candidates = op ? CardImageImport.CandidateList(rt) : Array.Empty<object>(),
                import = job is null ? null : new
                {
                    job.Running, job.Finished, job.Removed, job.Error, job.Source, job.Total, job.DoneFiles,
                    job.Copied, job.Updated, job.Unchanged, job.Skipped, job.PicturesAdded, job.PicturesSkipped, job.Kind, job.ImportedAt, job.Categories, job.SkipReasons,
                },
            });
        });
        app.MapPost("/api/op/imagesource", async (HttpContext h) =>
        {
            if (!sec.Operator(h)) throw new ApiException(403, "operator", "Only the operator can change this.");
            if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI.");
            var body = await JsonSerializer.DeserializeAsync<Dictionary<string, string?>>(h.Request.Body, cancellationToken: h.RequestAborted) ?? new();
            var path = (body.GetValueOrDefault("folder") ?? "").Trim().Trim('"');
            if (path.Length > 0)
            {
                if (!Path.IsPathFullyQualified(path)) throw new ApiException(400, "path", "Use the full path of the folder (the old card server folder, its wwwroot, or its images folder).");
                if (Normalize(path) is null) throw new ApiException(400, "path", "No images or data folder there. Pick the old card server folder, its wwwroot, or its images folder.");
                path = Path.GetFullPath(path);
            }
            rt.Settings.ImageFolder = path;
            rt.Settings.Save(rt.Config.DataDir);
            Invalidate();
            rt.Log.Info("images", path.Length > 0 ? "Image source folder set." : "Image source folder cleared (detect automatically).");
            var (live, detected) = LiveRoot(rt);
            var imported = CardImageImport.Root(rt);
            return Results.Json(new { available = imported is not null || live is not null, folder = imported ?? live, liveFolder = live, detected, setting = rt.Settings.ImageFolder, imported = imported is not null });
        });
        async Task<string?> ReadFolder(HttpContext h)
        {
            var body = await JsonSerializer.DeserializeAsync<Dictionary<string, string?>>(h.Request.Body, cancellationToken: h.RequestAborted) ?? new();
            return (body.GetValueOrDefault("folder") ?? "").Trim().Trim('"');
        }
        void NeedOp(HttpContext h)
        {
            if (!sec.Operator(h)) throw new ApiException(403, "operator", "Only the operator can change this.");
            if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI.");
        }
        app.MapPost("/api/op/images/import/preview", async (HttpContext h) =>
        {
            NeedOp(h);
            return Results.Json(CardImageImport.Preview(await ReadFolder(h), rt));
        });
        app.MapPost("/api/op/images/import", async (HttpContext h) =>
        {
            NeedOp(h);
            return Results.Json(CardImageImport.Start(rt, await ReadFolder(h)));
        });
        app.MapGet("/api/op/images/import", (HttpContext h) =>
        {
            if (!sec.Operator(h)) throw new ApiException(403, "operator", "Only the operator can change this.");
            var job = CardImageImport.Job(rt);
            var man = CardImageImport.ReadManifest(rt.Config.DataDir);
            var imp = CardImageImport.Root(rt);
            if (job is not null) return Results.Json(new
            {
                job.Running, job.Finished, job.Removed, job.Error, job.Source, job.Destination, job.Total, job.DoneFiles,
                job.Copied, job.Updated, job.Unchanged, job.Skipped, job.PicturesAdded, job.PicturesSkipped, job.Kind, job.ImportedAt, job.Categories, job.SkipReasons,
                imported = imp is not null, importedFolder = imp, importedFrom = man?.Source,
            });
            return Results.Json(new
            {
                running = false, finished = man is not null, imported = imp is not null, importedFolder = imp,
                importedFrom = man?.Source, source = man?.Source, importedAt = man?.ImportedAt, categories = man?.Categories,
                copied = man?.Copied ?? 0, updated = man?.Updated ?? 0, unchanged = man?.Unchanged ?? 0, skipped = man?.Skipped ?? 0,
                picturesAdded = man?.PicturesAdded ?? 0, picturesSkipped = man?.PicturesSkipped ?? 0, sources = man?.Sources,
            });
        });
        app.MapPost("/api/op/images/imported/remove", (HttpContext h) =>
        {
            NeedOp(h);
            return Results.Json(CardImageImport.Remove(rt));
        });
    }
}
