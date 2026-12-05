using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Input;

namespace Exvs2.CardServer.Tests;

/// <summary>2026-11-19: the pad list must match Windows Game Controllers (joy.cpl): same devices, same names, one row
/// per physical pad. All Windows data here is mocked (registry, WinMM, HID); no real device names are built in.</summary>
public class PadEnumerateTests
{
    private const string Generic = "Microsoft PC-joystick driver";

    internal sealed class FakeSys : IPadSystem
    {
        public bool Available { get; init; } = true;
        public List<int> Slots { get; } = new();
        public List<JoyInfo> Joys { get; } = new();
        public Dictionary<int, string> JoyKeys { get; } = new();        // MediaResources JoystickNOEMName
        public Dictionary<string, string> Oem { get; } = new();         // PrivateProperties\Joystick\OEM\<key>\OEMName
        public List<HidInfo> Hid { get; } = new();
        public IReadOnlyList<int> XInputSlots() => Slots;
        public IReadOnlyList<JoyInfo> Joysticks() => Joys;
        public string? JoystickOemKey(int id) => JoyKeys.GetValueOrDefault(id);
        public string? OemName(string key) => Oem.GetValueOrDefault(key);
        public IReadOnlyList<HidInfo> HidDevices() => Hid;
    }

    // The user's PC on 2026-11-19 (names made up here, same shape): an Xbox-style pad (XInput + DirectInput 0) and a
    // DirectInput-only arcade stick (DirectInput 1) that WinMM calls by the generic driver name.
    internal static FakeSys UsersPc()
    {
        var s = new FakeSys();
        s.Slots.Add(0);
        s.Joys.Add(new JoyInfo(0, Generic, 1, 2, 10, 5, true));
        s.Joys.Add(new JoyInfo(1, Generic, 1, 2, 14, 4, true));
        s.JoyKeys[0] = "VID_1111&PID_0001"; s.JoyKeys[1] = "VID_2222&PID_0002";
        s.Oem["VID_1111&PID_0001"] = "Test Pad (XBOX 360 For Windows)";
        s.Oem["VID_2222&PID_0002"] = "Test Arcade Stick";
        s.Hid.Add(new HidInfo(0x1111, 0x0001, "Test Pad HID", XInput: true));
        s.Hid.Add(new HidInfo(0x2222, 0x0002, "Test Stick HID", XInput: false));
        return s;
    }

    [Fact]
    public void DirectInput_only_pad_gets_its_OEMName_not_the_generic_driver_name()
    {
        var pads = PadLogic.Enumerate(UsersPc());
        var stick = Assert.Single(pads, p => p.Api == "directinput");
        Assert.Equal("Test Arcade Stick", stick.Name);
        Assert.Equal(Generic, stick.RawName);
        Assert.Equal("d1", stick.Key);
        Assert.Equal(1, stick.DiId); Assert.Null(stick.XSlot);
        Assert.DoesNotContain(pads, p => p.Name == Generic);
        Assert.Equal(("", "1", "Test Arcade Stick"), PadLogic.Assign(stick));
    }

    [Fact]
    public void XInput_pad_is_one_row_with_its_slot_and_DirectInput_number_and_both_modes()
    {
        var pads = PadLogic.Enumerate(UsersPc());
        Assert.Equal(2, pads.Count);                                   // not 3: the Xbox pad isn't listed twice
        var x = Assert.Single(pads, p => p.Api == "xinput");
        Assert.Equal("Test Pad (XBOX 360 For Windows)", x.Name);
        Assert.Equal(0, x.XSlot); Assert.Equal(0, x.DiId);
        Assert.Equal(new[] { "x0", "d0" }, x.StateKeys);
        Assert.Equal(("xinput-native", "0", x.Name), PadLogic.Assign(x, "xinput"));
        Assert.Equal(("", "0", x.Name), PadLogic.Assign(x, "directinput"));
        Assert.Same(x, PadLogic.Match(pads, "xinput-native", "0"));
        Assert.Same(x, PadLogic.Match(pads, "", "0"));                // a DirectInput section on joystick 0 is the same pad
        Assert.Equal("d1", PadLogic.Match(pads, "directinput", "1")?.Key);
    }

    [Fact]
    public void Two_identical_pads_both_show_with_the_same_Windows_name_and_their_own_numbers()
    {
        var s = new FakeSys();
        s.Joys.Add(new JoyInfo(0, Generic, 1, 2, 12, 2, true));
        s.Joys.Add(new JoyInfo(1, Generic, 1, 2, 12, 2, true));
        s.JoyKeys[0] = s.JoyKeys[1] = "VID_3333&PID_0003";
        s.Oem["VID_3333&PID_0003"] = "Same Stick";
        var pads = PadLogic.Enumerate(s);
        Assert.Equal(new[] { "d0", "d1" }, pads.Select(p => p.Key));
        Assert.All(pads, p => Assert.Equal("Same Stick", p.Name));
        Assert.Equal(new[] { 0, 1 }, pads.Select(p => p.DiId!.Value));
    }

    [Fact]
    public void Two_identical_XInput_pads_pair_with_slots_in_order()
    {
        var s = new FakeSys();
        s.Slots.AddRange(new[] { 0, 1 });
        s.Joys.Add(new JoyInfo(0, Generic, 1, 2, 10, 5, true));
        s.Joys.Add(new JoyInfo(1, Generic, 1, 2, 10, 5, true));
        s.JoyKeys[0] = s.JoyKeys[1] = "VID_4444&PID_0004";
        s.Hid.Add(new HidInfo(0x4444, 4, "Pad X", true)); s.Hid.Add(new HidInfo(0x4444, 4, "Pad X", true));
        var pads = PadLogic.Enumerate(s);
        Assert.Equal(2, pads.Count);
        Assert.Equal(new[] { (0, 0), (1, 1) }, pads.Select(p => (p.XSlot!.Value, p.DiId!.Value)));
        Assert.All(pads, p => Assert.Equal("Pad X", p.Name));          // no OEMName: the HID product string
    }

    [Fact]
    public void Names_fall_back_OEMName_then_DirectInput_name_then_HID_product_then_WinMM()
    {
        var s = new FakeSys();
        s.Joys.Add(new JoyInfo(0, "Vendor Stick DI", 1, 2, 8, 2, false));   // real DirectInput name, no OEMName
        s.Joys.Add(new JoyInfo(1, Generic, 1, 2, 8, 2, false));             // generic: HID product
        s.Joys.Add(new JoyInfo(2, Generic, 1, 2, 8, 2, false));             // nothing better known
        s.JoyKeys[0] = "VID_5555&PID_0005"; s.JoyKeys[1] = "VID_6666&PID_0006";
        s.Oem["VID_5555&PID_0005"] = "";                                    // blank OEMName is ignored (as joy.cpl does)
        s.Hid.Add(new HidInfo(0x6666, 6, "Product From HID", false));
        var pads = PadLogic.Enumerate(s);
        Assert.Equal(new[] { "Vendor Stick DI", "Product From HID", Generic }, pads.Select(p => p.Name));
    }

    [Fact]
    public void An_XInput_slot_WinMM_doesnt_list_still_shows_with_its_HID_name()
    {
        var s = new FakeSys();
        s.Slots.Add(2);
        s.Hid.Add(new HidInfo(0x7777, 7, "Wireless Pad", true));
        var p = Assert.Single(PadLogic.Enumerate(s));
        Assert.Equal(("x2", "Wireless Pad", 2), (p.Key, p.Name, p.XSlot!.Value));
        Assert.Null(p.DiId);
    }

    [Fact]
    public void Not_Windows_lists_nothing() => Assert.Empty(PadLogic.Enumerate(new FakeSys { Available = false }));

    [Fact]
    public void Old_file_with_the_generic_name_does_not_raise_a_name_mismatch()
    {
        var pads = PadLogic.Enumerate(UsersPc());
        Assert.DoesNotContain(PadLogic.Advice(pads, "", "1", Generic, true), a => a.Contains("but the file names"));
        Assert.Contains(PadLogic.Advice(pads, "", "1", "Some Other Pad", true), a => a.Contains("but the file names"));
    }

    private sealed class SysPads(IPadSystem sys) : IPadSource
    {
        public bool Available => true;
        public IReadOnlyList<PadDevice> List() => PadLogic.Enumerate(sys);
        public IReadOnlyList<PadState> States() => new[]
        {
            new PadState("x0", new[] { 1 }, new Dictionary<string, double>(), ""),
            new PadState("d0", new[] { 3 }, new Dictionary<string, double>(), ""),
            new PadState("d1", Array.Empty<int>(), new Dictionary<string, double>(), ""),
        };
    }

    [Fact]
    public async Task Pads_route_lists_one_row_per_pad_with_keys_and_mode_choices()
    {
        var c = await TestClient.Start();
        await using var _ = c;
        c.Rt.Pads = new SysPads(UsersPc());
        var l = await c.Get("api/op/pads");
        var pads = l["pads"]!.AsArray();
        Assert.Equal(2, pads.Count);
        var x = pads.First(p => p!["api"]!.GetValue<string>() == "xinput")!;
        Assert.Equal(new[] { "x0", "d0" }, x["keys"]!.AsArray().Select(k => k!.GetValue<string>()));
        Assert.Equal(0, x["xinputSlot"]!.GetValue<int>()); Assert.Equal(0, x["directInputId"]!.GetValue<int>());
        Assert.Equal(new[] { "xinput", "directinput" }, x["modes"]!.AsArray().Select(m => m!["api"]!.GetValue<string>()));
        var d = pads.First(p => p!["api"]!.GetValue<string>() == "directinput")!;
        Assert.Equal("Test Arcade Stick", d["name"]!.GetValue<string>());
        Assert.Single(d["modes"]!.AsArray());
        Assert.DoesNotContain("PC-joystick", l.ToJsonString());
    }

    [Fact]
    public void Test_input_reads_this_programs_pads_first_and_shows_the_source()
    {
        var js = System.Text.Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("binds.js")!);
        Assert.Contains("srvStates = st.pads; noteServerPresses(st.pads); drawServerTest();", js);
        Assert.Contains("if (!(srv?.available && srv.pads.length)) drawPads(list);", js);   // browser only as fallback
        Assert.Contains("Last press: #${srvLast.n} on ${padSource(last, srvLast.key)}", js);
        Assert.Contains("read by this program", js);
        Assert.Contains("Read by the browser", js);
        Assert.Contains("usePad(s, k, api)", js);                                           // mode choice for dual pads
    }
}
