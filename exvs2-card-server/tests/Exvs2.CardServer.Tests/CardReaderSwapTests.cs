using System.Security.Cryptography;
using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-06] Use a supported bngrw.dll already on this PC, with a backup first and a one-click restore.
/// The Client never ships a card reader; card.ini, card.txt and bngrw_orig.dll are left alone.
/// </summary>
public class CardReaderSwapTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "cardreader-swap-" + Guid.NewGuid().ToString("n"));
    public CardReaderSwapTests() { Directory.CreateDirectory(_root); }
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    sealed class Run(string? why = null) : ICabRunningCheck { public string? RunningIn(string folder) => why; }

    static readonly byte[] Good = Encoding.ASCII.GetBytes("supported card reader fixture, not a DLL");
    static readonly byte[] Other = Encoding.ASCII.GetBytes("another player's modified card reader fixture");
    static readonly byte[] Orig = Encoding.ASCII.GetBytes("stand-in for bngrw_orig.dll, never touched");
    const string CardIni = "[card]\r\n; fixture only, not a real card\r\nname=test-pilot\r\n";

    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    string Folder(string name, byte[]? reader = null, bool exe = true, byte[]? orig = null, string? cardIni = CardIni, string? cardTxt = null)
    {
        var d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        if (exe) File.WriteAllBytes(Path.Combine(d, "vsac29_Release.exe"), new byte[] { 9 });
        if (reader is not null) File.WriteAllBytes(Path.Combine(d, CardReaderTrust.FileName), reader);
        if (orig is not null) File.WriteAllBytes(Path.Combine(d, CardReaderSwap.OrigFileName), orig);
        if (cardIni is not null) File.WriteAllText(Path.Combine(d, "card.ini"), cardIni);
        if (cardTxt is not null) File.WriteAllText(Path.Combine(d, "card.txt"), cardTxt);
        return d;
    }

    (CardReaderSwap Swap, FolderBackups Backups) Make(ICabRunningCheck? run = null)
    {
        var data = Path.Combine(_root, "data");
        Directory.CreateDirectory(data);
        var backups = new FolderBackups(() => new DateTimeOffset(2026, 12, 6, 9, 51, 0, TimeSpan.FromHours(-8)))
        {
            SupportedCardSha = sha => sha.Equals(Sha(Good), StringComparison.OrdinalIgnoreCase),
        };
        var trust = new CardReaderTrust(data, new[] { Sha(Good) });
        return (new CardReaderSwap(trust, backups, run ?? new Run()) { DetectFolders = () => Array.Empty<string>() }, backups);
    }

    [Fact]
    public void Backup_is_created_before_swap_and_card_files_and_orig_are_left_alone()
    {
        var target = Folder("CAB1", Other, orig: Orig, cardTxt: "player-card-txt");
        var other = Folder("CAB2", Good);
        var (swap, backups) = Make();
        var before = File.ReadAllBytes(Path.Combine(target, "bngrw.dll"));

        var r = swap.Swap(target, new[] { ("CAB1", target), ("CAB2", other) });

        Assert.True(r.Ok, r.Message);
        Assert.Equal(CardReaderSwap.SwapOk, r.Message);
        Assert.False(string.IsNullOrEmpty(r.BackupId));
        Assert.Equal(Good, File.ReadAllBytes(Path.Combine(target, "bngrw.dll")));
        var entry = backups.List(target).Single(e => e.Id == r.BackupId);
        Assert.Equal(FolderBackups.KindCardReader, entry.Kind);
        Assert.Equal(CardReaderSwap.FileName, entry.OriginalName);
        Assert.Equal(CardReaderSwap.SwapNote, entry.Note);
        var bak = Path.Combine(FolderBackups.BackupRoot(target), entry.RelPath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(bak));
        Assert.Equal(before, File.ReadAllBytes(bak));
        Assert.Equal(Orig, File.ReadAllBytes(Path.Combine(target, "bngrw_orig.dll")));
        Assert.Equal(CardIni, File.ReadAllText(Path.Combine(target, "card.ini")));
        Assert.Equal("player-card-txt", File.ReadAllText(Path.Combine(target, "card.txt")));
        Assert.False(File.Exists(Path.Combine(target, "bngrw.dll.tmp-swap")));
        Assert.True(swap.Inspect(target, running: false).CanRestore);
        Assert.False(swap.Inspect(target, running: false).Needed);
    }

    [Fact]
    public void Restore_puts_the_original_bytes_back_and_keeps_card_files()
    {
        var target = Folder("CAB1", Other, orig: Orig);
        var other = Folder("CAB2", Good);
        var (swap, _) = Make();

        var swapped = swap.Swap(target, new[] { ("CAB1", target), ("CAB2", other) });
        Assert.True(swapped.Ok, swapped.Message);
        var restored = swap.Restore(target);
        Assert.True(restored.Ok, restored.Message);
        Assert.True(restored.Restored);
        Assert.Equal(CardReaderSwap.RestoreOk, restored.Message);
        Assert.Equal(Other, File.ReadAllBytes(Path.Combine(target, "bngrw.dll")));
        Assert.Equal(Orig, File.ReadAllBytes(Path.Combine(target, "bngrw_orig.dll")));
        Assert.Equal(CardIni, File.ReadAllText(Path.Combine(target, "card.ini")));
        Assert.True(swap.Inspect(target, running: false).Needed);
        // the allowed copy that was live is now also in the catalog (restore snapshots first), so a second restore can put it back
        Assert.True(swap.Inspect(target, running: false).CanRestore);
    }

    [Fact]
    public void Swap_and_restore_are_refused_while_the_cab_is_running()
    {
        var target = Folder("CAB1", Other);
        var other = Folder("CAB2", Good);
        var (swap, _) = Make(new Run("vsac29_Release.exe is running"));
        var before = File.ReadAllBytes(Path.Combine(target, "bngrw.dll"));

        var r = swap.Swap(target, new[] { ("CAB1", target), ("CAB2", other) });
        Assert.False(r.Ok);
        Assert.Equal(CardReaderSwap.CloseCabFirst, r.Message);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(target, "bngrw.dll")));
        Assert.False(Directory.Exists(FolderBackups.BackupRoot(target)));

        var rest = swap.Restore(target);
        Assert.False(rest.Ok);
        Assert.Equal(CardReaderSwap.CloseCabFirst, rest.Message);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(target, "bngrw.dll")));
    }

    [Fact]
    public void No_allowed_copy_found_leaves_the_folder_unchanged()
    {
        var target = Folder("CAB1", Other, orig: Orig);
        var (swap, _) = Make();
        var before = File.ReadAllBytes(Path.Combine(target, "bngrw.dll"));

        var r = swap.Swap(target, new[] { ("CAB1", target) }, detectRoots: Array.Empty<string>());
        Assert.False(r.Ok);
        Assert.Equal(CardReaderSwap.NoAllowedCopy, r.Message);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(target, "bngrw.dll")));
        Assert.False(Directory.Exists(FolderBackups.BackupRoot(target)));
        Assert.Equal(Orig, File.ReadAllBytes(Path.Combine(target, "bngrw_orig.dll")));
    }

    [Fact]
    public void A_picked_file_with_the_wrong_hash_is_rejected_and_nothing_changes()
    {
        var target = Folder("CAB1", Other, orig: Orig);
        var pick = Path.Combine(_root, "picked.dll");
        File.WriteAllBytes(pick, Encoding.ASCII.GetBytes("not a supported card reader"));
        var (swap, _) = Make();
        var before = File.ReadAllBytes(Path.Combine(target, "bngrw.dll"));

        var r = swap.Swap(target, new[] { ("CAB1", target) }, pickedPath: pick);
        Assert.False(r.Ok);
        Assert.Equal(CardReaderSwap.PickedUnsupported, r.Message);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(target, "bngrw.dll")));
        Assert.False(Directory.Exists(FolderBackups.BackupRoot(target)));
        Assert.Equal(Orig, File.ReadAllBytes(Path.Combine(target, "bngrw_orig.dll")));
        Assert.Equal(CardIni, File.ReadAllText(Path.Combine(target, "card.ini")));
    }

    [Fact]
    public void A_picked_supported_file_is_copied_in_after_a_backup()
    {
        var target = Folder("CAB1", Other);
        var pick = Path.Combine(_root, "from-disk", "bngrw.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(pick)!);
        File.WriteAllBytes(pick, Good);
        var (swap, _) = Make();

        var r = swap.Swap(target, new[] { ("CAB1", target) }, pickedPath: pick);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(Good, File.ReadAllBytes(Path.Combine(target, "bngrw.dll")));
        Assert.True(File.Exists(pick)); // the picked file is only read
        var restored = swap.Restore(target);
        Assert.True(restored.Ok, restored.Message);
        Assert.Equal(Other, File.ReadAllBytes(Path.Combine(target, "bngrw.dll")));
    }

    [Fact]
    public void Auto_detect_finds_a_supported_copy_outside_the_configured_list()
    {
        var target = Folder("CAB1", Other);
        var hidden = Folder("hidden-ok", Good);
        var (swap, _) = Make();
        swap.DetectFolders = null;

        var r = swap.Swap(target, new[] { ("CAB1", target) }, detectRoots: new[] { hidden });
        Assert.True(r.Ok, r.Message);
        Assert.Equal(Good, File.ReadAllBytes(Path.Combine(target, "bngrw.dll")));
    }

    [Fact]
    public void Bngrw_orig_in_another_folder_is_not_used_as_the_allowed_copy()
    {
        var target = Folder("CAB1", Other);
        var other = Folder("CAB2"); // no bngrw.dll
        File.WriteAllBytes(Path.Combine(other, "bngrw_orig.dll"), Good); // even if the bytes would be allowed, the live name is not used
        var (swap, _) = Make();

        var r = swap.Swap(target, new[] { ("CAB1", target), ("CAB2", other) });
        Assert.False(r.Ok);
        Assert.Equal(CardReaderSwap.NoAllowedCopy, r.Message);
        Assert.Equal(Other, File.ReadAllBytes(Path.Combine(target, "bngrw.dll")));
    }

    [Fact]
    public void A_missing_reader_can_still_receive_a_supported_copy()
    {
        var target = Folder("CAB1");
        var other = Folder("CAB2", Good);
        var (swap, _) = Make();

        var r = swap.Swap(target, new[] { ("CAB1", target), ("CAB2", other) });
        Assert.True(r.Ok, r.Message);
        Assert.Equal(CardReaderSwap.SwapOkMissingBefore, r.Message);
        Assert.Equal(Good, File.ReadAllBytes(Path.Combine(target, "bngrw.dll")));
        Assert.False(swap.Inspect(target, running: false).CanRestore); // there was nothing to back up
        Assert.Equal(CardReaderSwap.NoBackup, swap.Restore(target).Message);
    }
}

/// <summary>The existing exvs2-backups catalog also keeps bngrw.dll (never bngrw_orig.dll).</summary>
public class FolderBackupsCardReaderTests
{
    static string Folder()
    {
        var d = Path.Combine(Path.GetTempPath(), "exvs2-backups-bngrw-" + Guid.NewGuid().ToString("n")[..12]);
        Directory.CreateDirectory(d);
        File.WriteAllBytes(Path.Combine(d, "vsac29_Release.exe"), new byte[] { 0 });
        return d;
    }
    static void Wipe(string d) { try { Directory.Delete(d, true); } catch (IOException) { } }

    [Fact]
    public void Snapshot_catalogues_bngrw_dll_and_ignores_bngrw_orig()
    {
        var d = Folder();
        try
        {
            Assert.True(FolderBackups.IsCardReaderName("bngrw.dll"));
            Assert.False(FolderBackups.IsCardReaderName("bngrw_orig.dll"));
            var cat = new FolderBackups(() => new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.FromHours(-8)));
            File.WriteAllBytes(Path.Combine(d, "bngrw.dll"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(d, "bngrw_orig.dll"), new byte[] { 9, 9, 9 });
            Assert.NotNull(cat.Snapshot(d, Path.Combine(d, "bngrw.dll"), force: true));
            Assert.Null(cat.Snapshot(d, Path.Combine(d, "bngrw_orig.dll"), force: true));
            var all = cat.SnapshotExisting(d, "Manual backup");
            Assert.Contains(all, e => e.Kind == FolderBackups.KindCardReader && e.OriginalName == "bngrw.dll");
            Assert.DoesNotContain(cat.List(d), e => e.OriginalName.Equals("bngrw_orig.dll", StringComparison.OrdinalIgnoreCase));
            Assert.True(File.Exists(Path.Combine(d, "bngrw.dll"))); // copy, never a move
            Assert.True(File.Exists(Path.Combine(d, "bngrw_orig.dll")));
        }
        finally { Wipe(d); }
    }

    [Fact]
    public void Restore_of_a_card_reader_copies_the_live_file_aside_and_never_deletes_it()
    {
        var d = Folder();
        try
        {
            var cat = new FolderBackups(() => new DateTimeOffset(2026, 12, 6, 10, 1, 0, TimeSpan.FromHours(-8)))
            {
                SupportedCardSha = _ => false,
            };
            var live = Path.Combine(d, "bngrw.dll");
            File.WriteAllBytes(live, new byte[] { 1 });
            var entry = cat.Snapshot(d, live, force: true, move: false, note: "Before using a supported card reader");
            Assert.NotNull(entry);
            File.WriteAllBytes(live, new byte[] { 2 });
            var r = cat.Restore(d, entry!.Id, new Running());
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(live));
            Assert.True(r.UnsupportedCardReader);
            Assert.Contains("supported", r.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(cat.List(d).Count >= 2); // original backup plus the live file snapshotted on restore
            Assert.All(cat.List(d), e => Assert.True(File.Exists(Path.Combine(FolderBackups.BackupRoot(d), e.RelPath.Replace('/', Path.DirectorySeparatorChar)))));
        }
        finally { Wipe(d); }
    }

    sealed class Running : ICabRunningCheck { public string? RunningIn(string folder) => null; }
}
