using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] Vsync off in each cab's Graphics tab: writes only VsyncOff in that cab's own xinput-hook.ini.</summary>
public class CabGraphicsVsyncOffTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vsyncoff-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private string Cab(string name, string? hookIni)
    {
        var cab = Path.Combine(_root, name);
        Directory.CreateDirectory(cab);
        File.WriteAllText(Path.Combine(cab, "vsac29_Release.exe"), "exe");
        File.WriteAllText(Path.Combine(cab, "config.ini"), "[config]\r\nWindowed=True\r\n");
        if (hookIni is not null) File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), hookIni, new UTF8Encoding(false));
        return cab;
    }

    [Fact]
    public void Vsync_off_changes_only_that_key_in_that_cab_with_crlf_no_bom_and_undo_restores_it()
    {
        // [2026-12-08] New hook inis have VsyncOff=1; start both cabs from VsyncOff=0 to test turning it on.
        var iniA = HookDllSettings.DefaultIni().Replace("\r\nVsyncOff=1\r\n", "\r\nVsyncOff=0\r\n").Replace("\r\n", "\n");   // an LF ini, as a Linux editor may leave it
        Assert.Contains("\nVsyncOff=0\n", iniA);
        var a = Cab("CAB1", iniA);
        var iniB = HookDllSettings.DefaultIni().Replace("\r\nVsyncOff=1\r\n", "\r\nVsyncOff=0\r\n");
        var b = Cab("CAB2", iniB);
        var g = new GameFolderService(Path.Combine(_root, "data"));
        g.Add(a, "CAB1");
        g.Add(b, "CAB2");

        Assert.False(g.State("CAB1").VsyncOff);
        var p = g.Preview("CAB1", new GameFolderEdit { VsyncOff = true });
        var row = Assert.Single(p.Rows);
        Assert.Equal("xinput-hook.ini", row.File);
        Assert.Contains("VsyncOff", row.Setting);
        Assert.Contains("(on)", row.After);
        var r = g.Apply(p.Id);
        Assert.True(r.Ok, r.Message);

        var bytes = File.ReadAllBytes(Path.Combine(a, HookDllSettings.IniName));
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        var after = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("\n", after.Replace("\r\n", ""));
        var beforeLines = iniA.Replace("\r\n", "\n").Split('\n');
        var afterLines = after.Replace("\r\n", "\n").Split('\n');
        var diff = beforeLines.Zip(afterLines).Where(x => x.First != x.Second).ToList();
        Assert.Single(diff);
        Assert.StartsWith("VsyncOff=", diff[0].Second);
        Assert.EndsWith("=1", diff[0].Second);
        Assert.Equal(iniB, File.ReadAllText(Path.Combine(b, HookDllSettings.IniName)));   // the other cab is untouched
        Assert.True(g.State("CAB1").VsyncOff);

        var undo = g.Undo("CAB1");
        Assert.True(undo.Ok, undo.Message);
        Assert.False(g.State("CAB1").VsyncOff);
    }

    [Fact]
    public void A_cab_without_a_hook_ini_gets_a_plain_note_and_no_write()
    {
        var a = Cab("NOHOOK", null);
        var g = new GameFolderService(Path.Combine(_root, "data"));
        g.Add(a, "NOHOOK");
        var p = g.Preview("NOHOOK", new GameFolderEdit { VsyncOff = true });
        Assert.Empty(p.Rows);
        Assert.Contains(p.Notes, n => n.Contains("xinput-hook.ini not found"));
        Assert.False(File.Exists(Path.Combine(a, HookDllSettings.IniName)));
    }

    [Fact]
    public void Vsync_off_is_not_in_hook_settings_and_is_classified()
    {
        Assert.True(HookDllSettings.IsKnownKey("VsyncOff"));
        Assert.False(HookPlayerOptions.IsPlayerFacing("VsyncOff"));
        Assert.True(HookPlayerOptions.IsExcluded("VsyncOff"));
        Assert.Empty(HookPlayerOptions.UnclassifiedKeys());
    }
}
