using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13] Hook dsg1 keys: DesyncGuard on, DesyncGuardEndMatch and DesyncGuardTest off, each with a one-line note in
/// the shipped template; testers set them in the cab ini by hand (not player switches).</summary>
public class DesyncGuardKeysTests
{
    [Fact]
    public void Desync_guard_keys_have_their_defaults_and_one_line_notes_in_the_template()
    {
        var ini = HookDllSettings.DefaultIni();
        foreach (var (key, def) in new[] { ("DesyncGuard", "1"), ("DesyncGuardEndMatch", "0"), ("DesyncGuardTest", "0") })
        {
            var row = HookDllSettings.Extra.Single(k => k.Key == key);
            Assert.Equal(def, row.Default);
            Assert.False(string.IsNullOrWhiteSpace(row.Note));
            Assert.DoesNotContain('\n', row.Note);
            Assert.DoesNotContain("roll" + "back", row.Note, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("\r\n" + key + "=" + def + "\r\n", ini);
            // [2026-12-13] DesyncGuard is on the Hook options screen (Fixes); EndMatch (untested) and Test stay off it
            Assert.Equal(key != "DesyncGuard", HookPlayerOptions.IsExcluded(key));
            Assert.Equal(key == "DesyncGuard", HookPlayerOptions.IsPlayerFacing(key));
        }
    }

    [Fact]
    public void Desync_guard_does_not_change_the_shared_netcode_profile()
    {
        Assert.False(HookDllSettings.NetcodeProfile.ContainsKey("DesyncGuard"));
        Assert.False(HookDllSettings.NetcodeProfile.ContainsKey("DesyncGuardEndMatch"));
        Assert.DoesNotContain(HookDllSettings.Defaults20261212, d => d.Key.StartsWith("DesyncGuard", StringComparison.Ordinal));
    }
}
