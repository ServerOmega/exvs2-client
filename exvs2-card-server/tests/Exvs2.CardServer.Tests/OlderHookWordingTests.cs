using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[0.1.0-pre.5] Updating from an earlier EXVS2 hook (an official build or a test build the Client doesn't list) says
/// "an older EXVS2 hook" in every language. Only a DLL that isn't an EXVS2 hook at all is called a different XINPUT9_1_0.dll.</summary>
public class OlderHookWordingTests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "olderhook-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

    /// <summary>Stand-in bytes for a hook build: every EXVS2 hook names its xinput-hook.ini (UTF-16, as the hook's own path code does).</summary>
    private static byte[] FakeHook(string version)
    {
        var ms = new MemoryStream();
        ms.Write(new byte[] { 0x4d, 0x5a, 0x90, 0 });
        ms.Write(Encoding.ASCII.GetBytes("%04u-%02u-%02u xinput-hook " + version + " pid %lu\r\n\0"));
        ms.Write(Encoding.Unicode.GetBytes("%lsxinput-hook.ini\0"));
        ms.Write(Guid.NewGuid().ToByteArray());   // a hash no list knows
        return ms.ToArray();
    }

    private static (string Cab, HookDllSettings S) Cab(byte[] dll)
    {
        var cab = Tmp(); var ship = Tmp();
        File.WriteAllBytes(Path.Combine(ship, ExeFingerprints.HookDllName), new byte[] { 1, 1, 0 });
        File.WriteAllBytes(Path.Combine(cab, "vsac29_Release.exe"), new byte[] { 9, 9 });
        File.WriteAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName), dll);
        return (cab, new HookDllSettings(new Run(), ship));
    }

    [Theory]
    [InlineData("1.3.4-dly3-lmalt1-lsc1-smo1-cc4-hold1-res2-nofs2-lhl2")]   // a test hook
    [InlineData("1.3.0-dev21-dly1")]                                       // an old development build
    public void An_earlier_test_hook_is_updated_as_an_older_exvs2_hook_and_backed_up(string version)
    {
        var old = FakeHook(version);
        var (cab, s) = Cab(old);
        var r = s.AutoInstall(cab);
        Assert.Equal("updated", r.State);
        Assert.StartsWith("Patches updated. An older EXVS2 hook was here; it was backed up first.", r.Message);
        Assert.DoesNotContain("different", r.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("isn't the EXVS2 hook", r.Message);
        Assert.Equal(new byte[] { 1, 1, 0 }, File.ReadAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName)));
        var bak = Assert.Single(Directory.GetFiles(cab, ExeFingerprints.HookDllName + HookDllSettings.BackupTag + "*"));
        Assert.Equal(old, File.ReadAllBytes(bak));
    }

    [Fact]
    public void A_dll_that_is_not_an_exvs2_hook_is_still_called_a_different_dll()
    {
        var (cab, s) = Cab(Encoding.ASCII.GetBytes("MZ some other xinput wrapper"));
        var r = s.AutoInstall(cab);
        Assert.Equal("replaced", r.State);
        Assert.Contains("A different " + ExeFingerprints.HookDllName, r.Message);
    }

    [Fact]
    public void Only_hook_builds_look_like_an_exvs2_hook()
    {
        Assert.True(ExeFingerprints.LooksLikeExvs2Hook(FakeHook("1.3.5-dly3-lmalt1-lsc1-smo1-cc4")));
        Assert.True(ExeFingerprints.LooksLikeExvs2Hook(Encoding.ASCII.GetBytes("..xinput-hook.ini..")));
        Assert.False(ExeFingerprints.LooksLikeExvs2Hook(Encoding.ASCII.GetBytes("MZ XInputGetState xinput1_3.dll")));
        Assert.False(ExeFingerprints.LooksLikeExvs2Hook(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void Setup_hook_step_calls_an_earlier_exvs2_hook_older_not_different()
    {
        var closed = SetupHookStep.Classify("Cab 1", true, "bb", "aa", false, false, null, exvs2Hook: true);
        Assert.Equal("old", closed.State);
        Assert.Equal("An older EXVS2 hook is installed. Press Install the hook to update it.", closed.Text);
        var running = SetupHookStep.Classify("Cab 1", true, "bb", "aa", false, false, "vsac29_Release.exe", exvs2Hook: true);
        Assert.Equal("old", running.State);
        Assert.StartsWith("An older EXVS2 hook is installed. Close this cab", running.Text);
        Assert.StartsWith("An older EXVS2 hook", SetupHookStep.Classify("Cab 1", true, "bb", "aa", true, false, null).Text);   // official
        foreach (var f in new[] { closed, running }) Assert.DoesNotContain("different", f.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("other", SetupHookStep.Classify("Cab 1", true, "bb", "aa", false, false, null).State);   // not a hook build
    }

    [Theory]
    [InlineData("en", "An older EXVS2 hook")]
    [InlineData("ja", "EXVS2")]
    [InlineData("ko", "EXVS2")]
    [InlineData("zh-Hant", "EXVS2")]
    [InlineData("zh-Hans", "EXVS2")]
    public void Every_language_has_the_older_hook_line(string locale, string expect)
    {
        var tbl = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset("i18n." + locale + ".json")!))!;
        var line = tbl["server.patches_updated_an_older_exvs2_hook"];
        Assert.Contains(expect, line);
        Assert.False(tbl.ContainsKey("server.patches_updated_to_this_client"));
        if (locale == "en") Assert.Equal("Patches updated. An older EXVS2 hook was here; it was backed up first.", line);
        else Assert.NotEqual("Patches updated. An older EXVS2 hook was here; it was backed up first.", line);   // translated
    }
}
