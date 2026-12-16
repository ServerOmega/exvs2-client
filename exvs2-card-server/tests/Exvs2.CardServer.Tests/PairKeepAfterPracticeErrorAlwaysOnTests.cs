using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [0.1.0-pre.16] PairKeepAfterPracticeError is forced on: every time the Client starts or sets up a cab, the key is written as 1,
/// whether it is missing, 0 or 1. PairKeepContinuePair is left alone.
/// </summary>
public class PairKeepAfterPracticeErrorAlwaysOnTests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private const string Key = "PairKeepAfterPracticeError";

    [Fact]
    public void The_default_is_1_for_a_new_ini_and_the_key_is_not_a_netcode_key()
    {
        Assert.Equal("1", HookDllSettings.Extra.Single(k => k.Key == Key).Default);
        Assert.False(HookDllSettings.IsNetcodeResetKey(Key));
        Assert.Contains("\r\n" + Key + "=1\r\n", HookDllSettings.DefaultIni());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("off")]
    public void Every_start_puts_it_at_1(string? value)
    {
        var cab = Path.Combine(Path.GetTempPath(), "pkpe-on-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cab);
        try
        {
            var path = Path.Combine(cab, HookDllSettings.IniName);
            var body = "[hook]\r\nEnabled=1\r\nPairKeepContinuePair=0\r\n" + (value is null ? "" : Key + "=" + value + "\r\n");
            File.WriteAllText(path, body, Encoding.ASCII);
            var s = new HookDllSettings(new Run(), Path.GetTempPath());
            s.EnsureIniKeys(cab);
            s.EnsureIniKeys(cab);
            var lines = File.ReadAllLines(path);
            Assert.Equal(new[] { Key + "=1" }, lines.Where(l => l.StartsWith(Key + "=", StringComparison.Ordinal)).ToArray());
            Assert.Contains("PairKeepContinuePair=0", lines);
        }
        finally { Directory.Delete(cab, true); }
    }
}
