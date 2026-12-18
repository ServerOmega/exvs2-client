using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-17] PairKeepAfterPracticeError is on by default and a switch in Settings > Hook (Fixes group). It is no longer
/// forced back to 1 on every start, so a player's 0 stays 0. A missing key is still added as 1.
/// </summary>
public class PairKeepAfterPracticeErrorToggleTests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private const string Key = "PairKeepAfterPracticeError";

    [Fact]
    public void Shown_in_fixes_on_by_default_and_not_forced()
    {
        var o = HookPlayerOptions.All.Single(x => x.Key == Key);
        Assert.Equal("fixes", o.Group);
        Assert.Equal("onoff", o.Kind);
        Assert.Equal("1", o.Default);
        Assert.Equal("1", HookPlayerOptions.EffectiveDefault(o.Key, o.Default));
        Assert.False(o.Locked);
        Assert.True(HookPlayerOptions.IsPlayerFacing(Key));
        Assert.False(HookPlayerOptions.IsExcluded(Key));
        Assert.False(HookDllSettings.IsNetcodeResetKey(Key));
        Assert.False(HookDllSettings.IsAlwaysOn(Key));
        Assert.Contains(Key, HookDllSettings.NotNetcodeKeys);
        Assert.Empty(HookPlayerOptions.UnclassifiedKeys());
        Assert.Equal("1", HookDllSettings.Extra.Single(k => k.Key == Key).Default);
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\n" + Key + "=1\r\n", ini);
        Assert.DoesNotContain("always on since hook 1.3.15", ini);
        Assert.True(ini.IndexOf("\r\n" + Key + "=1\r\n", StringComparison.Ordinal) < 65536);
    }

    [Fact]
    public void A_new_ini_has_it_on()
    {
        var cab = Path.Combine(Path.GetTempPath(), "pkpe-new-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cab);
        try
        {
            var s = new HookDllSettings(new Run(), Path.GetTempPath());
            s.EnsureIniKeys(cab);
            Assert.Contains("\r\n" + Key + "=1\r\n", File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName)));
        }
        finally { Directory.Delete(cab, true); }
    }

    [Fact]
    public void An_older_ini_gets_the_key_on_and_a_player_off_stays_off_across_starts()
    {
        var cab = Path.Combine(Path.GetTempPath(), "pkpe-old-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cab);
        try
        {
            var s = new HookDllSettings(new Run(), Path.GetTempPath());
            var path = Path.Combine(cab, HookDllSettings.IniName);
            File.WriteAllText(path, "[hook]\r\nEnabled=1\r\nPairKeepContinuePair=0\r\n", Encoding.ASCII);
            s.EnsureIniKeys(cab);
            Assert.Contains("\r\n" + Key + "=1\r\n", File.ReadAllText(path));
            Assert.All(s.SetEverywhere(new[] { ("A", cab) }, Key, "0"), r => Assert.True(r.Ok, r.Message));
            Assert.Contains("\r\n" + Key + "=0\r\n", File.ReadAllText(path));
            s.EnsureIniKeys(cab);   // next Client start
            s.EnsureIniKeys(cab);   // and the one after
            s.CheckNetcodeBeforeStart(cab);   // the check before a cab starts
            var lines = File.ReadAllLines(path);
            Assert.Equal(new[] { Key + "=0" }, lines.Where(l => l.StartsWith(Key + "=", StringComparison.Ordinal)).ToArray());
            Assert.Contains("PairKeepContinuePair=0", lines);
            Assert.Equal("0", s.Read(cab).Settings.Single(x => x.Key == Key).Value);
            s.SetEverywhere(new[] { ("A", cab) }, Key, "1");
            Assert.Contains("\r\n" + Key + "=1\r\n", File.ReadAllText(path));
            Assert.Equal("1", s.Read(cab).Settings.Single(x => x.Key == Key).Value);
        }
        finally { Directory.Delete(cab, true); }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("off")]
    public void An_existing_off_in_the_ini_is_kept(string value)
    {
        var cab = Path.Combine(Path.GetTempPath(), "pkpe-off-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cab);
        try
        {
            var path = Path.Combine(cab, HookDllSettings.IniName);
            File.WriteAllText(path, "[hook]\r\nEnabled=1\r\n" + Key + "=" + value + "\r\n", Encoding.ASCII);
            var s = new HookDllSettings(new Run(), Path.GetTempPath());
            s.EnsureIniKeys(cab);
            s.EnsureIniKeys(cab);
            Assert.Contains(Key + "=" + value, File.ReadAllLines(path));
            Assert.DoesNotContain(Key + "=1", File.ReadAllLines(path));
        }
        finally { Directory.Delete(cab, true); }
    }

    [Fact]
    public void Label_and_hint_are_in_every_language_table()
    {
        var o = HookPlayerOptions.All.Single(x => x.Key == Key);
        foreach (var loc in ClientI18n.Locales)
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!;
            var vals = t.Values.ToHashSet(StringComparer.Ordinal);
            foreach (var s in new[] { o.Label, o.Note })
                Assert.True(vals.Contains(s) || loc != "en", $"{loc}: missing {s}");
        }
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset("i18n.en.json")!))!;
        Assert.Equal(o.Label, en["extra.hookopt_pkpe"]);
        Assert.Equal(o.Note, en["extra.hookopt_pkpe_note"]);
        foreach (var k in new[] { "extra.hookopt_pkpe", "extra.hookopt_pkpe_note" })
            foreach (var loc in ClientI18n.Locales)
            {
                var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!;
                Assert.True(t.ContainsKey(k), $"{loc}: {k}");
                Assert.False(string.IsNullOrWhiteSpace(t[k]), $"{loc}: {k} empty");
                if (loc != "en") Assert.NotEqual(en[k], t[k]);
            }
        Assert.Equal(7, ClientI18n.Locales.Count());
    }
}
