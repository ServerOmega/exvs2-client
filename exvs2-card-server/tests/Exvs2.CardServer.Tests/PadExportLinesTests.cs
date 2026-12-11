using Exvs2.CardServer.Local.Input;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>2026-12-10: a "pad shows presses in the tester but nothing in game" report came with no pad information. The log export now
/// says what the game's input hook reads (config.ini controller sections) and which pads Windows lists. All Windows data is mocked.</summary>
public class PadExportLinesTests
{
    private sealed class Sys : IPadSystem
    {
        public bool Available => true;
        public IReadOnlyList<int> XInputSlots() => Array.Empty<int>();
        public IReadOnlyList<JoyInfo> Joysticks() => new[] { new JoyInfo(0, "Microsoft PC-joystick driver", 0x3537, 0x1094, 14, 6, true) };
        public string? JoystickOemKey(int id) => "VID_3537&PID_1094";
        public string? OemName(string key) => "Test Pad";
        public IReadOnlyList<HidInfo> HidDevices() => Array.Empty<HidInfo>();
    }

    [Fact]
    public void Controller_lines_show_mode_device_name_and_binds_but_never_a_device_path()
    {
        var dir = Path.Combine(Path.GetTempPath(), "padlines-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "config.ini"),
                "[controller]\r\nEnabled=True\r\nMode=xinput-native\r\nDeviceId=2\r\nName=Test Pad\r\nPath=\\\\?\\HID#VID_1234&PID_5678#secret\r\nA=1\r\nB=2\r\nC=3\r\nD=4\r\nStart=8\r\n" +
                "[xinput]\r\nEmulatedXInputEnabled=True\r\n");
            var text = string.Join("\n", ClientLogExport.ControllerLines(dir));
            Assert.Contains("config.ini [controller]: Enabled=True Mode=xinput-native DeviceId=2 Name=Test Pad Path=set A=1 B=2 C=3 D=4 Start=8", text);
            Assert.Contains("EmulatedXInputEnabled=True", text);
            Assert.DoesNotContain("secret", text);
            Assert.DoesNotContain("PID_5678", text);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Controller_lines_are_empty_for_a_missing_folder()
    {
        Assert.Empty(ClientLogExport.ControllerLines(null));
        Assert.Empty(ClientLogExport.ControllerLines(Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void Pad_list_names_the_number_and_the_usb_id()
    {
        var line = Assert.Single(ClientLogExport.PadListLines(new Sys()));
        Assert.Contains("Test Pad", line);
        Assert.Contains("DirectInput number 0", line);
        Assert.Contains("id 3537-1094", line);
    }
}
