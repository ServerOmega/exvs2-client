using System.Net;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Parity;
using Exvs2LmStandin.Replays;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Watch a replay: place it first in the official LM list and start vsac29_Release_LM.exe.</summary>
public class ReplayWatchClientTests
{
    private const string File1 = "20261124_185151_00000000.bin";

    sealed class FakeLmExeHost : ILmExeHost
    {
        public readonly List<(string Exe, string Work, string Args)> Starts = new();
        public readonly List<int> Stops = new();
        public readonly HashSet<int> Live = new();
        int _next = 5000;
        public IReadOnlyList<int> Find(string exePath) => Live.Count == 0 ? Array.Empty<int>() : Live.ToList();
        public bool FailStart;
        public int Start(string exePath, string workDir, string arguments = "")
        {
            if (FailStart) throw new InvalidOperationException("The LM program didn't start.");
            Starts.Add((Path.GetFullPath(exePath), workDir, arguments ?? ""));
            var id = ++_next;
            Live.Add(id);
            return id;
        }
        public void Stop(int pid) { Stops.Add(pid); Live.Remove(pid); }
        public bool IsRunning(int pid) => Live.Contains(pid);
    }

    static byte[] ReplayFile(string name = "WATCH-A") =>
        Svd1.Wrap(Svd1.Body(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["format_version"] = 1,
            ["storage"] = new Dictionary<string, object>
            {
                [".data.m_SaveTimeUTC"] = new { type = 4, value = new[] { 1795546311u, 0u } },
                [".data.m_GameVersion.m_Major"] = new { type = 1, value = 13 },
                [".data.m_GameVersion.m_Minor"] = new { type = 1, value = 30 },
                [".data.m_GameVersion.m_Micro"] = new { type = 1, value = 1 },
                [".data.m_BattleInfo.m_StageNetowrkId"] = new { type = 2, value = 25 },
                [".data.m_BattleInfo.m_WinTeamId"] = new { type = 1, value = 0 },
                [".data.m_BattleInfo.m_PlayerInfo.[0].m_Name"] = new { type = 7, value = Convert.ToBase64String(Encoding.UTF8.GetBytes(name + "\0\0")) },
                [".data.m_BattleInfo.m_PlayerInfo.[0].m_IsHuman"] = new { type = 1, value = 1 },
            },
        })));

    [Fact]
    public async Task Watch_places_the_replay_first_starts_the_official_lm_and_stop_restores_the_previous_lm()
    {
        await using var c = await TestClient.Start();
        var game = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        var store = Path.Combine(game, "29", "replay_store");
        Directory.CreateDirectory(store);
        File.WriteAllBytes(Path.Combine(store, File1), ReplayFile());
        File.WriteAllBytes(Path.Combine(game, LmSettings.OfficialExeName), "stub-lm"u8.ToArray());
        await c.Post("api/op/games/add", new { path = game, name = "V29" });

        var host = new FakeLmExeHost();
        c.Rt.Lm.ExeHost = host;
        c.Rt.Lm.OfficialFolders = () => new[] { game };

        var r = await c.Post("api/op/replays/watch", new { folder = "V29", file = File1 });
        Assert.Contains("Official LM is running", r["message"]!.GetValue<string>());
        Assert.Equal(File1, r["watch"]!["file"]!.GetValue<string>());
        Assert.Equal(LmMode.Official, c.Rt.Lm.Status().Mode);
        Assert.Equal(LmState.Running, c.Rt.Lm.Status().State);
        Assert.Single(host.Starts);
        Assert.Equal(Path.GetFullPath(Path.Combine(game, LmSettings.OfficialExeName)), host.Starts[0].Exe);
        Assert.Equal(new[] { File1 }, ReplayStoreWriter.ListedFiles(game));
        var flag = Path.Combine(game, OfficialReplayWatch.FlagFileName);
        Assert.True(File.Exists(flag));
        using (var flagDoc = JsonDocument.Parse(File.ReadAllText(flag)))
        {
            Assert.Equal(File1, flagDoc.RootElement.GetProperty("file").GetString());
            Assert.True(DateTimeOffset.TryParse(flagDoc.RootElement.GetProperty("writtenAt").GetString(), out _));
        }
        Assert.DoesNotContain("Start one cab", r["message"]!.GetValue<string>());
        Assert.Contains("automatically", r["message"]!.GetValue<string>());
        Assert.Equal("off", JsonDocument.Parse(File.ReadAllText(Path.Combine(c.Data, "client.json"))).RootElement.GetProperty("lm").GetProperty("mode").GetString());

        var listed = await c.Get("api/op/replays");
        Assert.Equal(File1, listed["watch"]!["file"]!.GetValue<string>());

        var stop = await c.Post("api/op/replays/watch/stop", new { });
        Assert.Contains("previous LM", stop["message"]!.GetValue<string>());
        Assert.Equal(LmMode.Off, c.Rt.Lm.Status().Mode);
        Assert.True(File.Exists(Path.Combine(store, File1)));
    }

    [Fact]
    public async Task Watch_refuses_a_running_cab_a_missing_official_lm_and_a_bad_replay()
    {
        await using var c = await TestClient.Start();
        var game = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        var store = Path.Combine(game, "29", "replay_store");
        Directory.CreateDirectory(store);
        File.WriteAllBytes(Path.Combine(store, File1), ReplayFile());
        await c.Post("api/op/games/add", new { path = game, name = "V29" });

        var missing = await c.PostRaw("api/op/replays/watch", new { folder = "V29", file = File1 });
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        Assert.Contains("vsac29_Release_LM.exe", await missing.Content.ReadAsStringAsync());

        File.WriteAllBytes(Path.Combine(game, LmSettings.OfficialExeName), "stub-lm"u8.ToArray());
        File.WriteAllBytes(Path.Combine(store, File1), "not a replay"u8.ToArray());
        var bad = await c.PostRaw("api/op/replays/watch", new { folder = "V29", file = File1 });
        Assert.Equal(HttpStatusCode.Conflict, bad.StatusCode);
        Assert.Contains("Nothing was changed", await bad.Content.ReadAsStringAsync());
        Assert.False(File.Exists(Path.Combine(store, "replay_list.json")));

        File.WriteAllBytes(Path.Combine(store, File1), ReplayFile());
        var junk = "not an svd1 list"u8.ToArray();
        File.WriteAllBytes(Path.Combine(store, "replay_list.json"), junk);
        c.Rt.Lm.ExeHost = new FakeLmExeHost();
        var list = await c.PostRaw("api/op/replays/watch", new { folder = "V29", file = File1 });
        Assert.Equal(HttpStatusCode.Conflict, list.StatusCode);
        Assert.Equal(junk, File.ReadAllBytes(Path.Combine(store, "replay_list.json")));
    }

    [Fact]
    public void Replays_page_has_one_watch_button_and_a_plain_next_step()
    {
        var js = File.ReadAllText(Path.Combine(Root(), "src", "Exvs2.CardServer", "Web", "wwwroot", "replays.js"));
        Assert.Contains("/api/op/replays/watch", js);
        Assert.Contains("text: on ? \"Stop watching\" : \"Watch\"", js);
        Assert.Contains("Replay → Local", js);
        Assert.Contains("official LM", js);
        Assert.Contains("automatically", js);
        Assert.DoesNotContain("Start one cab with Play", js);
        Assert.Contains("upload: x.file", js);
    }

    [Fact]
    public void Auto_replay_flag_write_replaces_a_stale_flag()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-flag-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(dir);
        try
        {
            var stale = Path.Combine(dir, OfficialReplayWatch.FlagFileName);
            File.WriteAllText(stale, "{\"writtenAt\":\"2020-01-01T00:00:00Z\",\"file\":\"old.bin\"}");
            OfficialReplayWatch.WriteAutoReplayFlag(dir, File1);
            Assert.True(File.Exists(stale));
            using var doc = JsonDocument.Parse(File.ReadAllText(stale));
            Assert.Equal(File1, doc.RootElement.GetProperty("file").GetString());
            Assert.DoesNotContain("old.bin", File.ReadAllText(stale));
            OfficialReplayWatch.ClearAutoReplayFlag(dir);
            Assert.False(File.Exists(stale));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Watch_replaces_a_stale_flag_and_removes_it_when_the_lm_fails_to_start()
    {
        await using var c = await TestClient.Start();
        var game = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        var store = Path.Combine(game, "29", "replay_store");
        Directory.CreateDirectory(store);
        File.WriteAllBytes(Path.Combine(store, File1), ReplayFile());
        File.WriteAllBytes(Path.Combine(game, LmSettings.OfficialExeName), "stub-lm"u8.ToArray());
        await c.Post("api/op/games/add", new { path = game, name = "V29" });
        var flag = Path.Combine(game, OfficialReplayWatch.FlagFileName);
        File.WriteAllText(flag, "{\"writtenAt\":\"2020-01-01T00:00:00Z\",\"file\":\"stale.bin\"}");

        var host = new FakeLmExeHost();
        c.Rt.Lm.ExeHost = host;
        c.Rt.Lm.OfficialFolders = () => new[] { game };
        var ok = await c.Post("api/op/replays/watch", new { folder = "V29", file = File1 });
        Assert.Contains("automatically", ok["message"]!.GetValue<string>());
        Assert.True(File.Exists(flag));
        Assert.DoesNotContain("stale.bin", File.ReadAllText(flag));
        Assert.Contains(File1, File.ReadAllText(flag));

        await c.Post("api/op/replays/watch/stop", new { });
        File.WriteAllText(flag, "{\"writtenAt\":\"2020-01-01T00:00:00Z\",\"file\":\"stale.bin\"}");
        host.FailStart = true;
        host.Live.Clear();
        var fail = await c.PostRaw("api/op/replays/watch", new { folder = "V29", file = File1 });
        Assert.Equal(HttpStatusCode.Conflict, fail.StatusCode);
        Assert.False(File.Exists(flag));
    }

    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Exvs2CardServer.sln"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
