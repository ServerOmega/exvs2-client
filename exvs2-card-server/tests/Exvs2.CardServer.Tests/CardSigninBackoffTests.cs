using System.Net;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Web;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24 security audit L9] Card sign-in backoff: IPv6 keyed by /64, forgotten entries pruned.</summary>
public class CardSigninBackoffTests
{
    [Fact]
    public void Ipv6_addresses_share_their_64_and_ipv4_stays_whole()
    {
        Assert.Equal(WebSecurity.AddressKey(IPAddress.Parse("2001:db8:1:2::10")), WebSecurity.AddressKey(IPAddress.Parse("2001:db8:1:2:aaaa:bbbb:cccc:dddd")));
        Assert.NotEqual(WebSecurity.AddressKey(IPAddress.Parse("2001:db8:1:2::10")), WebSecurity.AddressKey(IPAddress.Parse("2001:db8:1:3::10")));
        Assert.Equal("192.168.1.20", WebSecurity.AddressKey(IPAddress.Parse("::ffff:192.168.1.20")));
        Assert.Equal("::1", WebSecurity.AddressKey(IPAddress.IPv6Loopback));
        Assert.Equal("?", WebSecurity.AddressKey(null));
    }

    static HttpContext From(string ip) { var h = new DefaultHttpContext(); h.Connection.RemoteIpAddress = IPAddress.Parse(ip); return h; }

    [Fact]
    public void Rotating_inside_one_64_still_backs_off()
    {
        var sec = new WebSecurity(Path.GetTempPath());
        for (var i = 1; i <= WebSecurity.FreeTries + 1; i++)
            Assert.Throws<ApiException>(() => sec.LoginOwnerByAccessCode(From($"2001:db8:1:2::{i:x}"), "0", _ => Array.Empty<long>()));
        var ex = Assert.Throws<ApiException>(() => sec.LoginOwnerByAccessCode(From("2001:db8:1:2::ffff"), "0", _ => Array.Empty<long>()));
        Assert.Equal(429, ex.Status);
    }

    [Fact]
    public void Forgotten_addresses_are_pruned()
    {
        var now = DateTimeOffset.UtcNow;
        var sec = new WebSecurity(Path.GetTempPath()) { Clock = () => now };
        for (var i = 0; i < WebSecurity.PruneAbove + 10; i++)
            Assert.Throws<ApiException>(() => sec.LoginOwnerByAccessCode(From($"10.{i / 65536 % 256}.{i / 256 % 256}.{i % 256}"), "0", _ => Array.Empty<long>()));
        Assert.True(sec.BackoffEntries > WebSecurity.PruneAbove);
        now += WebSecurity.ForgetAfter + TimeSpan.FromMinutes(1);
        Assert.Throws<ApiException>(() => sec.LoginOwnerByAccessCode(From("10.200.0.1"), "0", _ => Array.Empty<long>()));
        Assert.True(sec.BackoffEntries < 10, sec.BackoffEntries.ToString());
    }
}
