using Exvs2.CardServer.Local.Net;

namespace Exvs2.CardServer.Tests;

public class LmModeLineTests
{
    [Fact]
    public void One_cab_sharing_the_lan_address_is_single_ip()
    {
        var l = LmModeLine.Compute("Local", true, "192.168.1.64", new[] { "192.168.1.64" });
        Assert.Equal("single", l.Kind);
        Assert.Equal(LmModeLine.Single, l.Text);
    }

    [Fact]
    public void Loopback_lm_and_cab_is_only_this_computer()
    {
        var l = LmModeLine.Compute("local", true, "127.0.0.2", new[] { "127.0.0.3", "127.0.0.4" });
        Assert.Equal("thispc", l.Kind);
        Assert.Equal(LmModeLine.ThisPc, l.Text);
    }

    [Fact]
    public void Own_lm_address_with_cabs_on_other_addresses_is_lan()
    {
        var l = LmModeLine.Compute("local", true, "192.168.1.250", new[] { "192.168.1.64", "192.168.1.65" });
        Assert.Equal("lan", l.Kind);
        Assert.Equal(LmModeLine.Lan, l.Text);
    }

    [Fact]
    public void Cab_on_lan_and_lm_on_loopback_is_a_split()
    {
        Assert.Equal("split", LmModeLine.Compute("local", true, "127.0.0.2", new[] { "192.168.1.64" }).Kind);
        Assert.Equal("split", LmModeLine.Compute("local", true, "192.168.1.250", new[] { "127.0.0.3" }).Kind);
    }

    [Fact]
    public void Not_running_and_off_say_not_running_and_other_lms_get_no_line()
    {
        Assert.Equal(LmModeLine.NotRunning, LmModeLine.Compute("local", false, null, Array.Empty<string?>()).Text);
        Assert.Equal(LmModeLine.NotRunning, LmModeLine.Compute("off", false, null, Array.Empty<string?>()).Text);
        Assert.Equal("none", LmModeLine.Compute("official", true, "192.168.1.64", new[] { "192.168.1.64" }).Kind);
    }

    [Fact]
    public void Lines_never_contain_an_address()
    {
        foreach (var t in new[] { LmModeLine.Single, LmModeLine.ThisPc, LmModeLine.Lan, LmModeLine.NotRunning, LmModeLine.Split })
            Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", t);
    }
}
