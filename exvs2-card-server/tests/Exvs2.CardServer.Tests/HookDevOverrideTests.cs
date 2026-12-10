using System.Security.Cryptography;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Local data/dev-hook-override.json: listed SHA-256 values may go online, and AutoInstall/Play must not replace those DLLs. Off when the file is missing or empty.</summary>
public class HookDevOverrideTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "hook-devov-" + Guid.NewGuid().ToString("n"));

    public HookDevOverrideTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    string Data() => Path.Combine(_root, "data");

    HookTrust Trust()
    {
        Directory.CreateDirectory(Data());
        return new HookTrust(Data());
    }

    HookDllSettings Ship(byte[]? dll = null)
    {
        var ship = Path.Combine(_root, "ship-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(ship);
        File.WriteAllBytes(Path.Combine(ship, ExeFingerprints.HookDllName), dll ?? new byte[] { 1, 2, 3, 4 });
        return new HookDllSettings(shippedDir: ship);
    }

    string Cab(string name, byte[] hook)
    {
        var cab = Path.Combine(_root, name);
        Directory.CreateDirectory(cab);
        File.WriteAllBytes(Path.Combine(cab, "vsac29_Release.exe"), new byte[] { 9 });
        File.WriteAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName), hook);
        return cab;
    }

    static string Sha(byte[] hook) => Convert.ToHexString(SHA256.HashData(hook)).ToLowerInvariant();

    void WriteOverride(string json)
    {
        Directory.CreateDirectory(Data());
        File.WriteAllText(Path.Combine(Data(), HookTrust.OverrideFileName), json);
    }

    [Fact]
    public void Missing_or_empty_override_is_off_and_does_not_allow_online()
    {
        var trust = Trust();
        var hook = RandomNumberGenerator.GetBytes(32);
        var cab = Cab("OFF", hook);
        Assert.Empty(trust.DevOverrides());
        Assert.False(trust.OverrideActiveNow());
        Assert.False(trust.DevOverride(Sha(hook)));
        Assert.False(trust.Official(Sha(hook)));
        Assert.Equal(HookTrust.Kind.Block, trust.Evaluate(cab, requireOfficial: true).Kind);
        Assert.StartsWith(HookTrust.OnlineLaunchUnofficialPrefix, trust.Evaluate(cab, requireOfficial: true).Message);

        WriteOverride("[]");
        Assert.False(new HookTrust(Data()).OverrideActiveNow());
        WriteOverride("""{"sha256":[]}""");
        Assert.False(new HookTrust(Data()).OverrideActiveNow());
        WriteOverride("{");
        Assert.False(new HookTrust(Data()).OverrideActiveNow());
        WriteOverride("\"not-a-list\"");
        Assert.False(new HookTrust(Data()).OverrideActiveNow());
    }

    [Fact]
    public void Listed_hash_warns_and_allows_online_but_is_not_official()
    {
        var hook = RandomNumberGenerator.GetBytes(32);
        var sha = Sha(hook);
        var cab = Cab("TEST", hook);
        WriteOverride(JsonSerializer.Serialize(new[] { sha.ToUpperInvariant() }));
        var trust = new HookTrust(Data());
        if (!DevOverrides.HonoredInThisBuild)
        {
            // [2026-12-10] a Release build ignores the file: the listed hook is treated like any unapproved hook
            Assert.False(trust.OverrideActiveNow());
            Assert.False(trust.DevOverride(sha));
            Assert.Equal(HookTrust.Kind.Block, trust.Evaluate(cab, requireOfficial: true).Kind);
            return;
        }
        Assert.True(trust.OverrideActiveNow());
        Assert.True(trust.DevOverride(sha));
        Assert.True(trust.Trusted(sha));
        Assert.False(trust.Official(sha));
        var ev = trust.Evaluate(cab, requireOfficial: true);
        Assert.Equal(HookTrust.Kind.Warn, ev.Kind);
        Assert.StartsWith(HookTrust.WarnTestHookPrefix, ev.Message);
        Assert.Equal(sha, ev.Sha256);
        Assert.Contains("test hook", ev.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HookTrust.Kind.Warn, trust.Evaluate(cab, requireOfficial: false).Kind);
        Assert.Null(trust.Check(cab));
    }

    [Fact]
    public void Object_form_and_invalid_entries_are_accepted_or_ignored()
    {
        var hook = RandomNumberGenerator.GetBytes(16);
        var sha = Sha(hook);
        WriteOverride(JsonSerializer.Serialize(new { sha256 = new[] { "not-hex", "abcd", sha, "  " + sha + "  ", sha } }));
        var trust = new HookTrust(Data());
        Assert.Equal(DevOverrides.HonoredInThisBuild ? new[] { sha } : Array.Empty<string>(), trust.DevOverrides());
    }

    [Fact]
    public void Operator_approved_hash_alone_still_blocks_online()
    {
        var hook = RandomNumberGenerator.GetBytes(32);
        var cab = Cab("APPR", hook);
        var trust = Trust();
        trust.Approve(cab);
        Assert.True(trust.Trusted(Sha(hook)));
        Assert.False(trust.Official(Sha(hook)));
        Assert.False(trust.DevOverride(Sha(hook)));
        Assert.Equal(HookTrust.Kind.Block, trust.Evaluate(cab, requireOfficial: true).Kind);
    }

    [Fact]
    public void AutoInstall_keeps_an_override_dll_and_still_replaces_an_unlisted_one()
    {
        var installer = Ship(new byte[] { 1, 1, 1 });
        var keep = RandomNumberGenerator.GetBytes(24);
        var other = RandomNumberGenerator.GetBytes(24);
        var keepCab = Cab("KEEP", keep);
        var otherCab = Cab("OTHER", other);
        WriteOverride(JsonSerializer.Serialize(new[] { Sha(keep) }));
        var trust = new HookTrust(Data());

        var kept = installer.AutoInstall(keepCab, trust: trust);
        if (!DevOverrides.HonoredInThisBuild)
        {
            // [2026-12-10] a Release build ignores the file, so AutoInstall replaces the listed hook like any unapproved one
            Assert.Equal("replaced", kept.State);
            var replacedAnyway = installer.AutoInstall(otherCab, trust: trust);
            Assert.Equal("replaced", replacedAnyway.State);
            return;
        }
        Assert.Equal("kept-test", kept.State);
        Assert.Equal(keep, File.ReadAllBytes(Path.Combine(keepCab, ExeFingerprints.HookDllName)));
        Assert.Empty(Directory.GetFiles(keepCab, ExeFingerprints.HookDllName + HookDllSettings.BackupTag + "*"));
        Assert.StartsWith("Test hook kept", kept.Message);
        Assert.False(kept.KeptIni);
        Assert.True(File.Exists(Path.Combine(keepCab, HookDllSettings.IniName)));
        Assert.Contains("Wrote", kept.Message);

        var replaced = installer.AutoInstall(otherCab, trust: trust);
        Assert.Equal("replaced", replaced.State);
        Assert.Equal(new byte[] { 1, 1, 1 }, File.ReadAllBytes(Path.Combine(otherCab, ExeFingerprints.HookDllName)));
        Assert.Single(Directory.GetFiles(otherCab, ExeFingerprints.HookDllName + HookDllSettings.BackupTag + "*"));
    }

    [Fact]
    public void BlocksOnline_is_null_for_an_override_hook_and_does_not_replace_it()
    {
        var installer = Ship(new byte[] { 9, 9, 9 });
        var hook = RandomNumberGenerator.GetBytes(20);
        var cab = Cab("ONLINE", hook);
        WriteOverride(JsonSerializer.Serialize(new[] { Sha(hook) }));
        var trust = new HookTrust(Data(), () => installer.ShippedDll);
        if (!DevOverrides.HonoredInThisBuild)
        {
            Assert.NotNull(HookPolicy.BlocksOnline(installer, trust, new[] { ("ONLINE", cab) }));   // [2026-12-10] Release builds ignore the file
            return;
        }
        Assert.Null(HookPolicy.BlocksOnline(installer, trust, new[] { ("ONLINE", cab) }));
        Assert.Equal(hook, File.ReadAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName)));
        Assert.Equal(Sha(hook), HookPolicy.OfficialFingerprints(trust, new[] { cab }));
    }

    [Fact]
    public void AutoInstall_without_trust_still_replaces_a_listed_hash()
    {
        // The override only applies when AutoInstall is given the HookTrust that read the file.
        var installer = Ship(new byte[] { 2, 2, 2 });
        var hook = RandomNumberGenerator.GetBytes(12);
        var cab = Cab("NOTRUST", hook);
        WriteOverride(JsonSerializer.Serialize(new[] { Sha(hook) }));
        var r = installer.AutoInstall(cab);
        Assert.Equal("replaced", r.State);
        Assert.Equal(new byte[] { 2, 2, 2 }, File.ReadAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName)));
    }

    [Fact]
    public void Explicit_Install_still_replaces_an_override_dll()
    {
        var installer = Ship(new byte[] { 3, 3, 3 });
        var hook = RandomNumberGenerator.GetBytes(12);
        var cab = Cab("EXPL", hook);
        WriteOverride(JsonSerializer.Serialize(new[] { Sha(hook) }));
        installer.Install(cab);
        Assert.Equal(new byte[] { 3, 3, 3 }, File.ReadAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName)));
        Assert.Single(Directory.GetFiles(cab, ExeFingerprints.HookDllName + HookDllSettings.BackupTag + "*"));
    }
}
