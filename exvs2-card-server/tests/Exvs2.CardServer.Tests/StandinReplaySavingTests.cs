using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Parity;
using Exvs2LmStandin.Replays;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24] The built-in LM saves the cabs' replays into a game folder's 29/replay_store (stand-in
/// ReplayStoreWriter); the Client picks the folder, passes it to the relay node and reads the result back.</summary>
public class StandinReplaySavingTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(n)!);

    static string TempDir(string tag)
    {
        var d = Path.Combine(Path.GetTempPath(), $"exvs2-{tag}-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(d);
        return d;
    }

    static ushort FreeUdpPort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return (ushort)((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    [Fact]
    public void Replay_folder_is_the_setting_else_the_official_lm_folder_else_the_first_game_folder()
    {
        var a = TempDir("rf-a");
        var b = TempDir("rf-b");
        var missing = Path.Combine(a, "nope");
        try
        {
            Assert.Equal(Path.GetFullPath(a), LmSettings.ResolveReplayFolder("", "", new[] { a, b }));       // no LM exe anywhere
            File.WriteAllBytes(Path.Combine(b, LmSettings.OfficialExeName), new byte[] { 0 });
            Assert.Equal(Path.GetFullPath(b), LmSettings.ResolveReplayFolder("", "", new[] { missing, a, b }));  // folder with the LM exe
            Assert.Equal(Path.GetFullPath(a), LmSettings.ResolveReplayFolder(" " + a + " ", "", new[] { b })); // explicit setting wins
            Assert.Null(LmSettings.ResolveReplayFolder(missing, "", new[] { a, b }));                         // explicit but missing: off, no guessing
            Assert.Equal(Path.GetFullPath(a), LmSettings.ResolveReplayFolder("", Path.Combine(missing, "x.exe"), new[] { a })); // configured exe missing
            Assert.Null(LmSettings.ResolveReplayFolder("", "", new[] { missing }));
            Assert.Null(LmSettings.ResolveReplayFolder("", "", Array.Empty<string>()));
        }
        finally { Directory.Delete(a, true); Directory.Delete(b, true); }
    }

    [Fact]
    public void Settings_default_on_round_trip_and_reject_a_line_break()
    {
        var s = new LmSettings();
        Assert.True(s.SaveReplays);
        Assert.Equal("", s.ReplayFolder);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var old = JsonSerializer.Deserialize<LmSettings>("{\"seats\":4}", web)!;   // client.json from before this setting
        Assert.True(old.SaveReplays);
        Assert.True(old.TrafficLog);
        var back = JsonSerializer.Deserialize<LmSettings>(JsonSerializer.Serialize(new LmSettings { SaveReplays = false, ReplayFolder = @"D:\EXVS2" }, web), web)!;
        Assert.False(back.SaveReplays);
        Assert.Equal(@"D:\EXVS2", back.ReplayFolder);
        Assert.Null(new LmSettings { ReplayFolder = @"D:\EXVS2" }.Validate());
        Assert.Contains("Replay folder", new LmSettings { ReplayFolder = "D:\\a\nb" }.Validate());
        Assert.Contains("Replay folder", new LmSettings { ReplayFolder = new string('a', 513) }.Validate());
    }

    [Fact]
    public async Task The_relay_node_gets_the_folder_and_a_backup_dir_and_nothing_when_off()
    {
        var data = TempDir("rf-data");
        var game = TempDir("rf-game");
        var locks = Path.Combine(data, "locks");
        Directory.CreateDirectory(locks);
        try
        {
            File.WriteAllBytes(Path.Combine(game, LmSettings.OfficialExeName), new byte[] { 0 });
            await using var lm = new LmModule(data, new LogFeed())
            {
                Folders = () => new[] { new LmFolderLan("127.0.0.9", "127.0.0.9") },
                OfficialFolders = () => new[] { game },
                LockDir = locks,
                Discovery = false,
                RelayId = "replay-test",
            };
            var s = new LmSettings { Mode = LmMode.Local, LanIp = "127.0.0.9", DetectMs = 0, DiscoveryPort = FreeUdpPort(), SessionPort = FreeUdpPort() };
            await lm.ApplyAsync(s);
            Assert.Equal(LmState.Running, lm.Status().State);
            Assert.Equal(Path.GetFullPath(game), lm.LastRelayOptions!.ReplayFolder);
            Assert.Equal(Path.Combine(data, "replay-list-backups"), lm.LastRelayOptions.ReplayBackupDir);
            Assert.Equal(Path.Combine(data, "replay-rejected"), lm.LastRelayOptions.ReplayRejectDir);
            Assert.NotNull(lm.LastRelayOptions.ReplaySaved);
            Assert.Equal(Path.Combine(data, "logs"), lm.LastRelayOptions.TrafficLogDir);   // EXV-22 traffic journal, on by default

            var off = s.Clone();
            off.SaveReplays = false;
            await lm.ApplyAsync(off);
            Assert.Equal(LmState.Running, lm.Status().State);
            Assert.Null(lm.LastRelayOptions!.ReplayFolder);   // off: the stand-in leaves the cab's offer unanswered, as before

            var quiet = s.Clone();
            quiet.TrafficLog = false;
            await lm.ApplyAsync(quiet);
            Assert.Null(lm.LastRelayOptions!.TrafficLogDir);
            Assert.False(Directory.Exists(Path.Combine(game, "29")));
        }
        finally { Directory.Delete(data, true); Directory.Delete(game, true); }
    }

    static byte[] ReplayJson(uint saveTime, string name) => JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
    {
        ["format_version"] = 1,
        ["storage"] = new Dictionary<string, object>
        {
            [".data.m_SaveTimeUTC"] = new { type = 4, value = new[] { saveTime, 0u } },
            [".data.m_GameVersion.m_Major"] = new { type = 1, value = 13 },
            [".data.m_BattleInfo.m_StageNetowrkId"] = new { type = 2, value = 25 },
            [".data.m_BattleInfo.m_WinTeamId"] = new { type = 1, value = 0 },
            [".data.m_BattleInfo.m_PlayerInfo.[0].m_Name"] = new { type = 7, value = Convert.ToBase64String(Encoding.UTF8.GetBytes(name + "\0\0")) },
            [".data.m_BattleInfo.m_PlayerInfo.[0].m_IsHuman"] = new { type = 1, value = 1 },
        },
    });

    [Fact]
    public void Replays_page_lists_what_the_built_in_lm_saved()
    {
        var game = TempDir("rf-read");
        try
        {
            Assert.Contains("built-in LM with Save replays on", ReplayStore.Read("G", game).Problem);
            var w = new ReplayStoreWriter(game) { BackupDir = Path.Combine(game, "bk") };
            var r1 = w.Save(Svd1.Body(ReplayJson(1795546311, "PLAYER-A")));
            var r2 = w.Save(Svd1.Body(ReplayJson(1795546911, "PLAYER-B")));
            Assert.True(r1.Saved && r1.ListUpdated && r2.Saved && r2.ListUpdated, r1.Message + " / " + r2.Message);

            var f = ReplayStore.Read("G", game);
            Assert.Null(f.Problem);
            Assert.Equal(2, f.Listed);
            Assert.Equal(2, f.Files);
            Assert.Equal(new[] { r2.File, r1.File }, f.Replays.Select(e => e.File));   // newest first, both from the list
            Assert.All(f.Replays, e => Assert.True(e.Listed && e.OnDisk));
            // the Client's own reader accepts the stand-in's svd1 files byte for byte
            Assert.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("PLAYER-B\0\0")).TrimEnd('='), Encoding.UTF8.GetString(ReplayStore.Unwrap(ReplayStore.ReadFile(ReplayStore.FilePath(game, r2.File)!))));
        }
        finally { Directory.Delete(game, true); }
    }

    [Fact]
    public void A_cabs_send_record_is_saved_and_listed_on_the_replays_page()
    {
        var game = TempDir("rf-rec");
        try
        {
            using var doc = JsonDocument.Parse(ReplayJson(1795546311, "PLAYER-C"));
            var st = new Dictionary<string, object>
            {
                [".data.m_DataType"] = new { type = 1, value = 1 },
                [".data.m_Category"] = new { type = 1, value = 0 },
                [".data.m_IsNeedUpload"] = new { type = 1, value = 1 },
                [".data.m_IsForceUpload"] = new { type = 1, value = 0 },
            };
            foreach (var p in doc.RootElement.GetProperty("storage").EnumerateObject()) st[".data.m_FileData." + p.Name[6..]] = p.Value.Clone();
            var rec = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["format_version"] = 1, ["storage"] = st });
            var r = new ReplayStoreWriter(game).Save(Svd1.Body(rec));
            Assert.True(r.Saved && r.ListUpdated, r.Message);
            var f = ReplayStore.Read("G", game);
            Assert.Null(f.Problem);
            var e = Assert.Single(f.Replays);
            Assert.Equal(r.File, e.File);
            Assert.True(e.Listed && e.OnDisk);
            Assert.Equal(25, e.Stage);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1795546311), e.SavedAt);
        }
        finally { Directory.Delete(game, true); }
    }

    [Fact]
    public void Game_names_with_a_hex_counter_are_replays()
    {
        Assert.True(ReplayStore.IsReplayName("20261124_165512_0000000a.bin"));
        Assert.True(ReplayStore.IsReplayName("20261025_085524_00000000.bin"));
        Assert.False(ReplayStore.IsReplayName("20261124_165512_0000000g.bin"));
        Assert.False(ReplayStore.IsReplayName("..\\20261124.bin"));
    }

    [Fact]
    public void Settings_page_has_the_switch_and_folder_and_every_locale_has_the_strings()
    {
        var html = Asset("settings.html");
        Assert.Contains("id=\"savereplays\"", html);
        Assert.Contains("id=\"replayfolder\"", html);
        var js = Asset("app.js");
        Assert.Contains("saveReplays: $(\"#savereplays\")", js);
        Assert.Contains("replayFolder: $(\"#replayfolder\")", js);
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{loc}.json"))!;
            foreach (var k in new[] { "settings.save_replays_from_cabs_built", "common.replay_folder", "settings.after_each_match_the_built", "server.save_replays_from_cabs", "server.no_replay_store_folder_yet" })
                Assert.False(string.IsNullOrWhiteSpace(t.GetValueOrDefault(k)), loc + " " + k);
            Assert.False(t.ContainsKey("server.no_replay_store_folder_replays"), loc);
        }
    }
}
