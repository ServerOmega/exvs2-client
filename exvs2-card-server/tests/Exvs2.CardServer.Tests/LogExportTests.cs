using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-29] Log export: redaction, file selection, Settings / Status UI, and /api/op/logs/export.</summary>
public class LogExportTests : IDisposable
{
    // [2026-12-14] The network section would otherwise probe this machine (adapters, PowerShell) in every export test.
    public LogExportTests() { LogExportNetwork.SnapshotOverride = () => LogExportNetwork.Blank(); }

    public void Dispose()
    {
        LogExportNetwork.SnapshotOverride = null;
        LogExportNetwork.RunOverride = null;
        LogExportNetwork.RegistryOverride = null;
        ClientLogExport.DownloadsDirectoryOverride = null;
        ClientLogExport.Now = null;
        ClientLogExport.SessionStartOverride = null;
        LogExportHardware.SnapshotOverride = null;
        LogExportHardware.RunOverride = null;
        LogExportHardware.ResetCache();
    }

    const string Access = "12345678901234567890";
    const string Chip = "AABBCCDDEEFF00112233445566778899";
    const string Token = "super-secret-relay-token-value";

    [Fact]
    public void Redactor_strips_secrets_cards_and_optional_ips()
    {
        var raw = string.Join("\n", new[]
        {
            "accessCode=" + Access,
            "chipId=" + Chip,
            "password=hunter2",
            "tagSecret: " + Token,
            "inviteCode=JOIN-ME-NOW",
            "Authorization: Bearer abcdef0123456789",
            "token = \"abc-xyz\"",
            "peer 8.8.8.8 and lan 192.168.1.50 and loop 127.0.0.1",
            "standalone " + Access + " and " + Chip,
        });
        var keptIps = LogExportRedactor.Text(raw, redactIps: false);
        Assert.DoesNotContain(Access, keptIps);
        Assert.DoesNotContain(Chip, keptIps);
        Assert.DoesNotContain("hunter2", keptIps);
        Assert.DoesNotContain(Token, keptIps);
        Assert.DoesNotContain("JOIN-ME-NOW", keptIps);
        Assert.DoesNotContain("abcdef0123456789", keptIps);
        Assert.DoesNotContain("abc-xyz", keptIps);
        Assert.Contains(LogExportRedactor.CardId, keptIps);
        Assert.Contains(LogExportRedactor.Secret, keptIps);
        Assert.Contains("8.8.8.8", keptIps);
        Assert.Contains("192.168.1.50", keptIps);
        Assert.Contains("127.0.0.1", keptIps);

        var noIps = LogExportRedactor.Text(raw, redactIps: true);
        Assert.DoesNotContain("8.8.8.8", noIps);
        Assert.DoesNotContain("192.168.1.50", noIps);
        Assert.Contains("127.0.0.1", noIps);
        Assert.Contains(LogExportRedactor.Ip, noIps);
    }

    [Fact]
    public void Redactor_strips_server_json_secret_fields()
    {
        var json = """
            {
              "name": "My cab",
              "tagSecret": "live-secret-value",
              "inviteCode": "INVITE99",
              "password": "op-pass",
              "matchmaking": { "token": "mm-token-secret", "label": "Home" }
            }
            """;
        var outp = LogExportRedactor.JsonConfig(json, redactIps: false);
        Assert.DoesNotContain("live-secret-value", outp);
        Assert.DoesNotContain("INVITE99", outp);
        Assert.DoesNotContain("op-pass", outp);
        Assert.DoesNotContain("mm-token-secret", outp);
        Assert.Contains("My cab", outp);
        Assert.Contains("Home", outp);
        Assert.Contains(LogExportRedactor.Secret, outp);
        Assert.True(LogExportRedactor.LooksLikeJsonConfig("server.json"));
        Assert.True(LogExportRedactor.LooksLikeJsonConfig("cardserver.json"));
        Assert.True(LogExportRedactor.LooksLikeJsonConfig("client.json"));
    }

    [Fact]
    public void Plan_selects_logs_and_inis_and_skips_exe_dll_shaders_backups()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-logexport-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(root);
        try
        {
            var data = Path.Combine(root, "data");
            var logs = Path.Combine(data, "logs");
            Directory.CreateDirectory(logs);
            File.WriteAllText(Path.Combine(logs, "cardserver-20261129.jsonl"), """{"t":"2026-11-29T12:00:00Z","msg":"hello"}""" + "\n");
            File.WriteAllText(Path.Combine(logs, "lm-traffic-20261129.jsonl"), """{"t":"2026-11-29T12:00:00Z","rpc":"ping"}""" + "\n");
            File.WriteAllText(Path.Combine(data, "client.json"), """{"lm":{"mode":"off","token":"hide-me"}}""");
            File.WriteAllText(Path.Combine(data, "tag.secret"), "must-not-appear");
            File.WriteAllText(Path.Combine(root, "cardserver.json"), """{"listen":{"game":"http://127.0.0.1:28080"},"tagSecret":"cfg-secret"}""");

            var cab = Path.Combine(root, "CAB1");
            Directory.CreateDirectory(cab);
            File.WriteAllText(Path.Combine(cab, "xinput-hook.log"), "RESULT 3/3 patched accessCode=" + Access + "\n");
            File.WriteAllText(Path.Combine(cab, "xinput-hook.ini"), "[hook]\r\nLog=1\r\n");
            File.WriteAllText(Path.Combine(cab, "exvs2-frametiming.ini"), "RenderLog=0\r\n");
            File.WriteAllText(Path.Combine(cab, "exvs2-frametiming.log"), "frame 1\n");
            File.WriteAllText(Path.Combine(cab, "exvs2-render-battle.log"), "GPU draws\n");
            File.WriteAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName), new byte[] { 1, 2, 3, 4 });
            File.WriteAllBytes(Path.Combine(cab, "vsac29_Release.exe"), new byte[] { 9 });
            Directory.CreateDirectory(Path.Combine(cab, "rs3a-shaders"));
            File.WriteAllText(Path.Combine(cab, "rs3a-shaders", "dump.dxbc"), "shader");
            File.WriteAllText(Path.Combine(cab, "rs3a-shaders.log"), "should be excluded by name? wait this is a log named rs3a");
            Directory.CreateDirectory(Path.Combine(cab, "exvs2-backups"));
            File.WriteAllText(Path.Combine(cab, "exvs2-backups", "xinput-hook.ini"), "old");
            File.WriteAllText(Path.Combine(cab, "card.ini"), "[card]\r\naccessCode=" + Access + "\r\nchipId=" + Chip + "\r\n");

            var now = new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.FromHours(-8));
            ClientLogExport.Now = () => now;
            ClientLogExport.SessionStartOverride = now.AddHours(-1);
            var o = new LogExportOptions { Range = "all", IncludeRender = false, RedactIps = true, MaxMb = 50 };
            var cabs = new[] { new LogExportCab("CAB1", "abc", cab, "abcd1234", "Proton") };
            var feed = new[] { new LogLine(1, now, "info", "client", "started token=" + Token) };
            var sys = "EXVS2 Client log export\nHook SHA-256:\n  CAB1: abcd1234\n";
            var plan = ClientLogExport.BuildPlan(data, Path.Combine(root, "cardserver.json"), cabs, feed, o, sys, now);

            string[] included = plan.Files.Where(f => f.Included).Select(f => f.ZipPath).ToArray();
            Assert.Contains("system-info.txt", included);
            Assert.Contains("client/log-feed.txt", included);
            Assert.Contains("logs/cardserver-20261129.jsonl", included);
            Assert.Contains("logs/lm-traffic-20261129.jsonl", included);
            Assert.Contains("config/cardserver.json", included);
            Assert.Contains("config/client.json", included);
            Assert.Contains("cabs/CAB1/xinput-hook.log", included);
            Assert.Contains("cabs/CAB1/xinput-hook.ini", included);
            Assert.Contains("cabs/CAB1/exvs2-frametiming.ini", included);
            Assert.Contains("cabs/CAB1/exvs2-frametiming.log", included);
            Assert.DoesNotContain(included, p => p.Contains(ExeFingerprints.HookDllName, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(included, p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(included, p => p.Contains("rs3a-shader", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(included, p => p.Contains("exvs2-backups", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(included, p => p.EndsWith("card.ini", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(included, p => p.Contains("tag.secret", StringComparison.OrdinalIgnoreCase));
            var render = plan.Files.Single(f => f.ZipPath.EndsWith("exvs2-render-battle.log"));
            Assert.False(render.Included);
            Assert.Equal("render logs off", render.SkipReason);

            o.IncludeRender = true;
            var withRender = ClientLogExport.BuildPlan(data, Path.Combine(root, "cardserver.json"), cabs, feed, o, sys, now);
            Assert.Contains(withRender.Files, f => f.Included && f.ZipPath.EndsWith("exvs2-render-battle.log"));

            var zip = ClientLogExport.ZipWithFeed(plan, o, LogExportRedactor.Text("started token=" + Token, true));
            using var ms = new MemoryStream(zip);
            using var z = new ZipArchive(ms, ZipArchiveMode.Read);
            var names = z.Entries.Select(e => e.FullName.Replace('\\', '/')).ToList();
            Assert.Contains("system-info.txt", names);
            Assert.Contains("manifest.txt", names);
            Assert.DoesNotContain(names, n => n.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            string Read(string n)
            {
                using var s = z.GetEntry(n)!.Open();
                using var r = new StreamReader(s);
                return r.ReadToEnd();
            }
            var hook = Read("cabs/CAB1/xinput-hook.log");
            Assert.DoesNotContain(Access, hook);
            var cfg = Read("config/cardserver.json");
            Assert.DoesNotContain("cfg-secret", cfg);
            var client = Read("config/client.json");
            Assert.DoesNotContain("hide-me", client);
            var feedOut = Read("client/log-feed.txt");
            Assert.DoesNotContain(Token, feedOut);
            Assert.Contains("abcd1234", Read("system-info.txt"));
            var manifest = Read("manifest.txt");
            Assert.Contains("Hook DLLs:", manifest);
            Assert.Contains("SHA-256 abcd1234", manifest);
            Assert.Contains("path\tsize\tkind\tstatus", manifest);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Plan_applies_time_range_and_size_cap()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-logexport-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(root);
        try
        {
            var data = Path.Combine(root, "data");
            var logs = Path.Combine(data, "logs");
            Directory.CreateDirectory(logs);
            var oldF = Path.Combine(logs, "cardserver-20261101.jsonl");
            var newF = Path.Combine(logs, "cardserver-20261129.jsonl");
            File.WriteAllText(oldF, """{"t":"2026-11-01T00:00:00Z","msg":"old"}""" + "\n");
            File.WriteAllText(newF, """{"t":"2026-11-29T12:00:00Z","msg":"new"}""" + "\n");
            File.SetLastWriteTimeUtc(oldF, new DateTime(2026, 11, 1, 12, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(newF, new DateTime(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc));

            var now = new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero);
            var o = new LogExportOptions { Range = "24h", IncludeRender = false, RedactIps = true, MaxMb = 50 };
            var plan = ClientLogExport.BuildPlan(data, null, Array.Empty<LogExportCab>(), Array.Empty<LogLine>(), o, "info", now);
            var names = plan.Files.Where(f => f.Included).Select(f => f.ZipPath).ToArray();
            Assert.Contains("logs/cardserver-20261129.jsonl", names);
            var old = plan.Files.Single(f => f.ZipPath.EndsWith("cardserver-20261101.jsonl"));
            Assert.False(old.Included);
            Assert.Equal("outside time range", old.SkipReason);

            // Size cap: a large hook log is skipped after higher-priority files fill the cap.
            var cab = Path.Combine(root, "CAB1");
            Directory.CreateDirectory(cab);
            File.WriteAllBytes(Path.Combine(cab, "xinput-hook.log"), new byte[80_000]);
            var cabs = new[] { new LogExportCab("CAB1", "id", cab, null, null) };
            o = new LogExportOptions { Range = "all", IncludeRender = false, RedactIps = false, MaxMb = 1 };
            // 1 MB cap is huge for 80k — use CapItems directly with a tight cap.
            var loose = ClientLogExport.BuildPlan(data, null, cabs, Array.Empty<LogLine>(), o, "info", now);
            var list = loose.Files.ToList();
            ClientLogExport.CapItems(list, 2000);
            Assert.Contains(list, f => f.Kind == "system" && f.Included);
            Assert.Contains(list, f => f.Kind == "hook" && !f.Included && f.SkipReason == "over size cap");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Session_export_always_includes_the_latest_hook_log_live_file_and_ini_of_a_ticked_cab()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-logexport-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(root);
        try
        {
            var data = Path.Combine(root, "data"); Directory.CreateDirectory(data);
            var cab = Path.Combine(root, "CAB1"); Directory.CreateDirectory(cab);
            // The run that froze ended before the Client was restarted: all of these files are older than this session.
            var old = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
            foreach (var n in new[] { "xinput-hook.log", "xinput-hook-live.json", "xinput-hook.ini", "xinput-hook-trace.log", "exvs2-frametiming.ini" })
            {
                var f = Path.Combine(cab, n); File.WriteAllText(f, "x\n"); File.SetLastWriteTimeUtc(f, old);
            }
            var now = new DateTimeOffset(2026, 12, 6, 8, 0, 0, TimeSpan.Zero);
            var o = new LogExportOptions { Range = "session", IncludeRender = false, RedactIps = true, MaxMb = 50 };
            var plan = ClientLogExport.BuildPlan(data, null, new[] { new LogExportCab("CAB1", "id", cab, null, null) }, Array.Empty<LogLine>(), o, "info", now);
            foreach (var n in new[] { "xinput-hook.log", "xinput-hook-live.json", "xinput-hook.ini" })
                Assert.True(plan.Files.Single(f => f.ZipPath.EndsWith("/" + n)).Included, n);
            // other old files still follow the range
            Assert.Equal("outside time range", plan.Files.Single(f => f.ZipPath.EndsWith("xinput-hook-trace.log")).SkipReason);
            Assert.Equal("outside time range", plan.Files.Single(f => f.ZipPath.EndsWith("exvs2-frametiming.ini")).SkipReason);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Settings_and_status_have_the_export_ui()
    {
        var settings = Encoding.UTF8.GetString(ClientWeb.Asset("settings.html")!);
        var tabs = Encoding.UTF8.GetString(ClientWeb.Asset("settings-tabs.js")!);
        var index = Encoding.UTF8.GetString(ClientWeb.Asset("index.html")!);
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("log-export.js")!);
        Assert.Contains("data-stab=\"export\"", settings);
        Assert.Contains("id=\"exrange\"", settings);
        Assert.Contains("id=\"exrender\"", settings);
        Assert.Contains("id=\"excap\"", settings);
        Assert.Contains("id=\"exips\"", settings);
        Assert.Contains("id=\"expreview\"", settings);
        Assert.Contains("id=\"exdownload\"", settings);
        Assert.Contains("id=\"exsave\"", settings);
        Assert.Contains("/log-export.js", settings);
        Assert.Contains("[\"export\", \"Export logs\"]", tabs);
        Assert.Contains("id === \"export\"", tabs);
        Assert.Contains("export", ClientWeb.SettingsTabs);
        Assert.Contains("id=\"helpsec\"", index);
        Assert.Contains("href=\"/settings/export\"", index);
        Assert.Contains("Export logs", index);
        Assert.Contains("/api/op/logs/export", js);
        Assert.Contains("destination: \"downloads\"", js);
    }

    [Fact]
    public async Task Api_previews_and_saves_a_redacted_zip()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/settings", new { completeSetup = true, name = "Log Export Test" });
        var folder = ParityFixtures.GameFolder(c.Dir, "CAB1");
        File.WriteAllText(Path.Combine(folder, "xinput-hook.log"), "hook start accessCode=" + Access + " ip=192.168.10.20\n");
        File.WriteAllText(Path.Combine(folder, "xinput-hook.ini"), "[hook]\r\nLog=1\r\n");
        File.WriteAllBytes(Path.Combine(folder, ExeFingerprints.HookDllName), new byte[] { 7, 7, 7 });
        await c.Post("api/op/games/add", new { path = folder, name = "CAB1" });
        c.Rt.Log.Info("client", "relay token=" + Token);

        var prev = await c.Get("api/op/logs/export/preview?range=all&includeRender=false&redactIps=true&maxMb=50");
        Assert.True((prev["files"] as JsonArray)!.Count > 0);
        Assert.Contains((prev["files"] as JsonArray)!, f => f!["path"]!.GetValue<string>().EndsWith("xinput-hook.log") && f["included"]!.GetValue<bool>());
        Assert.DoesNotContain((prev["files"] as JsonArray)!, f => f!["path"]!.GetValue<string>().EndsWith(".dll", StringComparison.OrdinalIgnoreCase) && f["included"]!.GetValue<bool>());

        var dest = Path.Combine(c.Dir, "Downloads");
        ClientLogExport.DownloadsDirectoryOverride = () => dest;
        var saved = await c.Post("api/op/logs/export", new { range = "all", includeRender = false, redactIps = true, maxMb = 50, destination = "downloads" });
        Assert.True(saved["ok"]!.GetValue<bool>());
        var path = saved["path"]!.GetValue<string>();
        Assert.True(File.Exists(path));
        Assert.StartsWith(dest, path);
        using (var z = ZipFile.OpenRead(path))
        {
            Assert.DoesNotContain(z.Entries, e => e.FullName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            var hook = z.GetEntry(z.Entries.First(e => e.FullName.Replace('\\', '/').EndsWith("xinput-hook.log")).FullName)!;
            using var s = hook.Open();
            using var r = new StreamReader(s);
            var text = r.ReadToEnd();
            Assert.DoesNotContain(Access, text);
            Assert.DoesNotContain("192.168.10.20", text);
        }

        var rebind = new HttpRequestMessage(HttpMethod.Get, "api/op/logs/export/preview");
        rebind.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.SendAsync(rebind)).StatusCode);
        using var bare = new HttpClient { BaseAddress = c.Http.BaseAddress };
        var csrf = await bare.PostAsync("api/op/logs/export", new StringContent("{\"range\":\"all\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, csrf.StatusCode);

        var dl = await c.PostRaw("api/op/logs/export", new { range = "all", includeRender = false, redactIps = true, maxMb = 50, destination = "download" });
        Assert.Equal(HttpStatusCode.OK, dl.StatusCode);
        Assert.Equal("application/zip", dl.Content.Headers.ContentType?.MediaType);
        var bytes = await dl.Content.ReadAsByteArrayAsync();
        Assert.True(bytes.Length > 20);
        Assert.Equal((byte)'P', bytes[0]); // PK zip magic
        Assert.Equal((byte)'K', bytes[1]);
    }

    [Fact]
    public void Redactor_replaces_user_profile_path_segments()
    {
        Assert.Equal(@"C:\Users\[user]\exvs2", LogExportRedactor.UserPath(@"C:\Users\someone\exvs2"));
        Assert.Equal("/home/[user]/games", LogExportRedactor.UserPath("/home/someoneelse/games"));
        Assert.Equal("/Users/[user]/games", LogExportRedactor.UserPath("/Users/someoneelse/games"));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var red = LogExportRedactor.UserPath(Path.Combine(home, "Games", "EXVS2"));
            Assert.StartsWith("~", red);
            var user = Environment.UserName;
            if (!string.IsNullOrWhiteSpace(user))
                Assert.DoesNotContain(Path.DirectorySeparatorChar + user + Path.DirectorySeparatorChar, red, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void HookIdentity_labels_official_and_custom_builds()
    {
        ClientLogExport.HookIdentity(ExeFingerprints.CurrentHookDllSha256, null, null, out var label, out var kind);
        Assert.Equal("1.3.21", label);
        Assert.Equal("official", kind);
        Assert.Equal("1.3.21", ClientLogExport.OfficialHookVersion);

        // [0.1.0-pre.23] the pre.22 hook 1.3.20 is still official and keeps its version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook1320Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.20", label);
        Assert.Equal("official", kind);

        // [0.1.0-pre.22] the pre.21 hook 1.3.19 is still official and keeps its version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook1319Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.19", label);
        Assert.Equal("official", kind);

        // [0.1.0-pre.21] the pre.20 hook 1.3.18 is still official and keeps its version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook1318Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.18", label);
        Assert.Equal("official", kind);

        // [0.1.0-pre.20] the pre.19 hook 1.3.17 is still official and keeps its version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook1317Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.17", label);
        Assert.Equal("official", kind);

        // [0.1.0-pre.19] the pre.18 hook 1.3.16 is still official and keeps its version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook1316Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.16", label);
        Assert.Equal("official", kind);

        // [0.1.0-pre.18] the pre.16 / pre.17 hook 1.3.15 is still official and keeps its version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook1315Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.15", label);
        Assert.Equal("official", kind);

        // [0.1.0-pre.16] the pre.15 hook 1.3.14 is still official and keeps its version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook1314Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.14", label);
        Assert.Equal("official", kind);

        // [0.1.0-pre.15] the pre.13 / pre.14 hook 1.3.13 is still official and keeps its version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook1313Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.13", label);
        Assert.Equal("official", kind);

        // [0.1.0-pre.13] the 1.3.12 test hook is still official and keeps its version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook1312Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.12", label);
        Assert.Equal("official", kind);

        // [2026-12-13] the pre.12 hook 1.3.11 is still official and keeps its public version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook1311Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.11", label);
        Assert.Equal("official", kind);

        // [0.1.0-pre.12] the pre.11 hook 1.3.10 is still official and keeps its public version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook1310Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.10", label);
        Assert.Equal("official", kind);

        // [0.1.0-pre.11] the pre.10 hook 1.3.9 is still official and keeps its public version, even while the Client hook folder still holds it
        ClientLogExport.HookIdentity(ExeFingerprints.Hook139Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.9", label);
        Assert.Equal("official", kind);
        ClientLogExport.HookIdentity(ExeFingerprints.Hook139Sha256, null, ExeFingerprints.Hook139Sha256, out label, out kind);
        Assert.Equal("1.3.9", label);

        // [0.1.0-pre.10] the pre.9 hook 1.3.8 is still official and keeps its public version, even while the Client hook folder still holds it
        ClientLogExport.HookIdentity(ExeFingerprints.Hook138Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.8", label);
        Assert.Equal("official", kind);
        ClientLogExport.HookIdentity(ExeFingerprints.Hook138Sha256, null, ExeFingerprints.Hook138Sha256, out label, out kind);
        Assert.Equal("1.3.8", label);

        // [0.1.0-pre.9] the pre.8 hook 1.3.7 is still official and keeps its public version, even while the Client hook folder still holds it
        ClientLogExport.HookIdentity(ExeFingerprints.Hook137Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.7", label);
        Assert.Equal("official", kind);
        ClientLogExport.HookIdentity(ExeFingerprints.Hook137Sha256, null, ExeFingerprints.Hook137Sha256, out label, out kind);
        Assert.Equal("1.3.7", label);

        // [0.1.0-pre.8] the pre.7 hook 1.3.6 is still official and keeps its public version, even while the Client hook folder still holds it
        ClientLogExport.HookIdentity(ExeFingerprints.Hook136Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.6", label);
        Assert.Equal("official", kind);
        ClientLogExport.HookIdentity(ExeFingerprints.Hook136Sha256, null, ExeFingerprints.Hook136Sha256, out label, out kind);
        Assert.Equal("1.3.6", label);

        // [0.1.0-pre.7] the pre.6 hook 1.3.5-nnm1 is still official and keeps its public version
        ClientLogExport.HookIdentity(ExeFingerprints.HookNnm1Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.5-nnm1", label);
        Assert.Equal("official", kind);

        // [0.1.0-pre.6] the 1.3.5 release hook is still official and keeps its public version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook135Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.5", label);
        Assert.Equal("official", kind);

        // 1.3.4 with and without spike hold are still official and keep their own public version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook134Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.4", label);
        Assert.Equal("official", kind);
        ClientLogExport.HookIdentity(ExeFingerprints.Hook134Hold1Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.4", label);
        Assert.Equal("official", kind);

        // 1.3.3 is still official and keeps its own public version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook133Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.3", label);
        Assert.Equal("official", kind);

        // the pre.4 hook is still official and keeps its own public version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook132Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.2", label);
        Assert.Equal("official", kind);

        // [0.1.0-pre.4] the pre.3 hook is still official and keeps its own public version
        ClientLogExport.HookIdentity(ExeFingerprints.Hook131Sha256, null, null, out label, out kind);
        Assert.Equal("1.3.1", label);
        Assert.Equal("official", kind);

        ClientLogExport.HookIdentity("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", null, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", out label, out kind);
        Assert.Equal("1.3.21", label);
        Assert.Equal("official", kind);

        ClientLogExport.HookIdentity("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", null, null, out label, out kind);
        Assert.Null(label);
        Assert.Equal("custom/dev build", kind);

        ClientLogExport.HookIdentity(null, null, null, out label, out kind);
        Assert.Null(label);
        Assert.Null(kind);

        var line = ClientLogExport.HookLine(new LogExportCab("Test", "id", "/tmp", ExeFingerprints.CurrentHookDllSha256, "Windows (native)", "1.3.1", "official", "IB-1.13-b106547", true));
        Assert.Contains("SHA-256 " + ExeFingerprints.CurrentHookDllSha256, line);
        Assert.Contains("1.3.1", line);
        Assert.Contains("official", line);
        Assert.DoesNotContain("delay netcode", line, StringComparison.OrdinalIgnoreCase);
        var custom = ClientLogExport.HookLine(new LogExportCab("Other", "id2", "/tmp", "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", null, null, "custom/dev build"));
        Assert.Contains("custom/dev build", custom);
    }

    [Fact]
    public void SystemInfo_includes_hardware_and_clear_folder_labels()
    {
        LogExportHardware.SnapshotOverride = () => new LogExportHardware.HardwareSnapshot(
            "AMD Ryzen 7 9800X3D (8 cores, 16 threads)",
            "NVIDIA GeForce RTX 4090 (driver 32.0.15.7602)",
            "32 GB total, 20 GB available",
            "Windows 11 Pro (24H2, build 26100.1)",
            new[] { new LogExportHardware.DisplayInfo("3840x2160", "144 Hz", "on") },
            new[] { new LogExportHardware.DiskInfo("E:", "400 GB", "2 TB") },
            ".NET 8.0.11",
            "Ethernet",
            null, null, null);

        var now = new DateTimeOffset(2026, 12, 4, 18, 34, 49, TimeSpan.FromHours(-8));
        var o = new LogExportOptions { Range = "all", IncludeRender = false, RedactIps = true, MaxMb = 50 };
        var cabs = new[]
        {
            new LogExportCab("2", "a", @"C:\Users\someone\games\Test", ExeFingerprints.CurrentHookDllSha256, "Windows (native)", "1.3.1", "official", "IB-1.13-b106547", true),
            new LogExportCab("Spare", "b", @"E:\Games\Spare", null, "Windows (native)", null, null, null, false),
        };
        var text = ClientLogExport.SystemInfoText(cabs, o, now, null, "0.1.0-pre.2");
        Assert.Contains("Game folders: 2", text);
        Assert.Contains("Cabs ticked for Play: 1", text);
        Assert.DoesNotContain("\nFolders: ", text);
        Assert.DoesNotContain("\nCabs: ", text);
        Assert.Contains("CPU: AMD Ryzen 7 9800X3D (8 cores, 16 threads)", text);
        Assert.Contains("GPU: NVIDIA GeForce RTX 4090 (driver 32.0.15.7602)", text);
        Assert.Contains("RAM: 32 GB total, 20 GB available", text);
        Assert.Contains("OS edition: Windows 11 Pro (24H2, build 26100.1)", text);
        Assert.Contains(".NET: .NET 8.0.11", text);
        Assert.Contains("Network: Ethernet", text);
        Assert.Contains("3840x2160 @ 144 Hz, HDR on", text);
        Assert.Contains("E: 400 GB free of 2 TB", text);
        Assert.Contains("IB-1.13-b106547", text);
        Assert.Contains("Spare: unknown", text);
        Assert.Contains("SHA-256 " + ExeFingerprints.CurrentHookDllSha256, text);
        Assert.Contains("(1.3.1, official)", text);
        Assert.Contains("Spare: (no hook DLL)", text);
        Assert.DoesNotContain(@"C:\Users\someone", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("8.8.8.8", text);
        Assert.DoesNotContain("delay netcode", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Redact IPs: yes", text);

        LogExportHardware.SnapshotOverride = () => throw new InvalidOperationException("probe failed");
        var fallback = ClientLogExport.SystemInfoText(cabs, o, now, null, "0.1.0-pre.2");
        Assert.Contains("Game folders: 2", fallback);
        Assert.Contains("CPU: unknown", fallback);
        Assert.Contains("GPU: unknown", fallback);
        Assert.Contains("RAM: unknown", fallback);
    }

    [Fact]
    public void Hardware_collect_never_throws_and_uses_unknown_for_misses()
    {
        LogExportHardware.RunOverride = (_, _, _) => throw new InvalidOperationException("no helper");
        var snap = LogExportHardware.Collect(Array.Empty<string>());
        Assert.False(string.IsNullOrWhiteSpace(snap.Cpu));
        Assert.False(string.IsNullOrWhiteSpace(snap.Gpu));
        Assert.False(string.IsNullOrWhiteSpace(snap.Ram));
        Assert.False(string.IsNullOrWhiteSpace(snap.Os));
        Assert.False(string.IsNullOrWhiteSpace(snap.DotNet));
        Assert.False(string.IsNullOrWhiteSpace(snap.Network));
        Assert.DoesNotContain("serial", (snap.Cpu + snap.Gpu + snap.Ram + snap.Os + snap.Network).ToLowerInvariant());

        LogExportHardware.SnapshotOverride = () => throw new InvalidOperationException("boom");
        var stillWorks = LogExportHardware.Collect(null);
        Assert.False(string.IsNullOrWhiteSpace(stillWorks.Cpu));
        Assert.Equal(LogExportHardware.Unknown, stillWorks.Cpu);
        Assert.Equal(LogExportHardware.Unknown, LogExportHardware.Blank().Cpu);
        LogExportHardware.SnapshotOverride = null;

        var root = Path.Combine(Path.GetTempPath(), "exvs2-hw-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var disks = LogExportHardware.Collect(new[] { root }).Disks;
            Assert.NotEmpty(disks);
            Assert.Contains("free of", disks[0].Free + " free of " + disks[0].Total);
            Assert.DoesNotContain(":", disks[0].Free); // values are like "1.2 GB", drive letter is separate
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Manifest_and_system_info_include_hook_sha_and_game_build()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-logexport-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(root);
        try
        {
            var data = Path.Combine(root, "data");
            Directory.CreateDirectory(Path.Combine(data, "logs"));
            var cab = Path.Combine(root, "Test");
            Directory.CreateDirectory(cab);
            File.WriteAllBytes(Path.Combine(cab, "vsac29_Release.exe"), new byte[] { 1 });
            Assert.Equal("IB-1.13-b106547", ClientLogExport.GameBuildOf(cab));

            var now = new DateTimeOffset(2026, 12, 4, 18, 34, 49, TimeSpan.FromHours(-8));
            var o = new LogExportOptions { Range = "all", IncludeRender = false, RedactIps = true, MaxMb = 50 };
            var cabs = new[]
            {
                new LogExportCab("Test", "id", cab, ExeFingerprints.CurrentHookDllSha256, "Windows (native)", "1.3.1", "official", "IB-1.13-b106547", true),
            };
            LogExportHardware.SnapshotOverride = () => LogExportHardware.Blank();
            var sys = ClientLogExport.SystemInfoText(cabs, o, now, null, "0.1.0-pre.2");
            var plan = ClientLogExport.BuildPlan(data, null, cabs, Array.Empty<LogLine>(), o, sys, now);
            var man = ClientLogExport.ManifestText(plan);
            Assert.Contains("Hook DLLs:", man);
            Assert.Contains("SHA-256 " + ExeFingerprints.CurrentHookDllSha256, man);
            Assert.Contains("1.3.1", man);
            Assert.Contains("official", man);

            var zip = ClientLogExport.ZipWithFeed(plan, o, "feed");
            using var ms = new MemoryStream(zip);
            using var z = new ZipArchive(ms, ZipArchiveMode.Read);
            string Read(string n)
            {
                using var s = z.GetEntry(n)!.Open();
                using var r = new StreamReader(s);
                return r.ReadToEnd();
            }
            var mz = Read("manifest.txt");
            Assert.Contains("SHA-256 " + ExeFingerprints.CurrentHookDllSha256, mz);
            Assert.Contains("(1.3.1, official)", mz);
            var info = Read("system-info.txt");
            Assert.Contains("Game folders: 1", info);
            Assert.Contains("Cabs ticked for Play: 1", info);
            Assert.Contains("IB-1.13-b106547", info);
            Assert.Contains("Hardware:", info);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
