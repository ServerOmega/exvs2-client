using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13] More hook options on the Hook options screen: controls (FocusOnlyKeyboard, TapLatch, RawInputPump,
/// JvsFreshInput) at the top, after-match rescues and the out-of-sync warning under Fixes, netcode tuning and diagnostics in the
/// collapsed Advanced section. Forced-on, test-only and untested keys stay off the screen.</summary>
public class HookOptionsScreen20261213Tests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    static readonly (string Key, string Group, string Default)[] Added =
    {
        ("FocusOnlyKeyboard", "controls", "1"), ("TapLatch", "controls", "1"), ("RawInputPump", "controls", "1"), ("JvsFreshInput", "controls", "1"),
        ("PostResultsRescueMs", "fixes", "8000"), ("StuckResultsRescueMs", "fixes", "4000"), ("DesyncGuard", "fixes", "1"),
        ("LateFrameStart", "advanced", "1"), ("LowLatencyPresent", "advanced", "1"), ("ShortWaitRescueMs", "advanced", "auto"),
        ("MicroDupSendMs", "advanced", "1"), ("SharedInputDelay", "advanced", "0"), ("SmartDelayLossMargin", "advanced", "1"), ("UltraLowDelayRttMs", "advanced", "26"),
        ("SmartDelayLowerRttFloor", "advanced", "1"), ("SubFrameTimeSync", "advanced", "1"),
        ("PeerStallReport", "advanced", "1"), ("LatencyProbe", "advanced", "0"),
    };

    static Dictionary<string, string> Table(string locale) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{locale}.json")!))!;

    [Fact]
    public void Every_added_key_is_shown_in_its_group_with_the_template_default_and_a_one_line_label_and_hint()
    {
        var ini = HookDllSettings.DefaultIni();
        foreach (var (key, group, def) in Added)
        {
            var o = HookPlayerOptions.All.SingleOrDefault(x => x.Key == key);
            Assert.True(o is not null, key);
            Assert.Equal(group, o!.Group);
            Assert.Equal(def, o.Default);
            Assert.Equal(def, HookPlayerOptions.EffectiveDefault(key, o.Default));
            if (key == "MicroDupSendMs") Assert.Contains("\r\nMicroDupSendMs=auto\r\n", ini);   // on writes auto; the toggle default is on
            else Assert.True(ini.Contains("\r\n" + key + "=" + def + "\r\n", StringComparison.Ordinal), key + "=" + def + " in the template");
            Assert.True(ini.IndexOf("\r\n" + key + "=", StringComparison.Ordinal) < 65536, key + " within the 64 KB the hook reads");
            Assert.False(HookPlayerOptions.IsExcluded(key), key);
            Assert.DoesNotContain('\n', o.Label);
            Assert.DoesNotContain('\n', o.Note);
            Assert.True(o.Label.Length <= 60, key + " label is short");
            Assert.True(o.Note.Length <= 160, key + " hint is one line");
            Assert.DoesNotContain("roll" + "back", o.Note, StringComparison.OrdinalIgnoreCase);
            if (o.Kind == "choice")
            {
                Assert.NotNull(o.Options);
                Assert.Contains(def, o.Options!);
                Assert.Equal(o.Options!.Count, o.OptionLabels!.Count);
                foreach (var v in o.Options!) HookDllSettings.Normalize(key, v);   // every choice is a value the Client writes
            }
        }
        Assert.Empty(HookPlayerOptions.UnclassifiedKeys());
    }

    [Fact]
    public void Controls_come_first_and_tuning_and_diagnostics_sit_in_the_collapsed_advanced_section()
    {
        Assert.Equal("controls", HookPlayerOptions.Groups[0].Id);
        Assert.Equal("advanced", HookPlayerOptions.Groups[^1].Id);   // hook-options.js draws only "advanced" as a collapsed <details>
        Assert.Equal(new[] { "FocusOnlyKeyboard", "TapLatch", "RawInputPump", "JvsFreshInput" },
            HookPlayerOptions.All.Where(o => o.Group == "controls").Select(o => o.Key));
        var adv = HookPlayerOptions.All.Where(o => o.Group == "advanced").Select(o => o.Key).ToList();
        foreach (var k in new[] { "ShortWaitRescueMs", "MicroDupSendMs", "SharedInputDelay", "SmartDelayLossMargin", "UltraLowDelayRttMs", "SmartDelayLowerRttFloor", "SubFrameTimeSync", "PeerStallReport", "LatencyProbe" })
            Assert.Contains(k, adv);
        Assert.Equal("LatencyProbe", adv[^1]);
        Assert.True(HookDllSettings.NetcodeProfile.ContainsKey("SubFrameTimeSync"));   // shared: read-only on the screen while netcode is locked
        Assert.Equal(new[] { "FrameTiming" }, HookPlayerOptions.All.Where(x => x.Group == "visual").Select(x => x.Key));
    }

    [Fact]
    public void Forced_on_test_only_research_and_untested_keys_are_not_shown()
    {
        foreach (var k in new[] { "HolePunch", "Ipv6Direct", "FastRoomFail", "DynamicInputDelay", "DesyncGuardEndMatch", "DesyncGuardTest", "RelayTestBlockDirect", "RelayTestSilenceSeat" })
        {
            Assert.False(HookPlayerOptions.IsPlayerFacing(k), k);
            Assert.True(HookPlayerOptions.IsExcluded(k), k);
        }
        Assert.DoesNotContain(HookPlayerOptions.All, o => o.Key.EndsWith("Test", StringComparison.Ordinal));
        Assert.DoesNotContain(HookPlayerOptions.All, o => o.Key.StartsWith("Nr", StringComparison.Ordinal) || o.Key.StartsWith("Narrow", StringComparison.Ordinal));
        Assert.DoesNotContain(HookPlayerOptions.Groups, g => g.Id == "online");
        Assert.DoesNotContain(HookPlayerOptions.All, o => o.Locked && !HookDllSettings.NetcodeProfile.ContainsKey(o.Key));
    }

    [Fact]
    public void Focus_only_keyboard_is_in_the_template_with_its_one_line_comment()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("; FocusOnlyKeyboard: Ignore keyboard keys while the game window isn't focused", ini);
        Assert.Contains("\r\nFocusOnlyKeyboard=1\r\n", ini);
        Assert.Contains("-fok1", HookDllSettings.ShippedHookVersion);
    }

    [Fact]
    public void The_new_settings_write_to_every_cab_ini_and_read_back()
    {
        var a = Path.Combine(Path.GetTempPath(), "hookopt13-" + Guid.NewGuid().ToString("N"));
        var b = Path.Combine(Path.GetTempPath(), "hookopt13-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(a); Directory.CreateDirectory(b);
        try
        {
            foreach (var d in new[] { a, b }) File.WriteAllText(Path.Combine(d, HookDllSettings.IniName), HookDllSettings.DefaultIni(), Encoding.ASCII);
            var s = new HookDllSettings(new Run(), Path.GetTempPath()) { LockNetcode = false };   // [2026-12-14] unlocked: this test is about the one-time move and a value that is set by hand (a locked cab resets netcode keys on every start)
            var writes = new[]
            {
                ("FocusOnlyKeyboard", "0"), ("TapLatch", "0"), ("RawInputPump", "0"), ("JvsFreshInput", "0"),
                ("PostResultsRescueMs", "15000"), ("StuckResultsRescueMs", "6000"), ("DesyncGuard", "0"),
                ("LateFrameStart", "2"), ("LowLatencyPresent", "0"), ("ShortWaitRescueMs", "5"), ("MicroDupSendMs", "3"),
                ("SmartDelayLossMargin", "2"), ("UltraLowDelayRttMs", "20"), ("SmartDelayLowerRttFloor", "0"),
                ("PeerStallReport", "0"), ("LatencyProbe", "1"),
            };
            foreach (var (k, v) in writes)
                Assert.All(s.SetEverywhere(new[] { ("A", a), ("B", b) }, k, v), r => Assert.True(r.Ok, k + ": " + r.Message));
            foreach (var d in new[] { a, b })
            {
                var text = File.ReadAllText(Path.Combine(d, HookDllSettings.IniName));
                foreach (var (k, v) in writes) Assert.True(text.Contains("\r\n" + k + "=" + v + "\r\n", StringComparison.Ordinal), k + "=" + v);
                Assert.False(text.StartsWith('\uFEFF'));
                Assert.DoesNotContain("DynamicInputDelay=", text);   // the netcode lock still holds after every write
            }
            // auto comes back as auto; bad values are refused before anything is written
            s.SetEverywhere(new[] { ("A", a) }, "ShortWaitRescueMs", "Auto");
            Assert.Contains("\r\nShortWaitRescueMs=auto\r\n", File.ReadAllText(Path.Combine(a, HookDllSettings.IniName)));
            Assert.Throws<GameFolderException>(() => s.SetValue(a, "ShortWaitRescueMs", "99"));
            Assert.Throws<GameFolderException>(() => s.SetValue(a, "PostResultsRescueMs", "99999"));
            Assert.Throws<GameFolderException>(() => s.SetValue(a, "LateFrameStart", "3"));
        }
        finally { Directory.Delete(a, true); Directory.Delete(b, true); }
    }

    [Fact]
    public void Every_new_label_hint_and_choice_has_spanish_and_portuguese_text()
    {
        var en = Table("en");
        var byText = en.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);
        var texts = new List<string>();
        foreach (var (key, _, _) in Added)
        {
            var o = HookPlayerOptions.All.Single(x => x.Key == key);
            texts.Add(o.Label); texts.Add(o.Note);
            if (o.OptionLabels is not null) texts.AddRange(o.OptionLabels);
        }
        var g = HookPlayerOptions.Groups.Single(x => x.Id == "controls");
        texts.Add(g.Title); texts.Add(g.Note);
        var es = Table("es"); var pt = Table("pt");
        foreach (var t in texts.Distinct())
        {
            Assert.True(byText.TryGetValue(t, out var k), "no English table entry for: " + t);
            Assert.True(es.ContainsKey(k!) && pt.ContainsKey(k!), k);
            if (t.Any(char.IsLetter) && t != "Off" && t != "On" && !t.EndsWith(" ms", StringComparison.Ordinal))
            {
                Assert.NotEqual(t, es[k!]);
                Assert.NotEqual(t, pt[k!]);
            }
        }
    }
}
