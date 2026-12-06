using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2LmStandin.Lm;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-05] Names went blank after a loss in free play: the hook keeps the cab playing without a card read, but the LM's leave
/// message wiped the name. The Client turns on the stand-in LM's KeepNamesOnLeave from the game folders' hook ini.
/// </summary>
public class KeepNamesAfterMatchTests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "keepnames-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

    private static (HookDllSettings S, string Cab) Folder(string? ini, bool dll = true)
    {
        var cab = Tmp(); var ship = Tmp();
        if (dll) File.WriteAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName), new byte[] { 1 });
        if (ini is not null) File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), ini);
        return (new HookDllSettings(new Run(), ship), cab);
    }

    [Theory]
    [InlineData(null, true, true)]                                                    // no ini: the DLL's defaults, all on
    [InlineData("[hook]\r\nEnabled=1\r\nFreePlayNoEnd=1\r\n", true, true)]
    [InlineData("[hook]\r\nEnabled=1\r\nFreePlayNoEnd=0\r\nFreePlayNoLimit=1\r\n", true, true)]
    [InlineData("[hook]\r\nEnabled=1\r\nFreePlayNoEnd=0\r\nFreePlayNoLimit=0\r\n", true, false)]
    [InlineData("[hook]\r\nEnabled=0\r\nFreePlayNoEnd=1\r\n", true, false)]          // the hook is switched off
    [InlineData("[hook]\r\nEnabled=1\r\nFreePlayNoEnd=1\r\n", false, false)]         // no hook DLL in the folder
    public void A_folder_keeps_playing_only_with_the_hook_on_and_a_never_ending_free_play_patch(string? ini, bool dll, bool expected)
    {
        var (s, cab) = Folder(ini, dll);
        Assert.Equal(expected, HookDllSettings.KeepsPlaying(s.Read(cab)));
    }

    [Fact]
    public void The_LM_keeps_names_when_a_play_folder_keeps_playing_and_the_operator_did_not_choose()
    {
        var keep = new LmFolderLan("10.0.0.5", "10.0.0.6", "cab1", Play: true, KeepsPlaying: true);
        var plain = new LmFolderLan("10.0.0.7", "10.0.0.8", "cab2", Play: true);
        var off = new LmFolderLan("10.0.0.9", "10.0.0.10", "cab3", Play: false, KeepsPlaying: true);   // not launched with Play

        Assert.True(LmBootSettings.KeepNamesOnLeaveFor(LmModule.WithKeepNames(null, new[] { keep })));
        Assert.True(LmBootSettings.KeepNamesOnLeaveFor(LmModule.WithKeepNames(null, new[] { plain, keep })));
        Assert.Null(LmModule.WithKeepNames(null, new[] { plain }));
        Assert.Null(LmModule.WithKeepNames(null, new[] { off }));
        Assert.Null(LmModule.WithKeepNames(null, Array.Empty<LmFolderLan>()));

        var mine = new LmBootSettings { KeepNamesOnLeave = false };                                  // an explicit operator value wins
        Assert.False(LmBootSettings.KeepNamesOnLeaveFor(LmModule.WithKeepNames(mine, new[] { keep })));

        var other = new LmBootSettings { TotalConnectionNum = 4 };                                             // the operator's other settings stay
        var merged = LmModule.WithKeepNames(other, new[] { keep })!;
        Assert.Equal(4, merged.TotalConnectionNum); Assert.True(merged.KeepNamesOnLeave);
        Assert.Null(other.KeepNamesOnLeave);                                                         // and the saved copy is not changed
    }
}
