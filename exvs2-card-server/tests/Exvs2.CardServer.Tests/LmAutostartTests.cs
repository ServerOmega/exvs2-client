using System.Net.Sockets;
using System.Text.Json;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24] Start LM when the Client starts can be turned off; Start LM still works by hand.</summary>
public class LmAutostartTests
{
    private static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.Client"))) d = d.Parent;
        return d!.FullName;
    }
    private static string Src(params string[] p) => File.ReadAllText(Path.Combine(new[] { Root(), "src" }.Concat(p).ToArray()));
    private static string Asset(string name) => System.Text.Encoding.UTF8.GetString(ClientWeb.Asset(name)!);
    private static int FreeUdpPort() { using var u = new UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0)); return ((System.Net.IPEndPoint)u.Client.LocalEndPoint!).Port; }

    private static void WriteClient(string dir, bool startLmOnStart, LmSettings lm)
    {
        var s = new ClientSettings { StartLmOnStart = startLmOnStart, Lm = lm };
        File.WriteAllText(Path.Combine(dir, "data", "client.json"), JsonSerializer.Serialize(s, ClientSettings.Json));
    }

    private static LmSettings LocalPorts() => new()
    {
        Mode = LmMode.Local, LanIp = "127.0.0.9", DetectMs = 0, Seats = 1,
        DiscoveryPort = FreeUdpPort(), SessionPort = FreeUdpPort(),
    };

    private static async Task WaitState(ClientRuntime rt, LmState want, string? messageContains = null, int ms = 5000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        LmStatus st;
        do
        {
            st = rt.Lm.Status();
            if (st.State == want && (messageContains is null || st.Message.Contains(messageContains, StringComparison.Ordinal))) return;
            await Task.Delay(50);
        } while (DateTime.UtcNow < until);
        throw new TimeoutException($"LM stayed {st.State}: {st.Message} (wanted {want})");
    }

    [Fact]
    public async Task Start_lm_on_start_defaults_on_and_saves()
    {
        Assert.True(new ClientSettings().StartLmOnStart);
        await using var c = await TestClient.Start();
        Assert.True(c.Rt.Settings.StartLmOnStart);
        Assert.Contains("\"startLmOnStart\":true", await c.Http.GetStringAsync("api/op/settings"));
        await c.Post("api/op/settings", new { startLmOnStart = false });
        Assert.False(c.Rt.Settings.StartLmOnStart);
        Assert.False(ClientSettings.Load(c.Data).StartLmOnStart);
        Assert.Contains("\"startLmOnStart\": false", File.ReadAllText(Path.Combine(c.Data, "client.json")));
        // Saving the setting does not start a stopped LM.
        Assert.Equal(LmState.Off, c.Rt.Lm.Status().State);
    }

    [Fact]
    public async Task Client_start_skips_the_lm_when_the_setting_is_off_and_start_lm_still_works()
    {
        var lm = LocalPorts();
        await using var c = await TestClient.Start(dir => WriteClient(dir, startLmOnStart: false, lm));
        Assert.False(c.Rt.Settings.StartLmOnStart);
        await Task.Delay(300);
        var st = c.Rt.Lm.Status();
        Assert.Equal(LmState.Off, st.State);
        Assert.Equal("Not started.", st.Message);
        var log = string.Join("\n", c.Rt.Log.Since(0, 500).Select(l => l.Text));
        Assert.Contains("LM not started automatically", log);
        Assert.DoesNotContain("LM is off (set to Off).", log);

        await c.Post("api/op/lm/start", new { });
        await WaitState(c.Rt, LmState.Running);
        await c.Rt.Lm.StopAsync();
        Assert.Equal(LmState.Off, c.Rt.Lm.Status().State);
    }

    [Fact]
    public async Task Client_start_still_starts_the_lm_when_the_setting_is_on()
    {
        var lm = LocalPorts();
        await using var c = await TestClient.Start(dir => WriteClient(dir, startLmOnStart: true, lm));
        Assert.True(c.Rt.Settings.StartLmOnStart);
        await WaitState(c.Rt, LmState.Running);
        await c.Rt.Lm.StopAsync();
    }

    [Fact]
    public void Settings_page_and_client_window_have_the_toggle()
    {
        var html = Asset("settings.html");
        Assert.Contains("id=\"startlmonstart\"", html);
        Assert.Contains("Start LM when the Client starts", html);
        Assert.Contains("When off, the Client does not launch the LM at startup", html);
        // Lives in the LM section, before Mode, and Start LM is already on the page.
        var lm = html.IndexOf("id=\"lmsec\"", StringComparison.Ordinal);
        var box = html.IndexOf("id=\"startlmonstart\"", StringComparison.Ordinal);
        var mode = html.IndexOf("id=\"lmmode\"", StringComparison.Ordinal);
        Assert.True(lm >= 0 && box > lm && mode > box, "the checkbox belongs in the LM section, before Mode");
        Assert.Contains("id=\"lmsettoggle\"", html);
        var js = Asset("app.js");
        Assert.Contains("startLmOnStart: $(\"#startlmonstart\") ? $(\"#startlmonstart\").checked : null", js);
        Assert.Contains("$(\"#startlmonstart\").checked = s.startLmOnStart !== false", js);

        // [2026-12-01] the Client window is gone; Home has the same checkbox and the manual Start / Stop LM
        var home = Asset("home.html");
        Assert.Contains("<input type=\"checkbox\" id=\"h-startlm\"> Start LM when the Client starts", home);
        var mw = Asset("home.js");
        Assert.Contains("saveOpt(\"#h-startlm\", v => ({ startLmOnStart: v }));", mw);
        Assert.Contains("set(\"#h-startlm\", o.startLmOnStart !== false);", mw);
        Assert.Contains("bindStatusOperator", mw); // Restart card server stays on the Operator card
        var homeHtml = Asset("home.html");
        Assert.Contains("id=\"h-lm-start\"", homeHtml);
        Assert.Contains("id=\"h-lm-stop\"", homeHtml);
        Assert.Contains("$(\"#h-lm-start\")", mw);
        Assert.Contains("/api/op/lm/start", mw);
        Assert.Contains("/api/op/lm/stop", mw);
        var rt = Src("Exvs2.CardServer", "Web", "ClientRuntime.cs");
        Assert.Contains("if (Settings.StartLmOnStart)", rt);
        Assert.Contains("LM not started automatically", rt);
    }

    [Fact]
    public void All_five_locales_translate_the_autostart_strings_and_keep_the_machine_translation_notice()
    {
        var keys = new[] { "settings.start_lm_when_the_client", "settings.on_by_default_when_off" };
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!;
        Assert.Equal("Start LM when the Client starts", en[keys[0]]);
        Assert.StartsWith("On by default. When off, the Client does not launch the LM at startup", en[keys[1]]);
        foreach (var loc in new[] { "ja", "ko", "zh-Hant", "zh-Hans" })
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{loc}.json"))!;
            foreach (var k in keys) Assert.NotEqual(en[k], t[k]);
            Assert.True(t.ContainsKey("i18n.mt.banner"));
        }
    }
}
