using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Web;
using Exvs2LmStandin.Session;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// Client LM settings: stand-in / relay knobs, Official and Lite Monitor launch, sidecar INI next to LiteMonitor.exe,
/// and write-only private join codes (data/lm.code, never client.json or GET).
/// </summary>
public class LmSettingsTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(n)!);

    static ushort FreeUdpPort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return (ushort)((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    sealed class FakeLmExeHost : ILmExeHost
    {
        public readonly List<(string Exe, string Work, string Args)> Starts = new();
        public readonly List<int> Stops = new();
        public readonly HashSet<int> Live = new();
        public readonly List<int> Already = new();
        public string? AlreadyPath;
        int _next = 4000;

        public IReadOnlyList<int> Find(string exePath)
        {
            if (AlreadyPath is not null && ExactSame(AlreadyPath, exePath)) return Already;
            return Array.Empty<int>();
        }

        public int Start(string exePath, string workDir, string arguments = "")
        {
            Starts.Add((Path.GetFullPath(exePath), workDir, arguments ?? ""));
            var id = ++_next;
            Live.Add(id);
            return id;
        }

        public void Stop(int pid) { Stops.Add(pid); Live.Remove(pid); }
        public bool IsRunning(int pid) => Live.Contains(pid);

        static bool ExactSame(string a, string b) =>
            string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    [Fact]
    public void Defaults_match_the_embedded_stand_in()
    {
        var s = new LmSettings();
        Assert.Equal(LmMode.Local, s.Mode);
        Assert.Equal("auto", s.LanIp);
        Assert.Equal(48100, s.HubPort);
        Assert.Equal(800, s.DetectMs);
        Assert.False(s.IgnoreOtherLms);
        Assert.Equal(16, s.Seats);
        Assert.Equal(49000, s.DiscoveryPort);
        Assert.Equal(48000, s.SessionPort);
        Assert.Equal(3u, s.Group);
        Assert.Equal("", s.RelayId);
        Assert.Equal(120, s.IdleSeconds);
        Assert.Equal("keep", s.SeatConflict);
        Assert.True(s.LocalFallback);
        Assert.Empty(s.AllowCabs);
        Assert.Equal("", s.OfficialExePath);
        Assert.Equal("", s.LiteExePath);
        Assert.Equal("", s.CustomExePath);
        Assert.Equal("", s.CustomExeArgs);
        Assert.Equal("", s.CustomExeWorkDir);
        Assert.False(s.LiteSubLmMode);
        Assert.False(s.LiteCpuExclusion);
        Assert.False(s.LiteDeferShutdown);
        Assert.Equal(3, s.LmToCabDelaySeconds);
        Assert.Null(s.Validate());
    }

    [Fact]
    public void Validate_rejects_out_of_range_and_bad_paths()
    {
        Assert.Equal("Seats must be 1-16.", new LmSettings { Seats = 0 }.Validate());
        Assert.Equal("Seats must be 1-16.", new LmSettings { Seats = 17 }.Validate());
        Assert.Equal("Hub port must be 1-65535.", new LmSettings { HubPort = 0 }.Validate());
        Assert.Equal("Detect wait must be 0-15000 milliseconds.", new LmSettings { DetectMs = 15_001 }.Validate());
        Assert.Equal("LM-to-cab delay must be 0-60 seconds.", new LmSettings { LmToCabDelaySeconds = 61 }.Validate());
        Assert.Equal("Idle timeout must be 1-3600 seconds.", new LmSettings { IdleSeconds = 0 }.Validate());
        Assert.Equal("Seat conflict must be keep or replace.", new LmSettings { SeatConflict = "kick" }.Validate());
        Assert.Equal("LM IP must be auto or an IPv4 address.", new LmSettings { LanIp = "not-an-ip" }.Validate());
        Assert.Contains("not an IPv4", new LmSettings { AllowCabs = { "bogus" } }.Validate());
        Assert.Contains("line break", new LmSettings { OfficialExePath = "C:\\lm\n.exe" }.Validate());
        Assert.Contains("hub's address", new LmSettings { Mode = LmMode.Relay, HubHost = "  " }.Validate());
        Assert.Null(new LmSettings { Mode = LmMode.Official, OfficialExePath = @"C:\Games\vsac29_Release_LM.exe", LmToCabDelaySeconds = 0 }.Validate());
    }

    [Fact]
    public void Client_json_roundtrip_never_stores_the_join_code()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-lmset-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(dir);
        try
        {
            var s = new ClientSettings
            {
                Lm = new LmSettings
                {
                    Mode = LmMode.Lite,
                    LanIp = "10.0.0.8",
                    OfficialExePath = @"D:\official\vsac29_Release_LM.exe",
                    LiteExePath = @"D:\lite\LiteMonitor.exe",
                    LiteSubLmMode = true,
                    LiteCpuExclusion = true,
                    LiteDeferShutdown = false,
                    Seats = 8,
                    DiscoveryPort = 49100,
                    SessionPort = 48100,
                    Group = 7,
                    RelayId = "shop-1",
                    IdleSeconds = 90,
                    SeatConflict = "replace",
                    AllowCabs = { "10.0.0.21", "10.0.0.22" },
                    LocalFallback = false,
                    LmToCabDelaySeconds = 5,
                    DetectMs = 1000,
                    IgnoreOtherLms = true,
                    LmCode = "secret-join-code",
                }
            };
            s.Save(dir);
            var raw = File.ReadAllText(Path.Combine(dir, "client.json"));
            Assert.DoesNotContain("secret-join-code", raw);
            Assert.DoesNotContain("lmCode", raw);
            var loaded = ClientSettings.Load(dir);
            Assert.Equal(LmMode.Lite, loaded.Lm.Mode);
            Assert.Equal("10.0.0.8", loaded.Lm.LanIp);
            Assert.Equal(@"D:\official\vsac29_Release_LM.exe", loaded.Lm.OfficialExePath);
            Assert.Equal(@"D:\lite\LiteMonitor.exe", loaded.Lm.LiteExePath);
            Assert.True(loaded.Lm.LiteSubLmMode);
            Assert.True(loaded.Lm.LiteCpuExclusion);
            Assert.False(loaded.Lm.LiteDeferShutdown);
            Assert.Equal(8, loaded.Lm.Seats);
            Assert.Equal(49100, loaded.Lm.DiscoveryPort);
            Assert.Equal(48100, loaded.Lm.SessionPort);
            Assert.Equal(7u, loaded.Lm.Group);
            Assert.Equal("shop-1", loaded.Lm.RelayId);
            Assert.Equal(90, loaded.Lm.IdleSeconds);
            Assert.Equal("replace", loaded.Lm.SeatConflict);
            Assert.Equal(new[] { "10.0.0.21", "10.0.0.22" }, loaded.Lm.AllowCabs);
            Assert.False(loaded.Lm.LocalFallback);
            Assert.Equal(5, loaded.Lm.LmToCabDelaySeconds);
            Assert.Equal(1000, loaded.Lm.DetectMs);
            Assert.True(loaded.Lm.IgnoreOtherLms);
            Assert.Contains("ignoreOtherLms", raw);
            Assert.Null(loaded.Lm.LmCode);
            Assert.Null(s.Lm.PublicView().LmCode);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Official_exe_resolves_from_the_first_game_folder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-lmoff-" + Guid.NewGuid().ToString("n")[..10]);
        var empty = Path.Combine(dir, "empty");
        var game = Path.Combine(dir, "game");
        Directory.CreateDirectory(empty);
        Directory.CreateDirectory(game);
        var exe = Path.Combine(game, LmSettings.OfficialExeName);
        File.WriteAllText(exe, "stub");
        try
        {
            Assert.Null(LmSettings.ResolveOfficialExe("", new[] { empty }));
            Assert.Equal(Path.GetFullPath(exe), LmSettings.ResolveOfficialExe("", new[] { empty, game }));
            var configured = Path.Combine(dir, "custom", LmSettings.OfficialExeName);
            Assert.Equal(Path.GetFullPath(configured), LmSettings.ResolveOfficialExe(configured, new[] { game }));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Suggested_lite_path_uses_the_user_profile_downloads_folder()
    {
        var expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "LiteMonitor-v2.0.0-win64", LmSettings.LiteExeName);
        var got = LmSettings.SuggestedLitePath();
        if (File.Exists(expected)) Assert.Equal(expected, got);
        else Assert.Null(got);
        Assert.DoesNotContain("C:\\Users\\server\\", expected, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Lite_ini_writes_config_flags_and_IpAddress_without_dropping_other_keys()
    {
        var existing = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("[config]\r\nInterfaceName=Ethernet\r\nSubLmMode=False\r\n# keep me\r\nOther=1\r\n")).ToArray();
        var bytes = LmLiteConfig.Write(existing, "10.0.0.5", true, true, false);
        var ini = IniText.Parse(bytes);
        Assert.Equal("10.0.0.5", ini.Get("config", "IpAddress"));
        Assert.Equal("Ethernet", ini.Get("config", "InterfaceName")); // IpAddress is written; InterfaceName stays (IpAddress wins at runtime)
        Assert.Equal("True", ini.Get("config", "SubLmMode"));
        Assert.Equal("True", ini.Get("config", "CpuExclusion"));
        Assert.Equal("False", ini.Get("config", "DeferShutdown"));
        Assert.Equal("1", ini.Get("config", "Other"));
        var text = Encoding.UTF8.GetString(bytes);
        Assert.Contains("# keep me", text);
        Assert.True(bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);

        var noIp = IniText.Parse(LmLiteConfig.Write(null, null, false, false, true));
        Assert.Null(noIp.Get("config", "IpAddress"));
        Assert.Equal("False", noIp.Get("config", "SubLmMode"));
        Assert.Equal("True", noIp.Get("config", "DeferShutdown"));
    }

    [Fact]
    public void Lite_ini_apply_backs_up_only_when_the_file_changes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-lmini-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, LmSettings.LiteExeName);
        File.WriteAllText(exe, "stub");
        try
        {
            var path = LmLiteConfig.ApplyToExeFolder(exe, "192.168.1.8", false, false, true);
            Assert.Equal(Path.Combine(dir, "lmnfig.ini"), path);
            Assert.True(File.Exists(path));
            Assert.Empty(Directory.GetFiles(dir, "lmnfig.ini.bak"));

            LmLiteConfig.ApplyToExeFolder(exe, "192.168.1.8", false, false, true);
            Assert.Empty(Directory.GetFiles(dir, "lmnfig.ini.bak"));

            LmLiteConfig.ApplyToExeFolder(exe, "192.168.1.9", true, false, true);
            var baks = Directory.GetFiles(dir, "lmnfig.ini.bak");
            Assert.Single(baks);
            var after = IniText.Parse(File.ReadAllBytes(path));
            Assert.Equal("192.168.1.9", after.Get("config", "IpAddress"));
            Assert.Equal("True", after.Get("config", "SubLmMode"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task Official_and_lite_launch_use_the_exe_folder_and_stop_cleanly()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-lmexe-" + Guid.NewGuid().ToString("n")[..10]);
        var officialDir = Path.Combine(root, "official");
        var liteDir = Path.Combine(root, "lite");
        Directory.CreateDirectory(officialDir);
        Directory.CreateDirectory(liteDir);
        var official = Path.Combine(officialDir, LmSettings.OfficialExeName);
        var lite = Path.Combine(liteDir, LmSettings.LiteExeName);
        File.WriteAllText(official, "stub");
        File.WriteAllText(lite, "stub");
        var host = new FakeLmExeHost();
        var log = new LogFeed();
        await using var lm = new LmModule(root, log)
        {
            ExeHost = host,
            Discovery = false,
            OfficialFolders = () => new[] { officialDir },
            Folders = () => new[] { new LmFolderLan("10.0.0.2", "10.0.0.1") },
            Adapters = () => Array.Empty<LmLanCandidate>(),
        };

        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Official, OfficialExePath = official, LanIp = "10.0.0.1", DetectMs = 0, LmToCabDelaySeconds = 0 });
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Equal(Path.GetFullPath(official), lm.LastExePath);
        Assert.Single(host.Starts);
        Assert.Equal(Path.GetFullPath(official), host.Starts[0].Exe);
        Assert.Equal(officialDir, host.Starts[0].Work);
        Assert.NotNull(lm.ExeReadyAt);

        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Lite, LiteExePath = lite, LanIp = "10.0.0.1", LiteSubLmMode = true, LiteCpuExclusion = false, LiteDeferShutdown = true });
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Equal(Path.GetFullPath(lite), lm.LastExePath);
        Assert.Single(host.Stops); // official stopped on the mode switch
        Assert.Equal(2, host.Starts.Count);
        Assert.Equal(liteDir, host.Starts[1].Work);
        var ini = IniText.Parse(File.ReadAllBytes(Path.Combine(liteDir, "lmnfig.ini")));
        Assert.Equal("10.0.0.1", ini.Get("config", "IpAddress"));
        Assert.Equal("True", ini.Get("config", "SubLmMode"));
        Assert.Equal("False", ini.Get("config", "CpuExclusion"));
        Assert.Equal("True", ini.Get("config", "DeferShutdown"));

        await lm.StopAsync();
        Assert.Equal(2, host.Stops.Count);
        Assert.Equal(LmState.Off, lm.Status().State);
        Assert.Null(lm.ExeReadyAt);
    }

    [Fact]
    public async Task Official_attaches_to_a_process_already_running_and_errors_when_the_exe_is_missing()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-lmatt-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(root);
        var exe = Path.Combine(root, LmSettings.OfficialExeName);
        File.WriteAllText(exe, "stub");
        var host = new FakeLmExeHost { AlreadyPath = exe, Already = { 1234 } };
        await using var lm = new LmModule(root, new LogFeed())
        {
            ExeHost = host,
            Discovery = false,
            OfficialFolders = () => Array.Empty<string>(),
            Adapters = () => Array.Empty<LmLanCandidate>(),
        };

        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Official, OfficialExePath = exe });
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Empty(host.Starts);
        Assert.Contains("already running", lm.Status().Message, StringComparison.OrdinalIgnoreCase);

        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Official, OfficialExePath = Path.Combine(root, "missing", LmSettings.OfficialExeName) });
        Assert.Equal(LmState.Error, lm.Status().State);
        Assert.Empty(host.Starts);
        Assert.Contains("wasn't found", lm.Status().Message, StringComparison.OrdinalIgnoreCase);

        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Lite, LiteExePath = Path.Combine(root, "no-lite", LmSettings.LiteExeName) });
        Assert.Equal(LmState.Error, lm.Status().State);
        Assert.Contains("wasn't found", lm.Status().Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Stand_in_relay_options_follow_the_advanced_settings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-lmopt-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(dir);
        var lockDir = Path.Combine(dir, "locks");
        Directory.CreateDirectory(lockDir);
        await using var lm = new LmModule(dir, new LogFeed())
        {
            Folders = () => new[] { new LmFolderLan("127.0.0.9", "127.0.0.9") },
            LockDir = lockDir,
            Discovery = false,
            RelayId = "machine-fallback",
            HubLister = (_, _) => Task.FromResult<IReadOnlyList<Exvs2LmStandin.Relay.LmListing>>(Array.Empty<Exvs2LmStandin.Relay.LmListing>()),
        };
        lm.SetRelayToken(new string('t', 40));
        lm.SetLmCode("join-me-please");
        var disc = FreeUdpPort();
        var sess = FreeUdpPort();
        await lm.ApplyAsync(new LmSettings
        {
            Mode = LmMode.Relay,
            LanIp = "127.0.0.9",
            DetectMs = 0,
            HubHost = "127.0.0.1",
            HubPort = 48111,
            Seats = 8,
            DiscoveryPort = disc,
            SessionPort = sess,
            Group = 9,
            RelayId = "custom-relay",
            IdleSeconds = 45,
            SeatConflict = "replace",
            AllowCabs = { "10.1.2.3" },
            LocalFallback = false,
        });
        Assert.Equal(LmState.Running, lm.Status().State);
        var o = lm.LastRelayOptions;
        Assert.NotNull(o);
        Assert.Equal(8, o!.Seats);
        Assert.Equal(disc, o.DiscoveryPort);
        Assert.Equal(sess, o.SessionPort);
        Assert.Equal(9u, o.Group);
        Assert.Equal("custom-relay", o.RelayId);
        Assert.Equal("custom-relay", lm.EffectiveRelayId());
        Assert.Equal(45, o.IdleSeconds);
        Assert.Equal(SeatConflictPolicy.Replace, o.SeatConflict);
        Assert.False(o.LocalFallback);
        Assert.True(o.AllowedCabs.Allows(IPAddress.Parse("10.1.2.3")));
        Assert.False(o.AllowedCabs.Allows(IPAddress.Parse("10.1.2.4")));
        Assert.Equal("join-me-please", o.LmCode);
        Assert.Equal("127.0.0.1", o.HubHost);
        Assert.Equal(48111, o.HubPort);

        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Local, LanIp = "127.0.0.9", DetectMs = 0, Seats = 4, DiscoveryPort = disc, SessionPort = sess });
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Null(lm.LastRelayOptions!.LmCode); // join code is only sent in relay mode
        Assert.Equal("machine-fallback", lm.LastRelayOptions.RelayId); // blank RelayId uses the machine name
        Assert.Equal(4, lm.LastRelayOptions.Seats);
    }

    [Fact]
    public async Task Boot_settings_reach_the_stand_in_and_are_validated()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-lmboot-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(dir);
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
        boot.Group(0).FreePlay = 1;
        boot.Group(0).CpuMode = 1;
        var s = new LmSettings { Mode = LmMode.Local, LanIp = "127.0.0.9", DetectMs = 0, DiscoveryPort = FreeUdpPort(), SessionPort = FreeUdpPort(), BootSettings = boot };
        Assert.Null(s.Validate());
        await lm.ApplyAsync(s);
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Equal(1, lm.LastRelayOptions!.LmSettings!.Groups![0]!.FreePlay);

        // Empty or missing = the captured template (no settings object handed to the stand-in).
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Local, LanIp = "127.0.0.9", DetectMs = 0, DiscoveryPort = s.DiscoveryPort, SessionPort = s.SessionPort, BootSettings = new() });
        Assert.Null(lm.LastRelayOptions!.LmSettings);

        var bad = s.Clone();
        bad.BootSettings!.Group(0).FreePlay = 5;
        Assert.Contains("freePlay", bad.Validate());
        Assert.Equal(1, s.BootSettings!.Groups![0]!.FreePlay); // Clone is deep

        // client.json round trip (camelCase, same shape as standin.json's lmSettings)
        var json = JsonSerializer.Serialize(s, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"bootSettings\":{\"totalConnectionNum\":null,\"groups\":[{", json);
        var back = JsonSerializer.Deserialize<LmSettings>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(1, back.BootSettings!.Groups![0]!.CpuMode);
    }

    [Fact]
    public void Settings_page_has_the_boot_settings_form()
    {
        var html = Asset("settings.html");
        foreach (var id in new[] { "lmbootfree", "lmbootbattle", "lmbootcpu", "lmboottraining", "lmboottotal", "lmbootgroup" })
            Assert.Contains($"id=\"{id}\"", html);
        Assert.Contains("function lmBootFromForm", Asset("app.js"));
    }

    [Fact]
    public async Task Api_never_returns_the_join_code_and_persists_it_in_lm_code()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/settings", new { lm = new { mode = "off", detectMs = 0 }, lmCode = "private-join-xyz" });
        var get = await c.Http.GetStringAsync("api/op/settings");
        Assert.DoesNotContain("private-join-xyz", get);
        var n = await c.Get("api/op/settings");
        Assert.True(n["lmCodeSet"]!.GetValue<bool>());
        Assert.True(n["lm"] is not null);
        Assert.Null(n["lm"]!["lmCode"]);
        var raw = await c.Http.GetStringAsync("api/op/settings");
        Assert.Contains("suggestedOfficialExe", raw);
        Assert.Contains("suggestedLiteExe", raw);
        Assert.True(File.Exists(Path.Combine(c.Data, "lm.code")));
        Assert.Equal("private-join-xyz", File.ReadAllText(Path.Combine(c.Data, "lm.code")).Trim());
        Assert.DoesNotContain("private-join-xyz", File.ReadAllText(Path.Combine(c.Data, "client.json")));
        var logs = string.Join("\n", c.Rt.Log.Since(0, 5000).Select(l => l.Text));
        Assert.DoesNotContain("private-join-xyz", logs);

        await c.Post("api/op/settings", new { clearLmCode = true });
        Assert.False((await c.Get("api/op/settings"))["lmCodeSet"]!.GetValue<bool>());
        Assert.False(File.Exists(Path.Combine(c.Data, "lm.code")));
    }

    [Fact]
    public async Task Api_rejects_invalid_advanced_lm_settings()
    {
        await using var c = await TestClient.Start();
        var r = await c.PostRaw("api/op/settings", new { lm = new { mode = "local", seats = 0, detectMs = 0 } });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        var body = await r.Content.ReadAsStringAsync();
        Assert.Contains("Seats must be 1-16", body);
        var delay = await c.PostRaw("api/op/settings", new { lm = new { mode = "off", lmToCabDelaySeconds = 99 } });
        Assert.Equal(HttpStatusCode.BadRequest, delay.StatusCode);
    }

    [Fact]
    public void Setup_and_settings_pages_include_official_lite_and_advanced_fields()
    {
        var setup = Asset("setup.html");
        var settings = Asset("settings.html");
        var js = Asset("app.js");
        var css = Asset("app.css");
        // [2026-12-03] Official, Lite, Custom and Relay LMs are in Settings only; Setup uses the built-in stand-in LM
        Assert.DoesNotContain("name=\"lmmode\"", setup);
        Assert.DoesNotContain("id=\"s-officialexe\"", setup);
        Assert.Contains("id=\"officialexe\"", settings);
        Assert.Contains("id=\"liteexe\"", settings);
        Assert.Contains("id=\"customexe\"", settings);
        Assert.Contains("id=\"customargs\"", settings);
        Assert.Contains("id=\"customworkdir\"", settings);
        Assert.Contains("value=\"custom\"", settings);
        Assert.Contains("id=\"lmcode\"", settings);
        Assert.Contains("id=\"clearlmcode\"", settings);
        Assert.Contains("id=\"detectms\"", settings);
        Assert.Contains("id=\"lmseats\"", settings);
        Assert.Contains("id=\"lmtocab\"", settings);
        Assert.Contains("id=\"discport\"", settings);
        Assert.Contains("id=\"sessport\"", settings);
        Assert.Contains("id=\"relayid\"", settings);
        Assert.Contains("id=\"idleseconds\"", settings);
        Assert.Contains("id=\"seatconflict\"", settings);
        Assert.Contains("id=\"allowcabs\"", settings);
        Assert.Contains("id=\"localfallback\"", settings);
        Assert.Contains("Advanced LM settings", settings);
        Assert.Contains("Lite Monitor", settings);
        Assert.Contains("Official LM", settings);
        Assert.Contains("lmCodeSet", js);
        Assert.Contains("clearLmCode", js);
        Assert.Contains(".official .officialonly", css);
        Assert.Contains(".lite .liteonly", css);
        Assert.Contains(".custom .customonly", css);
        Assert.Contains(".relay .relayonly{display:flex;flex-direction:column;gap:12px}", css);
    }

    [Fact]
    public void New_standin_fields_default_and_validate_like_the_embedded_relay()
    {
        var s = new LmSettings();
        Assert.Equal(5000, s.AnnounceIntervalMs);
        Assert.Equal(60, s.IdleHoldSeconds);
        Assert.Equal(30, s.JoinRetrySeconds);
        Assert.Equal(15, s.DeadAfterSeconds);
        Assert.Equal("", s.HubBindIp);
        Assert.Equal("Announce interval must be 0-600000 milliseconds (0 turns announces off).", new LmSettings { AnnounceIntervalMs = 600_001 }.Validate());
        Assert.Equal("Seat hold after drop must be 0-600 seconds.", new LmSettings { IdleHoldSeconds = 601 }.Validate());
        Assert.Equal("Hub join retry must be 1-600 seconds.", new LmSettings { JoinRetrySeconds = 0 }.Validate());
        Assert.Equal("Hub quiet timeout must be 1-600 seconds.", new LmSettings { DeadAfterSeconds = 0 }.Validate());
        Assert.Equal("Hub bind IP must be blank or an IPv4 address.", new LmSettings { HubBindIp = "hub.example.com" }.Validate());
        Assert.Null(new LmSettings { AnnounceIntervalMs = 0, IdleHoldSeconds = 0, JoinRetrySeconds = 1, DeadAfterSeconds = 1, HubBindIp = "10.0.0.8" }.Validate());
    }

    [Fact]
    public async Task RelayOptions_gets_the_new_standin_timeouts_and_bind()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-lmnew-" + Guid.NewGuid().ToString("n")[..10]);
        var lockDir = Path.Combine(dir, "locks");
        Directory.CreateDirectory(lockDir);
        await using var lm = new LmModule(dir, new LogFeed())
        {
            Folders = () => new[] { new LmFolderLan("127.0.0.9", "127.0.0.9") },
            LockDir = lockDir,
            Discovery = false,
            HubLister = (_, _) => Task.FromResult<IReadOnlyList<Exvs2LmStandin.Relay.LmListing>>(Array.Empty<Exvs2LmStandin.Relay.LmListing>()),
        };
        var disc = FreeUdpPort();
        var sess = FreeUdpPort();
        await lm.ApplyAsync(new LmSettings
        {
            Mode = LmMode.Local,
            LanIp = "127.0.0.9",
            DetectMs = 0,
            Seats = 4,
            DiscoveryPort = disc,
            SessionPort = sess,
            AnnounceIntervalMs = 2500,
            IdleHoldSeconds = 12,
            JoinRetrySeconds = 8,
            DeadAfterSeconds = 20,
            HubBindIp = "127.0.0.9",
        });
        Assert.Equal(LmState.Running, lm.Status().State);
        var o = lm.LastRelayOptions!;
        Assert.Equal(2500, o.AnnounceIntervalMs);
        Assert.Equal(12_000, o.IdleHoldMs);
        Assert.Equal(8_000, o.JoinRetryMs);
        Assert.Equal(20_000, o.DeadAfterMs);
        Assert.Equal(IPAddress.Parse("127.0.0.9"), o.HubLocalAddress);
        await lm.StopAsync();
        try { Directory.Delete(dir, true); } catch { }
    }

    [Fact]
    public async Task Lm_preview_lists_changes_masks_secrets_and_offers_stop_then_save_when_the_standin_is_running()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/settings", new { lm = new { mode = "off", detectMs = 0, seats = 8 }, relayToken = "sample-relay-token-not-real" });
        var preview = await c.Post("api/op/settings/lm/preview", new { lm = new { mode = "local", detectMs = 0, seats = 4, announceIntervalMs = 1000 }, relayToken = "another-sample-token", lmCode = "sample-join" });
        Assert.True(preview["ok"]!.GetValue<bool>());
        Assert.True(preview["hasLmChanges"]!.GetValue<bool>());
        Assert.True(preview["canConfirm"]!.GetValue<bool>());
        Assert.False(preview["lmRunning"]!.GetValue<bool>());
        Assert.False(preview["stopThenSave"]!.GetValue<bool>());
        var raw = preview.ToJsonString();
        Assert.DoesNotContain("sample-relay-token-not-real", raw);
        Assert.DoesNotContain("another-sample-token", raw);
        Assert.DoesNotContain("sample-join", raw);
        Assert.Contains("Saved", raw);
        Assert.Contains("Replace", raw);
        Assert.Contains("card servers", raw);
        var rows = preview["rows"]!.AsArray();
        Assert.Contains(rows, r => r!["setting"]!.GetValue<string>() == "Seats" && r["before"]!.GetValue<string>() == "8" && r["after"]!.GetValue<string>() == "4");
        Assert.Contains(rows, r => r!["setting"]!.GetValue<string>() == "Relay token" && r["before"]!.GetValue<string>() == "Saved" && r["after"]!.GetValue<string>() == "Replace");
        Assert.Contains(rows, r => r!["setting"]!.GetValue<string>() == "Private LM join code" && r["after"]!.GetValue<string>() == "Replace");
        Assert.Contains(rows, r => r!["setting"]!.GetValue<string>() == "Announce every (ms)");

        c.Rt.TreatLmAsRunning = true;
        var ready = await c.Post("api/op/settings/lm/preview", new { lm = new { mode = "official", detectMs = 0, seats = 4 }, confirmLm = true });
        Assert.True(ready["lmRunning"]!.GetValue<bool>());
        Assert.False(ready["cabsRunning"]!.GetValue<bool>());
        Assert.True(ready["canConfirm"]!.GetValue<bool>());
        Assert.True(ready["stopThenSave"]!.GetValue<bool>());
        Assert.Contains("built-in stand-in", ready["message"]!.GetValue<string>());
        Assert.Contains("no separate window", ready["message"]!.GetValue<string>());
        var saved = await c.Post("api/op/settings", new { lm = new { mode = "official", detectMs = 0, seats = 4 }, confirmLm = true });
        Assert.True(saved["ok"]!.GetValue<bool>());
        Assert.False(c.Rt.TreatLmAsRunning);
        Assert.Equal("official", (await c.Get("api/op/settings"))["lm"]!["mode"]!.GetValue<string>());
        // Without confirmLm the existing save path still works (setup / older tests).
        await c.Post("api/op/settings", new { lm = new { mode = "off", detectMs = 0, seats = 4 } });
        Assert.Equal(4, (await c.Get("api/op/settings"))["lm"]!["seats"]!.GetValue<int>());
    }

    [Fact]
    public async Task Confirmed_lm_save_is_refused_while_a_cab_is_running()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/settings", new { lm = new { mode = "off", detectMs = 0, seats = 8 }, relayToken = "sample-relay-token-not-real" });
        c.Rt.TreatLmAsRunning = true;
        c.Rt.TreatCabsAsRunning = true;
        var blocked = await c.Post("api/op/settings/lm/preview", new { lm = new { mode = "official", detectMs = 0, seats = 4 }, confirmLm = true });
        Assert.True(blocked["lmRunning"]!.GetValue<bool>());
        Assert.True(blocked["cabsRunning"]!.GetValue<bool>());
        Assert.False(blocked["canConfirm"]!.GetValue<bool>());
        Assert.False(blocked["stopThenSave"]!.GetValue<bool>());
        Assert.Contains("cab is running", blocked["message"]!.GetValue<string>());
        var denied = await c.PostRaw("api/op/settings", new { lm = new { mode = "official", detectMs = 0, seats = 4 }, confirmLm = true });
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        var deniedBody = await denied.Content.ReadAsStringAsync();
        Assert.Contains("cab is running", deniedBody);
        Assert.DoesNotContain("sample-relay-token-not-real", deniedBody);
        Assert.Equal("off", (await c.Get("api/op/settings"))["lm"]!["mode"]!.GetValue<string>());
        Assert.True(c.Rt.TreatLmAsRunning);
    }

    [Fact]
    public async Task Confirmed_lm_save_writes_a_backup_and_does_not_store_secrets_in_client_json()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/settings", new { lm = new { mode = "off", detectMs = 0, seats = 16 } });
        var before = await File.ReadAllTextAsync(Path.Combine(c.Data, "client.json"));
        await c.Post("api/op/settings", new { lm = new { mode = "off", detectMs = 0, seats = 6, announceIntervalMs = 8000 }, confirmLm = true });
        var after = await c.Get("api/op/settings");
        Assert.Equal(6, after["lm"]!["seats"]!.GetValue<int>());
        Assert.Equal(8000, after["lm"]!["announceIntervalMs"]!.GetValue<int>());
        var baks = Directory.GetFiles(c.Data, "client.json.bak");
        Assert.NotEmpty(baks);
        Assert.DoesNotContain("relayToken", File.ReadAllText(Path.Combine(c.Data, "client.json")));
        Assert.True(File.Exists(baks[0]));
        _ = before;
    }

    [Fact]
    public void Settings_page_has_the_new_standin_fields_preview_and_secret_status()
    {
        var html = Asset("settings.html");
        var js = Asset("app.js");
        foreach (var id in new[] { "announcems", "idlehold", "joinretry", "deadafter", "hubbindip", "lmpreview", "lmpvcancel", "lmstatus", "lmsettoggle", "saverow", "relaystatelabel", "lmbootg1cabs", "lmbootg2cabs" })
            Assert.Contains($"id=\"{id}\"", html);
        Assert.DoesNotContain("id=\"lmpvok\"", html);
        Assert.DoesNotContain("<dialog id=\"lmpreview\"", html);
        Assert.Contains("Start in this order: card servers", html);
        Assert.Contains("Replace (leave blank to keep)", html);
        Assert.Contains("/api/op/settings/lm/preview", js);
        Assert.Contains("confirmLm", js);
        Assert.Contains("function showLmPreview", js);
        Assert.Contains("pendingLmSave", js);
        Assert.Contains("press Save again", js);
        Assert.Contains("Stop the LM and save", js);
        Assert.Contains("running inside this Client", js);
        Assert.Contains("getElementById(\"save\")", Asset("settings-tabs.js"));
        Assert.Contains("saveBtn.closest(\".row\")", Asset("settings-tabs.js"));
        Assert.DoesNotContain("main.querySelector(\".row.end\")", Asset("settings-tabs.js"));
        Assert.Contains("Saved", html + js);
        Assert.Contains("Not set", html + js);
    }

    [Fact]
    public void Custom_mode_requires_an_existing_exe_and_optional_workdir()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-lmcustom-" + Guid.NewGuid().ToString("n")[..10]);
        var exeDir = Path.Combine(root, "bin");
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(exeDir);
        Directory.CreateDirectory(work);
        var exe = Path.Combine(exeDir, "MyLm.exe");
        File.WriteAllText(exe, "stub");

        Assert.Equal("", new LmSettings().CustomExePath);
        Assert.Equal("Custom LM needs the path to the executable.", new LmSettings { Mode = LmMode.Custom }.Validate());
        Assert.Equal("Custom LM wasn't found at that path. Check the path in Settings.", new LmSettings { Mode = LmMode.Custom, CustomExePath = Path.Combine(root, "missing.exe") }.Validate());
        Assert.Equal("Custom LM path is too long or has a line break.", new LmSettings { CustomExePath = "C:\\lm\n.exe" }.Validate());
        Assert.Equal("Custom LM arguments must be one line of at most 1024 characters.", new LmSettings { CustomExeArgs = "a\nb" }.Validate());
        Assert.Equal("Custom LM working directory wasn't found. Leave it blank to use the exe folder.", new LmSettings { Mode = LmMode.Custom, CustomExePath = exe, CustomExeWorkDir = Path.Combine(root, "no-work") }.Validate());
        Assert.Null(new LmSettings { Mode = LmMode.Custom, CustomExePath = exe, CustomExeArgs = "--port 1", CustomExeWorkDir = work, LmToCabDelaySeconds = 0 }.Validate());
        Assert.Null(new LmSettings { Mode = LmMode.Local, CustomExePath = Path.Combine(root, "missing.exe") }.Validate());
    }

    [Fact]
    public async Task Custom_exe_launches_with_arguments_and_workdir_and_stops_cleanly()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-lmcustomrun-" + Guid.NewGuid().ToString("n")[..10]);
        var exeDir = Path.Combine(root, "bin");
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(exeDir);
        Directory.CreateDirectory(work);
        var exe = Path.Combine(exeDir, "MyLm.exe");
        File.WriteAllText(exe, "stub");
        var host = new FakeLmExeHost();
        await using var lm = new LmModule(root, new LogFeed())
        {
            ExeHost = host,
            Discovery = false,
            OfficialFolders = () => Array.Empty<string>(),
            Folders = () => new[] { new LmFolderLan("10.0.0.2", "10.0.0.1") },
            Adapters = () => Array.Empty<LmLanCandidate>(),
        };

        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Custom, CustomExePath = exe, CustomExeArgs = "--listen 1", CustomExeWorkDir = work, LanIp = "10.0.0.1", DetectMs = 0, LmToCabDelaySeconds = 0 });
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Equal(LmMode.Custom, lm.Status().Mode);
        Assert.Contains("Custom LM started", lm.Status().Message);
        Assert.Equal(Path.GetFullPath(exe), lm.LastExePath);
        Assert.Single(host.Starts);
        Assert.Equal(Path.GetFullPath(exe), host.Starts[0].Exe);
        Assert.Equal(Path.GetFullPath(work), host.Starts[0].Work);
        Assert.Equal("--listen 1", host.Starts[0].Args);

        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Custom, CustomExePath = exe, LanIp = "10.0.0.1", DetectMs = 0, LmToCabDelaySeconds = 0 });
        Assert.Equal(2, host.Starts.Count);
        Assert.Equal(exeDir, host.Starts[1].Work);
        Assert.Equal("", host.Starts[1].Args);
        Assert.Single(host.Stops);

        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Custom, CustomExePath = Path.Combine(root, "gone.exe"), LanIp = "10.0.0.1" });
        Assert.Equal(LmState.Error, lm.Status().State);
        Assert.Contains("wasn't found", lm.Status().Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, host.Stops.Count);

        await lm.StopAsync();
        Assert.Equal(LmState.Off, lm.Status().State);
    }

    [Fact]
    public async Task Lm_preview_lists_custom_exe_fields()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-lmcustompv-" + Guid.NewGuid().ToString("n")[..10]);
        var exeDir = Path.Combine(root, "bin");
        var work = Path.Combine(root, "work");
        Directory.CreateDirectory(exeDir);
        Directory.CreateDirectory(work);
        var exe = Path.Combine(exeDir, "MyLm.exe");
        File.WriteAllText(exe, "stub");
        await using var c = await TestClient.Start();
        await c.Post("api/op/settings", new { lm = new { mode = "off", detectMs = 0, seats = 8 } });
        var preview = await c.Post("api/op/settings/lm/preview", new { lm = new { mode = "custom", customExePath = exe, customExeArgs = "--x", customExeWorkDir = work, detectMs = 0, seats = 8 } });
        Assert.True(preview["ok"]!.GetValue<bool>());
        Assert.True(preview["canConfirm"]!.GetValue<bool>());
        var rows = preview["rows"]!.AsArray();
        Assert.Contains(rows, r => r!["setting"]!.GetValue<string>() == "Mode" && r["after"]!.GetValue<string>() == "Custom exe");
        Assert.Contains(rows, r => r!["setting"]!.GetValue<string>() == "Custom LM exe" && r["after"]!.GetValue<string>().Contains("MyLm.exe"));
        Assert.Contains(rows, r => r!["setting"]!.GetValue<string>() == "Custom LM arguments" && r["after"]!.GetValue<string>() == "--x");
        Assert.Contains(rows, r => r!["setting"]!.GetValue<string>() == "Custom LM working directory" && r["after"]!.GetValue<string>().Contains("work"));

        await c.Post("api/op/settings", new { lm = new { mode = "custom", customExePath = exe, detectMs = 0, seats = 8 } });
        c.Rt.TreatLmAsRunning = true;
        var ready = await c.Post("api/op/settings/lm/preview", new { lm = new { mode = "custom", customExePath = exe, customExeArgs = "--y", detectMs = 0, seats = 8 }, confirmLm = true });
        Assert.True(ready["stopThenSave"]!.GetValue<bool>());
        Assert.Equal(LmSettingsPreview.StopAndSaveCustom, ready["message"]!.GetValue<string>());
    }

    [Fact]
    public void Peer_sync_default_is_on_and_explicit_off_stays_off()
    {
        Assert.True(Exvs2LmStandin.Lm.LmBootSettings.PeerSyncFor(null));
        Assert.True(Exvs2LmStandin.Lm.LmBootSettings.PeerSyncFor(new Exvs2LmStandin.Lm.LmBootSettings()));
        Assert.True(new Exvs2LmStandin.Lm.LmBootSettings().PeerSyncOn);
        Assert.False(Exvs2LmStandin.Lm.LmBootSettings.PeerSyncFor(new Exvs2LmStandin.Lm.LmBootSettings { PeerSync = false }));

        var html = Asset("settings.html");
        Assert.Contains("<select id=\"lmbootpeersync\"><option value=\"\">Default (on)</option><option value=\"1\">On</option><option value=\"0\">Off</option></select>", html);
        Assert.DoesNotContain("Default (off)", html);
        Assert.Contains("It is on by default so every cab lists the others on Team Select", html);
        Assert.Contains("A single cab is unaffected", html);

        var js = Asset("app.js");
        Assert.Contains("b.peerSync = v === \"\" ? null : v === \"1\"", js);
        Assert.Contains("put(\"#lmbootpeersync\", b.peerSync == null ? \"\" : b.peerSync ? \"1\" : \"0\")", js);

        var en = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!;
        Assert.Equal("Default (on)", en["settings.default_on_peer_sync"]);
        Assert.StartsWith("Peer sync makes the built-in LM", en["settings.peer_sync_hint"]);
        Assert.Contains("on by default", en["settings.peer_sync_hint"]);
        foreach (var loc in new[] { "ja", "ko", "zh-Hant", "zh-Hans" })
        {
            var tr = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{loc}.json"))!;
            Assert.NotEqual(en["settings.default_on_peer_sync"], tr["settings.default_on_peer_sync"]);
            Assert.NotEqual(en["settings.peer_sync_hint"], tr["settings.peer_sync_hint"]);
        }
    }
    }
