using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06] Before a cab (or the official LM) starts, comment out InterfaceName when IpAddress is also set.</summary>
public class ConfigConflictFixTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-netif-" + Guid.NewGuid().ToString("n")[..10]);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    static byte[] Utf8(string s, bool bom = false)
    {
        var body = Encoding.UTF8.GetBytes(s);
        return bom ? new byte[] { 0xEF, 0xBB, 0xBF }.Concat(body).ToArray() : body;
    }

    static string Text(byte[] b)
    {
        var i = b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF ? 3 : 0;
        return Encoding.UTF8.GetString(b, i, b.Length - i);
    }

    static bool HasBom(byte[] b) => b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;

    string FilePath(string name = "config.ini")
    {
        Directory.CreateDirectory(_root);
        return Path.Combine(_root, name);
    }

    [Fact]
    public void Rewrite_comments_InterfaceName_when_both_keys_are_set_and_keeps_IpAddress()
    {
        var src = Utf8("[config]\r\nserial=AbC9\r\nInterfaceName=Ethernet\r\nIpAddress=192.168.0.10\r\nServer=127.0.0.1:28080\r\n");
        var next = ConfigConflictFix.Rewrite(src);
        Assert.NotNull(next);
        var text = Text(next!);
        Assert.Contains(";InterfaceName=Ethernet", text);
        Assert.DoesNotContain("\nInterfaceName=Ethernet", "\n" + text.Replace("\r\n", "\n"));
        Assert.Contains("IpAddress=192.168.0.10", text);
        Assert.Contains("serial=AbC9", text);
        Assert.Contains("Server=127.0.0.1:28080", text);
        Assert.False(HasBom(next!));
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
        var ini = IniText.Parse(next!);
        Assert.Null(ini.Get("config", "InterfaceName"));
        Assert.Equal("192.168.0.10", ini.Get("config", "IpAddress"));
    }

    [Theory]
    [InlineData("[config]\r\nIpAddress=192.168.0.10\r\n")]
    [InlineData("[config]\r\nInterfaceName=Ethernet\r\n")]
    [InlineData("[config]\r\nInterfaceName=\r\nIpAddress=192.168.0.10\r\n")]
    [InlineData("[config]\r\nInterfaceName=Ethernet\r\nIpAddress=\r\n")]
    [InlineData("[config]\r\nInterfaceName=  \r\nIpAddress=192.168.0.10\r\n")]
    [InlineData("[display]\r\nInterfaceName=Ethernet\r\n[config]\r\nIpAddress=192.168.0.10\r\n")]
    public void Rewrite_does_nothing_when_only_one_key_is_set_or_a_value_is_empty(string body)
    {
        var src = Utf8(body);
        Assert.Null(ConfigConflictFix.Rewrite(src));
    }

    [Fact]
    public void Rewrite_leaves_an_already_commented_InterfaceName_alone()
    {
        var src = Utf8("[config]\r\n;InterfaceName=Ethernet\r\nIpAddress=192.168.0.10\r\n");
        Assert.Null(ConfigConflictFix.Rewrite(src));
        var hash = Utf8("[config]\r\n# InterfaceName=Ethernet\r\nIpAddress=192.168.0.10\r\n");
        Assert.Null(ConfigConflictFix.Rewrite(hash));
    }

    [Fact]
    public void Rewrite_keeps_LF_line_endings()
    {
        var src = Utf8("[config]\nInterfaceName=Ethernet\nIpAddress=192.168.0.10\n");
        var next = ConfigConflictFix.Rewrite(src);
        Assert.NotNull(next);
        var text = Text(next!);
        Assert.DoesNotContain("\r\n", text);
        Assert.Contains(";\nInterfaceName=Ethernet\n".Replace(";\n", ";"), text);
        Assert.Contains(";InterfaceName=Ethernet\nIpAddress=192.168.0.10\n", text);
    }

    [Fact]
    public void Rewrite_keeps_a_UTF8_BOM()
    {
        var src = Utf8("[config]\r\nInterfaceName=Ethernet\r\nIpAddress=192.168.0.10\r\n", bom: true);
        var next = ConfigConflictFix.Rewrite(src);
        Assert.NotNull(next);
        Assert.True(HasBom(next!));
        Assert.Contains(";InterfaceName=Ethernet", Text(next!));
    }

    [Fact]
    public void TryFix_writes_a_timestamped_backup_and_skips_a_missing_file()
    {
        var path = FilePath();
        Assert.Null(ConfigConflictFix.TryFix(path));
        Assert.False(File.Exists(path));

        var now = new DateTime(2026, 12, 6, 4, 2, 0, 123);
        File.WriteAllBytes(path, Utf8("[config]\r\nInterfaceName=Ethernet\r\nIpAddress=192.168.0.10\r\n# keep me\r\n"));
        var notice = ConfigConflictFix.TryFix(path, now: now);
        Assert.Equal(ConfigConflictFix.Notice, notice);
        var text = File.ReadAllText(path);
        Assert.Contains(";InterfaceName=Ethernet", text);
        Assert.Contains("IpAddress=192.168.0.10", text);
        Assert.Contains("# keep me", text);
        var bak = path + ".bak";
        Assert.True(File.Exists(bak));
        Assert.Contains("\nInterfaceName=Ethernet", "\n" + File.ReadAllText(bak).Replace("\r\n", "\n"));
        Assert.DoesNotContain(";", File.ReadAllLines(bak).First(l => l.Contains("InterfaceName")));
        Assert.Empty(Directory.GetFiles(_root, "config.ini" + ConfigConflictFix.LegacyBackupTag + "*"));

        // A second pass is a no-op and does not write another backup.
        Assert.Null(ConfigConflictFix.TryFix(path, now: now));
        Assert.True(File.Exists(bak));
        Assert.Empty(Directory.GetFiles(_root, "config.ini" + ConfigConflictFix.LegacyBackupTag + "*"));
    }

    [Fact]
    public void TryFix_overwrites_the_one_backup_and_leaves_an_older_timestamped_copy()
    {
        var path = FilePath();
        var now = new DateTime(2026, 12, 6, 4, 2, 0, 1);
        File.WriteAllBytes(path, Utf8("[config]\r\nInterfaceName=Ethernet\r\nIpAddress=192.168.0.10\r\n"));
        var old = path + ConfigConflictFix.LegacyBackupTag + "20261206-040200-001";
        File.WriteAllText(old, "already there");
        Assert.Equal(ConfigConflictFix.Notice, ConfigConflictFix.TryFix(path, now: now));
        Assert.Equal("already there", File.ReadAllText(old));
        Assert.Contains("InterfaceName=Ethernet", File.ReadAllText(path + ".bak"));
        Assert.DoesNotContain(";", File.ReadAllLines(path + ".bak").First(l => l.Contains("InterfaceName")));
    }

    [Fact]
    public void TryFix_uses_the_LM_notice_for_lmnfig()
    {
        var path = FilePath("lmnfig.ini");
        File.WriteAllBytes(path, Utf8("[config]\r\nInterfaceName=Ethernet\r\nIpAddress=192.168.0.11\r\n"));
        Assert.Equal(ConfigConflictFix.LmNotice, ConfigConflictFix.TryFix(path, forLm: true));
        Assert.Null(IniText.Parse(File.ReadAllBytes(path)).Get("config", "InterfaceName"));
        Assert.Equal("192.168.0.11", IniText.Parse(File.ReadAllBytes(path)).Get("config", "IpAddress"));
    }

    [Fact]
    public void EnsureNetworkConfig_rewrites_a_conflicting_cab_and_skips_a_running_cab()
    {
        Directory.CreateDirectory(_root);
        var game = Path.Combine(_root, "cab");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, "vsac29_Release.exe"), Array.Empty<byte>());
        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\r\nInterfaceName=Ethernet\r\nIpAddress=192.168.0.10\r\nWindowed=True\r\nBorderlessWindow=True\r\n[display]\r\nResolution=1080p\r\nFramerateLimit=True\r\n");
        var run = new FakeRunning();
        var svc = new GameFolderService(Path.Combine(_root, "data"), run, new LogFeed());
        var name = svc.Add(game, "Cab").Name;
        Assert.Equal(ConfigConflictFix.Notice, svc.EnsureNetworkConfig(name));
        Assert.Contains(";InterfaceName=Ethernet", File.ReadAllText(Path.Combine(game, "config.ini")));
        Assert.NotEmpty(Directory.GetFiles(game, "config.ini" + ConfigConflictFix.BackupTag + "*"));

        File.WriteAllText(Path.Combine(game, "config.ini"), "[config]\r\nInterfaceName=Ethernet\r\nIpAddress=192.168.0.10\r\n");
        run.Running = "running";
        Assert.Null(svc.EnsureNetworkConfig(name));
        Assert.Contains("\nInterfaceName=Ethernet", "\n" + File.ReadAllText(Path.Combine(game, "config.ini")).Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task Starting_a_cab_fixes_a_conflicting_config_and_says_so()
    {
        var data = Path.Combine(_root, "data");
        var games = new GameFolderService(data, running: new FakeRunning());
        var folder = ParityFixtures.GameFolder(_root, "EXVS2IB_V29");
        File.WriteAllText(Path.Combine(folder, "config.ini"),
            "[config]\r\nserial=AbC9\r\nInterfaceName=Ethernet\r\nIpAddress=192.168.0.10\r\nServer=127.0.0.1:28080\r\nWindowed=True\r\nBorderlessWindow=True\r\n[display]\r\nResolution=1080p\r\nFramerateLimit=True\r\n");
        games.Add(folder, "V29");
        var launcher = new CabLauncher(data, games, new ExactExeRunningCheck(() => Array.Empty<string?>()), start: _ => 1,
            delay: (_, _) => Task.CompletedTask, hooks: ParityFixtures.BundledHook(data, _root, folder));
        var r = await launcher.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero);
        Assert.True(r.Single().Started);
        Assert.Contains(ConfigConflictFix.Notice, r.Single().Message);
        var cfg = File.ReadAllText(Path.Combine(folder, "config.ini"));
        Assert.Contains(";InterfaceName=Ethernet", cfg);
        Assert.Contains("IpAddress=192.168.0.10", cfg);
        Assert.NotEmpty(Directory.GetFiles(folder, "config.ini" + ConfigConflictFix.BackupTag + "*"));
    }

    [Fact]
    public async Task Official_LM_start_fixes_a_conflicting_lmnfig()
    {
        var officialDir = Path.Combine(_root, "official");
        Directory.CreateDirectory(officialDir);
        var official = Path.Combine(officialDir, LmSettings.OfficialExeName);
        File.WriteAllText(official, "stub");
        File.WriteAllText(Path.Combine(officialDir, "lmnfig.ini"), "[config]\r\nInterfaceName=Ethernet\r\nIpAddress=10.0.0.1\r\n");
        var host = new FakeLmExeHost();
        await using var lm = new LmModule(_root, new LogFeed())
        {
            ExeHost = host,
            Discovery = false,
            OfficialFolders = () => new[] { officialDir },
            Folders = () => new[] { new LmFolderLan("10.0.0.2", "10.0.0.1") },
            Adapters = () => Array.Empty<LmLanCandidate>(),
        };
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Official, OfficialExePath = official, LanIp = "10.0.0.1", DetectMs = 0, LmToCabDelaySeconds = 0 });
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Single(host.Starts);
        Assert.Contains(ConfigConflictFix.LmNotice, lm.Status().Message);
        var ini = IniText.Parse(File.ReadAllBytes(Path.Combine(officialDir, "lmnfig.ini")));
        Assert.Null(ini.Get("config", "InterfaceName"));
        Assert.Equal("10.0.0.1", ini.Get("config", "IpAddress"));
        Assert.NotEmpty(Directory.GetFiles(officialDir, "lmnfig.ini" + ConfigConflictFix.BackupTag + "*"));
    }

    private sealed class FakeRunning : ICabRunningCheck { public string? Running; public string? RunningIn(string folder) => Running; }

    private sealed class FakeLmExeHost : ILmExeHost
    {
        public readonly List<(string Exe, string Work, string Args)> Starts = new();
        int _next = 4000;
        public IReadOnlyList<int> Find(string exePath) => Array.Empty<int>();
        public int Start(string exePath, string workDir, string arguments = "")
        {
            Starts.Add((Path.GetFullPath(exePath), workDir, arguments ?? ""));
            return ++_next;
        }
        public void Stop(int pid) { }
        public bool IsRunning(int pid) => false;
    }
}
