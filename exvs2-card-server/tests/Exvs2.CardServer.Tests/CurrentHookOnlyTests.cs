using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-04 0.1.0-pre.1] Only the hooks this release names are official for online play.
/// [2026-12-06] The shipped hook is 1.3.5 (0.1.0-pre.5); 1.3.4 with and without spike hold, 1.3.3, 1.3.2 (pre.4) and 1.3.1 (pre.3) stay official.
/// [0.1.0-pre.6] The shipped hook is 1.3.5-nnm1; the asd2 test hook and 1.3.5 stay official.
/// [0.1.0-pre.7] The shipped hook is 1.3.6 (ExactMath on by default); 1.3.5-nnm1 stays official.</summary>
public class CurrentHookOnlyTests
{
    [Fact]
    public void Only_the_current_hook_134_133_132_and_131_are_built_in_official()
    {
        Assert.Equal(new[] { ExeFingerprints.CurrentHookDllSha256, ExeFingerprints.Hook1319Sha256, ExeFingerprints.Hook1318Sha256, ExeFingerprints.Hook1317Sha256, ExeFingerprints.Hook1316Sha256, ExeFingerprints.Hook1315Sha256, ExeFingerprints.Hook1314Sha256, ExeFingerprints.Hook1313Sha256, ExeFingerprints.Hook1312Sha256, ExeFingerprints.Hook1312PreFok1TestSha256, ExeFingerprints.HookNcl1TestSha256, ExeFingerprints.Hook1311Sha256, ExeFingerprints.Hook1310Sha256, ExeFingerprints.Hook139Sha256, ExeFingerprints.Hook138Sha256, ExeFingerprints.Hook137Sha256, ExeFingerprints.Hook136Sha256, ExeFingerprints.HookNnm1Sha256, ExeFingerprints.HookAsd2TestSha256, ExeFingerprints.Hook135Sha256, ExeFingerprints.Hook134Hold1Sha256, ExeFingerprints.Hook134Sha256, ExeFingerprints.Hook133Sha256, ExeFingerprints.Hook132Sha256, ExeFingerprints.Hook131Sha256 }, ExeFingerprints.KnownHookDllSha256);
        var dir = Path.Combine(Path.GetTempPath(), "hookonly-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var trust = new HookTrust(dir);
            Assert.True(trust.Official(ExeFingerprints.CurrentHookDllSha256));
            Assert.True(trust.Official(ExeFingerprints.Hook1316Sha256));
            Assert.True(trust.Official(ExeFingerprints.Hook1315Sha256));
            Assert.True(trust.Official(ExeFingerprints.Hook1314Sha256));
            Assert.True(trust.Official(ExeFingerprints.Hook1313Sha256));
            Assert.True(trust.Official(ExeFingerprints.Hook1312Sha256));
            Assert.True(trust.Official(ExeFingerprints.HookNcl1TestSha256));
            Assert.True(trust.Official(ExeFingerprints.Hook1312PreFok1TestSha256));
            Assert.True(trust.Official(ExeFingerprints.Hook1311Sha256));
            Assert.True(trust.Official(ExeFingerprints.Hook1310Sha256));
            Assert.True(trust.Official(ExeFingerprints.Hook139Sha256));
            Assert.True(trust.Official(ExeFingerprints.Hook138Sha256));
            Assert.True(trust.Official(ExeFingerprints.Hook137Sha256));
            Assert.True(trust.Official(ExeFingerprints.HookNnm1Sha256));
            Assert.True(trust.Official(ExeFingerprints.Hook135Sha256));
            Assert.True(trust.Official(ExeFingerprints.Hook134Sha256));
            Assert.True(trust.Official(ExeFingerprints.Hook133Sha256));
            Assert.True(trust.Official(ExeFingerprints.Hook132Sha256));
            Assert.True(trust.Official(ExeFingerprints.Hook131Sha256));
            foreach (var old in ExeFingerprints.RetiredHookDllSha256)
            {
                Assert.False(trust.Official(old));
                Assert.False(trust.Trusted(old));
            }
            Assert.DoesNotContain(ExeFingerprints.Hook134Sha256, ExeFingerprints.RetiredHookDllSha256);
            Assert.DoesNotContain(ExeFingerprints.Hook133Sha256, ExeFingerprints.RetiredHookDllSha256);
            Assert.DoesNotContain(ExeFingerprints.Hook132Sha256, ExeFingerprints.RetiredHookDllSha256);
            Assert.DoesNotContain(ExeFingerprints.Hook131Sha256, ExeFingerprints.RetiredHookDllSha256);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Shipped_version_names_the_136_release_build()
    {
        Assert.Equal("1.3.7-dly3-lmalt1-lsc1-smo1-cc4-lat1-esc1-dsf3-vso1-fpc1-rly1-hp1-frf5-mg1-frf6d2-sdly1-pc1-v6d1-on2-swr4-rp1-lfs1f-dxl1-lrt2c-pb1-dad1-nres1-pr1-lli1-lag1-dsg1-sdup1-ncl1-fok1-pkpe1-rdg1-lease1-ptl1-pkpe2-ro1-v6c1-v6h1-gt1-psd1-pp1-sr1-fpo1-sr1v6-gp1-lmexm1", HookDllSettings.ShippedHookVersion);   // the version the DLL reports
        Assert.Equal("1.3.20 delay netcode", HookDllSettings.ShippedHookLabel);
        Assert.DoesNotContain("test", HookDllSettings.ShippedHookLabel, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_130_hook_is_retired_and_135_is_the_shipped_hook()
    {
        const string v130 = "8da80c2b7f6f1ea63280ef354c80e93cb4aa340f9db76efc81d54fed5469b650";
        Assert.Equal("74ff583c27c19da46cf8f3252137894e46eb181ce1db0448f753bcbab88018ee", ExeFingerprints.CurrentHookDllSha256);   // [0.1.0-pre.22] hook 1.3.20 (Mix 1v1 results-screen fix + Mix in-session recall, release/hook-141 adcbfed)
        Assert.Equal("17c514e2d0d5cc8179ba6d4ade0abac502bac92fa79b4637754901286b4f76dc", ExeFingerprints.Hook1319Sha256);   // [0.1.0-pre.21] hook 1.3.19, shipped in 0.1.0-pre.21, stays official   // [0.1.0-pre.21] hook 1.3.19 (lmexm1 + psd2 + transparent overlay default, release/hook-140 b79b49d)
        Assert.Equal("53453e1fdae82def8125af3bc62b52c3728c4c7e6612c0aeb36c1bc202a06a98", ExeFingerprints.Hook1318Sha256);   // [0.1.0-pre.20] hook 1.3.18, shipped in 0.1.0-pre.20, stays official
        Assert.Equal("4ae4c43bbd5f14e9b666d22211e647fff18d8f9c88a88b793bc22dfb29289a96", ExeFingerprints.Hook1317Sha256);   // [0.1.0-pre.19] hook 1.3.17, shipped in 0.1.0-pre.19, stays official
        Assert.Equal("59b2fdd2c82aa9a48dc624bb528827158a9a26f81123dc149b6885f27a1c8b39", ExeFingerprints.Hook1316Sha256);   // [0.1.0-pre.18] hook 1.3.16 (UnlimitedReturnMatch=1 default + pkpe crash guard + packet auth, feat/default-unlimited-return-match 128f35e)
        Assert.Equal("0dd274446a638f015588e21406c3058208269c7602377076c06348ad5eeaafa3", ExeFingerprints.Hook1315Sha256);   // the 1.3.15 hook stays official
        Assert.Equal("5d02e9f23397f26cec6ebc0cc406508bfca35c0a4bbe6a40fa5c51f284391413", ExeFingerprints.Hook1314Sha256);   // the 1.3.14 hook stays official
        Assert.Equal("47c4751708c084fac1c4d1d85f2d36260f6144ff1bcad6256a1e544542d09d09", ExeFingerprints.Hook1313Sha256);   // the 1.3.13 hook stays official
        Assert.Equal("3bb0b89e2ddd9e055bc870764a61019434ec912a4898c4676c06145d6282bb39", ExeFingerprints.Hook1312Sha256);   // the 1.3.12 hook stays official
        Assert.Equal("8f623093bb5b4a74b728b95800d23e40ad9536eaa6f45b924de4e53ca02cc3e8", ExeFingerprints.Hook1312PreFok1TestSha256);   // the 4d0e9d8 test hook stays official
        Assert.Equal("48b691294e9f4705fc396a6284ff1b707e676a4f5c8b93c1eca8d7e69d18c5a6", ExeFingerprints.HookNcl1TestSha256);   // the a7c486b test hook stays official
        Assert.Equal("6f5228237562b9eb76d99888e72b5875d9a1d18a73b1e6bffcd85435ecaacf80", ExeFingerprints.Hook1311Sha256);   // the pre.12 hook stays official
        Assert.Equal("16dc2a36961395f7e027f7fa8b14ea554549baf9c07741ca0256cc1c5b43111c", ExeFingerprints.Hook1310Sha256);   // the pre.11 hook stays official
        Assert.Equal("9b01565dc9faad8e0d1a330b5c46a343ab5ba86cbaca4bef0d1b520ab6f628b4", ExeFingerprints.Hook139Sha256);   // the pre.10 hook stays official
        Assert.Equal("a772abf75361a6cd9b7c4f9664f172f13f275e037c72f4fa9fba7a0bb35a29e3", ExeFingerprints.Hook138Sha256);   // the pre.9 hook stays official
        Assert.Equal("86ddbecea069e5e019e8730792631413c14f7c2db8350533be3e47eabf5f545a", ExeFingerprints.Hook137Sha256);   // the pre.8 hook stays official
        Assert.Equal("a205a729d2cfe77606aef955139923c4c38b057206732f3c630f799cec735502", ExeFingerprints.Hook136Sha256);   // the pre.7 hook stays official
        Assert.Equal("a9b8e7e357a4b082bc90263936d76c589e5786a2730dfb1b7124f8b8ee6479bd", ExeFingerprints.HookNnm1Sha256);
        Assert.Equal("3b13110e22bf9dcc535cada399c974fe860a1b585ab4d039eeeaa4e8e6546444", ExeFingerprints.HookAsd2TestSha256);
        Assert.Equal("d8dde2547bc41a09c7aac7e3265f04809c342c9f4bf702097bc5d8382d7c1536", ExeFingerprints.Hook135Sha256);
        Assert.Contains(ExeFingerprints.Hook135Sha256, ExeFingerprints.KnownHookDllSha256);
        Assert.Equal("630cac06b2ca68316e5d98987b0a51a46dc5d0aec330fdc6be0e603ba02871ac", ExeFingerprints.Hook134Hold1Sha256);
        Assert.Equal("01feffe80a49ae477bf58ffb454cbf6ee5e34a5c1ee1c4748d8dbecb3176407f", ExeFingerprints.Hook134Sha256);
        Assert.Equal("9184312bf8d3bb4f3fb07742219724ec01aea9e81b770f2ca1c090c4f7f0cff2", ExeFingerprints.Hook133Sha256);
        Assert.Equal("796403656ff19abaddd8c5be57b7f61362b10a640f9d96e842bf73edfd6bd01a", ExeFingerprints.Hook132Sha256);
        Assert.Equal("c4a4e0a47937a9251cce35cf0d0f852f4890711b3adf755c6392605317c1a641", ExeFingerprints.Hook131Sha256);
        Assert.Contains(v130, ExeFingerprints.RetiredHookDllSha256);
        Assert.DoesNotContain(v130, ExeFingerprints.KnownHookDllSha256);
        const string v131Research = "8ddf93a2ba154aa036f1f21400c312bc77962f8498a666d0586258434abe2700";   // first 1.3.1 build (pre-release testers)
        Assert.Contains(v131Research, ExeFingerprints.RetiredHookDllSha256);
        Assert.DoesNotContain(v131Research, ExeFingerprints.KnownHookDllSha256);
    }

    [Fact]
    public void Client_card_auto_tap_is_a_known_hook_key_and_off_by_default()
    {
        Assert.True(HookDllSettings.IsKnownKey(HookAutoTapSetting.HookKey));
        Assert.Equal("0", HookDllSettings.Normalize(HookAutoTapSetting.HookKey, "0"));
        Assert.Contains("ClientCardAutoTap=0", HookDllSettings.DefaultIni());
        Assert.Contains("ClientCard=1", HookDllSettings.DefaultIni());
    }

    /// <summary>[0.1.0-pre.9] The new hook keys VsyncOff (on by default for testing since 2026-12-08) and DesyncFinder (off by
    /// default), each with a one-line note, and the desync finder is a tester switch (not offered in the player options).</summary>
    [Fact]
    public void New_hook_keys_VsyncOff_on_and_DesyncFinder_off_by_default_with_one_line_notes()
    {
        foreach (var (key, def) in new[] { ("VsyncOff", "1"), ("DesyncFinder", "0") })
        {
            var row = HookDllSettings.Extra.Single(k => k.Key == key);
            Assert.Equal(def, row.Default);
            Assert.False(string.IsNullOrWhiteSpace(row.Note));
            Assert.DoesNotContain('\n', row.Note);
        }
        Assert.Contains("\r\nVsyncOff=1\r\n", HookDllSettings.DefaultIni());
        Assert.True(HookPlayerOptions.IsExcluded("DesyncFinder"));
        Assert.False(HookPlayerOptions.IsPlayerFacing("DesyncFinder"));
    }
}
