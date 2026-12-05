using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-04 0.1.0-pre.1] Only the hook this release ships is official for online play.</summary>
public class CurrentHookOnlyTests
{
    [Fact]
    public void Only_the_current_hook_is_built_in_official()
    {
        Assert.Equal(new[] { ExeFingerprints.CurrentHookDllSha256 }, ExeFingerprints.KnownHookDllSha256);
        var dir = Path.Combine(Path.GetTempPath(), "hookonly-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var trust = new HookTrust(dir);
            Assert.True(trust.Official(ExeFingerprints.CurrentHookDllSha256));
            foreach (var old in ExeFingerprints.RetiredHookDllSha256)
            {
                Assert.False(trust.Official(old));
                Assert.False(trust.Trusted(old));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Shipped_version_names_the_131_build()
    {
        Assert.StartsWith("1.3.1-", HookDllSettings.ShippedHookVersion);
        Assert.EndsWith("-dly3-lmalt1-lsc1-smo1", HookDllSettings.ShippedHookVersion);
        Assert.Equal("1.3.1 delay netcode", HookDllSettings.ShippedHookLabel);
    }

    [Fact]
    public void The_130_hook_is_retired_and_131_is_the_one_official_hook()
    {
        const string v130 = "8da80c2b7f6f1ea63280ef354c80e93cb4aa340f9db76efc81d54fed5469b650";
        Assert.Equal("c4a4e0a47937a9251cce35cf0d0f852f4890711b3adf755c6392605317c1a641", ExeFingerprints.CurrentHookDllSha256);
        Assert.Contains(v130, ExeFingerprints.RetiredHookDllSha256);
        Assert.DoesNotContain(v130, ExeFingerprints.KnownHookDllSha256);
        const string v131Research = "8ddf93a2ba154aa036f1f21400c312bc77962f8498a666d0586258434abe2700";   // first 1.3.1 build (pre-release testers)
        Assert.Contains(v131Research, ExeFingerprints.RetiredHookDllSha256);
        Assert.DoesNotContain(v131Research, ExeFingerprints.KnownHookDllSha256);
    }
}
