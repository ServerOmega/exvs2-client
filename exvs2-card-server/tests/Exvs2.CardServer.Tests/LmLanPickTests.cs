using System.Net;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2LmStandin.Config;

namespace Exvs2.CardServer.Tests;

public class LmLanPickTests
{
    static IPAddress Ip(string s) => IPAddress.Parse(s);
    static LmLanCandidate Nic(string nic, string ip, int prefix = 24, bool gw = true, bool up = true, bool lo = false, int order = 0) =>
        new(nic, Ip(ip), prefix, gw, up, lo, order);
    static LmFolderLan Folder(string? cab, string? lm) => new(cab, lm);

    [Fact]
    public void Auto_PrefersLmIniAddress_WhenItIsLocalAndNotACabIp()
    {
        // The primary address on the adapter is the cab's own IP (what PickPrimary would choose).
        var adapters = new[]
        {
            Nic("eth", "192.168.0.10", order: 0, gw: true),
            Nic("eth", "192.168.0.21", order: 1, gw: true),
        };
        var folders = new[] { Folder("192.168.0.10", "192.168.0.21") };
        var r = LmLanPick.Choose("auto", adapters, folders);
        Assert.Equal(LmLanPickKind.PreferredLmIni, r.Kind);
        Assert.Equal(Ip("192.168.0.21"), r.Address);
        Assert.Equal(LmLanPick.WhyLmIni, r.StatusWhy);
        Assert.False(r.WarnsCabCollision);
        Assert.NotEqual(LanAddress.Pick(adapters.Select(c => new LanAddress.Candidate(c.Interface, c.Address, c.HasGateway, c.IsUp, c.IsLoopbackOrTunnel, c.Order))), r.Address);
    }

    [Fact]
    public void Auto_NeverChoosesACabIp_EvenIfItIsThePrimary()
    {
        var adapters = new[]
        {
            Nic("eth", "192.168.0.10", order: 0, gw: true),
            Nic("eth", "192.168.0.50", order: 1, gw: true),
        };
        var folders = new[] { Folder("192.168.0.10", null) };
        var r = LmLanPick.Choose("auto", adapters, folders);
        Assert.Equal(LmLanPickKind.SameSubnet, r.Kind);
        Assert.Equal(Ip("192.168.0.50"), r.Address);
        Assert.Equal(LmLanPick.WhySubnet, r.StatusWhy);
        Assert.DoesNotContain(r.Address, new[] { Ip("192.168.0.10") });
    }

    [Fact]
    public void Auto_PrefersFreeAddressOnTheSameAdapterAsTheCab()
    {
        var adapters = new[]
        {
            Nic("wifi", "192.168.0.80", order: 0, gw: true),
            Nic("eth", "192.168.0.10", order: 1, gw: true),
            Nic("eth", "192.168.0.21", order: 2, gw: true),
        };
        var folders = new[] { Folder("192.168.0.10", null) };
        var r = LmLanPick.Choose("", adapters, folders);
        Assert.Equal(Ip("192.168.0.21"), r.Address);
        Assert.Equal(LmLanPickKind.SameSubnet, r.Kind);
    }

    [Fact]
    public void Auto_OneCabSharingThisPcsAddress_PicksThatAddress()
    {
        var adapters = new[]
        {
            Nic("eth", "192.168.0.10", order: 0),
            Nic("eth", "192.168.0.21", order: 1),
        };
        var folders = new[] { Folder("192.168.0.10", "192.168.0.10") };
        var r = LmLanPick.Choose("AUTO", adapters, folders);
        Assert.Equal(LmLanPickKind.PreferredLmIni, r.Kind);
        Assert.Equal(Ip("192.168.0.10"), r.Address);
        Assert.Equal(LmLanPick.WhyShared, r.StatusWhy);
    }

    [Fact]
    public void Auto_OneCabSharingThisPcsAddress_WorksWhenItIsTheOnlyLocalAddress()
    {
        var adapters = new[] { Nic("eth", "192.168.0.10", order: 0, gw: true) };
        var folders = new[] { Folder("192.168.0.10", "192.168.0.10") };
        var r = LmLanPick.Choose("auto", adapters, folders);
        Assert.Equal(LmLanPickKind.PreferredLmIni, r.Kind);
        Assert.Equal(Ip("192.168.0.10"), r.Address);
        Assert.Equal(LmLanPick.WhyShared, r.StatusWhy);
    }

    [Fact]
    public void Manual_OneCabSharingThisPcsAddress_IsUsed()
    {
        var adapters = new[] { Nic("eth", "192.168.0.10", order: 0), Nic("eth", "192.168.0.21", order: 1) };
        var r = LmLanPick.Choose("192.168.0.10", adapters, new[] { Folder("192.168.0.10", "192.168.0.10") });
        Assert.Equal(LmLanPickKind.Manual, r.Kind);
        Assert.Equal(Ip("192.168.0.10"), r.Address);
        Assert.Null(r.Ignored);
        Assert.False(r.WarnsCabCollision);
    }

    [Fact]
    public void Auto_WhenSeveralFolders_PrefersTheMostCommonLocalLmIniAddress()
    {
        var adapters = new[]
        {
            Nic("eth", "192.168.0.10", order: 0),
            Nic("eth", "192.168.0.21", order: 1),
            Nic("eth", "192.168.0.22", order: 2),
        };
        var folders = new[]
        {
            Folder("192.168.0.10", "192.168.0.22"),
            Folder("192.168.0.11", "192.168.0.21"),
            Folder("192.168.0.12", "192.168.0.21"),
        };
        var r = LmLanPick.Choose("auto", adapters, folders);
        Assert.Equal(Ip("192.168.0.21"), r.Address);
        Assert.Equal(LmLanPickKind.PreferredLmIni, r.Kind);
    }

    [Fact]
    public void Auto_ErrorsWhenEveryLocalAddressOnTheCabSubnetIsACabIp()
    {
        var adapters = new[]
        {
            Nic("eth", "192.168.0.10", order: 0, gw: true),
            Nic("other", "10.0.0.5", order: 1, gw: false),
        };
        var folders = new[] { Folder("192.168.0.10", "192.168.0.21") };
        var r = LmLanPick.Choose("auto", adapters, folders);
        Assert.Equal(LmLanPickKind.None, r.Kind);
        Assert.Null(r.Address);
        Assert.StartsWith(LmLanPick.NeedsOwnIp, r.Message);
        Assert.Contains("not assigned to this PC", r.Message);
    }

    [Fact]
    public void Auto_WithNoCabIps_UsesPrimaryLanAddress()
    {
        var adapters = new[]
        {
            Nic("eth", "192.168.0.10", order: 0, gw: true),
            Nic("eth", "192.168.0.21", order: 1, gw: true),
        };
        var r = LmLanPick.Choose("auto", adapters, Array.Empty<LmFolderLan>());
        Assert.Equal(LmLanPickKind.Primary, r.Kind);
        Assert.Equal(Ip("192.168.0.10"), r.Address);
        Assert.Equal(LmLanPick.WhyPrimary, r.StatusWhy);
    }

    [Fact]
    public void Auto_WithNoUsableAdapters_ReportsNoLan()
    {
        var adapters = new[] { Nic("lo", "127.0.0.1", lo: true, gw: false) };
        var r = LmLanPick.Choose("auto", adapters, Array.Empty<LmFolderLan>());
        Assert.Equal(LmLanPickKind.None, r.Kind);
        Assert.Null(r.Address);
        Assert.Equal(LmLanPick.NoLan, r.Message);
    }

    [Fact]
    public void Manual_EqualToACabIp_IsIgnoredWithOneLine()
    {
        // [2026-12-02 auto network] was "used with a warning": the LM on a cab's own address made the cab show 21-01.
        var adapters = new[]
        {
            Nic("eth", "192.168.0.10", order: 0),
            Nic("eth", "192.168.0.21", order: 1),
        };
        var r = LmLanPick.Choose("192.168.0.10", adapters, new[] { Folder("192.168.0.10", "192.168.0.21") });
        Assert.NotEqual(LmLanPickKind.Manual, r.Kind);
        Assert.Equal(Ip("192.168.0.21"), r.Address);
        Assert.False(r.WarnsCabCollision);
        Assert.Equal(LmLanPick.IgnoredCab, r.Ignored);
    }

    [Fact]
    public void Manual_NotACabIp_HasNoWarning()
    {
        var r = LmLanPick.Choose("192.168.0.21", new[] { Nic("eth", "192.168.0.21") }, new[] { Folder("192.168.0.10", "192.168.0.21") });
        Assert.Equal(Ip("192.168.0.21"), r.Address);
        Assert.False(r.WarnsCabCollision);
        Assert.Equal(LmLanPickKind.Manual, r.Kind);
    }

    [Fact]
    public void Manual_Invalid_IsAnError()
    {
        var r = LmLanPick.Choose("not-an-ip", Array.Empty<LmLanCandidate>(), Array.Empty<LmFolderLan>());
        Assert.Null(r.Address);
        Assert.Equal(LmLanPick.BadManual, r.Message);
    }

    [Theory]
    [InlineData("192.168.0.10", "192.168.0.21", 24, true)]
    [InlineData("192.168.0.10", "192.168.1.21", 24, false)]
    [InlineData("10.0.0.1", "10.0.0.200", 16, true)]
    [InlineData("10.0.0.1", "10.1.0.200", 16, false)]
    public void OnSubnet_UsesTheAdapterPrefix(string a, string b, int prefix, bool same) =>
        Assert.Equal(same, LmLanPick.OnSubnet(Ip(a), Ip(b), prefix));

    [Fact]
    public void Manual_NotOnThisPcAnyMore_IsIgnored_AndThePickFollowsTheCabsLmIni()
    {
        // The stand-in was saved on 192.168.1.69; Multi-cab IPs left this PC with .245, .246 and .70, and the cabs' lmnfig.ini name .245.
        var adapters = new[] { Nic("eth", "192.168.1.245", order: 0), Nic("eth", "192.168.1.246", order: 1), Nic("eth", "192.168.1.70", order: 2) };
        var folders = new[] { Folder("192.168.1.70", "192.168.1.245"), Folder("192.168.1.246", "192.168.1.245") };
        var r = LmLanPick.Choose("192.168.1.69", adapters, folders, windows: true);
        Assert.Equal(Ip("192.168.1.245"), r.Address);
        Assert.Equal(LmLanPick.IgnoredGone, r.Ignored);
    }

    [Fact]
    public void Manual_StillOnThisPc_IsKept_EvenIfTheCabsLmIniNamesAnother()
    {
        var adapters = new[] { Nic("eth", "192.168.1.245", order: 0), Nic("eth", "192.168.1.246", order: 1) };
        var r = LmLanPick.Choose("192.168.1.246", adapters, new[] { Folder("192.168.1.70", "192.168.1.245") }, windows: true);
        Assert.Equal(Ip("192.168.1.246"), r.Address);
        Assert.Equal(LmLanPickKind.Manual, r.Kind);
    }

    [Fact]
    public void Manual_WithNoAddressListedOnThisPc_IsKept()
    {
        var r = LmLanPick.Choose("192.168.1.69", Array.Empty<LmLanCandidate>(), new[] { Folder("192.168.1.70", "192.168.1.245") }, windows: true);
        Assert.Equal(Ip("192.168.1.69"), r.Address);
    }

}

public class LmModuleLanPickTests
{
    static LmLanCandidate Nic(string ip, int order, bool lo = false) =>
        new("eth", IPAddress.Parse(ip), 24, true, true, lo, order);

    static int FreeUdpPort()
    {
        using var u = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    [Fact]
    public async Task Auto_WhenOnlyTheCabIpIsLocal_StaysInErrorAndLogsError()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2lm-" + Guid.NewGuid().ToString("n")[..8]);
        var log = new LogFeed();
        await using var lm = new LmModule(dir, log)
        {
            Adapters = () => new[] { Nic("192.168.0.10", 0) },
            Folders = () => new[] { new LmFolderLan("192.168.0.10", "192.168.0.21") },
            Discovery = false,
        };
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Local, LanIp = "auto", DetectMs = 0 });
        var st = lm.Status();
        Assert.Equal(LmState.Error, st.State);
        Assert.Null(lm.Node);
        Assert.StartsWith(LmLanPick.NeedsOwnIp, st.Message);
        Assert.Contains(log.Since(0), l => l.Level == "error" && l.Source == "lm" && l.Text.StartsWith(LmLanPick.NeedsOwnIp));
    }

    [Fact]
    public async Task Manual_EqualToACabIp_IsIgnoredWithOneLine_AndTheLmIsNeverBoundToTheCab()
    {
        // [2026-12-02 auto network] was "logs a warning and still runs" on the cab's own address.
        var dir = Path.Combine(Path.GetTempPath(), "exvs2lm-" + Guid.NewGuid().ToString("n")[..8]);
        var lockDir = Path.Combine(dir, "locks"); Directory.CreateDirectory(lockDir);
        var log = new LogFeed();
        await using var lm = new LmModule(dir, log)
        {
            Folders = () => new[] { new LmFolderLan("127.0.0.9", "127.0.0.10") },
            Adapters = () => Array.Empty<LmLanCandidate>(),
            LockDir = lockDir,
            SessionPort = (ushort)FreeUdpPort(),
            DiscoveryPort = (ushort)FreeUdpPort(),
            Discovery = false,
        };
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Local, LanIp = "127.0.0.9", DetectMs = 0 });
        Assert.NotEqual("127.0.0.9", lm.Status().LanIp);
        Assert.Contains(log.Since(0), l => l.Level == "warn" && l.Text == LmLanPick.IgnoredCab);
        await lm.StopAsync();
    }


}
