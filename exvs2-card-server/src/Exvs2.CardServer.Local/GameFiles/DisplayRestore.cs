using System.Text.Json;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-06] An earlier Client wrote 1080p borderless with the frame limit on into config.ini. If that file
/// still has those values and an earlier backup is next to it (a timestamped config.ini.bak-web- copy, or the
/// single config.ini.bak), put those display keys back once. Other keys, comments, and line endings stay as they
/// are. After this runs for a folder (or when there is nothing to put back), it is not tried again, so a later
/// choice of those same values is left alone.
/// </summary>
public static class DisplayRestore
{
    public const string BackupTag = ".bak-display-restore-";
    public const string MarkerName = "display-restore.json";
    public const string SnowIni = "SnowLauncher.ini";
    public const string ForcedResolution = "1080p";
    public const string Notice = "Display settings were put back to what they were before.";

    public sealed record Keys(string? Resolution, string? Windowed, string? Borderless, string? FramerateLimit);

    public static bool FlagOn(string? value) =>
        string.Equals(value, "True", StringComparison.OrdinalIgnoreCase);

    public static bool IsForced(Keys? k) =>
        k is not null
        && string.Equals(k.Resolution, ForcedResolution, StringComparison.OrdinalIgnoreCase)
        && FlagOn(k.Windowed) && FlagOn(k.Borderless) && FlagOn(k.FramerateLimit);

    public static Keys Read(IniText ini) => new(
        ini.Get("display", "Resolution"),
        ini.Get("config", "Windowed"),
        ini.Get("config", "BorderlessWindow"),
        ini.Get("display", "FramerateLimit"));

    /// <summary>Pure rewrite. Returns the new bytes when the four display keys needed a change; otherwise null.</summary>
    public static byte[]? Rewrite(byte[] current, Keys previous)
    {
        if (IsForced(previous)) return null;
        var ini = IniText.Parse(current);
        if (!IsForced(Read(ini))) return null;
        var changed = false;
        void Set(string section, string key, string? value)
        {
            if (string.IsNullOrEmpty(value)) return;
            if (ini.Set(section, key, value)) changed = true;
        }
        Set("display", "Resolution", previous.Resolution);
        Set("config", "Windowed", previous.Windowed);
        Set("config", "BorderlessWindow", previous.Borderless);
        Set("display", "FramerateLimit", previous.FramerateLimit);
        return changed ? ini.ToBytes() : null;
    }

    /// <summary>
    /// Newest config.ini.bak-web-* whose display keys are not the forced 1080p borderless set, by the stamp in
    /// the file name (not the copy's last-write time, which File.Copy keeps from the original). When no timestamped
    /// copy qualifies, <c>config.ini.bak</c> is used if it has those keys.
    /// </summary>
    public static string? FindPreviousConfigBackup(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;
        var prefix = GameFolderService.ConfigIni + GameFolderService.LegacyBackupTag;
        string? best = null, bestStamp = null;
        foreach (var path in Directory.EnumerateFiles(folder, prefix + "*"))
        {
            var name = Path.GetFileName(path);
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var stamp = name[prefix.Length..];
            if (bestStamp is not null && string.CompareOrdinal(stamp, bestStamp) <= 0) continue;
            if (!UsableDisplayBackup(path)) continue;
            best = path;
            bestStamp = stamp;
        }
        if (best is not null) return best;
        var single = Path.Combine(folder, GameFolderService.ConfigIni + SidecarBackup.Suffix);
        return File.Exists(single) && UsableDisplayBackup(single) ? single : null;
    }

    static bool UsableDisplayBackup(string path)
    {
        try
        {
            var keys = Read(IniText.Parse(File.ReadAllBytes(path)));
            if (IsForced(keys)) return false;
            return keys.Resolution is not null || keys.Windowed is not null || keys.Borderless is not null || keys.FramerateLimit is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
    }

    public static bool AlreadyDone(string markerPath, string id, string path)
    {
        var set = Load(markerPath);
        return Contains(set, id) || Contains(set, CabRunningCheck.Norm(path));
    }

    public static void MarkDone(string markerPath, string id, string path)
    {
        var set = Load(markerPath);
        var changed = set.Add(id);
        if (set.Add(CabRunningCheck.Norm(path))) changed = true;
        if (!changed && File.Exists(markerPath)) return;
        Save(markerPath, set);
    }

    /// <summary>
    /// If <paramref name="folder"/> still has the forced display values and an earlier backup is next to it, write
    /// those display keys back (and SnowLauncher.ini [Game_Config] FramerateLimit only when that key is already
    /// there and differs). Marks the folder done even when nothing is written. Returns the notice when config.ini
    /// changed.
    /// </summary>
    public static string? TryRestore(string folder, string id, string markerPath, DateTime? now = null)
    {
        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(markerPath)) return null;
        if (AlreadyDone(markerPath, id, folder)) return null;
        var cfg = Path.Combine(folder, GameFolderService.ConfigIni);
        if (!File.Exists(cfg))
        {
            MarkDone(markerPath, id, folder);
            return null;
        }
        var bytes = File.ReadAllBytes(cfg);
        if (!IsForced(Read(IniText.Parse(bytes))))
        {
            MarkDone(markerPath, id, folder);
            return null;
        }
        var bak = FindPreviousConfigBackup(folder);
        if (bak is null)
        {
            MarkDone(markerPath, id, folder);
            return null;
        }
        var previous = Read(IniText.Parse(File.ReadAllBytes(bak)));
        var next = Rewrite(bytes, previous);
        if (next is null)
        {
            MarkDone(markerPath, id, folder);
            return null;
        }
        WriteWithBackup(cfg, next, now);
        RestoreSnowFramerate(folder, previous.FramerateLimit, now);
        MarkDone(markerPath, id, folder);
        return Notice;
    }

    static void RestoreSnowFramerate(string folder, string? previous, DateTime? now)
    {
        if (string.IsNullOrEmpty(previous)) return;
        var snow = Path.Combine(folder, SnowIni);
        if (!File.Exists(snow)) return;
        var bytes = File.ReadAllBytes(snow);
        var ini = IniText.Parse(bytes);
        var cur = ini.Get("Game_Config", "FramerateLimit");
        if (cur is null || string.Equals(cur, previous, StringComparison.OrdinalIgnoreCase)) return;
        if (!ini.Set("Game_Config", "FramerateLimit", previous)) return;
        WriteWithBackup(snow, ini.ToBytes(), now);
    }

    static void WriteWithBackup(string path, byte[] next, DateTime? now)
    {
        _ = now;
        SidecarBackup.WriteIfChanged(path, next);
    }

    static HashSet<string> Load(string markerPath)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(markerPath) || !File.Exists(markerPath)) return set;
        try
        {
            var file = JsonSerializer.Deserialize<MarkerFile>(File.ReadAllText(markerPath));
            if (file?.Folders is { } list)
                foreach (var item in list)
                    if (!string.IsNullOrWhiteSpace(item)) set.Add(item);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return set;
    }

    static void Save(string markerPath, HashSet<string> set)
    {
        var dir = Path.GetDirectoryName(markerPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(new MarkerFile { Folders = set.OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList() });
        var tmp = markerPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, markerPath, overwrite: true);
    }

    static bool Contains(HashSet<string> set, string? value) =>
        !string.IsNullOrWhiteSpace(value) && set.Contains(value);

    sealed class MarkerFile
    {
        public List<string> Folders { get; set; } = new();
    }
}
