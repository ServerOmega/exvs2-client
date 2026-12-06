using System.Security.Cryptography;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-06] When a game folder's <c>bngrw.dll</c> isn't a supported one, copy a supported file the player already
/// has on this PC (another of their game folders, a folder the Client can find, or a file they pick). The current file
/// is catalogued in <c>exvs2-backups/</c> first and can be restored. The Client never ships, bundles or downloads a
/// <c>bngrw.dll</c>. <c>bngrw_orig.dll</c>, <c>card.ini</c> and <c>card.txt</c> are never opened for writing. The player's
/// file is never deleted (it is copied into the catalog, then the live path is overwritten).
/// </summary>
public sealed class CardReaderSwap(CardReaderTrust trust, FolderBackups backups, ICabRunningCheck running)
{
    public const string FileName = CardReaderTrust.FileName;
    public const string OrigFileName = "bngrw_orig.dll";
    public const string SwapNote = "Before using a supported card reader";

    public const string CloseCabFirst = "Close this cab first, then try again.";
    public const string NoAllowedCopy = "No supported card reader was found on this PC. Add a game folder that already has one, or choose a supported bngrw.dll file.";
    public const string PickedUnsupported = "That file isn't a supported card reader, so it wasn't used. Nothing was changed.";
    public const string AlreadySupported = "This folder already has a supported card reader.";
    public const string NoBackup = "There's no backed-up card reader to restore in this folder.";
    public const string PickedMissing = "That file wasn't found, so nothing was changed.";
    public const string SameFile = "That file is already this folder's card reader, so nothing was changed.";

    public const string SwapOk =
        "A supported card reader is in this folder now. Your previous one was backed up and can be restored. Card files in this folder were not changed; the game will read the card file in this folder (card.ini or card.txt).";

    public const string SwapOkMissingBefore =
        "A supported card reader is in this folder now. Card files in this folder were not changed; the game will read the card file in this folder (card.ini or card.txt).";

    public const string RestoreOk =
        "Your original card reader was put back. Card files in this folder were not changed.";

    public const string ConfirmSwap =
        "Use a supported card reader in this folder? Your current one is backed up and can be restored. Card files in this folder are left as they are.";

    public const string ConfirmRestore =
        "Put your original card reader back? The one in use now is backed up first. Card files in this folder are left as they are.";

    /// <summary>Tests replace auto-detect so the real machine is not scanned.</summary>
    public Func<IReadOnlyList<string>>? DetectFolders { get; set; }

    public sealed record FoundCopy(string Path, string Sha256, string From);
    public sealed record Offer(bool Needed, bool Running, bool CanRestore);
    public sealed record Result(bool Ok, string Message, bool Restored = false, string? BackupId = null);

    /// <summary>Fast to show on a cab row: whether a swap is needed, whether the cab is running, and whether a restore is available. Does not scan other folders.</summary>
    public Offer Inspect(string folder, bool running)
    {
        folder = Path.GetFullPath(folder);
        var ev = trust.Evaluate(folder, requireSupported: true, forLaunch: false);
        var needed = ev.Kind == CardReaderTrust.Kind.Block;
        return new(needed, running || IsRunning(folder), HasRestorableBackup(folder));
    }

    public bool HasRestorableBackup(string folder)
    {
        folder = Path.GetFullPath(folder);
        var live = HashOf(Path.Combine(folder, FileName));
        return backups.List(folder).Any(e => IsReaderEntry(e) && (live is null || (e.Sha256 is { } s && !s.Equals(live, StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>
    /// A supported <c>bngrw.dll</c> already on this PC: other known game folders first, then folders auto-detect finds.
    /// Never returns the target folder's own live file. Never looks at <c>bngrw_orig.dll</c> unless a caller passes it as
    /// a picked path (and then only if its hash is supported).
    /// </summary>
    public FoundCopy? FindAllowed(string targetFolder, IEnumerable<(string Name, string Path)> knownFolders, IEnumerable<string>? detectRoots = null)
    {
        targetFolder = Path.GetFullPath(targetFolder);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { targetFolder };
        foreach (var (name, path) in knownFolders)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string full;
            try { full = Path.GetFullPath(path); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (!seen.Add(full)) continue;
            if (TryAllowed(full, string.IsNullOrWhiteSpace(name) ? Path.GetFileName(full) : name) is { } hit) return hit;
        }
        IEnumerable<string> extra = detectRoots ?? DetectFolders?.Invoke() ?? DetectDefault(knownFolders.Select(k => k.Path).Append(targetFolder));
        foreach (var path in extra)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            string full;
            try { full = Path.GetFullPath(path); } catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (!seen.Add(full)) continue;
            if (TryAllowed(full, Path.GetFileName(full)) is { } hit) return hit;
        }
        return null;
    }

    /// <summary>Copy a found or picked supported file into <paramref name="folder"/>. Backs up the current file first when it exists.</summary>
    public Result Swap(string folder, IEnumerable<(string Name, string Path)> knownFolders, string? pickedPath = null, IEnumerable<string>? detectRoots = null)
    {
        folder = Path.GetFullPath(folder);
        if (IsRunning(folder)) return new(false, CloseCabFirst);
        var ev = trust.Evaluate(folder, requireSupported: true, forLaunch: false);
        if (ev.Kind != CardReaderTrust.Kind.Block) return new(false, AlreadySupported);

        string source;
        if (!string.IsNullOrWhiteSpace(pickedPath))
        {
            try { source = Path.GetFullPath(pickedPath); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return new(false, PickedMissing); }
            if (!File.Exists(source)) return new(false, PickedMissing);
            var destLive = Path.Combine(folder, FileName);
            if (PathsEqual(source, destLive)) return new(false, SameFile);
            var sha = HashOf(source);
            if (sha is null || !trust.Supported(sha)) return new(false, PickedUnsupported);
        }
        else
        {
            var found = FindAllowed(folder, knownFolders, detectRoots);
            if (found is null) return new(false, NoAllowedCopy);
            source = found.Path;
        }

        var dest = Path.Combine(folder, FileName);
        var had = File.Exists(dest);
        BackupEntry? backup = null;
        if (had)
        {
            backup = backups.Snapshot(folder, dest, force: true, move: false, note: SwapNote);
            if (backup is null) return new(false, "Couldn't back up this folder's card reader, so nothing was changed.");
            // Confirm the catalog holds the original bytes before overwriting the live file.
            var bakPath = Path.Combine(FolderBackups.BackupRoot(folder), backup.RelPath.Replace('/', Path.DirectorySeparatorChar));
            var liveSha = HashOf(dest);
            var bakSha = HashOf(bakPath);
            if (liveSha is null || bakSha is null || !liveSha.Equals(bakSha, StringComparison.OrdinalIgnoreCase))
                return new(false, "Couldn't back up this folder's card reader, so nothing was changed.");
        }

        var tmp = dest + ".tmp-swap";
        try
        {
            File.Copy(source, tmp, overwrite: true);
            var tmpSha = HashOf(tmp);
            if (tmpSha is null || !trust.Supported(tmpSha))
            {
                TryDelete(tmp);
                return new(false, pickedPath is null ? NoAllowedCopy : PickedUnsupported);
            }
            File.Move(tmp, dest, overwrite: true);
            var after = HashOf(dest);
            if (after is null || !trust.Supported(after))
            {
                if (backup is not null)
                {
                    try { backups.Restore(folder, backup.Id, running); } catch (GameFolderException) { }
                }
                return new(false, "The copy didn't match a supported card reader, so it wasn't kept. Your original file is still in this folder.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(tmp);
            return new(false, "Couldn't copy the card reader: " + OneLine(ex.Message));
        }

        return new(true, had ? SwapOk : SwapOkMissingBefore, BackupId: backup?.Id);
    }

    /// <summary>Puts back the most recent backed-up card reader that isn't the live file. The live file is catalogued first, never deleted.</summary>
    public Result Restore(string folder)
    {
        folder = Path.GetFullPath(folder);
        if (IsRunning(folder)) return new(false, CloseCabFirst);
        var entry = LatestRestorable(folder);
        if (entry is null) return new(false, NoBackup);
        try
        {
            backups.Restore(folder, entry.Id, running);
            return new(true, RestoreOk, Restored: true, BackupId: entry.Id);
        }
        catch (GameFolderException ex) { return new(false, OneLine(ex.Message)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(false, "Couldn't restore the card reader: " + OneLine(ex.Message)); }
    }

    public BackupEntry? LatestRestorable(string folder)
    {
        folder = Path.GetFullPath(folder);
        var live = HashOf(Path.Combine(folder, FileName));
        return backups.List(folder)
            .Where(e => IsReaderEntry(e) && (live is null || (e.Sha256 is { } s && !s.Equals(live, StringComparison.OrdinalIgnoreCase))))
            .OrderByDescending(e => e.Note == SwapNote)   // prefer the copy taken just before a swap
            .ThenByDescending(e => e.At)
            .ThenByDescending(e => e.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    FoundCopy? TryAllowed(string folder, string from)
    {
        try
        {
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path)) return null;
            var sha = HashOf(path);
            if (sha is null || !trust.Supported(sha)) return null;
            return new FoundCopy(path, sha, from);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    static IReadOnlyList<string> DetectDefault(IEnumerable<string> listed)
    {
        try { return GameFolderDetect.Find(listed).Select(f => f.Path).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    bool IsRunning(string folder) =>
        running.RunningIn(folder) is not null || CabRunningCheck.ProgramRunningFrom(folder) is not null;

    static bool IsReaderEntry(BackupEntry e) =>
        e.Kind == FolderBackups.KindCardReader && e.OriginalName.Equals(FileName, StringComparison.OrdinalIgnoreCase);

    public static string? HashOf(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    static bool PathsEqual(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static string OneLine(string s)
    {
        s = (s ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length == 0 ? "Something went wrong." : s;
    }
}
