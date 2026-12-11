using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>The old separate overlay window is gone: its ini keys are no longer offered, and the Client removes them from a cab's
/// xinput-hook.ini when it next writes the file. The in-game ping overlay keys (PingOverlay*) are never touched.</summary>
public class RetiredOverlayKeysTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "hook-retired-" + Guid.NewGuid().ToString("n"));

    public RetiredOverlayKeysTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    HookDllSettings Ship(byte[]? dll = null)
    {
        var ship = Path.Combine(_root, "ship-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(ship);
        File.WriteAllBytes(Path.Combine(ship, ExeFingerprints.HookDllName), dll ?? new byte[] { 1, 2, 3, 4 });
        return new HookDllSettings(shippedDir: ship);
    }

    string Cab(string name = "CAB")
    {
        var cab = Path.Combine(_root, name);
        Directory.CreateDirectory(cab);
        File.WriteAllBytes(Path.Combine(cab, "vsac29_Release.exe"), new byte[] { 9 });
        return cab;
    }

    const string OldIni =
        "[hook]\r\n" +
        "Enabled=1\r\n" +
        "; InputRedundancy: kept\r\n" +
        "InputRedundancy=4\r\n" +
        "; Overlay: A see-through in-game panel of peer ping, jitter, delay and stalls. Off by default.\r\n" +
        "Overlay=1\r\n" +
        "; OverlayShow: When the overlay is on, show it from the start of a battle.\r\n" +
        "OverlayShow=1\r\n" +
        "; OverlayKey: The function key used with Ctrl+Shift.\r\n" +
        "OverlayKey=F10\r\n" +
        "; OverlayPos: Corner for the overlay.\r\n" +
        "OverlayPos=tl\r\n" +
        "; PingOverlay: In-game ping overlay.\r\n" +
        "PingOverlay=1\r\n" +
        "PingOverlayKey=F9\r\n" +
        "; LivePing: kept too\r\n" +
        "LivePing=1\r\n";

    [Fact]
    public void The_old_overlay_keys_are_not_offered_anywhere()
    {
        var retired = HookDllSettings.RetiredKeys;
        Assert.Equal(new[] { "Overlay", "OverlayShow", "OverlayKey", "OverlayPos" }, retired);
        Assert.DoesNotContain(HookDllSettings.Extra, k => retired.Contains(k.Key));
        Assert.DoesNotContain(HookDllSettings.OverlayDefaults.Keys, k => retired.Contains(k));
        Assert.DoesNotContain(HookPlayerOptions.All, o => retired.Contains(o.Key) || retired.Contains(o.Parent ?? ""));
        Assert.False(HookDllSettings.IsKnownKey("Overlay"));
        var ini = HookDllSettings.DefaultIni();
        foreach (var k in retired) { Assert.DoesNotContain($"\r\n{k}=", ini); Assert.DoesNotContain($"; {k}:", ini); }
        Assert.DoesNotContain("Overlay window", ini);
        foreach (var k in HookDllSettings.Extra) Assert.DoesNotContain("Overlay window", k.Note);
        foreach (var o in HookPlayerOptions.All) { Assert.DoesNotContain("older network overlay", o.Note, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("Overlay window", o.Note); }
        Assert.Throws<GameFolderException>(() => HookDllSettings.Normalize("Overlay", "1"));
    }

    [Fact]
    public void EnsureIniKeys_removes_the_four_old_keys_with_their_comments_and_keeps_everything_else()
    {
        var installer = Ship();
        var cab = Cab();
        var path = Path.Combine(cab, HookDllSettings.IniName);
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes(OldIni));
        Assert.True(installer.EnsureIniKeys(cab));
        var bytes = File.ReadAllBytes(path);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB);   // no BOM
        var text = Encoding.ASCII.GetString(bytes);
        foreach (var k in new[] { "Overlay", "OverlayShow", "OverlayKey", "OverlayPos" })
        {
            Assert.DoesNotContain($"\r\n{k}=", text);
            Assert.DoesNotContain($"; {k}:", text);
        }
        Assert.DoesNotContain("see-through", text);
        Assert.Contains("; InputRedundancy: kept\r\nInputRedundancy=4\r\n", text);
        Assert.Contains("; PingOverlay: In-game ping overlay.\r\nPingOverlay=1\r\nPingOverlayKey=F9\r\n", text);
        Assert.Contains("; LivePing: kept too\r\nLivePing=1\r\n", text);
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));   // still all CRLF
        // the old file was renamed first
        var bak = Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        Assert.Equal(OldIni, File.ReadAllText(bak));
        // nothing left to do the second time
        Assert.False(installer.EnsureIniKeys(cab));
    }

    [Fact]
    public void An_ini_with_only_old_overlay_keys_to_drop_still_counts_as_changed()
    {
        var installer = Ship();
        var cab = Cab();
        var path = Path.Combine(cab, HookDllSettings.IniName);
        File.WriteAllText(path, HookDllSettings.DefaultIni() + "Overlay=1\r\nOverlayPos=tl\r\n");
        Assert.True(installer.EnsureIniKeys(cab));
        Assert.Equal(HookDllSettings.DefaultIni(), File.ReadAllText(path));
    }

    [Fact]
    public void Line_endings_and_a_BOM_are_kept_when_the_keys_are_removed()
    {
        var doc = IniText.Parse(Encoding.UTF8.GetBytes("\uFEFF[hook]\nEnabled=1\n; Overlay: x\nOverlay=1\nLog=1\n"));
        Assert.True(doc.RemoveWithComment("hook", "Overlay"));
        var bytes = doc.ToBytes();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        Assert.Equal("[hook]\nEnabled=1\nLog=1\n", Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
        Assert.False(doc.RemoveWithComment("hook", "Overlay"));
    }

    [Fact]
    public void RemoveWithComment_only_takes_the_keys_own_comment_and_never_a_PingOverlay_key()
    {
        var doc = IniText.Parse(Encoding.ASCII.GetBytes("[hook]\r\n; LivePing: someone else\r\nOverlay=1\r\n; PingOverlay: mine\r\nPingOverlay=1\r\n[other]\r\nOverlay=2\r\n"));
        Assert.True(doc.RemoveWithComment("hook", "Overlay"));
        Assert.Equal("[hook]\r\n; LivePing: someone else\r\n; PingOverlay: mine\r\nPingOverlay=1\r\n[other]\r\nOverlay=2\r\n", Encoding.ASCII.GetString(doc.ToBytes()));
        Assert.Equal("1", doc.Get("hook", "PingOverlay"));
        Assert.Equal("2", doc.Get("other", "Overlay"));
    }

    [Fact]
    public void SetValue_also_removes_the_old_keys_when_it_writes_the_file()
    {
        var cab = Cab();
        var s = new HookDllSettings(shippedDir: Ship().ShippedDirectory);
        var path = Path.Combine(cab, HookDllSettings.IniName);
        File.WriteAllText(path, OldIni);
        s.SetValue(cab, "PingOverlayPos", "bl");
        var text = File.ReadAllText(path);
        Assert.Contains("PingOverlayPos=bl", text);
        Assert.DoesNotContain("\r\nOverlay=", text);
        Assert.DoesNotContain("OverlayKey=F10", text.Replace("PingOverlayKey=F10", ""));
        Assert.Contains("PingOverlayKey=F9", text);
    }

    [Fact]
    public void A_kept_test_hook_keeps_its_ini_keys_and_dev_hook_override_json_is_not_involved()
    {
        var installer = Ship(new byte[] { 1, 1, 1 });
        var keep = RandomNumberGenerator.GetBytes(24);
        var cab = Cab("KEEP");
        File.WriteAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName), keep);
        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), OldIni);
        var data = Path.Combine(_root, "data");
        Directory.CreateDirectory(data);
        var overrideJson = JsonSerializer.Serialize(new[] { Convert.ToHexString(SHA256.HashData(keep)).ToLowerInvariant() });
        File.WriteAllText(Path.Combine(data, HookTrust.OverrideFileName), overrideJson);
        var res = installer.AutoInstall(cab, trust: new HookTrust(data));
        if (!DevOverrides.HonoredInThisBuild)
        {
            // [2026-12-10] a Release build ignores the file, so AutoInstall replaces the listed hook
            Assert.Equal("replaced", res.State);
            Assert.Equal(overrideJson, File.ReadAllText(Path.Combine(data, HookTrust.OverrideFileName)));
            return;
        }
        Assert.Equal("kept-test", res.State);
        var text = File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName));
        Assert.Contains("\r\nOverlay=1\r\n", text);   // a test hook may still read them
        Assert.Contains("\r\nOverlayKey=F10\r\n", text);
        Assert.Equal(overrideJson, File.ReadAllText(Path.Combine(data, HookTrust.OverrideFileName)));   // the override file is never rewritten
    }

    [Fact]
    public void Install_of_the_shipped_hook_cleans_an_existing_ini()
    {
        var installer = Ship();
        var cab = Cab();
        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), OldIni);
        var note = installer.Install(cab);
        Assert.Contains("keys were added", note);
        var text = File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName));
        Assert.DoesNotContain("\r\nOverlay=", text);
        Assert.DoesNotContain("\r\nOverlayPos=", text);
    }
}
