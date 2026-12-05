using System.Text.Json;
using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Core.Config;

/// <summary>How this Client was installed: a portable folder, an AppImage, a Flatpak, or a distro / AUR package.</summary>
public enum PackageKind { Portable, AppImage, Flatpak, Pacman, System }

/// <summary>
/// [2026-11-29] Detects the install type and the XDG config / data folders used when the program folder is
/// read-only (AppImage, Flatpak, /opt). A portable copy next to a writable binary is left as it is.
/// Migration from an older folder is a copy only; nothing is deleted.
/// </summary>
public sealed class AppInstall
{
    public const string AppId = "exvs2-client";
    public const string FlatpakIdDefault = "org.serveromega.Exvs2Client";
    public const string PacmanName = "exvs2-client";
    public const string LegacyConfigFolder = "EXVS2 Client";
    public const string MarkerFileName = "package-kind";
    public const string ConfigFileName = ConfigLoader.FileName;

    public string? FlatpakId { get; init; }
    public string? AppImagePath { get; init; }
    public string? PackageEnv { get; init; }
    public string? ProcessPath { get; init; }
    public string BaseDirectory { get; init; } = "";
    public string Home { get; init; } = "";
    public string? ConfigHome { get; init; }
    public string? DataHome { get; init; }
    public bool? ExeDirWritable { get; init; }
    public string? MarkerKind { get; init; }
    public bool IsWindows { get; init; } = OperatingSystem.IsWindows();

    /// <summary>Read the process environment. Tests build an instance instead.</summary>
    public static AppInstall FromEnvironment()
    {
        var exe = Environment.ProcessPath;
        var baseDir = AppContext.BaseDirectory;
        string? marker = null;
        try
        {
            var m = Path.Combine(baseDir, MarkerFileName);
            if (File.Exists(m) && new FileInfo(m).Length is > 0 and < 256) marker = File.ReadAllText(m).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return new AppInstall
        {
            FlatpakId = EmptyToNull(Environment.GetEnvironmentVariable("FLATPAK_ID")),
            AppImagePath = EmptyToNull(Environment.GetEnvironmentVariable("APPIMAGE")),
            PackageEnv = EmptyToNull(Environment.GetEnvironmentVariable("EXVS2_PACKAGE")),
            ProcessPath = exe,
            BaseDirectory = baseDir,
            Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ConfigHome = EmptyToNull(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME")),
            DataHome = EmptyToNull(Environment.GetEnvironmentVariable("XDG_DATA_HOME")),
            MarkerKind = marker,
        };
    }

    static string? EmptyToNull(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    public PackageKind Kind => Detect();
    public bool IsPackaged => Kind != PackageKind.Portable;
    /// <summary>Linux packaged or unwritable program folder: config and data go under XDG, not next to the binary.</summary>
    public bool PreferXdg => !IsWindows && Kind != PackageKind.Portable;
    public string KindName => Kind switch
    {
        PackageKind.AppImage => "appimage",
        PackageKind.Flatpak => "flatpak",
        PackageKind.Pacman => "pacman",
        PackageKind.System => "system",
        _ => "portable",
    };

    public string XdgConfigDir => Path.Combine(string.IsNullOrWhiteSpace(ConfigHome) ? Path.Combine(Home, ".config") : ConfigHome, AppId);
    public string XdgDataDir => Path.Combine(string.IsNullOrWhiteSpace(DataHome) ? Path.Combine(Home, ".local", "share") : DataHome, AppId, "data");
    public string XdgConfigFile => Path.Combine(XdgConfigDir, ConfigFileName);

    /// <summary>Command the Updates page should show for this package, or null when the in-app updater applies.</summary>
    public string? UpdateCommand => Kind switch
    {
        PackageKind.Flatpak => "flatpak update " + (FlatpakId ?? FlatpakIdDefault),
        PackageKind.Pacman => "pacman -Syu " + PacmanName,
        _ => null,
    };

    public string? UpdateHintEnglish => Kind switch
    {
        PackageKind.Flatpak => "This copy is a Flatpak. Update it with: " + UpdateCommand,
        PackageKind.AppImage => "This copy is an AppImage. Download a new AppImage to update it; this file can't replace itself.",
        PackageKind.Pacman => "This copy is the Arch / CachyOS package (AUR). Update it with: " + UpdateCommand,
        PackageKind.System => "This copy is installed in a read-only folder. Use your system's package manager to update it.",
        _ => null,
    };

    PackageKind Detect()
    {
        if (!string.IsNullOrEmpty(FlatpakId)) return PackageKind.Flatpak;
        var env = (PackageEnv ?? "").ToLowerInvariant();
        if (env is "appimage" || !string.IsNullOrEmpty(AppImagePath)) return PackageKind.AppImage;
        if (env is "aur" or "pacman" or "arch" or "cachyos" or "cachy") return PackageKind.Pacman;
        var marker = (MarkerKind ?? "").ToLowerInvariant();
        if (marker is "aur" or "pacman" or "arch" or "cachyos" or "cachy") return PackageKind.Pacman;
        if (marker is "appimage") return PackageKind.AppImage;
        if (marker is "flatpak") return PackageKind.Flatpak;
        if (LooksLikeOptOrUsr(ProcessPath) || LooksLikeOptOrUsr(BaseDirectory)) return PackageKind.Pacman;
        if (!IsWindows && !IsExeDirWritable()) return PackageKind.System;
        return PackageKind.Portable;
    }

    static bool LooksLikeOptOrUsr(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var p = path.Replace('\\', '/');
        return p.StartsWith("/opt/exvs2-client", StringComparison.Ordinal)
            || p.StartsWith("/usr/lib/exvs2-client", StringComparison.Ordinal)
            || p.StartsWith("/usr/share/exvs2-client", StringComparison.Ordinal);
    }

    public bool IsExeDirWritable()
    {
        if (ExeDirWritable is bool b) return b;
        var dir = string.IsNullOrWhiteSpace(BaseDirectory) ? null : BaseDirectory;
        if (dir is null || !Directory.Exists(dir)) return false;
        try
        {
            var probe = Path.Combine(dir, ".write-test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Config path for a first run: a writable portable folder keeps cardserver.json next to the program;
    /// a packaged or read-only Linux install uses ~/.config/exvs2-client.
    /// </summary>
    public string DefaultConfigPath()
    {
        var exeDir = string.IsNullOrWhiteSpace(BaseDirectory) ? null : Path.GetFullPath(BaseDirectory);
        var portable = exeDir is null ? null : Path.Combine(exeDir, ConfigFileName);
        if (portable is not null && File.Exists(portable) && (IsWindows || IsFileWritable(portable) || IsExeDirWritable()))
            return portable;
        if (PreferXdg) return XdgConfigFile;
        if (IsWindows)
        {
            if (portable is not null && IsExeDirWritable()) return portable;
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), LegacyConfigFolder);
            return Path.Combine(dir, ConfigFileName);
        }
        if (portable is not null && IsExeDirWritable()) return portable;
        return XdgConfigFile;
    }

    static bool IsFileWritable(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// If the new XDG config is missing, copy (never delete) from the older ~/.config/EXVS2 Client folder or a
    /// tarball install under ~/.local/share/exvs2-client. Existing destination files are left alone.
    /// Returns a short note, or null when nothing was copied.
    /// </summary>
    public string? MigrateFromPrevious(string destConfigFile, string destDataDir)
    {
        destConfigFile = Path.GetFullPath(destConfigFile);
        destDataDir = Path.GetFullPath(destDataDir);
        if (File.Exists(destConfigFile)) return null;

        var configRoot = string.IsNullOrWhiteSpace(ConfigHome) ? Path.Combine(Home, ".config") : ConfigHome;
        var dataRoot = string.IsNullOrWhiteSpace(DataHome) ? Path.Combine(Home, ".local", "share") : DataHome;
        var candidates = new (string Config, string? DataHint)[]
        {
            (Path.Combine(configRoot, LegacyConfigFolder, ConfigFileName), null),
            (Path.Combine(dataRoot, AppId, ConfigFileName), Path.Combine(dataRoot, AppId, "data")),
        };

        foreach (var (srcCfg, dataHint) in candidates)
        {
            if (!File.Exists(srcCfg)) continue;
            if (PathsEqual(srcCfg, destConfigFile)) continue;
            var srcData = dataHint ?? DataDirFromConfig(srcCfg) ?? Path.Combine(Path.GetDirectoryName(srcCfg)!, "data");
            var note = CopyConfigAndData(srcCfg, srcData, destConfigFile, destDataDir);
            if (note is not null) return note;
        }
        return null;
    }

    static string? DataDirFromConfig(string configFile)
    {
        try
        {
            var cfg = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(configFile), ServerConfig.JsonOptions);
            if (cfg is null || string.IsNullOrWhiteSpace(cfg.DataDir)) return null;
            return Path.IsPathRooted(cfg.DataDir) ? cfg.DataDir : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(configFile)!, cfg.DataDir));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    static string? CopyConfigAndData(string srcCfg, string srcData, string destCfg, string destData)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destCfg)!);
        if (!File.Exists(destCfg))
        {
            var text = File.ReadAllText(srcCfg);
            text = RewriteDataDir(text, destData);
            File.WriteAllText(destCfg, text);
        }
        var copied = 0;
        if (Directory.Exists(srcData) && !PathsEqual(srcData, destData))
            copied = CopyTree(srcData, destData);
        return $"Copied settings from {srcCfg}" + (copied > 0 ? $" and {copied} data file(s)." : ".");
    }

    /// <summary>Set or replace the dataDir field in a cardserver.json (comments kept when the value is a simple string).</summary>
    public static string RewriteDataDir(string json, string dataDir)
    {
        var escaped = dataDir.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var replaced = System.Text.RegularExpressions.Regex.Replace(json, "\"dataDir\"\\s*:\\s*\"[^\"]*\"", "\"dataDir\": \"" + escaped + "\"", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (replaced != json) return replaced;
        try
        {
            var node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (node is JsonObject o) { o["dataDir"] = dataDir; return o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }); }
        }
        catch (JsonException) { }
        return json;
    }

    static readonly HashSet<string> SkipNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "client.instance", "cardserver.db-shm", "cardserver.db-wal",
        "exvs2-client", "exvs2-card-server", "exvs2-client.exe", "exvs2-card-server.exe",
        "FILES.sha256", "libexvs2reuse.so", ".write-test", MarkerFileName,
    };

    public static int CopyTree(string src, string dest)
    {
        Directory.CreateDirectory(dest);
        var n = 0;
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (SkipNames.Contains(name) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".so", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.Equals("XINPUT9_1_0.dll", StringComparison.OrdinalIgnoreCase)) continue;
            var rel = Path.GetRelativePath(src, file);
            if (rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p is "hook" or "previous" or "bak-import")) continue;
            var to = Path.Combine(dest, rel);
            if (File.Exists(to)) continue;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(file, to);
                n++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return n;
    }

    static bool PathsEqual(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
}
