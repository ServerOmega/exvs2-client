using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-24] Time rental for the built-in stand-in LM (EXV-4: names survive between matches in a rental).
/// Turning it on in the official LM changed only settingFile[0].group[0].timeRental (0 -> 1) in its testmode_lm.json;
/// the stand-in sends it at group +16 (10r offset 56, 9r 260). Default: not set = as captured (off).
/// </summary>
public class TimeRentalTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(n)!);

    static ushort FreeUdpPort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return (ushort)((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    [Fact]
    public void Default_is_on_for_new_and_unset_configs_and_a_saved_off_stays_off()
    {
        // [2026-11-24] On by default: unset = the stand-in template, which carries timeRental 1.
        var s = new LmSettings();
        Assert.True(s.BootSettings is null || s.BootSettings.IsEmpty);
        var b = Exvs2LmStandin.Lm.LmBootSettings.TemplateBootInfo10();
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(56, 4)));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(Exvs2LmStandin.Lm.LmBootSettings.TemplateTerminalTable9().AsSpan(260, 4)));
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        // Free play with time rental unset also writes time rental off, so a test reset goes through a card login.
        var free = JsonSerializer.Deserialize<LmSettings>("{\"bootSettings\":{\"groups\":[{\"freePlay\":1}]}}", web)!;
        var f10 = Exvs2LmStandin.Lm.LmBootSettings.TemplateBootInfo10(); free.BootSettings!.ApplyTo10(f10);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(f10.AsSpan(56, 4)));
        // An older client.json with boot settings but no freePlay and no timeRental key: still on (the template).
        var unset = JsonSerializer.Deserialize<LmSettings>("{\"bootSettings\":{\"groups\":[{\"cpuMode\":1}]}}", web)!;
        var u10 = Exvs2LmStandin.Lm.LmBootSettings.TemplateBootInfo10(); unset.BootSettings!.ApplyTo10(u10);
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(u10.AsSpan(56, 4)));
        // Explicit time rental stays on even with free play (EXV-22).
        var both = JsonSerializer.Deserialize<LmSettings>("{\"bootSettings\":{\"groups\":[{\"freePlay\":1,\"timeRental\":1}]}}", web)!;
        var b10 = Exvs2LmStandin.Lm.LmBootSettings.TemplateBootInfo10(); both.BootSettings!.ApplyTo10(b10);
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(b10.AsSpan(56, 4)));
        // A user who saved Off keeps it off.
        var off = JsonSerializer.Deserialize<LmSettings>("{\"bootSettings\":{\"groups\":[{\"timeRental\":0}]}}", web)!;
        var o10 = Exvs2LmStandin.Lm.LmBootSettings.TemplateBootInfo10(); off.BootSettings!.ApplyTo10(o10);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(o10.AsSpan(56, 4)));
    }

    [Fact]
    public void Time_rental_off_writes_group0_offset_56_and_the_terminal_table_copy()
    {
        var boot = new Exvs2LmStandin.Lm.LmBootSettings();
        boot.Group(0).TimeRental = 0;
        Assert.Empty(boot.Validate());
        var r10 = Exvs2LmStandin.Lm.LmBootSettings.TemplateBootInfo10();
        var r9 = Exvs2LmStandin.Lm.LmBootSettings.TemplateTerminalTable9();
        var old10 = (byte[])r10.Clone();
        boot.ApplyTo10(r10); boot.ApplyTo9(r9);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(r10.AsSpan(56, 4)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(r9.AsSpan(260, 4)));
        Assert.Equal(new[] { 56 }, Enumerable.Range(0, r10.Length).Where(i => r10[i] != old10[i]).ToArray());
        Assert.Equal("groups[0].timeRental=0", boot.Summary());
    }

    [Fact]
    public async Task Time_rental_reaches_the_stand_in_is_validated_and_round_trips_client_json()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-rental-" + Guid.NewGuid().ToString("n")[..10]);
        var lockDir = Path.Combine(dir, "locks");
        Directory.CreateDirectory(lockDir);
        await using var lm = new LmModule(dir, new LogFeed())
        {
            Folders = () => new[] { new LmFolderLan("127.0.0.9", "127.0.0.9") },
            LockDir = lockDir,
            Discovery = false,
            RelayId = "machine-fallback",
        };
        var boot = new Exvs2LmStandin.Lm.LmBootSettings();
        boot.Group(0).TimeRental = 1;
        var s = new LmSettings { Mode = LmMode.Local, LanIp = "127.0.0.9", DetectMs = 0, DiscoveryPort = FreeUdpPort(), SessionPort = FreeUdpPort(), BootSettings = boot };
        Assert.Null(s.Validate());
        await lm.ApplyAsync(s);
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Equal(1, lm.LastRelayOptions!.LmSettings!.Groups![0]!.TimeRental);

        var bad = s.Clone();
        bad.BootSettings!.Group(0).TimeRental = 2;
        Assert.Contains("timeRental", bad.Validate());
        Assert.Equal(1, s.BootSettings!.Groups![0]!.TimeRental); // Clone is deep

        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.Serialize(s, web);
        Assert.Contains("\"timeRental\":1", json);
        Assert.Equal(1, JsonSerializer.Deserialize<LmSettings>(json, web)!.BootSettings!.Groups![0]!.TimeRental);
        // Older client.json without the key: unset = as captured.
        var old = JsonSerializer.Deserialize<LmSettings>("{\"bootSettings\":{\"groups\":[{\"freePlay\":1}]}}", web)!;
        Assert.Null(old.BootSettings!.Groups![0]!.TimeRental);
    }

    [Fact]
    public async Task Settings_api_saves_time_rental()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/settings", new { lm = new { mode = "off", detectMs = 0, bootSettings = new { groups = new[] { new { timeRental = 1 } } } } });
        var n = await c.Get("api/op/settings");
        Assert.Equal(1, n["lm"]!["bootSettings"]!["groups"]![0]!["timeRental"]!.GetValue<int>());
        Assert.Contains("\"timeRental\": 1", File.ReadAllText(Path.Combine(c.Data, "client.json")));
    }

    [Fact]
    public void Settings_page_has_a_time_rental_select_default_as_captured_and_app_js_wires_it()
    {
        var html = Asset("settings.html");
        Assert.Contains("<select id=\"lmbootrental\"><option value=\"\">Default: on (5 credits, 30 minutes)</option><option value=\"0\">Off</option><option value=\"1\">On (5 credits, 30 minutes)</option></select>", html);
        var js = Asset("app.js");
        Assert.Contains("timeRental: num(\"#lmbootrental\")", js);
        Assert.Contains("put(\"#lmbootrental\", g.timeRental)", js);
    }

    [Fact]
    public void All_five_locales_translate_the_time_rental_strings_and_keep_the_machine_translation_notice()
    {
        var keys = new[] { "settings.time_rental", "settings.on_5_credits_30_minutes", "settings.time_rental_adds_a_time", "settings.default_on_5_credits_30" };
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!;
        Assert.Equal("Time rental", en[keys[0]]);
        Assert.StartsWith("Time rental is on by default", en[keys[2]]);
        foreach (var loc in new[] { "ja", "ko", "zh-Hant", "zh-Hans" })
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{loc}.json"))!;
            foreach (var k in keys) Assert.NotEqual(en[k], t[k]);
            Assert.True(t.ContainsKey("i18n.mt.banner"));
        }
    }
}
