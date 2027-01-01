using System.Security.Cryptography;
using Exvs2LmStandin.Relay;
using Xunit;

namespace Exvs2LmStandin.Tests;

public class AuditFixes20270101Tests
{
    [Fact]
    public void Rate_limiter_does_not_over_admit_under_parallel_takes()
    {
        var lim = new KeyedRateLimiter(perMinute: 1, burst: 2);
        var ok = 0;
        Parallel.For(0, 40, _ => { if (lim.Take("1.2.3.4")) Interlocked.Increment(ref ok); });
        Assert.Equal(2, ok);
    }

    [Fact]
    public void Corrupt_hub_identity_key_fails_with_a_plain_error()
    {
        var path = Path.Combine(Path.GetTempPath(), "hub-key-" + Guid.NewGuid().ToString("n")[..8]);
        File.WriteAllText(path, "not-a-key");
        try
        {
            var ex = Assert.Throws<ArgumentException>(() => CardSignin.LoadOrCreateKey(path));
            Assert.Contains("hub identity key", ex.Message);
        }
        finally { File.Delete(path); }
    }
}
