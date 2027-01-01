using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>Operator choices for game-folder hook and config backups. Keep = 0 means keep every copy (the default); a positive number is an explicit cap and is the only time old backups are removed.</summary>
public sealed class FolderBackupOptions
{
    public bool BackupOtherHooks { get; set; } = true;
    public bool BackupConfigs { get; set; } = true;
    /// <summary>0 (default) = keep all. Greater than 0 = keep at most this many entries of each kind in a folder, oldest first.</summary>
    public int Keep { get; set; }
}

/// <summary>One catalogued copy under <c>exvs2-backups/</c> in a game folder.</summary>
public sealed class BackupEntry
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";        // hook | config
    public string Source { get; set; } = "";      // ours | third-party | user
    public string OriginalName { get; set; } = "";
    public string RelPath { get; set; } = "";
    public string? Sha256 { get; set; }
    public string? Version { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// Timestamped hook and config copies in <c>exvs2-backups/</c> (hooks/ and configs/ plus a manifest).
/// Existing files are copied or moved here; they are never deleted unless the operator sets a keep limit.
/// Restoring a hook that is not official leaves online play blocked.
/// </summary>
public sealed class FolderBackups
{
    public const string DirName = "exvs2-backups", ManifestName = "manifest.json";
    public const string KindHook = "hook", KindConfig = "config", KindCardReader = "card-reader";
    public const string SourceOurs = "ours", SourceThirdParty = "third-party", SourceUser = "user";

    public static readonly string[] ConfigNames =
    {
        HookDllSettings.IniName, "exvs2-frametiming.ini", GameFolderService.ConfigIni, GameFolderService.LmIni, "SnowLauncher.ini",
    };

    /// <summary>Proxy-style DLLs that may be someone else's hook (not compiler or vendor fix DLLs).</summary>
    public static bool IsProxyDll(string fileName)
    {
        var n = Path.GetFileName(fileName);
        if (n.Length == 0 || !n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return false;
        return n.StartsWith("XINPUT", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("DINPUT", StringComparison.OrdinalIgnoreCase)
            || n.Equals("d3d8.dll", StringComparison.OrdinalIgnoreCase)
            || n.Equals("d3d9.dll", StringComparison.OrdinalIgnoreCase)
            || n.Equals("d3d11.dll", StringComparison.OrdinalIgnoreCase)
            || n.Equals("dxgi.dll", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsConfigName(string fileName)
    {
        var n = Path.GetFileName(fileName);
        return ConfigNames.Any(c => c.Equals(n, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The live card-reader DLL only (<c>bngrw.dll</c>). Never <c>bngrw_orig.dll</c>.</summary>
    public static bool IsCardReaderName(string fileName) =>
        Path.GetFileName(fileName).Equals(CardReaderTrust.FileName, StringComparison.OrdinalIgnoreCase);

    readonly object _gate = new();
    readonly Func<DateTimeOffset> _now;
    public Func<FolderBackupOptions> Options { get; set; } = () => new();
    public Func<string, bool>? OfficialSha { get; set; }
    /// <summary>True when a bngrw.dll SHA-256 is on the Client's supported list (not a local test override).</summary>
    public Func<string, bool>? SupportedCardSha { get; set; }
    public Func<string?>? ShippedVersion { get; set; }
    /// <summary>Tests: open a directory without a shell. Production uses the OS file manager.</summary>
    public Func<string, string?>? OpenDir { get; set; }
    /// <summary>Tests: open a registered game folder without a shell.</summary>
    public Func<string, string?>? OpenGameDir { get; set; }

    public FolderBackups(Func<DateTimeOffset>? now = null) => _now = now ?? (() => DateTimeOffset.Now);

    public static string BackupRoot(string folder) => Path.Combine(Path.GetFullPath(folder), DirName);

    public IReadOnlyList<BackupEntry> List(string folder)
    {
        folder = Path.GetFullPath(folder);
        lock (_gate) return Load(folder);
    }

    /// <summary>
    /// Copies (or, when <paramref name="move"/> is true, renames) an existing file into the catalog.
    /// Hook files being replaced should use <paramref name="move"/> so the live file is not deleted.
    /// Null when the file is missing, unchanged from the latest copy, or skipped by options (unless <paramref name="force"/>).
    /// </summary>
    public BackupEntry? Snapshot(string folder, string path, bool force = false, bool move = false, string? note = null)
    {
        folder = Path.GetFullPath(folder);
        path = Path.GetFullPath(path);
        lock (_gate) return SnapshotLocked(folder, path, force, move, note);
    }

    BackupEntry? SnapshotLocked(string folder, string path, bool force, bool move, string? note)
    {
        if (!File.Exists(path)) return null;
        var name = Path.GetFileName(path);
        var hook = IsProxyDll(name);
        var config = IsConfigName(name);
        var reader = IsCardReaderName(name);
        if (!hook && !config && !reader) return null;
        var opt = Options() ?? new();
        if (!force)
        {
            if (hook && !name.Equals(ExeFingerprints.HookDllName, StringComparison.OrdinalIgnoreCase) && !opt.BackupOtherHooks) return null;
            if (config && !opt.BackupConfigs) return null;
        }
        var sha = HashOf(path);
        var all = Load(folder);
        var kind0 = hook ? KindHook : reader ? KindCardReader : KindConfig;
        var last = all.LastOrDefault(e => e.OriginalName.Equals(name, StringComparison.OrdinalIgnoreCase) && e.Kind == kind0);
        // A copy of bytes already in the catalog can be skipped. A move must still take the live file aside into a
        // unique new backup so a replace can go through; never reuse an old backup name or leave the live file in place.
        if (!move && last is { Sha256: { } prev } && sha is not null && prev.Equals(sha, StringComparison.OrdinalIgnoreCase))
            return last;
        var kind = kind0;
        var source = hook ? (sha is not null && Official(sha) ? SourceOurs : SourceThirdParty) : SourceUser;
        var stamp = _now().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var rel = Path.Combine(kind == KindHook ? "hooks" : kind == KindCardReader ? "card-readers" : "configs", stamp + "-" + SafeName(name));
        var dest = Path.Combine(BackupRoot(folder), rel);
        dest = BackupNames.Unique(dest);
        rel = Path.GetRelativePath(BackupRoot(folder), dest);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (move) File.Move(path, dest);
        else File.Copy(path, dest, overwrite: false);
        var entry = new BackupEntry
        {
            Id = stamp + "-" + Guid.NewGuid().ToString("n")[..8],
            Kind = kind,
            Source = source,
            OriginalName = name,
            RelPath = rel.Replace('\\', '/'),
            Sha256 = sha ?? HashOf(dest),
            Version = source == SourceOurs ? TryVersion() : null,
            Note = note,
            At = _now(),
        };
        all.Add(entry);
        PruneLocked(folder, all, opt);
        Save(folder, all);
        return entry;
    }

    /// <summary>Backs up every hook, config and card reader already in the folder (Setup and the Settings "Back up now" button).</summary>
    public IReadOnlyList<BackupEntry> SnapshotExisting(string folder, string? note = "Manual backup")
    {
        folder = Path.GetFullPath(folder);
        var list = new List<BackupEntry>();
        if (!Directory.Exists(folder)) return list;
        foreach (var path in Directory.GetFiles(folder))
        {
            try
            {
                if (Snapshot(folder, path, force: true, move: false, note: note) is { } e
                    && !list.Any(x => x.Id == e.Id))
                    list.Add(e);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return list;
    }

    /// <summary>
    /// Restores a catalogued copy. The file currently in the folder is snapshotted first (renamed for hooks, copied for configs), never deleted.
    /// Blocked while the cab is running. A restored unofficial hook is allowed; the caller should tell the operator that online play will be blocked.
    /// </summary>
    public RestoreResult Restore(string folder, string id, ICabRunningCheck running)
    {
        folder = Path.GetFullPath(folder);
        if (running.RunningIn(folder) is { } why)
            throw new GameFolderException("Can't restore while the game in this folder is running (" + why + "). Close the cab first.");
        if (CabRunningCheck.ProgramRunningFrom(folder) is { } also)
            throw new GameFolderException("Can't restore while the game in this folder is running (" + also + "). Close the cab first.");
        lock (_gate)
        {
            var all = Load(folder);
            var entry = all.FirstOrDefault(e => e.Id == id) ?? throw new GameFolderException("That backup isn't in this folder's catalog.");
            var src = Path.GetFullPath(Path.Combine(BackupRoot(folder), entry.RelPath.Replace('/', Path.DirectorySeparatorChar)));
            var backupRoot = Path.GetFullPath(BackupRoot(folder)).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!src.StartsWith(backupRoot, StringComparison.OrdinalIgnoreCase) || entry.RelPath.Split('/', '\\').Any(p => p is "." or ".."))
                throw new GameFolderException("That backup path is not valid.");
            if (!File.Exists(src)) throw new GameFolderException("The backup file is missing; nothing was changed.");
            var destName = Path.GetFileName(entry.OriginalName);
            if (string.IsNullOrEmpty(destName) || destName != entry.OriginalName) throw new GameFolderException("That backup path is not valid.");
            var dest = Path.GetFullPath(Path.Combine(folder, destName));
            var folderRoot = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!dest.StartsWith(folderRoot, StringComparison.OrdinalIgnoreCase)) throw new GameFolderException("That backup path is not valid.");
            if (File.Exists(dest))
                SnapshotLocked(folder, dest, force: true, move: entry.Kind == KindHook, note: "Replaced by restore");
            // After a hook move, dest is gone; write the restored copy.
            var tmp = dest + ".tmp-restore";
            File.Copy(src, tmp, overwrite: true);
            File.Move(tmp, dest, overwrite: true);
            var unofficial = entry.Kind == KindHook && (entry.Sha256 is null || !Official(entry.Sha256));
            var unsupportedCard = entry.Kind == KindCardReader && (entry.Sha256 is null || !SupportedCard(entry.Sha256));
            var msg = "Restored " + entry.OriginalName + " from the backup taken " + entry.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + ".";
            if (unofficial)
                msg += " This hook isn't the official EXVS2 hook, so online play and matchmaking will be blocked until the official hook is installed again.";
            if (unsupportedCard)
                msg += " This card reader isn't a supported one, so online play stays off until a supported one is in this folder.";
            return new RestoreResult(entry, unofficial, msg, unsupportedCard);
        }
    }

    public string? Open(string folder)
    {
        folder = Path.GetFullPath(folder);
        var dir = BackupRoot(folder);
        Directory.CreateDirectory(dir);
        if (OpenDir is { } o) return o(dir);
        return OpenWithShell(dir);
    }

    /// <summary>[2026-12-13] Open a game folder that is already registered with the Client (the caller looks it up by id or name; a
    /// path from a request is never passed in). Null when the file manager was started, otherwise one plain line.</summary>
    public string? OpenGameFolder(string registeredPath)
    {
        string dir;
        try { dir = Path.GetFullPath(registeredPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return MissingFolderMessage; }
        if (!Directory.Exists(dir)) return MissingFolderMessage;
        if (OpenGameDir is { } o) return o(dir);
        return OpenWithShell(dir);
    }

    public const string MissingFolderMessage = "This game folder is missing. Check that its drive is connected.";

    public static string? OpenWithShell(string dir)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = "explorer.exe", UseShellExecute = false, ArgumentList = { dir } });
                return null;
            }
            var psi = new System.Diagnostics.ProcessStartInfo { FileName = "xdg-open", UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            psi.ArgumentList.Add(dir);
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("FLATPAK_ID")))
            {
                psi.FileName = "flatpak-spawn";
                psi.ArgumentList.Clear();
                psi.ArgumentList.Add("--host");
                psi.ArgumentList.Add("xdg-open");
                psi.ArgumentList.Add(dir);
            }
            System.Diagnostics.Process.Start(psi);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return "Couldn't open the folder: " + ex.Message;
        }
    }

    bool Official(string sha) => OfficialSha?.Invoke(sha) == true;

    bool SupportedCard(string sha) => SupportedCardSha?.Invoke(sha) == true;

    string? TryVersion()
    {
        try { return ShippedVersion?.Invoke(); } catch (IOException) { return null; }
    }

    static string SafeName(string name)
    {
        var n = Path.GetFileName(name);
        foreach (var c in Path.GetInvalidFileNameChars()) n = n.Replace(c, '_');
        return n.Length == 0 ? "file" : n;
    }

    static string? HashOf(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    List<BackupEntry> Load(string folder)
    {
        var f = Path.Combine(BackupRoot(folder), ManifestName);
        if (!File.Exists(f)) return new();
        try { return JsonSerializer.Deserialize<List<BackupEntry>>(File.ReadAllText(f), Json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    void Save(string folder, List<BackupEntry> all)
    {
        var root = BackupRoot(folder);
        Directory.CreateDirectory(root);
        var f = Path.Combine(root, ManifestName);
        var tmp = f + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(all, Json));
        File.Move(tmp, f, true);
    }

    /// <summary>Removes oldest entries of a kind only when Keep is a positive, explicit cap. Live game files are never touched.</summary>
    void PruneLocked(string folder, List<BackupEntry> all, FolderBackupOptions opt)
    {
        if (opt.Keep <= 0) return;
        foreach (var kind in new[] { KindHook, KindConfig, KindCardReader })
        {
            var extra = all.Where(e => e.Kind == kind).OrderBy(e => e.At).ThenBy(e => e.Id).SkipLast(opt.Keep).ToList();
            foreach (var e in extra)
            {
                try
                {
                    var p = Path.GetFullPath(Path.Combine(BackupRoot(folder), e.RelPath.Replace('/', Path.DirectorySeparatorChar)));
                    var root = Path.GetFullPath(BackupRoot(folder)).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (!p.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
                    if (File.Exists(p)) File.Delete(p);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                all.Remove(e);
            }
        }
    }

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

public sealed record RestoreResult(BackupEntry Entry, bool UnofficialHook, string Message, bool UnsupportedCardReader = false);
