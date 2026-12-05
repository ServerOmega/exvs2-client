using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] Relay needs a token; patched exe label; hook DLL status; page wiring.</summary>
public class RelayTokenAndExeLabelTests
{
    private static string Www(string f) => File.ReadAllText(Path.Combine(FindRoot(), "src", "Exvs2.CardServer", "Web", "wwwroot", f));
    private static string FindRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.CardServer"))) d = d.Parent;
        return d!.FullName;
    }

    [Theory]
    [InlineData("hub 1.2.3.4:48100 unavailable: hub rejected the relay token; answering cabs locally until it is back", "Relay not connected: hub refused token")]
    [InlineData("hub 1.2.3.4:48100 unavailable: hub could not prove it knows the token", "Relay not connected: hub refused token")]
    [InlineData("hub 1.2.3.4:48100 unavailable: ConnectionRefused; answering cabs locally until it is back", "Relay not connected: hub unreachable")]
    [InlineData("hub 1.2.3.4:48100 unavailable: timed out", "Relay not connected: hub unreachable")]
    [InlineData("hub connection closed", "Relay not connected: hub unreachable")]
    [InlineData("seat 3 taken over by the cab", null)]
    public void Hub_problem_is_sorted(string warn, string? expected) => Assert.Equal(expected, LmModule.HubProblemFrom(warn));

    [Fact]
    public void Known_patched_exe_is_recognised_by_hash_and_size()
    {
        var k = ExeFingerprints.FindPatched("vsac29_Release.exe", "85B35BCDEFC4328481A980715985E00D8BDE89EE00298C9EDEF285FE58C8B5C9", 41_198_080);
        Assert.NotNull(k);
        Assert.Contains("Pair keep searching", k!.Patches);
        Assert.Null(ExeFingerprints.FindPatched("vsac29_Release.exe", "85B35BCDEFC4328481A980715985E00D8BDE89EE00298C9EDEF285FE58C8B5C9", 41_198_081));
    }

    [Fact]
    public void Hook_dll_status_reads_last_result_and_warns_on_patched_exe()
    {
        var dir = Directory.CreateTempSubdirectory("hook").FullName;
        try
        {
            Assert.Null(ExePatchService.HookStatus(dir, "original"));
            File.WriteAllBytes(Path.Combine(dir, "XINPUT9_1_0.dll"), new byte[] { 1, 2, 3 });
            File.WriteAllText(Path.Combine(dir, "xinput-hook.log"), "start\nRESULT 1/3 patched\nother\nRESULT 3/3 patched in memory\n");
            var h = ExePatchService.HookStatus(dir, "original")!;
            Assert.True(h.Present); Assert.False(h.Known);
            Assert.Equal("RESULT 3/3 patched in memory", h.LastResult);
            Assert.Contains("only patches the original", ExePatchService.HookStatus(dir, "patched")!.Warning);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Pages_refuse_relay_without_token_and_show_help()
    {
        var js = Www("app.js");
        Assert.Contains("Relay mode needs the hub's relay token, or pick", js);   // [2026-11-20] card sign-in is the other way in
        Assert.Contains("id=\"savemsg\"", Www("settings.html"));
        Assert.Contains("Ask your hub operator for this token", Www("settings.html"));
        Assert.DoesNotContain("s-relaytoken", Www("setup.html"));   // [2026-12-03] Relay is in Settings › LM only
        Assert.Contains("lm.hubProblem", js);
        Assert.Contains("id=\"lmline\"", Www("games.html"));
        Assert.Contains("Hook DLL", js);
        // nameRow is local to the Game folders page; the retired Exe patches page must not call it
        var patches = js[js.IndexOf("pages.patches = ", StringComparison.Ordinal)..];
        var next = patches.IndexOf("\nfunction ", 10, StringComparison.Ordinal);
        if (next > 0) patches = patches[..next];
        Assert.DoesNotContain("nameRow(", patches);
        Assert.Contains("location.replace(\"/settings/hook\")", patches);
    }
}
