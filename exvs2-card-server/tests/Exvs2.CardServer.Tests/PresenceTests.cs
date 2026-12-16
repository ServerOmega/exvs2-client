using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Presence;

namespace Exvs2.CardServer.Tests;

public class PresenceTests
{
    [Fact]
    public void Activity_IdleAndRunning_ArePublicOnly()
    {
        var idle = PresenceText.Activity(new PresenceSnapshot(PresenceText.Phase.Idle, 0, 0, 0, null, null, true, DateTimeOffset.UnixEpoch));
        Assert.Equal("Idle", idle["details"]!.GetValue<string>());
        Assert.Equal("Online", idle["state"]!.GetValue<string>());

        var run = PresenceText.Activity(new PresenceSnapshot(PresenceText.Phase.Running, 2, 0, 0, null, "North America", true, DateTimeOffset.UnixEpoch));
        Assert.Equal("2 cabs running", run["details"]!.GetValue<string>());
        Assert.Equal("North America", run["state"]!.GetValue<string>());
        AssertNoPrivate(run);
    }

    [Fact]
    public void Activity_SearchingAndInMatch_IncludeModeRegionAndCounts()
    {
        var q = PresenceText.Activity(new PresenceSnapshot(PresenceText.Phase.Searching, 2, 2, 0, "Class", "North America", true, DateTimeOffset.UnixEpoch));
        Assert.Equal("Searching for a match", q["details"]!.GetValue<string>());
        Assert.Equal("Class · 2 cabs · North America", q["state"]!.GetValue<string>());

        var m = PresenceText.Activity(new PresenceSnapshot(PresenceText.Phase.InMatch, 2, 1, 1, "Practice", "Europe", true, DateTimeOffset.UnixEpoch));
        Assert.Equal("In a match", m["details"]!.GetValue<string>());
        Assert.Equal("Practice · 2 cabs · 1 in queue, 1 in match · Europe", m["state"]!.GetValue<string>());
        AssertNoPrivate(q);
        AssertNoPrivate(m);
    }

    [Fact]
    public void Activity_DropsPrivateRegionAndUnknownMode()
    {
        var a = PresenceText.Activity(new PresenceSnapshot(PresenceText.Phase.AtCab, 1, 0, 0, "pilot-1234567", "127.0.0.1", true, DateTimeOffset.UnixEpoch));
        Assert.Equal("At the cab", a["details"]!.GetValue<string>());
        Assert.Equal("Online", a["state"]!.GetValue<string>());
        AssertNoPrivate(a);
        Assert.Null(PresenceText.CleanPublic("http://example:28090/match"));
        Assert.Null(PresenceText.CleanPublic("10.0.0.5"));
        Assert.Null(PresenceText.CleanPublic("card 123456789012"));
        Assert.Equal("Server A", PresenceText.CleanPublic("Server A"));
        Assert.Equal("Class", PresenceText.CleanMode("class-solo"));
        Assert.Equal("Practice", PresenceText.ModeFromActivity("practice_result"));
        Assert.Equal("Class team", PresenceText.ModeFromActivity("mode:class-team"));
    }

    [Fact]
    public void Session_TracksSearchThenMatchThenResult()
    {
        var s = new PresenceSession();
        var t0 = DateTimeOffset.Parse("2026-11-20T12:00:00Z");
        var idle = s.Build(0, 0, 0, "NA", true, t0);
        Assert.Equal(PresenceText.Phase.Idle, idle.Phase);

        var menus = s.Build(2, 1, 0, "North America", true, t0.AddSeconds(1));
        Assert.Equal(PresenceText.Phase.AtCab, menus.Phase);
        Assert.Equal(2, menus.CabsRunning);

        var search = s.Build(2, 2, 2, "North America", true, t0.AddMinutes(1));
        Assert.Equal(PresenceText.Phase.Searching, search.Phase);
        Assert.Equal(2, search.Searching);

        var match = s.Build(2, 2, 0, "North America", true, t0.AddMinutes(2));
        Assert.Equal(PresenceText.Phase.InMatch, match.Phase);
        Assert.Equal(2, match.InMatch);

        s.NoteActivity("online_result", t0.AddMinutes(10));
        s.NoteActivity("mode:class-solo", t0.AddMinutes(10));
        var after = s.Build(2, 2, 0, "North America", true, t0.AddMinutes(10));
        Assert.Equal(PresenceText.Phase.Menu, after.Phase);
        Assert.Equal("Class", after.Mode);

        var later = s.Build(0, 0, 0, "North America", true, t0.AddMinutes(11));
        Assert.Equal(PresenceText.Phase.Idle, later.Phase);
        Assert.Null(later.Mode);
    }

    [Fact]
    public void Activity_NamesTheModesThisClientCanSee()
    {
        var at = DateTimeOffset.UnixEpoch;
        PresenceSnapshot S(PresenceText.Phase phase, string? mode = null, bool custom = false) =>
            new(phase, 1, phase == PresenceText.Phase.Searching ? 1 : 0, phase == PresenceText.Phase.InMatch ? 1 : 0, mode, "North America", true, at, custom);

        Assert.Equal("Main menu", PresenceText.Activity(S(PresenceText.Phase.Menu, "Class"))["details"]!.GetValue<string>());
        Assert.Equal("Class · North America", PresenceText.Activity(S(PresenceText.Phase.Menu, "Class"))["state"]!.GetValue<string>());
        Assert.Equal("Training", PresenceText.Activity(S(PresenceText.Phase.Training, "Training"))["details"]!.GetValue<string>());
        Assert.Equal("North America", PresenceText.Activity(S(PresenceText.Phase.Training, "Training"))["state"]!.GetValue<string>());
        Assert.Equal("Practice", PresenceText.Activity(S(PresenceText.Phase.Practice, "Practice"))["details"]!.GetValue<string>());
        Assert.Equal("CPU match", PresenceText.Activity(S(PresenceText.Phase.Cpu, "CPU"))["details"]!.GetValue<string>());
        Assert.Equal("Local versus", PresenceText.Activity(S(PresenceText.Phase.Local, "Local versus"))["details"]!.GetValue<string>());
        Assert.Equal("Stage", PresenceText.Activity(S(PresenceText.Phase.Stage, "Stage"))["details"]!.GetValue<string>());
        Assert.Equal("Tournament", PresenceText.Activity(S(PresenceText.Phase.Tournament, "Tournament"))["details"]!.GetValue<string>());
        Assert.Equal("Viewing results", PresenceText.Activity(S(PresenceText.Phase.Results, "Class"))["details"]!.GetValue<string>());
        Assert.Equal("Class · North America", PresenceText.Activity(S(PresenceText.Phase.Results, "Class"))["state"]!.GetValue<string>());
        Assert.Equal("Searching in a custom room", PresenceText.Activity(S(PresenceText.Phase.Searching, "Class", true))["details"]!.GetValue<string>());
        Assert.Equal("In a custom room match", PresenceText.Activity(S(PresenceText.Phase.InMatch, "Free", true))["details"]!.GetValue<string>());
        Assert.Equal("Offline", PresenceText.Activity(new PresenceSnapshot(PresenceText.Phase.Training, 1, 0, 0, null, null, false, at))["state"]!.GetValue<string>());
    }

    [Fact]
    public void ApplyLive_UsesHookPhaseAndCustomRoomMode()
    {
        var at = DateTimeOffset.UnixEpoch;
        var atCab = new PresenceSnapshot(PresenceText.Phase.AtCab, 1, 0, 0, null, null, true, at);
        Assert.Equal(PresenceText.Phase.InMatch, PresenceText.ApplyLive(atCab, false, 4).Phase);
        Assert.Equal(PresenceText.Phase.Results, PresenceText.ApplyLive(atCab, false, 6).Phase);
        Assert.Equal(PresenceText.Phase.AtCab, PresenceText.ApplyLive(atCab, false, 1).Phase);
        var idle = new PresenceSnapshot(PresenceText.Phase.Idle, 0, 0, 0, null, null, true, at);
        Assert.Equal(PresenceText.Phase.Idle, PresenceText.ApplyLive(idle, true, 4).Phase);

        var search = new PresenceSnapshot(PresenceText.Phase.Searching, 1, 1, 0, "Class", null, true, at);
        var custom = PresenceText.ApplyLive(search, true, null);
        Assert.True(custom.InCustomRoom);
        Assert.Equal("Searching in a custom room", PresenceText.Details(custom));
        Assert.False(PresenceText.ApplyLive(search, false, null).InCustomRoom);
        Assert.True(PresenceText.IsCustomRoomMode("tag-team"));
        Assert.True(PresenceText.IsCustomRoomMode("Tag-Solo-Def"));
        Assert.False(PresenceText.IsCustomRoomMode("class-solo"));
    }

    [Fact]
    public void Session_TrainingPracticeAndOfflineResults_SetTheirOwnPhase()
    {
        var s = new PresenceSession();
        var t0 = DateTimeOffset.Parse("2026-11-20T12:00:00Z");
        s.NoteActivity("card_in", t0);
        Assert.Equal(PresenceText.Phase.Menu, s.Build(1, 1, 0, null, true, t0).Phase);

        s.NoteActivity("training_result", t0.AddMinutes(1));
        var training = s.Build(1, 1, 0, null, true, t0.AddMinutes(1));
        Assert.Equal(PresenceText.Phase.Training, training.Phase);
        Assert.Equal("Training", training.Mode);

        s.NoteActivity("practice_result", t0.AddMinutes(2));
        Assert.Equal(PresenceText.Phase.Practice, s.Build(1, 1, 0, null, true, t0.AddMinutes(2)).Phase);

        s.NoteActivity("cpu_result", t0.AddMinutes(3));
        Assert.Equal(PresenceText.Phase.Cpu, s.Build(1, 1, 0, null, true, t0.AddMinutes(3)).Phase);

        s.NoteActivity("local_result", t0.AddMinutes(4));
        var local = s.Build(1, 1, 0, null, true, t0.AddMinutes(4));
        Assert.Equal(PresenceText.Phase.Local, local.Phase);
        Assert.Equal("Local versus", local.Mode);

        s.NoteActivity("stage_result", t0.AddMinutes(5));
        Assert.Equal(PresenceText.Phase.Stage, s.Build(1, 1, 0, null, true, t0.AddMinutes(5)).Phase);

        s.NoteActivity("tournament_result", t0.AddMinutes(6));
        Assert.Equal(PresenceText.Phase.Tournament, s.Build(1, 1, 0, null, true, t0.AddMinutes(6)).Phase);

        // a live search still wins over the last result
        Assert.Equal(PresenceText.Phase.Searching, s.Build(1, 1, 1, null, true, t0.AddMinutes(7)).Phase);
        Assert.Equal(PresenceText.Phase.Idle, s.Build(0, 0, 0, null, false, t0.AddMinutes(8)).Phase);
    }

    [Fact]
    public void Session_MatchHoldExpires()
    {
        var s = new PresenceSession();
        var t0 = DateTimeOffset.Parse("2026-11-20T12:00:00Z");
        s.Build(1, 1, 1, null, true, t0);
        var mid = s.Build(1, 1, 0, null, true, t0.AddMinutes(1));
        Assert.Equal(PresenceText.Phase.InMatch, mid.Phase);
        var expired = s.Build(1, 1, 0, null, true, t0.AddMinutes(1) + PresenceSession.MatchHold + TimeSpan.FromSeconds(1));
        Assert.Equal(PresenceText.Phase.AtCab, expired.Phase);
    }

    [Fact]
    public void Frame_RoundTripsOpcodeAndJson_AndRejectsBadLength()
    {
        var bytes = DiscordPresence.Frame(1, "{\"cmd\":\"SET_ACTIVITY\"}");
        Assert.True(DiscordPresence.TryParseFrame(bytes, out var op, out var json, out var n));
        Assert.Equal(1, op);
        Assert.Equal(bytes.Length, n);
        Assert.Equal("{\"cmd\":\"SET_ACTIVITY\"}", json);
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(bytes));
        Assert.Equal(Encoding.UTF8.GetByteCount("{\"cmd\":\"SET_ACTIVITY\"}"), BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(4)));

        Assert.False(DiscordPresence.TryParseFrame(bytes.AsSpan(0, 7), out _, out _, out _));
        var bad = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(bad, 1);
        BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(4), 70_000);
        Assert.Throws<InvalidDataException>(() => DiscordPresence.TryParseFrame(bad, out _, out _, out _));
    }

    [Fact]
    public void EffectiveAppId_UsesBuiltInWhenBlank()
    {
        Assert.Equal(DiscordPresence.DefaultAppId, DiscordPresence.EffectiveAppId(null));
        Assert.Equal(DiscordPresence.DefaultAppId, DiscordPresence.EffectiveAppId(""));
        Assert.Equal(DiscordPresence.DefaultAppId, DiscordPresence.EffectiveAppId("12ab"));
        Assert.Equal("123456789012345678", DiscordPresence.EffectiveAppId(" 123456789012345678 "));
        Assert.True(DiscordPresence.IsValidAppId(DiscordPresence.DefaultAppId));
        Assert.Equal("1572280922043064454", DiscordPresence.DefaultAppId);
    }

    [Fact]
    public async Task SetsActivity_OverDiscordIpc_WithoutPrivateValues()
    {
        var (client, server) = Pair();
        var discord = Task.Run(async () =>
        {
            var (op, hello) = await Read(server);
            Assert.Equal(0, op);
            Assert.Contains(DiscordPresence.DefaultAppId, hello);
            Assert.Contains("\"v\":1", hello);
            await server.WriteAsync(DiscordPresence.Frame(1, "{\"cmd\":\"DISPATCH\",\"evt\":\"READY\"}"));
            var (op2, cmd) = await Read(server);
            Assert.Equal(1, op2);
            await server.WriteAsync(DiscordPresence.Frame(1, "{\"cmd\":\"SET_ACTIVITY\",\"data\":{}}"));
            return cmd;
        });
        await using var p = new DiscordPresence(_ => Task.FromResult<Stream?>(client));
        var act = PresenceText.Activity(PresenceText.Phase.Searching, "Class", DateTimeOffset.Now, true);
        Assert.True(await p.SetAsync(DiscordPresence.DefaultAppId, act, CancellationToken.None), p.LastError);
        var sent = await discord;
        Assert.Contains("SET_ACTIVITY", sent);
        Assert.Contains("Searching for a match", sent);
        Assert.Contains("Class", sent);
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", sent);
        Assert.DoesNotContain("secret", sent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SetAsync_AnswersPing_AndFailsSilentlyWhenDiscordIsGone()
    {
        var (client, server) = Pair();
        var discord = Task.Run(async () =>
        {
            await Read(server);
            await server.WriteAsync(DiscordPresence.Frame(1, "{\"cmd\":\"DISPATCH\",\"evt\":\"READY\"}"));
            await Read(server);
            await server.WriteAsync(DiscordPresence.Frame(3, "{\"nonce\":\"ping-1\"}"));
            var (pongOp, pong) = await Read(server);
            Assert.Equal(4, pongOp);
            Assert.Contains("ping-1", pong);
            await server.WriteAsync(DiscordPresence.Frame(1, "{\"cmd\":\"SET_ACTIVITY\",\"data\":{}}"));
        });
        await using var p = new DiscordPresence(_ => Task.FromResult<Stream?>(client));
        Assert.True(await p.SetAsync(DiscordPresence.DefaultAppId, PresenceText.Activity(PresenceText.Phase.Idle, null, DateTimeOffset.Now, false), CancellationToken.None), p.LastError);
        await discord;

        await using var gone = new DiscordPresence(_ => Task.FromResult<Stream?>(null));
        Assert.False(await gone.SetAsync(DiscordPresence.DefaultAppId, null, CancellationToken.None));
        Assert.Equal("Discord isn't running.", gone.LastError);
        Assert.False(gone.Connected);
    }

    [Fact]
    public async Task NoAppId_IsOff()
    {
        await using var p = new DiscordPresence(_ => throw new InvalidOperationException("must not connect"));
        Assert.False(await p.SetAsync("", null, CancellationToken.None));
        Assert.False(DiscordPresence.IsValidAppId("12ab"));
    }

    [Fact]
    public void UnixSockets_CoverDiscordIpcSlots()
    {
        var paths = DiscordPresence.UnixSocketCandidates().ToList();
        Assert.Contains(paths, p => p.EndsWith("discord-ipc-0", StringComparison.Ordinal));
        Assert.Contains(paths, p => p.EndsWith("discord-ipc-9", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.Contains("discord-ipc-10", StringComparison.Ordinal));
    }

    private static void AssertNoPrivate(JsonObject a)
    {
        var text = string.Join(" ", new[] { a["details"]?.GetValue<string>(), a["state"]?.GetValue<string>(), a["assets"]?["large_text"]?.GetValue<string>() });
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", text);
        Assert.DoesNotContain("://", text, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\d{6,}", text);
    }

    private static (Stream, Stream) Pair()
    {
        var l = new TcpListener(IPAddress.Loopback, 0); l.Start();
        var c = new TcpClient(); c.Connect((IPEndPoint)l.LocalEndpoint);
        var s = l.AcceptTcpClient(); l.Stop();
        return (c.GetStream(), s.GetStream());
    }

    private static async Task<(int, string)> Read(Stream s)
    {
        var h = new byte[8]; await s.ReadExactlyAsync(h);
        var b = new byte[BitConverter.ToInt32(h, 4)]; await s.ReadExactlyAsync(b);
        return (BitConverter.ToInt32(h, 0), Encoding.UTF8.GetString(b));
    }
}
