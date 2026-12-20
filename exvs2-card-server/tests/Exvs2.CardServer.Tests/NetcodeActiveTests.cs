using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06 netcode active] Per cab: the game exe and the hook's own netcode report decide whether it may queue online.</summary>
public class NetcodeActiveTests
{
    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    static long NowMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    const string HsOn = "\"hs\":{\"hv\":1,\"nc\":1,\"dyn\":1,\"pk\":1,\"pkn\":9,\"od\":0,\"plan\":1,\"det\":7,\"poll\":1,\"bld\":1}";
    static string Live(string? hs, long? ts = null) =>
        "{\"v\":1,\"ts\":" + (ts ?? NowMs) + ",\"pid\":1,\"phase\":-1,\"delay\":-1,\"stalls\":-1,\"maxRtt\":-1,\"peers\":[]" + (hs is null ? "" : "," + hs) + "}";

    sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // ---------------------------------------------------------------- live file

    [Fact]
    public void Live_file_status_block_is_parsed_and_only_trusted_when_every_part_agrees()
    {
        var now = DateTimeOffset.UtcNow;
        var on = HookLiveStats.Parse(Live(HsOn, now.ToUnixTimeMilliseconds()), now)!;
        Assert.NotNull(on.Status);
        Assert.True(on.Status!.Active);
        Assert.Equal(7, on.Status.Detours);
        Assert.Equal(9, on.Status.Patched);
        Assert.Equal(0, on.Status.OnDisk);

        // "nc":1 with no detours is not trusted
        var lie = HookLiveStats.Parse(Live(HsOn.Replace("\"det\":7", "\"det\":0"), now.ToUnixTimeMilliseconds()), now)!;
        Assert.False(lie.Status!.Active);
        // DynamicInputDelay not applied
        var dyn = HookLiveStats.Parse(Live(HsOn.Replace("\"nc\":1,\"dyn\":1", "\"nc\":0,\"dyn\":0"), now.ToUnixTimeMilliseconds()), now)!;
        Assert.False(dyn.Status!.Active);
        Assert.Equal(0, dyn.Status.DynamicDelay);
        // build not checked (-1) still counts; another build (0) does not
        Assert.True(HookLiveStats.Parse(Live(HsOn.Replace("\"bld\":1", "\"bld\":-1"), now.ToUnixTimeMilliseconds()), now)!.Status!.Active);
        Assert.False(HookLiveStats.Parse(Live(HsOn.Replace("\"bld\":1", "\"bld\":0"), now.ToUnixTimeMilliseconds()), now)!.Status!.Active);
        // odd values read as "not run"
        var odd = HookLiveStats.Parse(Live(HsOn.Replace("\"poll\":1", "\"poll\":\"yes\""), now.ToUnixTimeMilliseconds()), now)!;
        Assert.Equal(-1, odd.Status!.DelayPoll);
        Assert.False(odd.Status.Active);
        // unknown version or no block: no status (an older hook)
        Assert.Null(HookLiveStats.Parse(Live(HsOn.Replace("\"hv\":1", "\"hv\":2"), now.ToUnixTimeMilliseconds()), now)!.Status);
        Assert.Null(HookLiveStats.Parse(Live(null, now.ToUnixTimeMilliseconds()), now)!.Status);
        // a stale file is no reading at all
        Assert.Null(HookLiveStats.Parse(Live(HsOn, now.AddSeconds(-10).ToUnixTimeMilliseconds()), now));
    }

    // ---------------------------------------------------------------- decision

    static HookLiveSnap Snap(HookLiveStatus? st) => new(DateTimeOffset.UtcNow, -1, null, null, null, null, Array.Empty<HookLivePeer>(), null, st);
    static readonly HookLiveStatus On = new(true, 1, 1, 9, 0, 1, 7, 1, 1);
    static readonly HookLiveStatus Off = new(false, 0, 0, 0, 0, 1, 7, 1, 1);
    static readonly GameExeTrust.Advice ExeOk = new(GameExeTrust.Kind.Ok, null, "aa");
    static readonly GameExeTrust.Advice ExeBad = new(GameExeTrust.Kind.Block, GameExeTrust.OnlineModified, "bb");

    [Fact]
    public void Decide_covers_exe_netcode_and_the_grace_period()
    {
        var ok = CabNetStatus.Decide(ExeOk, Snap(On), TimeSpan.FromMinutes(1));
        Assert.Equal(CabNetState.Ok, ok.State);
        Assert.False(ok.BlocksOnline);
        Assert.True(ok.ExeOk); Assert.True(ok.NetActive);

        var exe = CabNetStatus.Decide(ExeBad, Snap(On), TimeSpan.FromMinutes(1));
        Assert.Equal(CabNetState.ExeFailed, exe.State);
        Assert.Equal(GameExeTrust.OnlineModified, exe.Message);
        Assert.True(exe.BlocksOnline);
        Assert.False(exe.ExeOk);

        var off = CabNetStatus.Decide(ExeOk, Snap(Off), TimeSpan.FromMinutes(1));
        Assert.Equal(CabNetState.NetcodeOff, off.State);
        Assert.Equal(CabNetStatus.NetcodeOffLine, off.Message);
        Assert.False(off.NetActive);

        // just came up, no live file yet: checking (held, but not a failure)
        var early = CabNetStatus.Decide(ExeOk, null, TimeSpan.FromSeconds(3));
        Assert.Equal(CabNetState.Checking, early.State);
        Assert.Equal(CabNetStatus.CheckingLine, early.Message);
        Assert.True(early.BlocksOnline);
        Assert.Null(early.NetActive);
        // no fresh evidence after the grace period is unknown, not a hard netcode failure
        var late = CabNetStatus.Decide(ExeOk, null, CabNetStatus.Grace + TimeSpan.FromSeconds(1));
        Assert.Equal(CabNetState.Unknown, late.State);
        Assert.Null(late.Message);
        Assert.Null(late.NetActive);
        Assert.False(late.BlocksOnline);

        // an older hook that runs (fresh file) but doesn't report: not held back
        var older = CabNetStatus.Decide(ExeOk, Snap(null), TimeSpan.FromMinutes(1));
        Assert.Equal(CabNetState.Unknown, older.State);
        Assert.False(older.BlocksOnline);
        Assert.Null(older.NetActive);
        // not running: nothing to say
        Assert.Equal(CabNetState.Unknown, CabNetStatus.Decide(ExeOk, null, null).State);
        Assert.False(CabNetStatus.Decide(null, null, null).BlocksOnline);
    }

    [Fact]
    public void Messages_are_one_plain_line_and_never_name_a_server_or_address()
    {
        foreach (var m in new[] { CabNetStatus.NetcodeOffLine, CabNetStatus.NoStatusLine, CabNetStatus.CheckingLine })
        {
            Assert.DoesNotContain('\n', m);
            Assert.True(m.Length < 120, m);
            foreach (var bad in new[] { "server", "http", "127.", "IP" }) Assert.DoesNotContain(bad, m, StringComparison.Ordinal);
        }
        var log = CabNetStatus.LogLine("Cab 1", CabNetStatus.Decide(ExeOk, Snap(Off), TimeSpan.FromMinutes(1)), Off);
        Assert.Contains("Cab 1: online off", log);
        Assert.Contains("DynamicInputDelay 0", log);
        Assert.DoesNotContain("0x", log);
    }

    [Fact]
    public void Every_language_has_the_netcode_lines()
    {
        var en = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("i18n.en.json")!))!.AsObject();
        Assert.Equal(CabNetStatus.NetcodeOffLine, en["net.netcode_off"]!.GetValue<string>());
        Assert.Equal(CabNetStatus.NoStatusLine, en["net.no_status"]!.GetValue<string>());
        Assert.Equal(CabNetStatus.CheckingLine, en["net.checking"]!.GetValue<string>());
        Assert.Equal(MatchNet.HookOffLabel, en["room.delay_hook_off"]!.GetValue<string>());
        foreach (var lang in new[] { "ja", "ko", "zh-Hans", "zh-Hant" })
        {
            var t = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{lang}.json")!))!.AsObject();
            foreach (var k in new[] { "net.netcode_off", "net.no_status", "net.checking", "room.delay_hook_off" })
                Assert.False(string.IsNullOrWhiteSpace(t[k]?.GetValue<string>()), $"{lang} {k}");
        }
    }

    // ---------------------------------------------------------------- gate

    static readonly string Tag = Redact.Serial("PCBNETGATE1");   // RegisterPcb hands the gate the redacted tag, as PcbTags lists it

    sealed class Fixture : IDisposable
    {
        public readonly DirectoryInfo Root = Directory.CreateTempSubdirectory("netgate-");
        public readonly GameFolderEntry Cab;
        public bool Running = true;
        public HookLiveSnap? LiveNow;
        public readonly List<string> Warnings = new(), Infos = new();
        public readonly GameExeTrust Exes;
        public readonly byte[] ExeBytes = { 1, 2, 3, 4 };
        public Fixture(bool officialExe = true)
        {
            var d = Path.Combine(Root.FullName, "CAB1");
            Directory.CreateDirectory(d);
            File.WriteAllBytes(Path.Combine(d, GameExeTrust.CabFileName), ExeBytes);
            File.WriteAllText(Path.Combine(d, "config.ini"), "[config]\r\nserial=PCBNETGATE1\r\n");
            Cab = new GameFolderEntry { Id = "aaaaaaaaaaaa", Name = "Cab 1", Path = d };
            Exes = new GameExeTrust(Root.FullName, officialExe ? new[] { Sha(ExeBytes) } : new[] { new string('0', 64) });
        }
        public CabNetGate Gate(TimeProvider? time = null, GameFolderEntry? byIp = null) =>
            new(() => new[] { Cab }, () => Exes, _ => Running, _ => byIp, _ => "Cab 1", Warnings.Add, Infos.Add, time)
            { BootWait = TimeSpan.FromMilliseconds(300), ReadLive = (_, _) => LiveNow };
        public void Dispose() { try { Root.Delete(true); } catch { } }
    }

    [Fact]
    public void Gate_finds_the_cab_by_its_pcb_tag_or_its_address()
    {
        using var f = new Fixture();
        var g = f.Gate();
        Assert.Same(f.Cab, g.FolderFor(Tag, null));
        Assert.Null(g.FolderFor(Redact.Serial("SOMEONEELSE"), null));
        var byIp = f.Gate(byIp: f.Cab);
        Assert.Same(f.Cab, byIp.FolderFor(Redact.Serial("SOMEONEELSE"), IPAddress.Loopback));
    }

    [Fact]
    public void Gate_lets_a_cab_queue_when_its_exe_is_original_and_its_netcode_is_on()
    {
        using var f = new Fixture();
        f.LiveNow = Snap(On);
        var g = f.Gate();
        Assert.True(g.AllowQueue(Tag, null));
        Assert.Empty(f.Warnings);
        Assert.Contains(f.Infos, x => x.StartsWith("Cab 1: online on", StringComparison.Ordinal));
        Assert.Null(g.RowLine(f.Cab));
        Assert.True(g.Check(f.Cab).NetActive);
    }

    [Fact]
    public void Gate_holds_back_a_cab_whose_netcode_did_not_turn_on_until_it_closes()
    {
        using var f = new Fixture();
        f.LiveNow = Snap(Off);
        var g = f.Gate();
        Assert.False(g.AllowQueue(Tag, null));
        Assert.Equal("Cab 1: " + CabNetStatus.NetcodeOffLine, Assert.Single(f.Warnings));
        Assert.Equal(CabNetStatus.NetcodeOffLine, g.RowLine(f.Cab));
        // a later good reading doesn't help this boot (the cab got no matchmaker)
        f.LiveNow = Snap(On);
        Assert.Equal(CabNetState.NetcodeOff, g.Check(f.Cab).State);
        // closing the cab clears it
        f.Running = false;
        Assert.Null(g.RowLine(f.Cab));
        Assert.Equal(CabNetState.Unknown, g.Check(f.Cab).State);
        f.Running = true;
        Assert.True(g.AllowQueue(Tag, null));
    }

    [Fact]
    public void Gate_holds_back_a_cab_with_a_modified_exe_without_waiting_for_its_hook()
    {
        using var f = new Fixture(officialExe: false);
        f.LiveNow = Snap(On);
        var g = f.Gate();
        g.BootWait = TimeSpan.FromSeconds(30);   // must not wait: the exe already decides
        var t0 = DateTimeOffset.UtcNow;
        Assert.False(g.AllowQueue(Tag, null));
        Assert.True(DateTimeOffset.UtcNow - t0 < TimeSpan.FromSeconds(5));
        Assert.Contains(f.Warnings, w => w.Contains(GameExeTrust.OnlineModified, StringComparison.Ordinal));
        Assert.False(g.Check(f.Cab).ExeOk);
    }

    [Fact]
    public void Gate_waits_briefly_for_the_live_file_and_holds_back_a_cab_that_never_reports()
    {
        using var f = new Fixture();
        var g = f.Gate();
        var calls = 0;
        g.ReadLive = (_, _) => ++calls >= 2 ? Snap(On) : null;   // appears on the second read
        Assert.True(g.AllowQueue(Tag, null));
        Assert.True(calls >= 2);

        using var f2 = new Fixture();
        var g2 = f2.Gate();
        f2.LiveNow = null;
        Assert.False(g2.AllowQueue(Tag, null));
        Assert.Equal("Cab 1: " + CabNetStatus.NoStatusLine, Assert.Single(f2.Warnings));
    }

    [Fact]
    public void Gate_leaves_older_hooks_and_cabs_of_other_clients_alone()
    {
        using var f = new Fixture();
        f.LiveNow = Snap(null);   // an older hook: fresh file, no status block
        Assert.True(f.Gate().AllowQueue(Tag, null));
        Assert.True(f.Gate().AllowQueue("NOTOURS", IPAddress.Parse("192.0.2.9")));
    }

    [Fact]
    public void Row_says_checking_right_after_a_cab_comes_up_then_off_without_fresh_evidence_until_verified()
    {
        using var f = new Fixture();
        var clock = new Clock(DateTimeOffset.UtcNow);
        var g = f.Gate(clock);
        Assert.Equal(CabNetStatus.CheckingLine, g.RowLine(f.Cab));
        Assert.Null(g.Check(f.Cab).NetActive);
        clock.Now += CabNetStatus.Grace + TimeSpan.FromSeconds(1);
        // never verified on during this boot: no fresh status is reported off, as before, so no server lets it queue
        Assert.Equal(CabNetStatus.NoStatusLine, g.RowLine(f.Cab));
        Assert.False(g.Check(f.Cab).NetActive);
        f.LiveNow = Snap(On);
        Assert.Null(g.RowLine(f.Cab));
        Assert.True(g.Check(f.Cab).NetActive);
    }

    [Fact]
    public void Never_verified_cab_with_a_stale_file_is_off_and_a_verified_cab_carries_then_becomes_unknown()
    {
        using var f = new Fixture();
        var clock = new Clock(DateTimeOffset.UtcNow);
        var gate = f.Gate(clock);
        f.LiveNow = null;
        Assert.Null(gate.Check(f.Cab).NetActive);   // just came up: checking
        clock.Now += CabNetStatus.Grace + TimeSpan.FromSeconds(1);
        Assert.False(gate.Check(f.Cab).NetActive);
        f.LiveNow = Snap(On) with { At = clock.Now };
        Assert.True(gate.Check(f.Cab).NetActive);
        f.LiveNow = null;
        clock.Now += TimeSpan.FromSeconds(60);
        Assert.True(gate.Check(f.Cab).NetActive);   // bounded carry after a verified boot
        clock.Now += CabNetStatus.ActiveCarry;
        Assert.Null(gate.Check(f.Cab).NetActive);   // verified earlier this boot: unknown after the carry, never a false "off"
    }

    [Fact]
    public void Boot_holds_a_hook_that_reports_off_even_when_its_failure_details_are_incomplete()
    {
        using var f = new Fixture();
        f.LiveNow = Snap(On with { Active = false, PatchCheck = -1, DetourCheck = -1, Detours = -1, DelayPoll = -1, Build = -1 });
        var gate = f.Gate();
        Assert.False(gate.AllowQueue(Tag, null));
        Assert.Equal(CabNetState.NetcodeOff, gate.Check(f.Cab).State);
    }

    [Fact]
    public void Post_match_stale_file_and_briefly_inactive_status_do_not_report_netcode_off()
    {
        using var f = new Fixture();
        var clock = new Clock(DateTimeOffset.UtcNow);
        var gate = f.Gate(clock);
        gate.ReadLive = HookLiveStats.Read;
        var path = Path.Combine(f.Cab.Path, HookLiveStats.FileName);
        void Write(string hs) => File.WriteAllText(path, Live(hs, clock.Now.ToUnixTimeMilliseconds()));
        Write(HsOn);
        Assert.True(gate.Check(f.Cab).NetActive);
        clock.Now += TimeSpan.FromMinutes(1); // saved result; old live file stops refreshing
        Assert.True(gate.Check(f.Cab).NetActive); // bounded carry of the positively verified boot keeps strict-mode presence usable
        Assert.False(gate.Check(f.Cab).BlocksOnline);
        File.Delete(path);
        clock.Now += TimeSpan.FromSeconds(30);
        Assert.True(gate.Check(f.Cab).NetActive); // card out/in does not reset the running cab's verified boot
        for (var i = 0; i < 2; i++)
        {
            clock.Now += TimeSpan.FromSeconds(2);
            Write(HsOn.Replace("\"nc\":1", "\"nc\":0").Replace("\"poll\":1", "\"poll\":0"));
            Assert.True(gate.Check(f.Cab).NetActive); // brief contradictory readings do not replace the confirmed boot verdict
        }
        Write(HsOn);
        Assert.True(gate.Check(f.Cab).NetActive);
        clock.Now += CabNetStatus.ActiveCarry + TimeSpan.FromSeconds(1);
        Assert.Null(gate.Check(f.Cab).NetActive); // do not claim a fresh or indefinitely valid observation
        Assert.Contains(f.Infos, line => line.Contains("netcode not reported", StringComparison.Ordinal));
        Assert.Contains(f.Infos, line => line.Contains("last confirmed on (no fresh status)", StringComparison.Ordinal));
        Assert.DoesNotContain(f.Infos, line => line.Contains("online off", StringComparison.Ordinal));
    }

    [Fact]
    public void Runtime_off_needs_concrete_failure_and_advancing_samples_for_the_confirmation_window()
    {
        using var f = new Fixture();
        var clock = new Clock(DateTimeOffset.UtcNow);
        var gate = f.Gate(clock);
        f.LiveNow = Snap(On) with { At = clock.Now };
        Assert.True(gate.Check(f.Cab).NetActive);
        clock.Now += TimeSpan.FromMinutes(1);
        f.LiveNow = Snap(Off) with { At = clock.Now };
        Assert.Equal(CabNetState.Unknown, gate.Check(f.Cab).State);
        Assert.True(gate.Check(f.Cab).NetActive);
        clock.Now += CabNetStatus.OffConfirmation + TimeSpan.FromSeconds(1);
        Assert.True(gate.Check(f.Cab).NetActive); // repeatedly reading the same sample is not confirmation
        f.LiveNow = Snap(On) with { At = clock.Now };
        Assert.True(gate.Check(f.Cab).NetActive); // recovery cancels the tentative failure
        f.LiveNow = Snap(Off) with { At = clock.Now };
        Assert.True(gate.Check(f.Cab).NetActive);
        clock.Now += CabNetStatus.OffConfirmation;
        f.LiveNow = Snap(Off) with { At = clock.Now };
        Assert.False(gate.Check(f.Cab).NetActive);
        Assert.True(gate.Check(f.Cab).BlocksOnline);
        f.LiveNow = null;
        Assert.False(gate.Check(f.Cab).NetActive); // a confirmed off stays off while the file is missing or stale
        Assert.True(gate.Check(f.Cab).BlocksOnline);
        f.LiveNow = Snap(Off) with { At = clock.Now };
        Assert.False(gate.Check(f.Cab).NetActive);
        f.Running = false;
        gate.Check(f.Cab);
        f.Running = true;
        f.LiveNow = Snap(On) with { At = clock.Now };
        Assert.True(gate.Check(f.Cab).NetActive);
    }

    [Fact]
    public void Confirmed_boot_carry_is_cab_scoped_and_never_survives_a_new_boot()
    {
        using var first = new Fixture();
        using var other = new Fixture();
        var clock = new Clock(DateTimeOffset.UtcNow);
        var gate = first.Gate(clock);
        first.LiveNow = Snap(On);
        Assert.True(gate.Check(first.Cab).NetActive);
        first.LiveNow = null;
        clock.Now += TimeSpan.FromSeconds(30);
        Assert.True(gate.Check(first.Cab).NetActive);
        Assert.Null(gate.Check(other.Cab).NetActive);
        gate.BootWait = TimeSpan.Zero;
        Assert.False(gate.AllowQueue(Tag, null));
        Assert.Null(gate.Check(first.Cab).NetActive);
    }

    [Fact]
    public async Task First_presence_after_card_reentry_keeps_the_cabs_verified_status_in_strict_mode()
    {
        var (client, mm) = await ParityWebTests.Start();
        await using var disposable = client;
        var folder = ParityFixtures.GameFolderOnline(client.Dir, "CAB1");
        File.AppendAllText(Path.Combine(folder, "config.ini"), "serial=" + new FakeCab().Serial + "\r\nIpAddress=127.0.0.1\r\n");
        client.Rt.Games.Add(folder, "CAB1");
        client.Rt.Parity.CabRunningOverride = _ => true;
        client.Rt.Parity.NetGate.ReadLive = (_, at) => Snap(On) with { At = at };
        var card = FakeCard.Make(891);
        var pilot = await ParityWebTests.CardIn(client, card);
        await ParityWebTests.Until(() => mm.Snapshot().Any(x => x.Path == "/tag/presence"));
        Assert.All(mm.Snapshot().Where(x => x.Path == "/tag/presence"),
            x => Assert.True(JsonNode.Parse(x.Body)!["netActive"]!.GetValue<bool>()));
        var id = client.Rt.Server!.Context.Cards.FindByPilot(pilot)!.CardId;
        client.Rt.Parity.NetGate.ReadLive = (_, _) => null;
        client.Rt.Parity.Here.MatchDone(id);
        await client.Rt.Parity.SendAsync(new[] { id }, CancellationToken.None);
        client.Rt.Parity.Here.Drop(id);
        var before = mm.Snapshot().Count;
        await ParityWebTests.CardIn(client, card);
        await ParityWebTests.Until(() => mm.Snapshot().Skip(before).Any(x => x.Path == "/tag/presence"));
        Assert.All(mm.Snapshot().Skip(before).Where(x => x.Path == "/tag/presence"),
            x => Assert.True(JsonNode.Parse(x.Body)!["netActive"]!.GetValue<bool>()));
    }

    private sealed class PausedLeave : HttpMessageHandler
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<JsonObject> _reports = new();
        public JsonObject[] Reports() { lock (_reports) return _reports.ToArray(); }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            if (body["leave"]?.GetValue<bool>() == true)
            {
                Started.TrySetResult();
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(15)); // control simulated server completion, not the HTTP timeout
            }
            lock (_reports) _reports.Add(body);
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
        }
    }

    [Fact]
    public async Task Delayed_card_out_cannot_delete_a_new_card_in_presence()
    {
        var (client, _) = await ParityWebTests.Start();
        await using var disposable = client;
        using var remote = new PausedLeave();
        client.Rt.Parity.Remote = new PlayerListClient(remote);
        var folder = ParityFixtures.GameFolderOnline(client.Dir, "CAB1");
        File.AppendAllText(Path.Combine(folder, "config.ini"), "serial=" + new FakeCab().Serial + "\r\nIpAddress=127.0.0.1\r\n");
        client.Rt.Games.Add(folder, "CAB1");
        client.Rt.Parity.CabRunningOverride = _ => true;
        client.Rt.Server!.Context.Game.TeamSync = null;
        client.Rt.Parity.NetGate.ReadLive = (_, at) => Snap(On) with { At = at };
        var card = FakeCard.Make(892);
        var pilot = await ParityWebTests.CardIn(client, card);
        var id = client.Rt.Server!.Context.Cards.FindByPilot(pilot)!.CardId;
        await client.Rt.Parity.SendAsync(new[] { id }, CancellationToken.None);
        await client.Rt.Server.Context.Game.HandleAsync(new FakeCab().Charge(), IPAddress.Loopback, null, CancellationToken.None);
        await remote.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            client.Rt.Parity.NetGate.ReadLive = (_, _) => null;
            await ParityWebTests.CardIn(client, card);
            var report = client.Rt.Parity.SendAsync(new[] { id }, CancellationToken.None);
            Assert.False(report.IsCompleted);
            remote.Resume.TrySetResult();
            await report;
            var sent = remote.Reports();
            var leave = Array.FindLastIndex(sent, r => r["leave"]?.GetValue<bool>() == true);
            Assert.True(leave >= 0);
            Assert.NotEmpty(sent.Skip(leave + 1));
            Assert.All(sent.Skip(leave + 1), r => Assert.True(r["netActive"]!.GetValue<bool>()));
        }
        finally { remote.Resume.TrySetResult(); }
    }

    [Fact]
    public void Incomplete_install_checks_are_unknown_rather_than_positive_failure()
    {
        var incomplete = On with { Active = false, PatchCheck = -1, Patched = -1,
            OnDisk = -1, DetourCheck = -1, Detours = -1, DelayPoll = -1, Build = -1 };
        Assert.Null(CabNetStatus.Decide(ExeOk, Snap(incomplete), TimeSpan.FromMinutes(1)).NetActive);
        Assert.False(CabNetStatus.Decide(ExeOk, Snap(On with { Active = false, DelayPoll = 0 }), TimeSpan.FromMinutes(1)).NetActive);
        Assert.False(CabNetStatus.Decide(ExeOk, Snap(On with { Active = false, DynamicDelay = -1 }), TimeSpan.FromMinutes(1)).NetActive);
        Assert.True(CabNetStatus.Decide(ExeOk, Snap(On with { Patched = 0, OnDisk = 9 }), TimeSpan.FromMinutes(1)).NetActive);
        Assert.False(CabNetStatus.Decide(ExeOk, Snap(On with { Active = false, Build = 0 }), TimeSpan.FromMinutes(1)).NetActive);
    }

    // ---------------------------------------------------------------- RegisterPcb

    [Fact]
    public async Task RegisterPcb_gives_no_matchmaker_to_a_cab_the_gate_refuses_but_keeps_stun()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Matchmaking.MatchUrl = "http://127.0.0.1:28999/match";
        cfg.Matchmaking.StunHost = "127.0.0.1";
        await using var s = await TestServer.Start(cfg);
        string? seenPcb = null;
        s.Ctx.Game.CabOnlineGate = (pcb, _) => { seenPcb = pcb; return false; };
        var cab = new FakeCab();
        var reg = await s.Send(cab.RegisterPcb());
        Assert.Equal(Error.Success, reg.Error);
        Assert.DoesNotContain(reg.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvMatch);
        Assert.Contains(reg.RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvStun);
        Assert.Equal(Redact.Serial(cab.Serial), seenPcb);

        s.Ctx.Game.CabOnlineGate = (_, _) => true;
        Assert.Contains((await s.Send(cab.RegisterPcb())).RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvMatch);
        s.Ctx.Game.CabOnlineGate = (_, _) => throw new InvalidOperationException("broken gate");
        Assert.Contains((await s.Send(cab.RegisterPcb())).RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvMatch);
        // only cabinets are checked (a live monitor PCB is not a cab with a hook)
        var asked = false;
        s.Ctx.Game.CabOnlineGate = (_, _) => { asked = true; return false; };
        var monitor = cab.RegisterPcb(); monitor.RegisterPcb.PcbType = PcbType.PcbLiveMonitor;
        Assert.Contains((await s.Send(monitor)).RegisterPcb.ServerInfo, i => i.ServerType == ServerType.SrvMatch);
        Assert.False(asked);
    }

    [Fact]
    public async Task RegisterPcb_doesnt_ask_the_gate_when_there_is_no_matchmaker()
    {
        await using var s = await TestServer.Start();
        var asked = false;
        s.Ctx.Game.CabOnlineGate = (_, _) => { asked = true; return false; };
        await s.Send(new FakeCab().RegisterPcb());
        Assert.False(asked);
    }

    // ---------------------------------------------------------------- post-match delay evidence

    [Fact]
    public void Missing_samples_or_a_current_inactive_hook_do_not_assert_a_historical_hook_off()
    {
        // the ini says adaptive but there are no samples at all
        var none = HookDelayStats.Merge(null, null, null, adaptive: true, cap: 12);
        Assert.Equal("Not reported", none.Label);
        var o = HookDelayStats.Overlay(none);
        Assert.Equal("reported", o.Source);
        Assert.Equal("Not reported", o.Label);
        // keyDelay doesn't make it look adaptive either
        Assert.Equal("Not reported", HookDelayStats.Overlay(HookDelayStats.Merge(null, null, 4, true, 12)).Label);
        // A current inactive snapshot does not discard the saved game measurement.
        var off = HookDelayStats.Overlay(new HookDelay(4, 8, 6, 4, 8, 12, 8, null, null, null, true), netActive: false);
        Assert.Equal("reported", off.Source);
        Assert.Equal("8f", off.Label);
        Assert.Null(off.Min);
        // a working hook keeps its label
        Assert.Equal("adaptive", HookDelayStats.Overlay(new HookDelay(4, 8, 6, 4, 8, 12, 8, null, null, null, true), netActive: true).Source);
        // DynamicInputDelay=0 with a keyDelay keeps the honest keyDelay label
        Assert.Equal("Fixed 4f (keyDelay)", HookDelayStats.Merge(null, null, 4, false, null).Label);
    }

    [Fact]
    public void Local_and_legacy_shared_game_measurements_do_not_infer_hook_state()
    {
        var rep = new MatchNet.Report(1, 2, 0, 0, false, 0, null, Array.Empty<MatchNet.Man>(),
            new MatchNet.Net(6, 6, 0, 0, 0, Array.Empty<MatchNet.Peer>()), 0, false);
        var shared = MatchShare.Build(rep, null, null, null);
        Assert.Equal("reported", shared.Net!.DelaySource);
        Assert.Equal("6f", shared.Net.DelayLabel);

        var old = new SharedReport { Pk = "0123456789abcdef", Net = new SharedNet { InputDelay = 6, DelaySource = "fixed" } };
        var net = MatchShare.NetOf(old)!;
        Assert.Equal("reported", net.DelaySource);
        Assert.Equal("6f", net.DelayLabel);
        var keyed = new SharedReport { Pk = "0123456789abcdef", Net = new SharedNet { InputDelay = 4, DelaySource = "fixed", DelayLabel = "Fixed 4f (keyDelay)" } };
        Assert.Equal("Fixed 4f (keyDelay)", MatchShare.NetOf(keyed)!.DelayLabel);
        var adaptive = new SharedReport { Pk = "0123456789abcdef", Net = new SharedNet { InputDelay = 8, DelaySource = "adaptive", DelayMin = 4, DelayMax = 8 } };
        Assert.Equal("adaptive", MatchShare.NetOf(adaptive)!.DelaySource);
    }

    [Theory]
    [InlineData(9u, "9f")]
    [InlineData(0u, "Not reported")]
    public void Legacy_hook_off_labels_are_repaired_without_losing_stalls_or_start_delay(uint delay, string label)
    {
        var old = new SharedReport
        {
            Pk = "0123456789abcdef",
            Net = new SharedNet { InputDelay = delay, StartDelay = 9, Stalls = 122, StallFrames = 396,
                DelaySource = MatchNet.HookOffSource, DelayLabel = MatchNet.HookOffLabel },
        };
        var result = MatchShare.NetOf(old)!;
        Assert.Equal(label, result.DelayLabel);
        Assert.Equal(9u, result.StartDelay);
        Assert.Equal(122u, result.Stalls);
        Assert.Equal(396u, result.StallFrames);
        Assert.Null(result.DelayMin);
        Assert.Null(result.DelayMax);
        var absent = old with { Net = old.Net! with { InputDelay = null } };
        Assert.Equal("Not reported", MatchShare.NetOf(absent)!.DelayLabel);
    }

    [Fact]
    public void Saved_1on1_summary_uses_game_report_when_the_overlay_has_no_samples()
    {
        var report = new MatchNet.Report(1, 2, 0, 0, true, 106, null,
            new[] { new MatchNet.Man(2, false, 111) }, new MatchNet.Net(9, 9, 0, 121, 288, Array.Empty<MatchNet.Peer>()),
            4, true);
        var summary = MatchNet.Summarize(report, Array.Empty<MatchNet.Report>(), _ => null, Array.Empty<MatchNet.SeatInfo>());
        var own = Assert.Single(summary.Players, p => p.You);
        Assert.Equal("9f", own.Net!.DelayLabel);
        var overlay = HookDelayStats.Overlay(HookDelayStats.Merge(null, null, 4, true, 9), netActive: true);
        var overlaid = MatchNet.WithHookDelay(summary, new Dictionary<string, MatchNet.HookDelayOverlay>
            { [SeatKeys.Pilot(2, 1)] = overlay });
        Assert.Equal("9f", Assert.Single(overlaid.Players, p => p.You).Net!.DelayLabel);
        Assert.Equal(121u, Assert.Single(overlaid.Players, p => p.You).Net!.Stalls);
        Assert.Null(Assert.Single(overlaid.Players, p => p.You).Net!.DelayMin);
        Assert.Equal("9f", MatchShare.Build(report, null, null, overlay).Net!.DelayLabel);
    }

    // ---------------------------------------------------------------- presence

    [Fact]
    public async Task Presence_reports_the_cab_exe_hash_and_netcode_state_of_the_cab_the_card_is_in()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        c.Rt.Games.Add(dir, "CAB1");
        var card = FakeCard.Make(61);
        await ParityWebTests.CardIn(c, card);
        var n0 = mm.Snapshot().Count(x => x.Path == "/tag/presence");
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        await ParityWebTests.Until(() => mm.Snapshot().Count(x => x.Path == "/tag/presence") > n0);
        var body = mm.Snapshot().Where(x => x.Path == "/tag/presence").Select(x => JsonNode.Parse(x.Body)!).Last(b => b["name"] is not null);
        Assert.Equal(Sha(Array.Empty<byte>()), body["exeKey"]!.GetValue<string>());
        Assert.NotNull(body["exeOk"]);
        Assert.Null(body["netActive"]);   // the cab isn't running: not known
        // [2026-12-10] the cab's hook DLL and bngrw.dll verdicts ride beside exeOk; both pass for this fixture folder
        Assert.True(body["hookOk"]!.GetValue<bool>());
        Assert.True(body["readerOk"]!.GetValue<bool>());
        Assert.DoesNotContain(dir, body.ToJsonString());
    }
}
