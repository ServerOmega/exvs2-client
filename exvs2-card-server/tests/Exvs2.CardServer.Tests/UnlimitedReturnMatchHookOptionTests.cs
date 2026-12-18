using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-17] UnlimitedReturnMatch: on by default in the shipped hook ini, shown on the Hook settings page (Play), and a player can turn it off.</summary>
public class UnlimitedReturnMatchHookOptionTests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    [Fact]
    public void Shown_in_play_on_by_default_and_classified()
    {
        var o = HookPlayerOptions.All.Single(x => x.Key == "UnlimitedReturnMatch");
        Assert.Equal("play", o.Group);
        Assert.Equal("onoff", o.Kind);
        Assert.Equal("1", o.Default);
        Assert.Equal("1", HookPlayerOptions.EffectiveDefault(o.Key, o.Default));
        Assert.False(o.Locked);
        Assert.False(HookDllSettings.IsNetcodeResetKey(o.Key));
        Assert.Contains("UnlimitedReturnMatch", HookDllSettings.NotNetcodeKeys);
        Assert.Empty(HookPlayerOptions.UnclassifiedKeys());
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nUnlimitedReturnMatch=1\r\n", ini);
        Assert.True(ini.IndexOf("\r\nUnlimitedReturnMatch=1\r\n", StringComparison.Ordinal) < 65536);
    }

    [Fact]
    public void An_older_ini_gets_the_key_on_and_a_player_off_stays_off()
    {
        var cab = Path.Combine(Path.GetTempPath(), "urm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cab);
        try
        {
            var s = new HookDllSettings(new Run(), Path.GetTempPath());
            var path = Path.Combine(cab, HookDllSettings.IniName);
            File.WriteAllText(path, "[hook]\r\nEnabled=1\r\nFreePlayNoEnd=1\r\n");
            s.EnsureIniKeys(cab);
            Assert.Contains("\r\nUnlimitedReturnMatch=1\r\n", File.ReadAllText(path));
            Assert.All(s.SetEverywhere(new[] { ("A", cab) }, "UnlimitedReturnMatch", "0"), r => Assert.True(r.Ok, r.Message));
            Assert.Contains("\r\nUnlimitedReturnMatch=0\r\n", File.ReadAllText(path));
            s.EnsureIniKeys(cab);   // next Client start: the player's off stays off
            Assert.Contains("\r\nUnlimitedReturnMatch=0\r\n", File.ReadAllText(path));
            var st = s.Read(cab).Settings.Single(x => x.Key == "UnlimitedReturnMatch");
            Assert.Equal("0", st.Value);
            s.SetEverywhere(new[] { ("A", cab) }, "UnlimitedReturnMatch", "1");
            Assert.Contains("\r\nUnlimitedReturnMatch=1\r\n", File.ReadAllText(path));
        }
        finally { Directory.Delete(cab, true); }
    }

    [Fact]
    public void Label_hint_and_play_note_are_in_every_language_table()
    {
        var o = HookPlayerOptions.All.Single(x => x.Key == "UnlimitedReturnMatch");
        var note = HookPlayerOptions.Groups.Single(g => g.Id == "play").Note;
        foreach (var loc in ClientI18n.Locales)
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!;
            var vals = t.Values.ToHashSet(StringComparer.Ordinal);
            foreach (var s in new[] { o.Label, o.Note, note })
                Assert.True(vals.Contains(s) || loc != "en", $"{loc}: missing {s}");
        }
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset("i18n.en.json")!))!;
        foreach (var k in new[] { "extra.hookopt_urm", "extra.hookopt_urm_note", "extra.hookopt_play_note" })
            foreach (var loc in ClientI18n.Locales)
            {
                var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!;
                Assert.True(t.ContainsKey(k), $"{loc}: {k}");
                if (loc != "en") Assert.NotEqual(en[k], t[k]);
            }
    }
}
