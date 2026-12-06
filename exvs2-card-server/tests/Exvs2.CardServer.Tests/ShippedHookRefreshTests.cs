using System.Security.Cryptography;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-05] An in-app update keeps the old hook folder; the build's own copy replaces only older official hooks.</summary>
public class ShippedHookRefreshTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "shr-" + Guid.NewGuid().ToString("N"));
    string HookDir => Path.Combine(_root, "hook");
    string Data => Path.Combine(_root, "data");
    static readonly byte[] NewHook = { 1, 2, 3, 4 }, OldHook = { 9, 9, 9 }, Custom = { 7 };
    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    string Dll => Path.Combine(HookDir, ExeFingerprints.HookDllName);
    string? Go(byte[]? copy) => ShippedHookRefresh.Run(HookDir, Data, copy, Sha(NewHook), new[] { Sha(NewHook), Sha(OldHook) }, "9.9 test");

    public ShippedHookRefreshTests() { Directory.CreateDirectory(HookDir); Directory.CreateDirectory(Data); }
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    [Fact]
    public void Older_official_hook_is_replaced_and_kept_in_backups()
    {
        File.WriteAllBytes(Dll, OldHook); File.WriteAllText(Path.Combine(HookDir, "VERSION.txt"), "old\n");
        Assert.Contains("updated to 9.9 test", Go(NewHook));
        Assert.Equal(NewHook, File.ReadAllBytes(Dll));
        Assert.Equal("9.9 test", File.ReadAllText(Path.Combine(HookDir, "VERSION.txt")).Trim());
        Assert.Equal(Sha(NewHook), File.ReadAllText(Path.Combine(HookDir, "SHA256")).Trim());
        var kept = Directory.GetDirectories(Path.Combine(Data, "backups", "hook-folder")).Single();
        Assert.Equal(OldHook, File.ReadAllBytes(Path.Combine(kept, ExeFingerprints.HookDllName)));
        Assert.False(File.Exists(Dll + ".new"));
    }

    [Fact]
    public void Current_hook_unknown_hook_and_no_copy_are_left_alone()
    {
        File.WriteAllBytes(Dll, NewHook);
        Assert.Null(Go(NewHook));
        File.WriteAllBytes(Dll, Custom);
        Assert.Null(Go(NewHook));
        Assert.Equal(Custom, File.ReadAllBytes(Dll));
        File.WriteAllBytes(Dll, OldHook);
        Assert.Null(Go(null));
        Assert.Equal(OldHook, File.ReadAllBytes(Dll));
        Assert.False(Directory.Exists(Path.Combine(Data, "backups")));
    }

    [Fact]
    public void A_copy_that_does_not_match_the_build_hash_is_never_used()
    {
        File.WriteAllBytes(Dll, OldHook);
        Assert.Contains("doesn't match", Go(Custom));
        Assert.Equal(OldHook, File.ReadAllBytes(Dll));
    }

    [Fact]
    public void Missing_hook_is_put_in_place()
    {
        Assert.Contains("had no hook", Go(NewHook));
        Assert.Equal(NewHook, File.ReadAllBytes(Dll));
    }

    [Fact]
    public void Builds_without_a_copy_do_nothing_and_131_is_replaceable()
    {
        Assert.Null(ShippedHookRefresh.BuiltInCopy());   // test builds never embed the hook
        Assert.Contains(ExeFingerprints.Hook134Hold1Sha256, ExeFingerprints.KnownHookDllSha256);
        Assert.Contains(ExeFingerprints.Hook134Sha256, ExeFingerprints.KnownHookDllSha256);
        Assert.Contains(ExeFingerprints.Hook133Sha256, ExeFingerprints.KnownHookDllSha256);
        Assert.Contains(ExeFingerprints.Hook132Sha256, ExeFingerprints.KnownHookDllSha256);
        Assert.Contains(ExeFingerprints.Hook131Sha256, ExeFingerprints.KnownHookDllSha256);
    }
}
