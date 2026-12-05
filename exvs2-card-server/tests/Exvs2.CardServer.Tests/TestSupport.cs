using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;

namespace Exvs2.CardServer.Tests;

/// <summary>Obviously fake card values. Never real identifiers.</summary>
public sealed record FakeCard(string AccessCode, string ChipId)
{
    public static FakeCard Make(int n) => new($"99990000000000{n:000000}", $"FAKECHIP{n:00000000}DEADBEEFCAFE0000");
}

/// <summary>A running server on ephemeral loopback ports, with its own temp data directory.</summary>
public sealed class TestServer : IAsyncDisposable
{
    public required ServerHandle Handle { get; init; }
    public required string Dir { get; init; }
    public HttpClient Game { get; private set; } = null!;
    public HttpClient Admin { get; private set; } = null!;
    public HttpClient Owner { get; private set; } = null!;
    public ServerContext Ctx => Handle.Context;
    private bool _keepDir;

    public static ServerConfig BaseConfig() => new()
    {
        Listen = new ListenConfig { Game = "http://127.0.0.1:0", Admin = "http://127.0.0.1:0", Owner = "http://127.0.0.1:0" },
        Logging = new LogConfig { Level = "debug" },
    };

    public static async Task<TestServer> Start(ServerConfig? cfg = null, string? dir = null, string? tagSecret = null, HttpMessageHandler? matchmaker = null)
    {
        dir ??= Path.Combine(Path.GetTempPath(), "exvs2cs-test-" + Guid.NewGuid().ToString("n")[..12]);
        Directory.CreateDirectory(dir);
        cfg ??= BaseConfig();
        cfg.DataDir = dir;
        if (string.IsNullOrWhiteSpace(cfg.GameData.TablesPath)
            && Environment.GetEnvironmentVariable("EXVS2_GAMEDATA_DEFAULTS") is { Length: > 0 } env
            && File.Exists(env))
            cfg.GameData.TablesPath = env;
        if (tagSecret is not null) File.WriteAllText(Path.Combine(dir, cfg.Matchmaking.TagSecretFile), tagSecret);
        ConfigLoader.Validate(cfg);
        var h = ServerHost.Build(new LoadedConfig(cfg, null, dir), matchmakerHandler: matchmaker is null ? null : () => matchmaker, consoleLog: false);
        await h.App.StartAsync();
        var s = new TestServer { Handle = h, Dir = dir };
        s.Game = new HttpClient { BaseAddress = new Uri(h.Context.GameAddress + "/") };
        s.Admin = new HttpClient { BaseAddress = new Uri(h.Context.AdminAddress + "/") };
        s.Admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", File.ReadAllText(Path.Combine(dir, "admin.token")).Trim());
        s.Owner = new HttpClient { BaseAddress = new Uri(h.Context.OwnerAddress + "/") };
        return s;
    }

    /// <summary>Stops the server but keeps the data directory, for restart tests.</summary>
    public async Task<string> StopKeepData()
    {
        _keepDir = true;
        await DisposeAsync();
        return Dir;
    }

    public async Task<Response> Send(Request req)
    {
        using var content = new ByteArrayContent(req.ToByteArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/x-protobuf");
        content.Headers.Add("X-Nue-Protobuf-Revision", "141");
        using var resp = await Game.PostAsync("", content);
        Assert.Equal(200, (int)resp.StatusCode);
        Assert.Equal("application/x-protobuf", resp.Content.Headers.ContentType?.MediaType);
        var bytes = await resp.Content.ReadAsByteArrayAsync();
        var parsed = Response.Parser.ParseFrom(bytes);
        // The cab parses strictly (proto2 required fields): every reply must be complete.
        Assert.Empty(ProtoRequired.Missing(parsed));
        Assert.Equal(req.Type, parsed.Type);
        return parsed;
    }

    public async Task<JsonNode> AdminGet(string path)
    {
        var r = await Admin.GetAsync(path);
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{path}: {(int)r.StatusCode} {text}");
        return JsonNode.Parse(text)!;
    }

    public string AllLogs() => Directory.Exists(Ctx.LogDir)
        ? string.Join("\n", Directory.GetFiles(Ctx.LogDir).Select(f => { using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); return new StreamReader(fs).ReadToEnd(); }))
        : "";

    public async ValueTask DisposeAsync()
    {
        Game?.Dispose(); Admin?.Dispose(); Owner?.Dispose();
        await Handle.App.StopAsync();
        await Handle.App.DisposeAsync();
        if (!_keepDir) try { Directory.Delete(Dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Builds game requests the way a cab sends them (fields from the game's schema).</summary>
public sealed class FakeCab(string serial = FakeCab.DefaultSerial)
{
    public const string DefaultSerial = "FAKEPCB00001";
    private int _n;
    public string Serial { get; } = serial;

    public Request R(MethodType t)
    {
        var r = new Request { Type = t, RequestId = $"{t}-{_n++}", PcbSerial = Serial, LocId = "TESTLOC0", Token = "" };
        return r;
    }

    public Request RegisterPcb() { var r = R(MethodType.MthdRegisterPcb); r.RegisterPcb = ProtoRequired.Fill(new Request.Types.RegisterPcb { PcbType = PcbType.PcbCabinet, GameId = "TEST", GameVer = "0.00", LocName = "TEST SHOP" }); return r; }
    public Request PreLoad(FakeCard c) { var r = R(MethodType.MthdPreLoadCard); r.PreLoadCard = new Request.Types.PreLoadCard { IsCard = true, AccessCode = c.AccessCode, ChipId = c.ChipId, MuchaCountryCode = "JPN" }; return r; }
    public Request Register(FakeCard c, string session) { var r = R(MethodType.MthdRegisterCard); r.RegisterCard = new Request.Types.RegisterCard { SessionId = session, IsCard = true, AccessCode = c.AccessCode, ChipId = c.ChipId, MuchaCountryCode = "JPN" }; return r; }
    public Request Load(string session, uint pilot) { var r = R(MethodType.MthdLoadCard); r.LoadCard = new Request.Types.LoadCard { SessionId = session, PilotId = pilot }; return r; }
    public Request Charge(ChargeType type = ChargeType.ChrgPlay, uint amount = 1)
    {
        var r = R(MethodType.MthdSaveCharge);
        r.SaveCharge = new Request.Types.SaveCharge();
        r.SaveCharge.ChargeData.Add(new Request.Types.SaveCharge.Types.ChargeData
        {
            Index = 1, PcbSerial = Serial, ChargeLocId = "TESTLOC0", PlayedAt = 1, ChargeType = type, Amount = amount,
        });
        return r;
    }


    public Request OnlineResult(string session, uint pilot, bool win, OnlineMatchingMode mode, ulong playedAt, uint? teamId = null, float? afterRate = null)
    {
        var r = R(MethodType.MthdSaveVsmOnResult);
        var res = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult.Types.PlayResultGroup { PlayedAt = playedAt, WinFlag = win, OnlineMatchingMode = mode, PlayerLevelId = 3 });
        if (teamId is { } t) res.TagTeamId = t;
        if (afterRate is { } ar)
            res.ClassMatchResult = new Request.Types.SaveVsmOnResult.Types.PlayResultGroup.Types.ClassMatchResult { ClassIdSolo = 2, ClassIdTeam = 1, BeforeRate = 1500, AfterRate = ar, ObtainedRate = ar - 1500, GradeId = 1 };
        // [2026-11-25 class-rank] the game marks a solo class entry with shuffle_flag true; a team entry (teamId) with false
        r.SaveVsmOnResult = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult { PilotId = pilot, SessionId = session, ShuffleFlag = mode == OnlineMatchingMode.OmmClass && teamId is null, Result = res });
        return r;
    }

    /// <summary>Boot to a card in hand: new card registered and loaded. Returns (session, pilot).</summary>
    public async Task<(string Session, uint Pilot)> Login(TestServer s, FakeCard card)
    {
        var pre = await s.Send(PreLoad(card));
        Assert.Equal(Error.Success, pre.Error);
        string session = pre.PreLoadCard.SessionId;
        uint pilot;
        if (pre.PreLoadCard.IsNewCard)
        {
            var reg = await s.Send(Register(card, session));
            Assert.Equal(Error.Success, reg.Error);
            Assert.True(reg.RegisterCard.IsRegistered);
            pilot = reg.RegisterCard.PilotId;
        }
        else pilot = pre.PreLoadCard.AmId;
        var load = await s.Send(Load(session, pilot));
        Assert.Equal(Error.Success, load.Error);
        return (session, pilot);
    }
}

public static class Json
{
    public static StringContent Body(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");
}
