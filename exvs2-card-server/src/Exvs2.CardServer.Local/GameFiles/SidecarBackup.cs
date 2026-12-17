using System.Text;
using System.Text.RegularExpressions;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-17] One previous copy per file, named <c>file.bak</c>, and only when a write changes the file.
/// Older builds left a new timestamped copy (<c>.bak-web-</c>, <c>.bak-seat-</c>, and the other tags below) on every
/// save, including saves that only rewrote the same settings. <see cref="CollapseCab"/> removes those leftovers.
/// The original exe copy (<c>.bak-original-</c>) is not one of these and is never removed.
/// </summary>
public static class SidecarBackup
{
    public const string Suffix = ".bak";

    /// <summary>Timestamped sidecar tags this Client used to write beside a game or settings file.</summary>
    public static readonly string[] LegacyTags =
    {
        ".bak-web-",
        ".bak-lm-",
        ".bak-binds-",
        ".bak-preundo-",
        ".bak-display-restore-",
        ".bak-netif-",
        ".bak-swap-",
        ".bak-shared-",
        ".bak-seat-",
        ".bak-copy-",
    };

    static readonly Regex StampAfterBak = new(@"\.bak-\d{8}-\d{6}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    static readonly Regex StampInName = new(@"\d{8}-\d{6}(?:-\d+)*", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static string PathOf(string file) => file + Suffix;

    /// <summary>True when both payloads are the same file contents. Text compares equal across a UTF-8 BOM and CR/LF differences.</summary>
    public static bool Same(ReadOnlySpan<byte> existing, ReadOnlySpan<byte> next)
    {
        if (existing.SequenceEqual(next)) return true;
        if (!IsAsciiText(existing) || !IsAsciiText(next)) return false;
        return Normalize(existing).AsSpan().SequenceEqual(Normalize(next));
    }

    /// <summary>
    /// Replaces <paramref name="path"/> with <paramref name="next"/> only when the contents differ.
    /// The previous bytes overwrite <c>path.bak</c>. Returns true when the file was written.
    /// </summary>
    public static bool WriteIfChanged(string path, byte[] next)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (File.Exists(path))
        {
            var existing = File.ReadAllBytes(path);
            if (Same(existing, next)) return false;
            Atomic(PathOf(path), existing);
        }
        Atomic(path, next);
        return true;
    }

    /// <summary>Writes <paramref name="bytes"/> via a temp file in the same folder, then replaces <paramref name="path"/>.</summary>
    public static void Atomic(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>True when <paramref name="fileName"/> is a timestamped sidecar this Client created. <paramref name="liveName"/> is the file it backs up.</summary>
    public static bool IsLegacyBackupName(string fileName, out string liveName)
    {
        liveName = "";
        if (string.IsNullOrEmpty(fileName)) return false;
        if (fileName.Contains(".bak-original-", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var tag in LegacyTags)
        {
            var i = fileName.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
            if (i <= 0) continue;
            liveName = fileName[..i];
            return true;
        }
        var m = StampAfterBak.Match(fileName);
        if (!m.Success || m.Index <= 0) return false;
        liveName = fileName[..m.Index];
        return liveName.Length > 0;
    }

    /// <summary>
    /// In <paramref name="folder"/> and its <c>29</c> save folder, deletes timestamped sidecars this Client created.
    /// The newest copy of each file is kept as <c>file.bak</c> when that backup is not already there.
    /// Does not walk the rest of the game tree, and does not open <c>exvs2-backups</c>.
    /// </summary>
    public static int CollapseCab(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return 0;
        var n = CollapseDirectory(folder);
        var saves = Path.Combine(folder, "29");
        if (Directory.Exists(saves)) n += CollapseDirectory(saves);
        return n;
    }

    /// <summary>Same cleanup for one directory, without subfolders. Returns how many timestamped names were removed.</summary>
    public static int CollapseDirectory(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return 0;
        if (string.Equals(Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), FolderBackups.DirName, StringComparison.OrdinalIgnoreCase))
            return 0;
        string[] files;
        try { files = Directory.GetFiles(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }

        var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            if (!IsLegacyBackupName(Path.GetFileName(file), out var live)) continue;
            var key = Path.Combine(dir, live);
            if (!groups.TryGetValue(key, out var list)) groups[key] = list = new List<string>();
            list.Add(file);
        }

        var removed = 0;
        foreach (var (live, list) in groups)
        {
            list.Sort(CompareNewestFirst);
            var bak = live + Suffix;
            var newest = list[0];
            var promoted = false;
            if (!File.Exists(bak))
            {
                try
                {
                    File.Move(newest, bak, overwrite: false);
                    promoted = true;
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    try
                    {
                        File.Copy(newest, bak, overwrite: false);
                        File.Delete(newest);
                        promoted = true;
                        removed++;
                    }
                    catch (Exception ex2) when (ex2 is IOException or UnauthorizedAccessException) { }
                }
            }
            foreach (var file in list)
            {
                if (promoted && string.Equals(file, newest, StringComparison.OrdinalIgnoreCase)) continue;
                if (!File.Exists(file)) continue;
                if (string.Equals(Path.GetFullPath(file), Path.GetFullPath(bak), StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Delete(file); removed++; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return removed;
    }

    static int CompareNewestFirst(string a, string b)
    {
        var stamp = string.CompareOrdinal(StampKey(Path.GetFileName(b)), StampKey(Path.GetFileName(a)));
        return stamp != 0 ? stamp : string.CompareOrdinal(Path.GetFileName(b), Path.GetFileName(a));
    }

    static string StampKey(string fileName)
    {
        var m = StampInName.Match(fileName);
        return m.Success ? m.Value : "";
    }

    /// <summary>ASCII text, optionally with a UTF-8 BOM. Binary game files (their hash bytes are not ASCII) stay byte-for-byte.</summary>
    public static bool IsAsciiText(ReadOnlySpan<byte> bytes)
    {
        var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        for (var i = start; i < bytes.Length; i++)
        {
            var b = bytes[i];
            if (b is 0x09 or 0x0A or 0x0D) continue;
            if (b < 0x20 || b >= 0x7F) return false;
        }
        return true;
    }

    public static byte[] Normalize(ReadOnlySpan<byte> bytes)
    {
        var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var text = Encoding.UTF8.GetString(bytes[start..]);
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd('\n');
        return Encoding.UTF8.GetBytes(text);
    }
}
