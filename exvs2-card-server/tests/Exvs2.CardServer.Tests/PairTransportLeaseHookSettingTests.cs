using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-15] PairTransportLease on the Hook settings screen: an on/off switch that keeps a paired team's connection
/// while they search again after practice. On by default, including when the key is missing. It is not a netcode key,
/// so the reset on every launch leaves a player's off alone.
/// </summary>
public class PairTransportLeaseHookSettingTests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    [Fact]
    public void It_shows_under_Fixes_on_by_default_and_a_missing_key_means_on()
    {
        var o = HookPlayerOptions.All.Single(x => x.Key == "PairTransportLease");
        Assert.Equal("fixes", o.Group);
        Assert.Equal("onoff", o.Kind);
        Assert.Equal("1", o.Default);
        Assert.Equal("1", HookPlayerOptions.EffectiveDefault(o.Key, o.Default));
        Assert.Equal("Keep the pair connected after practice", o.Label);
        Assert.Contains("paired team's connection", o.Note);
        Assert.Contains("search again after practice", o.Note);
        Assert.Contains("On by default", o.Note);
        Assert.True(o.Label.Length <= 60, o.Label);
        Assert.True(o.Note.Length <= 160, o.Note);
        Assert.DoesNotContain("roll" + "back", o.Note, StringComparison.OrdinalIgnoreCase);
        Assert.False(HookPlayerOptions.IsExcluded(o.Key));
        Assert.True(HookPlayerOptions.IsPlayerFacing(o.Key));
        Assert.False(o.Locked);
        Assert.False(HookDllSettings.IsNetcodeResetKey(o.Key));
        Assert.False(HookDllSettings.IsNetcodeLocked(o.Key));
        Assert.Contains(o.Key, HookDllSettings.NotNetcodeKeys);
        Assert.DoesNotContain(HookDllSettings.NetcodeKeys, k => k == o.Key);
        Assert.DoesNotContain(HookDllSettings.NetcodeResetDefaults, d => d.Key == o.Key);

        var dll = HookDllSettings.Extra.Single(k => k.Key == "PairTransportLease");
        Assert.Equal("1", dll.Default);
        Assert.Equal("onoff", dll.Kind);
        Assert.Contains("missing key means on", dll.Note);

        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nPairTransportLease=1\r\n", ini);
        Assert.Contains("; PairTransportLease: Keeps a paired team's connection", ini);
        Assert.True(ini.IndexOf("\r\nPairTransportLease=", StringComparison.Ordinal) < 65536);

        var cab = Path.Combine(Path.GetTempPath(), "ptl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cab);
        try
        {
            var s = new HookDllSettings(new Run(), Path.GetTempPath());
            File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), "[hook]\r\nEnabled=1\r\n", Encoding.ASCII);
            Assert.Equal("1", s.Read(cab).Settings.Single(x => x.Key == "PairTransportLease").Value);

            s.EnsureIniKeys(cab);
            Assert.Contains("\r\nPairTransportLease=1\r\n", File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName)));
            Assert.DoesNotContain(s.LastNetcodeReset, line => line.Contains("PairTransportLease", StringComparison.Ordinal));

            s.Set(cab, "PairTransportLease", false);
            Assert.Equal("0", s.Read(cab).Settings.Single(x => x.Key == "PairTransportLease").Value);
            s.EnsureIniKeys(cab);
            Assert.Equal("0", s.Read(cab).Settings.Single(x => x.Key == "PairTransportLease").Value);
            Assert.Empty(s.LastNetcodeReset);
        }
        finally { Directory.Delete(cab, true); }
    }

    [Fact]
    public void The_label_and_hint_are_in_every_language()
    {
        var en = Table("en");
        var o = HookPlayerOptions.All.Single(x => x.Key == "PairTransportLease");
        Assert.Equal(o.Label, en["extra.hookopt_ptl"]);
        Assert.Equal(o.Note, en["extra.hookopt_ptl_note"]);
        foreach (var loc in new[] { "ja", "ko", "zh-Hans", "zh-Hant", "es", "pt" })
        {
            var t = Table(loc);
            Assert.NotEqual(en["extra.hookopt_ptl"], t["extra.hookopt_ptl"]);
            Assert.NotEqual(en["extra.hookopt_ptl_note"], t["extra.hookopt_ptl_note"]);
            Assert.False(string.IsNullOrWhiteSpace(t["extra.hookopt_ptl"]));
            Assert.False(string.IsNullOrWhiteSpace(t["extra.hookopt_ptl_note"]));
        }
    }

    static Dictionary<string, string> Table(string locale) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{locale}.json")!))!;
}
