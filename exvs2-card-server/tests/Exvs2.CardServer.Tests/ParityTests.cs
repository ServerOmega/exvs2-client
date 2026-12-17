using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Google.Protobuf;

namespace Exvs2.CardServer.Tests;

/// <summary>Records matchmaker calls; answers /players with a fixed reply. No network.</summary>
public sealed class StubMatchmaker(string playersJson = "{\"players\":[]}", HttpStatusCode playersStatus = HttpStatusCode.OK) : HttpMessageHandler
{
    public List<(string Path, string? Secret, string Body)> Calls { get; } = new();
    /// <summary>[2026-11-20] Reply body for POST /tag/presence (default {"ok":true}, like a matchmaker without the filter).</summary>
    public string PresenceReply { get; set; } = "{\"ok\":true}";
    public List<(string Path, string? Secret, string Body)> Snapshot() { lock (Calls) return Calls.ToList(); }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
    {
        var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
        lock (Calls) Calls.Add((r.RequestUri!.AbsolutePath, r.Headers.TryGetValues("X-Tag-Secret", out var v) ? v.Single() : null, body));
        if (r.RequestUri!.AbsolutePath.EndsWith("/players")) return new HttpResponseMessage(playersStatus) { Content = new StringContent(playersJson, Encoding.UTF8, "application/json") };
        if (r.RequestUri!.AbsolutePath.EndsWith("/tag/presence")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PresenceReply, Encoding.UTF8, "application/json") };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
    }
}

public static class ParityFixtures
{
    /// <summary>A fake game folder (empty placeholder files only, never game data).</summary>
    public static string GameFolder(string root, string name)
    {
        var d = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(d, "29"));
        File.WriteAllBytes(Path.Combine(d, "vsac29_Release.exe"), Array.Empty<byte>());
        File.WriteAllText(Path.Combine(d, "config.ini"), "[config]\r\nServer=127.0.0.1:28080\r\n");
        return d;
    }

    /// <summary>[2026-12-06] <see cref="GameFolder"/> plus a fixture bngrw.dll that a <see cref="TestClient"/> accepts for online play.
    /// For tests that switch a cab's server (the card reader gate refuses a folder with no supported bngrw.dll).</summary>
    public static string GameFolderOnline(string root, string name)
    {
        var d = GameFolder(root, name);
        File.WriteAllBytes(Path.Combine(d, "bngrw.dll"), ReaderFixtureBytes);
        // [2026-12-06 integrity gate] and the fixture hook a TestClient ships (same marker bytes), so every check passes for it
        File.WriteAllBytes(Path.Combine(d, ExeFingerprints.HookDllName), System.Text.Encoding.ASCII.GetBytes("exvs2 test hook fixture, not a DLL"));
        return d;
    }

    /// <summary>[2026-12-06] Marker bytes for a fake bngrw.dll (never a real DLL). <see cref="TestClient.Start"/> lists their SHA-256 in the
    /// Client's local test override, so tests written before the card reader gate can still go online.</summary>
    public static readonly byte[] ReaderFixtureBytes = System.Text.Encoding.ASCII.GetBytes("exvs2 test card reader fixture, not a DLL");
    /// <summary>[2026-12-06] SHA-256 of the fixture game exes tests write (an empty file, and one marker byte). <see cref="TestClient.Start"/>
    /// lists them in the Client's local test override so tests written before the game exe check can still go online.</summary>
    public static readonly string[] ExeFixtureShas =
    {
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Array.Empty<byte>())).ToLowerInvariant(),
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(new byte[] { 9 })).ToLowerInvariant(),
    };
    public static string ReaderFixtureSha => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ReaderFixtureBytes)).ToLowerInvariant();

    /// <summary>
    /// [2026-12-04] A fake bundled hook (a few marker bytes, never the real DLL) in <paramref name="root"/>/ship-hook, copied
    /// into each folder, and a <see cref="HookTrust"/> that treats it as the hook this Client shipped. Launch and online tests
    /// written before the hook-required gate use it, so they test what they were written for instead of the gate.
    /// </summary>
    public static HookTrust BundledHook(string dataDir, string root, params string[] folders)
    {
        var ship = Path.Combine(root, "ship-hook");
        Directory.CreateDirectory(ship);
        var dll = Path.Combine(ship, ExeFingerprints.HookDllName);
        if (!File.Exists(dll)) File.WriteAllBytes(dll, System.Text.Encoding.ASCII.GetBytes("exvs2 test hook fixture, not a DLL"));
        foreach (var f in folders) File.Copy(dll, Path.Combine(f, ExeFingerprints.HookDllName), true);
        // [2026-12-06] the fixture game exes (empty file, one marker byte) count as a local test exe here, so launches that were written
        // before the game exe check start without its warning. A test that wants the real rule writes its own override file first.
        Directory.CreateDirectory(dataDir);
        var exeOverride = Path.Combine(dataDir, GameExeTrust.OverrideFileName);
        if (!File.Exists(exeOverride)) File.WriteAllText(exeOverride, "[\"" + ExeFixtureShas[0] + "\", \"" + ExeFixtureShas[1] + "\"]");
        return new HookTrust(dataDir, () => dll);
    }

    /// <summary>A synthetic svd1 replay container: header, SHA-1, 16-byte inner header, zlib JSON.</summary>
    public static byte[] Svd1(object storage)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["format_version"] = 1, ["storage"] = storage });
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(json);
        var zb = ms.ToArray();
        var body = new byte[16 + zb.Length];
        RandomNumberGenerator.Fill(body.AsSpan(0, 8));   // the unknown inner check: any value
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8), (uint)zb.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12), 0x00640389);
        zb.CopyTo(body, 16);
        var head = new byte[16];
        "svd1"u8.CopyTo(head);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(head.AsSpan(8), (ulong)body.Length);
        var sha = SHA1.HashData(head.Concat(body).ToArray());
        return head.Concat(sha).Concat(body).ToArray();
    }

    public static Dictionary<string, object> V(int type, object value) => new() { ["type"] = type, ["value"] = value };
    public static string Name(string s) { var b = new byte[64]; Encoding.UTF8.GetBytes(s).CopyTo(b, 0); return Convert.ToBase64String(b); }

    public static Dictionary<string, object> Battle(string p, string[] names, int win)
    {
        var d = new Dictionary<string, object>
        {
            [p + "m_BattleInfo.m_WinTeamId"] = V(1, win), [p + "m_BattleInfo.m_IsDraw"] = V(1, 0), [p + "m_BattleInfo.m_SpotName"] = V(8, "FAKESHOP"),
            [p + "m_BattleInfo.m_StageNetowrkId"] = V(2, 27), [p + "m_GameVersion.m_Major"] = V(1, 13), [p + "m_GameVersion.m_Minor"] = V(1, 30), [p + "m_GameVersion.m_Micro"] = V(1, 1),
        };
        for (var i = 0; i < names.Length; i++)
        {
            var q = $"{p}m_BattleInfo.m_PlayerInfo.[{i}].";
            d[q + "m_Name"] = V(7, Name(names[i])); d[q + "m_PlayerNo"] = V(1, i); d[q + "m_IsHuman"] = V(1, i < 3 ? 1 : 0);
            d[q + "m_CharacterNetowrkId"] = V(2, 100 + i); d[q + "m_ClassId"] = V(2, 1); d[q + "m_PlayerLevel"] = V(2, 5);
            d[q + "m_CardChipId"] = V(7, Convert.ToBase64String(Encoding.ASCII.GetBytes("FAKECHIPSECRETVALUE" + i)));
            d[q + "m_PilotId"] = V(2, 777000 + i);
            d[$"{p}m_BattleInfo.m_TeamInfo.[{i % 2}].m_PlayerNo.[{i / 2}]"] = V(1, i);
        }
        return d;
    }
}

public sealed class ParityUnitTests
{
    [Fact]
    public void ExactExe_PrefixFoldersNeverMatch_AndTheLmExeIsNotTheCab()
    {
        var root = OperatingSystem.IsWindows() ? @"C:\Games" : "/games";
        var v29 = Path.Combine(root, "EXVS2IB_V29", "vsac29_Release.exe");
        var p2 = Path.Combine(root, "EXVS2IB_V29_P2", "vsac29_Release.exe");
        var check = new ExactExeRunningCheck(() => new string?[] { p2 });
        Assert.Null(check.Running(v29));
        Assert.NotNull(check.Running(p2));
        Assert.Null(new ExactExeRunningCheck(() => new string?[] { v29 }).Running(p2));
        // Only processes named exactly vsac29_Release.exe are listed, so the game LM never counts as this cab.
        Assert.Equal("vsac29_Release_LM.exe", ExactExeRunningCheck.LastSegment(@"Z:\games\EXVS2IB_V29\vsac29_Release_LM.exe"));
        Assert.NotEqual(ExactExeRunningCheck.CabExe, ExactExeRunningCheck.LastSegment(@"Z:\games\EXVS2IB_V29\vsac29_Release_LM.exe"));
        // A game whose path can't be told counts as running, to be safe.
        Assert.NotNull(new ExactExeRunningCheck(() => new string?[] { null }).Running(v29));
    }

    [Fact]
    public void ExactExe_WineZDrive_MapsBack()
    {
        if (OperatingSystem.IsWindows()) return;
        var folder = CabRunningCheck.FolderOf(@"Z:\games\EXVS2IB_V29_P2\vsac29_Release.exe", () => null);
        Assert.Equal("/games/EXVS2IB_V29_P2", folder);
        Assert.Null(CabRunningCheck.FolderOf(@"C:\games\vsac29_Release.exe", () => null));
    }

    private static (CabLauncher L, GameFolderService G, string Root, List<ProcessStartInfo> Started, HashSet<string> Running) Launcher()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-cabs-" + Guid.NewGuid().ToString("n")[..10]);
        var data = Path.Combine(root, "data");
        var g = new GameFolderService(data, running: new NoCab());
        g.Add(ParityFixtures.GameFolder(root, "EXVS2IB_V29"), "V29");
        g.Add(ParityFixtures.GameFolder(root, "EXVS2IB_V29_P2"), "P2");
        var started = new List<ProcessStartInfo>();
        var running = new HashSet<string>();
        var check = new ExactExeRunningCheck(() => running.ToList()!);
        var l = new CabLauncher(data, g, check, psi => { started.Add(psi); return 1; }, delay: (_, _) => Task.CompletedTask);
        return (l, g, root, started, running);
    }

    private sealed class NoCab : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    [Fact]
    public async Task Cabs_StartOnlyAfterReady_InOrder_AndSkipTheRunningOne()
    {
        var (l, _, root, started, running) = Launcher();
        var order = new List<string>();
        running.Add(Path.Combine(root, "EXVS2IB_V29_P2", "vsac29_Release.exe"));
        var r = await l.StartAsync(new[] { "V29", "P2" }, _ => { order.Add("ready"); return Task.CompletedTask; }, TimeSpan.FromSeconds(1));
        Assert.Single(started);
        Assert.Equal("ready", order[0]);
        Assert.True(r.Single(x => x.Name == "V29").Started);
        Assert.False(r.Single(x => x.Name == "P2").Started);
        Assert.EndsWith(Path.Combine("EXVS2IB_V29", "vsac29_Release.exe"), OperatingSystem.IsWindows() ? started[0].FileName : started[0].ArgumentList.Last());
        Assert.Equal(Path.Combine(root, "EXVS2IB_V29"), started[0].WorkingDirectory);
        // A second press right away doesn't start it twice.
        var again = await l.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero);
        Assert.False(again.Single().Started);
        Assert.Single(started);
    }

    [Fact]
    public async Task Cabs_NotReady_StartsNothing()
    {
        var (l, _, _, started, _) = Launcher();
        await Assert.ThrowsAsync<GameFolderException>(() => l.StartAsync(new[] { "V29", "P2" }, _ => throw new GameFolderException("LM off"), TimeSpan.Zero));
        Assert.Empty(started);
    }

    [Fact]
    public async Task Cabs_MissingExe_OrUnknownName_FailBeforeReady()
    {
        var (l, _, root, started, _) = Launcher();
        File.Delete(Path.Combine(root, "EXVS2IB_V29_P2", "vsac29_Release.exe"));
        var readyCalls = 0;
        await Assert.ThrowsAsync<GameFolderException>(() => l.StartAsync(new[] { "V29", "P2" }, _ => { readyCalls++; return Task.CompletedTask; }, TimeSpan.Zero));
        await Assert.ThrowsAsync<GameFolderException>(() => l.StartAsync(new[] { "Nope" }, _ => { readyCalls++; return Task.CompletedTask; }, TimeSpan.Zero));
        Assert.Equal(0, readyCalls);
        Assert.Empty(started);
    }

    [Fact]
    public void Cabs_LinuxProfile_IsValidated()
    {
        var (l, _, _, _, _) = Launcher();
        Assert.Throws<GameFolderException>(() => l.SaveProfile(new CabLaunchProfile { Name = "V29", Linux = new LinuxRunner { Kind = RunnerKind.Native } }));
        Assert.Throws<GameFolderException>(() => l.SaveProfile(new CabLaunchProfile { Name = "V29", Linux = new LinuxRunner { Kind = RunnerKind.Wine, RunnerPath = "wine; rm -rf ~" } }));
        Assert.Throws<GameFolderException>(() => l.SaveProfile(new CabLaunchProfile { Name = "Nope" }));
        l.SaveProfile(new CabLaunchProfile { Name = "V29", Linux = new LinuxRunner { Kind = RunnerKind.Wine, RunnerPath = "wine" } });
        Assert.Equal(RunnerKind.Wine, l.Profiles().Single().Linux!.Kind);
    }

    [Fact]
    public void PlayerList_CleansRows_DropsEverythingElse()
    {
        var row = PlayerListClient.Clean(JsonNode.Parse("{\"name\":\"Al\\u0001ice\",\"state\":\"searching\",\"mode\":\"mix-match\",\"connection\":\"wifi\",\"quality\":\"great\",\"ip\":\"10.0.0.9\",\"cardId\":5,\"classId\":9}")!.AsObject());
        Assert.Equal(new PlayerRow("Alice", "searching", "mix-match", "wifi", "unknown", 0), row);
        Assert.Equal("http://mm.example:28090", PlayerListClient.BaseUrl("http://mm.example:28090/match"));
    }

    [Fact]
    public void LocalPlayers_GoIdleAfterTenMinutes()
    {
        var now = DateTimeOffset.UtcNow;
        var lp = new LocalPlayers(() => now);
        lp.Seen(1); now += TimeSpan.FromMinutes(5); lp.Seen(2);
        Assert.Equal(new long[] { 2, 1 }, lp.Active());
        now += TimeSpan.FromMinutes(6);
        Assert.Equal(new long[] { 2 }, lp.Active());
    }

    [Fact]
    public void LocalPlayers_Drop_stops_counting_at_once()
    {
        var now = DateTimeOffset.UtcNow;
        var lp = new LocalPlayers(() => now);
        lp.Seen(1); lp.Seen(2);
        Assert.True(lp.Drop(1));
        Assert.Equal(new long[] { 2 }, lp.Active());
        Assert.False(lp.Drop(1));
    }

    [Fact]
    public void Replays_ReadListAndOrphans_WithoutIds_AndNeverWrite()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-replays-" + Guid.NewGuid().ToString("n")[..10]);
        var dir = Path.Combine(root, "29", "replay_store");
        Directory.CreateDirectory(dir);
        var list = ParityFixtures.Battle(".list.m_FileList.[0].", new[] { "PILOT-A", "PILOT-B", "PILOT-C", "CPU" }, 1);
        list[".list.m_FileList.size"] = ParityFixtures.V(2, 1);
        list[".list.m_FileList.[0].m_FileName"] = ParityFixtures.V(7, Convert.ToBase64String(Encoding.ASCII.GetBytes("./29/replay_store/20261025_085524_00000000.bin\0\0\0")));
        list[".list.m_FileList.[0].m_SaveTimePosixUTC"] = ParityFixtures.V(4, new[] { 1792918524u, 0u });
        File.WriteAllBytes(Path.Combine(dir, "replay_list.json"), ParityFixtures.Svd1(list));
        File.WriteAllBytes(Path.Combine(dir, "20261025_085524_00000000.bin"), ParityFixtures.Svd1(ParityFixtures.Battle(".data.", new[] { "PILOT-A" }, 0)));
        var orphan = ParityFixtures.Battle(".data.", new[] { "PILOT-Z", "PILOT-Y" }, 0);
        orphan[".data.m_SaveTimeUTC"] = ParityFixtures.V(4, new[] { 1792999999u, 0u });
        File.WriteAllBytes(Path.Combine(dir, "20261026_000000_00000000.bin"), ParityFixtures.Svd1(orphan));
        File.WriteAllBytes(Path.Combine(dir, "20261027_000000_00000000.bin"), new byte[] { 1, 2, 3 });
        var before = Directory.GetFiles(dir).ToDictionary(f => f, f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))));

        var r = ReplayStore.Read("V29", root);
        Assert.Null(r.Problem);
        Assert.Equal(1, r.Listed); Assert.Equal(3, r.Files);
        var listed = r.Replays.Single(x => x.Listed);
        Assert.Equal("20261025_085524_00000000.bin", listed.File);
        Assert.True(listed.OnDisk);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1792918524), listed.SavedAt);
        Assert.Equal(new[] { "PILOT-A", "PILOT-B", "PILOT-C", "CPU" }, listed.Players.Select(p => p.Name));
        Assert.False(listed.Players[3].Human);
        Assert.Equal(new[] { 0, 1, 0, 1 }, listed.Players.Select(p => p.Team));
        Assert.Equal("FAKESHOP", listed.Spot);
        Assert.Equal("13.30.1", listed.GameVersion);
        var orph = r.Replays.Single(x => x.File == "20261026_000000_00000000.bin");
        Assert.False(orph.Listed);
        Assert.Equal(new[] { "PILOT-Z", "PILOT-Y" }, orph.Players.Select(p => p.Name));
        Assert.Equal(orph, r.Replays[0]); // newest first
        Assert.Contains(r.Replays, x => x.File == "20261027_000000_00000000.bin" && x.Players.Count == 0);
        var json = JsonSerializer.Serialize(r);
        Assert.DoesNotContain("FAKECHIP", json);
        Assert.DoesNotContain("777000", json);
        Assert.Equal(before, Directory.GetFiles(dir).ToDictionary(f => f, f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))));
    }

    [Fact]
    public void Replays_BadChecksum_IsReportedAndLeftAlone()
    {
        var bytes = ParityFixtures.Svd1(new Dictionary<string, object>());
        bytes[^1] ^= 0xFF;
        Assert.Throws<ReplayFormatException>(() => ReplayStore.Unwrap(bytes));
        Assert.Throws<ReplayFormatException>(() => ReplayStore.Unwrap(Encoding.ASCII.GetBytes("not a replay at all, nope, nope, nope, nope, nope!!")));
        Assert.False(ReplayStore.IsReplayName("../../evil.bin"));
        Assert.True(ReplayStore.IsReplayName("20261025_085524_00000000.bin"));
    }

    [Fact]
    public void HideFile_IsRetiredOnLoad_AndSettingsPersist()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-hide-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "playerlist-hidden.json"), "[17]");
        var h = new PlayerHideStore(root);
        Assert.False(h.IsHidden(17));
        Assert.False(File.Exists(Path.Combine(root, "playerlist-hidden.json")));
        Assert.True(h.BackupPath is { } bak && File.Exists(bak) && File.ReadAllText(bak) == "[17]");
        h.Set(17, true);
        Assert.False(h.IsHidden(17));
        File.WriteAllText(Path.Combine(root, "playerlist-hidden.json"), "corrupt");
        var h2 = new PlayerHideStore(root);
        Assert.False(h2.IsHidden(17));
        Assert.False(File.Exists(Path.Combine(root, "playerlist-hidden.json")));
        var settings = new ParitySettings { PlayerList = false, CabDelaySeconds = 7 };
        settings.Save(root);
        Assert.False(ParitySettings.Load(root).PlayerList);
        Assert.Equal(7, ParitySettings.Load(root).CabDelaySeconds);
        Directory.Delete(root, true);
    }

    [Fact]
    public async Task Cabs_OrderAndReadiness_RecheckedBeforeEachCab()
    {
        var (l, g, root, _, _) = Launcher();
        var events = new List<string>();
        l = new CabLauncher(Path.Combine(root, "data"), g, new ExactExeRunningCheck(() => Array.Empty<string?>()),
            psi => { events.Add(Path.GetFileName(psi.WorkingDirectory)); return 1; }, (_, _) => { events.Add("delay"); return Task.CompletedTask; });
        var r = await l.StartAsync(new[] { "V29", "P2" }, _ => { events.Add("ready"); return Task.CompletedTask; }, TimeSpan.FromSeconds(3));
        Assert.Equal(new[] { "ready", "ready", "EXVS2IB_V29", "delay", "ready", "EXVS2IB_V29_P2" }, events);
        Assert.All(r, x => Assert.True(x.Started));
    }

    [Fact]
    public async Task PlayerList_OldMatchmaker_AndUntrustedFields_AreHandled()
    {
        var old = new PlayerListClient(new StubMatchmaker("{}", HttpStatusCode.NotFound));
        Assert.Equal("no_list", (await old.FetchAsync("http://mm.example/match", default)).State);
        var odd = new PlayerListClient(new StubMatchmaker("{\"players\":[{\"name\":{},\"mode\":\"<script>\",\"state\":{},\"connection\":42,\"quality\":false,\"classId\":-1,\"secret\":\"do not echo\"}]}"));
        var r = await odd.FetchAsync("http://mm.example/match", default);
        Assert.Equal(new PlayerRow(null, "online", null, "unknown", "unknown"), Assert.Single(r.Players));
    }

    /// <summary>Optional: point EXVS2_REPLAY_SAMPLES at a private copy of a replay_store (never in the repo).</summary>
    [Fact]
    public void Replays_PrivateSamples_ParseIfPresent()
    {
        var dir = Environment.GetEnvironmentVariable("EXVS2_REPLAY_SAMPLES");
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        var root = Path.Combine(Path.GetTempPath(), "exvs2-replay-sample-" + Guid.NewGuid().ToString("n")[..8]);
        var store = Path.Combine(root, "29", "replay_store");
        Directory.CreateDirectory(store);
        foreach (var f in Directory.GetFiles(dir)) File.Copy(f, Path.Combine(store, Path.GetFileName(f)));
        try
        {
            var r = ReplayStore.Read("sample", root);
            Assert.Null(r.Problem);
            Assert.True(r.Listed > 0);
            Assert.All(r.Replays, x => Assert.NotNull(x.SavedAt));
            Assert.True(r.Replays.Count(x => x.Players.Count >= 2) >= r.Replays.Count / 2);
        }
        finally { Directory.Delete(root, true); }
    }
}

public sealed class ParityWebTests
{
    internal static async Task<(TestClient C, StubMatchmaker Mm)> Start(string playersJson = "{\"players\":[]}", bool secret = true)
    {
        var mm = new StubMatchmaker(playersJson);
        var c = await TestClient.Start(dir =>
        {
            var path = Path.Combine(dir, ConfigLoader.FileName);
            var cfg = JsonNode.Parse(File.ReadAllText(path))!;
            cfg["matchmaking"] ??= new JsonObject();
            cfg["matchmaking"]!["matchUrl"] = "http://127.0.0.1:9/match";
            cfg["matchmaking"]!["label"] = "Test MM";
            File.WriteAllText(path, cfg.ToJsonString());
            if (secret) File.WriteAllText(Path.Combine(dir, "data", "tag.secret"), "fake-tag-secret-for-tests");
        });
        c.Rt.Parity.Remote = new PlayerListClient(mm);
        c.Rt.Parity.ConnectionProbe = (_, _) => "wired";
        File.WriteAllText(Path.Combine(c.Data, "client.json"), File.ReadAllText(Path.Combine(c.Data, "client.json")));
        c.Rt.Settings.SetupComplete = true;
        return (c, mm);
    }

    internal static async Task<uint> CardIn(TestClient c, FakeCard card)
    {
        using var game = new HttpClient { BaseAddress = new Uri(c.Rt.WebUrl + "/") };
        var cab = new FakeCab();
        async Task<Response> Send(Request req)
        {
            using var content = new ByteArrayContent(req.ToByteArray());
            content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
            using var resp = await game.PostAsync("", content);
            return Response.Parser.ParseFrom(await resp.Content.ReadAsByteArrayAsync());
        }
        var pre = await Send(cab.PreLoad(card));
        var session = pre.PreLoadCard.SessionId;
        uint pilot = pre.PreLoadCard.AmId;
        if (pre.PreLoadCard.IsNewCard) pilot = (await Send(cab.Register(card, session))).RegisterCard.PilotId;
        var load = await Send(cab.Load(session, pilot));
        Assert.Equal(Error.Success, load.Error);
        return pilot;
    }

    internal static async Task Until(Func<bool> f) { for (var i = 0; i < 50 && !f(); i++) await Task.Delay(50); Assert.True(f()); }

    [Fact]
    public async Task PlayerList_CardIn_ShowsName_NoIds_AndReportsPresence()
    {
        var (c, mm) = await Start("{\"players\":[{\"name\":\"Remote\",\"state\":\"searching\",\"mode\":\"mix-match\",\"connection\":\"wifi\",\"quality\":\"stable\",\"ip\":\"10.1.2.3\",\"pcbSerial\":\"FAKEPCB\"}]}");
        await using var _ = c;
        var card = FakeCard.Make(41);
        var pilot = await CardIn(c, card);
        await Until(() => mm.Snapshot().Any(x => x.Path == "/tag/presence"));
        var call = mm.Snapshot().First(x => x.Path == "/tag/presence");
        Assert.Equal("fake-tag-secret-for-tests", call.Secret);
        var body = JsonNode.Parse(call.Body)!.AsObject();
        Assert.Equal(pilot, body["pilotId"]!.GetValue<uint>());
        Assert.False(body["hidden"]!.GetValue<bool>());
        Assert.Equal("wired", body["connection"]!.GetValue<string>());
        Assert.Equal("unknown", body["quality"]!.GetValue<string>());
        Assert.Equal(new[] { "activity", "activityAgeSeconds", "altClassId", "altGrade", "badgeId", "classId", "clientVersion", "connection", "connFilter", "favMsId", "gameVersion", "grade", "hidden", "level", "matchesDone", "minBars", "name", "netcodeProfile", "noWiden", "pilotId", "portMap", "probeSession", "profile", "quality", "region", "regionFilter", "shareProfile", "strictWired" }, body.Select(kv => kv.Key).Where(k => !k.StartsWith("hook") && !k.StartsWith("netProto") && k is not "cardDllKey" and not "lmDllKey" and not "exeKey" and not "exeOk" and not "netActive" and not "readerOk").Order());   // hook version / protocol keys depend on the hook beside the test run
        Assert.Equal(Exvs2.CardServer.Core.BuildInfo.ClientVersion, body["clientVersion"]!.GetValue<string>());
        Assert.Equal("IB-1.13-b106547", body["gameVersion"]!.GetValue<string>());
        Assert.Equal(1u, body["classId"]!.GetValue<uint>());   // a new card is Pilot; now sent while idle too

        var text = await c.Http.GetStringAsync("api/players");
        var j = JsonNode.Parse(text)!;
        Assert.True(j["enabled"]!.GetValue<bool>());
        Assert.Single(j["here"]!.AsArray());
        Assert.Equal("card_in", j["here"]![0]!["state"]!.GetValue<string>());
        Assert.Equal(1u, j["here"]![0]!["classId"]!.GetValue<uint>());               // flair: a new card's own class
        Assert.NotNull(j["labels"]?["suits"]);                                         // operator labels (empty template)
        Assert.True(File.Exists(Path.Combine(c.Rt.Config.DataDir, FlairLabels.FileName)));
        Assert.Equal("Remote", j["server"]!["players"]![0]!["name"]!.GetValue<string>());
        foreach (var bad in new[] { card.AccessCode, card.ChipId, "10.1.2.3", "FAKEPCB", "cardId", "127.0.0.1", "fake-tag" }) Assert.False(text.Contains(bad, StringComparison.OrdinalIgnoreCase), bad + " in " + text);
        // [2026-12-17 friend id] a card at this Client shows its Friend ID (pilot id) on its own row
        Assert.Equal(pilot, j["here"]![0]!["pilotId"]!.GetValue<uint>());
    }

    [Fact]
    public async Task HideSwitch_IsGone_AndPresenceStaysVisible()
    {
        var (c, mm) = await Start();
        await using var _ = c;
        var card = FakeCard.Make(42);
        File.WriteAllText(Path.Combine(c.Rt.Config.DataDir, "playerlist-hidden.json"), "[1]");
        // A leftover hide file is retired when the store is constructed; this Client already built one at start.
        // Recreate the store against this data dir to prove retirement, then card-in should still list the player.
        var retired = new PlayerHideStore(c.Rt.Config.DataDir);
        Assert.False(retired.IsHidden(1));
        Assert.False(File.Exists(Path.Combine(c.Rt.Config.DataDir, "playerlist-hidden.json")));
        await CardIn(c, card);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostRaw("api/card/playerlist", new { hidden = true })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.Http.GetAsync("api/card/playerlist")).StatusCode);
        Assert.Single((await c.Get("api/players"))["here"]!.AsArray());
        Assert.True((await c.PostRaw("api/card/login", new { accessCode = card.AccessCode, chipId = card.ChipId })).IsSuccessStatusCode);
        await Until(() => mm.Snapshot().Any(x => x.Path == "/tag/presence"));
        Assert.Contains(mm.Snapshot(), x => x.Path == "/tag/presence" && x.Body.Contains("\"hidden\":false"));
        Assert.DoesNotContain(mm.Snapshot(), x => x.Path == "/tag/presence" && x.Body.Contains("\"hidden\":true"));
        Assert.False(c.Rt.Parity.Hidden.IsHidden(c.Rt.Server!.Context.Cards.FindByUid(Exvs2.CardServer.Core.Security.CardKeys.Derive(card.AccessCode, card.ChipId).Uid)!.CardId));
    }

    [Fact]
    public async Task PlayerList_OffSetting_HidesLocalPage_ButStillSendsVisiblePresence()
    {
        var (c, mm) = await Start();
        await using var _ = c;
        await c.Post("api/op/parity", new { playerList = false });
        await CardIn(c, FakeCard.Make(43));
        await Until(() => mm.Snapshot().Any(x => x.Path == "/tag/presence"));
        Assert.Contains(mm.Snapshot(), x => x.Path == "/tag/presence" && x.Body.Contains("\"hidden\":false"));
        var j = await c.Get("api/players");
        Assert.False(j["enabled"]!.GetValue<bool>());
        Assert.Empty(j["here"]!.AsArray());
    }

    [Fact]
    public async Task PlayerList_NoSecret_SendsNoPresence()
    {
        var (c, mm) = await Start(secret: false);
        await using var _ = c;
        await CardIn(c, FakeCard.Make(44));
        await Task.Delay(300);
        Assert.DoesNotContain(mm.Snapshot(), x => x.Path == "/tag/presence");
        Assert.Single((await c.Get("api/players"))["here"]!.AsArray());
    }

    [Fact]
    public async Task Cabs_Api_RespectsStartOrder_AndOperatorOnly()
    {
        var (c, _) = await Start();
        await using var _ = c;
        var started = new List<ProcessStartInfo>();
        c.Rt.Parity.Cabs = new CabLauncher(c.Data, c.Rt.Games, new ExactExeRunningCheck(() => Array.Empty<string?>()), psi => { started.Add(psi); return 1; }, (_, _) => Task.CompletedTask);
        var folder = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        await c.Post("api/op/games/add", new { path = folder, name = "V29" });
        var st = await c.Get("api/op/cabs");
        Assert.True(st["cabs"]![0]!["exeFound"]!.GetValue<bool>());
        // LM is Off in tests: cabs still start; a warning is logged unless another LM/relay is ticked.
        var offWarns = () => c.Rt.Log.Since(0, 5000).Count(l => l.Level == "warn" && l.Source == "cabs" && l.Text == ClientParity.LmOffLaunchWarning);
        var before = offWarns();
        var r = await c.Post("api/op/cabs/start", new { names = new[] { "V29" }, externalLm = false });
        Assert.True(r["results"]![0]!["started"]!.GetValue<bool>());
        Assert.Single(started);
        Assert.Equal(before + 1, offWarns());
        var folder2 = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29_P2");
        await c.Post("api/op/games/add", new { path = folder2, name = "P2" });
        var afterOff = offWarns();
        var ok = await c.Post("api/op/cabs/start", new { names = new[] { "P2" }, externalLm = true });
        Assert.True(ok["results"]![0]!["started"]!.GetValue<bool>());
        Assert.Equal(2, started.Count);
        Assert.Equal(afterOff, offWarns());
        // Cross-site is refused.
        using var raw = new HttpClient { BaseAddress = c.Http.BaseAddress };
        Assert.Equal(HttpStatusCode.Forbidden, (await raw.PostAsync("api/op/cabs/start", new StringContent("{\"names\":[\"V29\"],\"externalLm\":true}", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(2, started.Count);
    }


    [Fact]
    public async Task Play_ReusesCabsStart_AndIsOperatorOnly()
    {
        var (c, _) = await Start();
        await using var _ = c;
        var started = new List<ProcessStartInfo>();
        var running = new List<string?>();
        c.Rt.Parity.Cabs = new CabLauncher(c.Data, c.Rt.Games, new ExactExeRunningCheck(() => running), psi => { started.Add(psi); return 1; }, (_, _) => Task.CompletedTask);
        c.Rt.Parity.Settings.ExternalLm = true;
        c.Rt.Parity.Settings.CabDelaySeconds = 0;
        var empty = await c.PostRaw("api/op/cabs/play", new { });
        Assert.Equal(HttpStatusCode.Conflict, empty.StatusCode);
        Assert.Contains("No game folders", await empty.Content.ReadAsStringAsync());
        Assert.Empty(started);
        var folder = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        await c.Post("api/op/games/add", new { path = folder, name = "V29" });
        Assert.Equal("idle", (await c.Get("api/status"))["play"]!["state"]!.GetValue<string>());
        var ok = await c.Post("api/op/cabs/play", new { });
        Assert.True(ok["results"]![0]!["started"]!.GetValue<bool>());
        Assert.Single(started);
        running.Add(Path.Combine(folder, ExactExeRunningCheck.CabExe));
        Assert.Equal("playing", (await c.Get("api/status"))["play"]!["state"]!.GetValue<string>());
        var again = await c.Post("api/op/cabs/play", new { });
        Assert.False(again["results"]![0]!["started"]!.GetValue<bool>());
        Assert.Single(started);
        using var raw = new HttpClient { BaseAddress = c.Http.BaseAddress };
        Assert.Equal(HttpStatusCode.Forbidden, (await raw.PostAsync("api/op/cabs/play", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
        var rebind = new HttpRequestMessage(HttpMethod.Post, "api/op/cabs/play") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        rebind.Headers.Add("X-Requested-With", "exvs2");
        rebind.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, (await c.Http.SendAsync(rebind)).StatusCode);
        Assert.Single(started);
    }

    [Fact]
    public async Task Replays_Api_ReadOnly_OperatorView()
    {
        var (c, _) = await Start();
        await using var _ = c;
        var folder = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        var store = Path.Combine(folder, "29", "replay_store");
        Directory.CreateDirectory(store);
        var list = ParityFixtures.Battle(".list.m_FileList.[0].", new[] { "PILOT-A", "PILOT-B" }, 0);
        list[".list.m_FileList.size"] = ParityFixtures.V(2, 1);
        list[".list.m_FileList.[0].m_FileName"] = ParityFixtures.V(7, Convert.ToBase64String(Encoding.ASCII.GetBytes("./29/replay_store/20261025_085524_00000000.bin")));
        File.WriteAllBytes(Path.Combine(store, "replay_list.json"), ParityFixtures.Svd1(list));
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(store, "replay_list.json"))));
        await c.Post("api/op/games/add", new { path = folder, name = "V29" });
        var text = await c.Http.GetStringAsync("api/op/replays");
        Assert.Contains("PILOT-A", text);
        Assert.DoesNotContain("FAKECHIP", text);
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(store, "replay_list.json")))));
        foreach (var page in new[] { "players", "cabs", "replays", "home", "updates", "parity.js", "parity.css" })
            Assert.True((await c.Http.GetAsync(page)).IsSuccessStatusCode, page);
    }
}
