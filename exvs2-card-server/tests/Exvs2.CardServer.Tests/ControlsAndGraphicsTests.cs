using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Input;

namespace Exvs2.CardServer.Tests;

public class PadLogicTests
{
    private static readonly PadDevice X0 = new("x0", "XInput pad 1 (Xbox-style)", "xinput", 0, 10, 6, true);
    private static readonly PadDevice D1 = new("d1", "Razer Panthera", "directinput", 1, 14, 4, true);

    [Fact]
    public void Assign_XInputUsesSlotAndNativeMode_DirectInputUsesJoystickId()
    {
        Assert.Equal(("xinput-native", "0", X0.Name), PadLogic.Assign(X0));
        Assert.Equal(("", "1", "Razer Panthera"), PadLogic.Assign(D1));
    }

    [Fact]
    public void Match_TellsXInputSlotsFromDirectInputIds()
    {
        var pads = new[] { X0, D1 };
        Assert.Equal("x0", PadLogic.Match(pads, "xinput-native", "0")?.Key);
        Assert.Null(PadLogic.Match(pads, "", "0"));                  // DirectInput 0 isn't plugged in
        Assert.Equal("d1", PadLogic.Match(pads, "directinput", "1")?.Key);
        Assert.Null(PadLogic.Match(pads, "", "16"));
        Assert.Null(PadLogic.Match(pads, "", ""));
    }

    [Fact]
    public void Conflicts_FindSharedPads_AcrossCabs_AndAllDevices()
    {
        PadLogic.SectionUse U(string f, string l, string? m, string? d, bool on = true) => new(f, l == "P1" ? "controller" : "controller-1", l, on, m, d);
        Assert.Empty(PadLogic.Conflicts(new[] { U("V29", "P1", "", "1"), U("V29_P2", "P1", "", "2"), U("V29", "P2", "xinput-native", "1") }));
        var c = PadLogic.Conflicts(new[] { U("V29", "P1", "", "1"), U("V29_P2", "P1", "directinput", "1") });
        Assert.Single(c); Assert.Contains("V29 P1 and V29_P2 P1", c[0]);
        // [2026-12-10 two cabs] Blank / 16 with no name and no path reads no pad, so it shares nothing.
        Assert.Empty(PadLogic.Conflicts(new[] { U("V29", "P1", "", "16"), U("V29_P2", "P1", "", "3") }));
        Assert.Empty(PadLogic.Conflicts(new[] { U("V29", "P1", "", null), U("V29_P2", "P1", "", "3") }));
        // The same slot on two XInput sections is not a shared pad (the game ignores the number in XInput mode); the
        // two-cab XInput warning is shown instead.
        var xi = PadLogic.Conflicts(new[] { U("V29", "P1", "xinput-native", "0"), U("V29_P2", "P1", "xinput-native", "0") });
        Assert.Single(xi); Assert.Equal(PadLogic.XInputTwoCabs, xi[0]);
        Assert.Empty(PadLogic.Conflicts(new[] { U("V29", "P1", "xinput-native", "0"), U("V29", "P2", "xinput-native", "1") }));
        // A name reads every pad with that name.
        Assert.Single(PadLogic.Conflicts(new[] { U("V29", "P1", "", "16") with { Name = "Pad X" }, U("V29_P2", "P1", "", "16") with { Name = "pad x" } }));
        Assert.Single(PadLogic.Conflicts(new[] { U("V29", "P1", "", "16") with { Name = "Pad X" }, U("V29_P2", "P1", "", "3") }));
        Assert.Empty(PadLogic.Conflicts(new[] { U("V29", "P1", "", "16") with { Name = "Pad X" }, U("V29_P2", "P1", "", "16") }));
        Assert.Empty(PadLogic.Conflicts(new[] { U("V29", "P1", "", "16"), U("V29_P2", "P1", "", "3", on: false) }));
    }

    [Fact]
    public void Advice_FlagsAllDevices_MissingPad_AndRenamedPad()
    {
        var pads = new[] { X0, D1 };
        Assert.Contains(PadLogic.Advice(pads, "", "16", null, true), a => a.Contains("gets no pad"));
        Assert.Contains(PadLogic.Advice(pads, "", "", null, true), a => a.Contains("gets no pad"));
        Assert.DoesNotContain(PadLogic.Advice(pads, "", "16", "Razer Panthera", true), a => a.Contains("gets no pad"));
        Assert.DoesNotContain(PadLogic.Advice(pads, "xinput-native", "16", null, true), a => a.Contains("gets no pad"));
        Assert.Contains(PadLogic.Advice(pads, "", "5", null, true), a => a.Contains("No DirectInput joystick 5"));
        Assert.Contains(PadLogic.Advice(pads, "", "1", "Hori RAP", true), a => a.Contains("renumber"));
        Assert.Empty(PadLogic.Advice(pads, "", "1", "Razer Panthera", true));
        Assert.Empty(PadLogic.Advice(pads, "", "16", null, false));
    }

    [Fact]
    public void Decoding_Buttons_Dpad_Pov_Axes()
    {
        Assert.Equal(new[] { 1, 6, 8 }, PadLogic.XInputButtons(0x1000 | 0x0200 | 0x0010));
        Assert.Equal("Up-Left", PadLogic.XInputDpad(0x1 | 0x4));
        Assert.Equal("", PadLogic.XInputDpad(0x1 | 0x2));
        Assert.Equal(new[] { 1, 3, 32 }, PadLogic.Bits(0x80000005));
        Assert.Equal("", PadLogic.Pov(0xFFFF));
        Assert.Equal("Up", PadLogic.Pov(0));
        Assert.Equal("Right", PadLogic.Pov(9000));
        Assert.Equal("Down-Left", PadLogic.Pov(22500));
        Assert.Equal(-1, PadLogic.Stick(short.MinValue));
        Assert.Equal(1, PadLogic.Trigger(255));
        Assert.Equal(0, PadLogic.Range(32767, 0, 65534), 2);
    }

    [Fact]
    public void FirstNewPress_IgnoresHeldButtons()
    {
        var empty = new Dictionary<string, double>();
        var before = new[] { new PadState("d1", new[] { 3 }, empty, "") };
        Assert.Null(PadLogic.FirstNewPress(before, new[] { new PadState("d1", new[] { 3 }, empty, "") }));
        Assert.Equal(("d1", 5), PadLogic.FirstNewPress(before, new[] { new PadState("d1", new[] { 3, 5 }, empty, "") }));
        Assert.Equal(("x0", 1), PadLogic.FirstNewPress(before, new[] { new PadState("d1", new[] { 3 }, empty, ""), new PadState("x0", new[] { 1 }, empty, "") }));
    }
}

public class IpCheckTests
{
    private static readonly string[] Local = { "192.168.1.10", "192.168.1.11", "127.0.0.1" };

    [Fact]
    public void GoodSetup_IsOk_AndMessagesHaveNoAddresses()
    {
        var r = IpCheck.Check("192.168.1.10", "192.168.1.11", Local, "192.168.1.11", true, new[] { "192.168.1.12" });
        Assert.Equal("ok", Assert.Single(r).Level);
        var bad = IpCheck.Check("192.168.1.10", "192.168.1.10", Local, "192.168.1.11", true, new[] { "192.168.1.10" });
        Assert.All(bad, x => Assert.DoesNotContain("192.168", x.Text));
    }

    [Fact]
    public void FlagsSameIp_NotOnThisPc_LmMismatch_AndSharedCabIp()
    {
        Assert.Contains(IpCheck.Check("192.168.1.10", "192.168.1.10", Local, null, false, Array.Empty<string>()), x => x.Level == "bad" && x.Text.Contains("21-01"));
        Assert.Contains(IpCheck.Check("10.0.0.5", "192.168.1.11", Local, null, false, Array.Empty<string>()), x => x.Text.Contains("isn't an address of this PC"));
        Assert.Contains(IpCheck.Check("192.168.1.10", "192.168.1.20", Local, "192.168.1.11", true, Array.Empty<string>()), x => x.Text.Contains("differs from the address the built-in LM is using"));
        Assert.Contains(IpCheck.Check("192.168.1.10", "192.168.1.11", Local, null, false, new[] { "192.168.1.10" }), x => x.Text.Contains("same cab (PCB) IP"));
    }
}

public class GraphicsAndSnowTests
{
    private static (string Dir, GameFolderService Svc, string Name) Make(bool snow = true)
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2gx-" + Guid.NewGuid().ToString("n")[..10]);
        var game = Path.Combine(root, "EXVS2IB");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, "vsac29_Release.exe"), Array.Empty<byte>());
        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\r\nserial=AbC9\r\nIpAddress=192.168.0.10\r\nServer=127.0.0.1:28080\r\nWindowed=False\r\n[display]\r\nResolution=720p\r\nFramerateLimit=True\r\n");
        File.WriteAllText(Path.Combine(game, "lmnfig.ini"), "[config]\r\nIpAddress=192.168.0.11\r\nServer=127.0.0.1:28080\r\nWindowed=True\r\nBorderlessWindow=False\r\n[display]\r\nResolution=480p\r\nFramerateLimit=True\r\n");
        if (snow) File.WriteAllText(Path.Combine(game, "SnowLauncher.ini"), "[Game_Config]\r\nServer=127.0.0.1:28080\r\nPCB_IpAddress=192.168.0.10\r\nLM_IpAddress=192.168.0.11\r\nSerial=AbC9\r\nFramerateLimit=True\r\nOpeningScreenSkip=0\r\nPCB_Resolution=3\r\n");
        var svc = new GameFolderService(Path.Combine(root, "data"), new ExactRunningNone(), new Exvs2.CardServer.Local.Logging.LogFeed());
        return (game, svc, svc.Add(game, "Cab").Name);
    }

    private sealed class ExactRunningNone : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    [Fact]
    public void LmDisplay_AndOpeningSkip_AreWrittenToTheirOwnFiles()
    {
        var (dir, svc, name) = Make();
        var st = svc.State(name);
        Assert.Equal("480p", st.LmResolution); Assert.Equal("True", st.LmWindowed);
        var p = svc.Preview(name, new GameFolderEdit { LmResolution = "1080p", LmBorderlessWindow = true, OpeningScreenSkip = "skipbrand", LmOpeningScreenSkip = "SkipAll" });
        Assert.Contains(p.Rows, r => r.File == "lmnfig.ini" && r.Setting == "[display] Resolution" && r.After == "1080p");
        Assert.Contains(p.Rows, r => r.File == "config.ini" && r.Setting == "[config] OpeningScreenSkip" && r.After == "SkipBrand");
        Assert.True(svc.Apply(p.Id).Ok);
        Assert.Contains("BorderlessWindow=True", File.ReadAllText(Path.Combine(dir, "lmnfig.ini")));
        Assert.Contains("Resolution=720p", File.ReadAllText(Path.Combine(dir, "config.ini")));    // cab untouched
        Assert.Throws<GameFolderException>(() => svc.Preview(name, new GameFolderEdit { OpeningScreenSkip = "Nope" }));
    }

    [Fact]
    public void EightK_WithoutBorderless_GetsANote()
    {
        var (_, svc, name) = Make();
        Assert.Contains(svc.Preview(name, new GameFolderEdit { Resolution = "8k" }).Notes, n => n.Contains("8k on the cab"));
        Assert.DoesNotContain(svc.Preview(name, new GameFolderEdit { Resolution = "8k", Windowed = true, BorderlessWindow = true }).Notes, n => n.Contains("8k on the cab"));
    }

    [Fact]
    public void SnowLauncher_SyncsOnlyExistingKeys_HidesSerial_AndUndoes()
    {
        var (dir, svc, name) = Make();
        var snowPath = Path.Combine(dir, "SnowLauncher.ini");
        var before = File.ReadAllText(snowPath);
        var p = svc.Preview(name, new GameFolderEdit { PcbIp = "192.168.0.20", RandomizeSerial = true, OpeningScreenSkip = "SkipAll", Server = "10.0.0.2:28080" });
        Assert.Contains(p.Rows, r => r.File == "SnowLauncher.ini" && r.Setting == "[Game_Config] PCB_IpAddress" && r.After == "192.168.0.20");
        Assert.Contains(p.Rows, r => r.File == "SnowLauncher.ini" && r.Setting == "[Game_Config] OpeningScreenSkip" && r.After == "3");
        var serialRow = Assert.Single(p.Rows, r => r.File == "SnowLauncher.ini" && r.Setting == "[Game_Config] Serial");
        Assert.DoesNotContain("AbC9", serialRow.Before + serialRow.After);
        Assert.DoesNotContain(p.Rows, r => r.Setting.Contains("LM_IpAddress"));      // LM IP not changed
        Assert.True(svc.Apply(p.Id).Ok);
        var cfgSerial = IniText.Parse(File.ReadAllBytes(Path.Combine(dir, "config.ini"))).Get("config", "serial");
        var snow = IniText.Parse(File.ReadAllBytes(snowPath));
        Assert.Equal(cfgSerial, snow.Get("Game_Config", "Serial"));
        Assert.NotEqual("AbC9", cfgSerial);
        Assert.Equal("3", snow.Get("Game_Config", "PCB_Resolution"));                // index left alone
        Assert.Empty(svc.State(name).SnowOutOfSync);
        Assert.True(svc.Undo(name).Ok);
        Assert.Equal(before, File.ReadAllText(snowPath));
    }

    [Fact]
    public void SnowLauncher_CanBeLeftAlone_AndDriftIsReportedByName()
    {
        var (dir, svc, name) = Make();
        var p = svc.Preview(name, new GameFolderEdit { PcbIp = "192.168.0.20", AlsoSnowLauncher = false });
        Assert.DoesNotContain(p.Rows, r => r.File == "SnowLauncher.ini");
        Assert.True(svc.Apply(p.Id).Ok);
        Assert.Equal(new[] { "PCB_IpAddress" }, svc.State(name).SnowOutOfSync);
    }
}

public class PadsRouteTests
{
    private sealed class FakePads : IPadSource
    {
        public bool Available => true;
        public int Calls;
        public IReadOnlyList<PadDevice> List() => new[] { new PadDevice("d0", "Hori RAP", "directinput", 0, 12, 2, true) };
        public IReadOnlyList<PadState> States() => new[] { new PadState("d0", Interlocked.Increment(ref Calls) > 3 ? new[] { 4 } : Array.Empty<int>(), new Dictionary<string, double> { ["X"] = 0 }, "") };
    }

    [Fact]
    public async Task Pads_List_State_AndServerCapture()
    {
        var c = await TestClient.Start();
        await using var _ = c;
        c.Rt.Pads = new FakePads();
        var game = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        await c.Post("api/op/games/add", new { path = game, name = "V29" });
        var l = await c.Get("api/op/pads");
        Assert.True(l["available"]!.GetValue<bool>());
        Assert.Equal("", l["pads"]![0]!["assign"]!["mode"]!.GetValue<string>());
        Assert.Equal("0", l["pads"]![0]!["assign"]!["deviceId"]!.GetValue<string>());
        Assert.NotNull(l["conflicts"]);
        var s = await c.Get("api/op/pads/state");
        Assert.Equal("d0", s["pads"]![0]!["key"]!.GetValue<string>());
        var cap = await c.Post("api/op/pads/capture", new { });
        Assert.True(cap["ok"]!.GetValue<bool>());
        Assert.Equal(4, cap["button"]!.GetValue<int>());
        using var raw = new HttpClient { BaseAddress = c.Http.BaseAddress };
        Assert.False((await raw.PostAsync("api/op/pads/capture", new StringContent("{}", Encoding.UTF8, "application/json"))).IsSuccessStatusCode);
    }
}
/// <summary>Item 20 (2026-11-19): lmnfig.ini's IP is the real LM's own setting; checked only in real/another-LM mode.</summary>
public class RealLmIpTests
{
    private static readonly string[] Local = { "192.168.1.69", "192.168.1.70" };

    [Fact]
    public void Built_in_LM_mode_ignores_lmnfig_ip_and_snowlauncher_lm_ip()
    {
        var r = IpCheck.Check("192.168.1.70", "192.168.1.245", Local, "192.168.1.69", true, Array.Empty<string>(), realLm: false, snowLmIp: "192.168.1.69");
        Assert.DoesNotContain(r, x => x.Text.Contains("LM IP") || x.Text.Contains("real LM") || x.Text.Contains("different address"));
        Assert.Equal("ok", Assert.Single(r).Level);
        // even an empty or bad lmnfig value isn't a problem then
        Assert.Equal("ok", Assert.Single(IpCheck.Check("192.168.1.70", "", Local, "192.168.1.69", true, Array.Empty<string>(), false, null)).Level);
    }

    [Fact]
    public void Real_LM_mode_checks_lmnfig_and_the_snowlauncher_difference()
    {
        var r = IpCheck.Check("192.168.1.70", "192.168.1.245", Local, null, false, Array.Empty<string>(), realLm: true, snowLmIp: "192.168.1.69");
        Assert.Contains(r, x => x.Level == "warn" && x.Text.Contains("SnowLauncher.ini's LM_IpAddress differs"));
        Assert.Contains(r, x => x.Level == "info" && x.Text.Contains("real LM IP isn't an address of this PC"));
        Assert.DoesNotContain(r, x => x.Text.Contains("192.168"));                     // messages never carry addresses
        Assert.Contains(IpCheck.Check("192.168.1.70", "192.168.1.70", Local, null, false, Array.Empty<string>(), true, null), x => x.Level == "bad" && x.Text.Contains("21-01"));
    }

    [Fact(Skip = "Replaced by CabsFaceliftTests: pins the cab table, hint copy and tabs the 2026-12-13 Cabs facelift replaced")]
    public async Task Games_api_and_page_follow_the_LM_mode()
    {
        await using var c = await TestClient.Start();
        var dir = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        File.WriteAllText(Path.Combine(dir, "lmnfig.ini"), "[config]\r\nIpAddress=192.168.1.245\r\n");
        File.WriteAllText(Path.Combine(dir, "SnowLauncher.ini"), "[Game_Config]\r\nLM_IpAddress=192.168.1.69\r\n");
        c.Rt.Games.Add(dir, "V29");
        var mode0 = c.Rt.Settings.Lm.Mode;
        c.Rt.Settings.Lm.Mode = Exvs2.CardServer.Local.Lm.LmMode.Local;                  // built-in LM chosen (only the setting is read)
        c.Rt.Parity.Settings.ExternalLm = false;
        var builtIn = System.Text.Json.Nodes.JsonNode.Parse(await c.Http.GetStringAsync("api/op/games"))!;
        Assert.False(builtIn["realLm"]!.GetValue<bool>());
        Assert.DoesNotContain("LM_IpAddress", builtIn["folders"]![0]!["snowOutOfSync"]!.ToJsonString());
        Assert.DoesNotContain("real LM", builtIn["ipChecks"]!.ToJsonString());
        c.Rt.Parity.Settings.ExternalLm = true;                                           // "another LM or relay is already running"
        var real = System.Text.Json.Nodes.JsonNode.Parse(await c.Http.GetStringAsync("api/op/games"))!;
        Assert.True(real["realLm"]!.GetValue<bool>());
        Assert.Contains("LM_IpAddress", real["folders"]![0]!["snowOutOfSync"]!.ToJsonString());
        Assert.Contains("LM_IpAddress differs from the real LM IP", real["ipChecks"]!.ToJsonString());
        c.Rt.Parity.Settings.ExternalLm = false;
        c.Rt.Settings.Lm.Mode = Exvs2.CardServer.Local.Lm.LmMode.Off;                    // built-in LM off = real LM
        Assert.True(System.Text.Json.Nodes.JsonNode.Parse(await c.Http.GetStringAsync("api/op/games"))!["realLm"]!.GetValue<bool>());
        c.Rt.Settings.Lm.Mode = mode0;
        var js = await c.Http.GetStringAsync("app.js");
        Assert.Contains("Real LM IP (lmnfig.ini, only used when you run the real LM)", js);
        Assert.DoesNotContain("el(\"label\", {}, \"LM IP\", lmip)", js);
        Assert.Contains("Change ${f.battleModeNotOnline} battle mode setting(s) to online (0)", js);
        Assert.Contains("const bm = el(\"input\", { type: \"checkbox\" })", js);
    }
}
