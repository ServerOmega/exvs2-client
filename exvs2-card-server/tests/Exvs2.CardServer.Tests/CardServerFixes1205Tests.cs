using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-05] Card-server fixes: PreLoadCard never hard-fails for missing keys (it uses the cab's own values like the upstream
/// server, or answers with a card error the game can show), a missing Client card file warns instead of rejecting, failed game
/// requests log the server's message text, the log export shows each cab's Server= and menu settings, and a closed cab on a
/// port this Client doesn't open is healed or warned about.
/// </summary>
public class CardServerFixes1205Tests
{
    static int FreePort() { var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); l.Start(); var p = ((System.Net.IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    // ---------- 1. PreLoadCard keys ----------

    [Fact]
    public async Task PreLoad_without_the_is_card_flag_still_uses_the_values_the_cab_sent()
    {
        await using var c = await TestClient.Start();
        var game = c.Rt.Server!.Context.Game;
        var cab = new FakeCab("NOFLAG-SERIAL-0001");
        var card = FakeCard.Make(61);
        var req = cab.PreLoad(card);
        req.PreLoadCard.IsCard = false;
        var pre = await game.HandleAsync(req, CancellationToken.None);
        Assert.Equal(Error.Success, pre.Error);
        Assert.Equal(AcidError.AcidSuccess, pre.PreLoadCard.AcidError);
        Assert.True(pre.PreLoadCard.IsNewCard);
        Assert.NotEmpty(pre.PreLoadCard.SessionId);
        // the same card is the same card whether or not the flag came
        var reg = await game.HandleAsync(cab.Register(card, pre.PreLoadCard.SessionId), CancellationToken.None);
        Assert.Equal(Error.Success, reg.Error);
        var again = await game.HandleAsync(cab.PreLoad(card), CancellationToken.None);
        Assert.Equal(Error.Success, again.Error);
        Assert.False(again.PreLoadCard.IsNewCard);
        Assert.Equal(reg.RegisterCard.PilotId, again.PreLoadCard.AmId);
    }

    [Fact]
    public async Task PreLoad_with_nothing_to_use_answers_with_a_card_error_not_a_request_error()
    {
        await using var c = await TestClient.Start();
        var game = c.Rt.Server!.Context.Game;
        var seen = new List<CardEventKind>();
        game.CardEvent += (_, k) => seen.Add(k);
        var cab = new FakeCab("NOCARD-SERIAL-0001");
        var none = cab.R(MethodType.MthdPreLoadCard);
        none.PreLoadCard = new Request.Types.PreLoadCard { IsCard = false, AccessCode = "", ChipId = "", MuchaCountryCode = "JPN" };
        var resp = await game.HandleAsync(none, CancellationToken.None);
        Assert.Equal(Error.Success, resp.Error);
        Assert.Equal(AcidError.AcidNoUse, resp.PreLoadCard.AcidError);
        Assert.Equal("", resp.PreLoadCard.SessionId);
        Assert.Contains(CardEventKind.NoCardData, seen);
        Assert.Empty(c.Rt.Server!.Context.Cards.OpenSessions());
    }

    [Fact]
    public async Task A_cab_that_sends_only_a_chip_id_still_gets_a_steady_card()
    {
        await using var c = await TestClient.Start();
        var game = c.Rt.Server!.Context.Game;
        var cab = new FakeCab("CHIPONLY-SERIAL-001");
        Request Req()
        {
            var r = cab.R(MethodType.MthdPreLoadCard);
            r.PreLoadCard = new Request.Types.PreLoadCard { IsCard = true, AccessCode = "", ChipId = "0123456789ABCDEF0123456789ABCDEF", MuchaCountryCode = "JPN" };
            return r;
        }
        var a = await game.HandleAsync(Req(), CancellationToken.None);
        Assert.Equal(Error.Success, a.Error);
        Assert.NotEmpty(a.PreLoadCard.SessionId);
        // RegisterCard that carries no values still finishes the card its session opened
        var reg = cab.R(MethodType.MthdRegisterCard);
        reg.RegisterCard = new Request.Types.RegisterCard { SessionId = a.PreLoadCard.SessionId, IsCard = false, MuchaCountryCode = "JPN" };
        var done = await game.HandleAsync(reg, CancellationToken.None);
        Assert.Equal(Error.Success, done.Error);
        var b = await game.HandleAsync(Req(), CancellationToken.None);
        Assert.False(b.PreLoadCard.IsNewCard);
        Assert.Equal(done.RegisterCard.PilotId, b.PreLoadCard.AmId);
    }

    [Fact]
    public async Task The_in_use_and_registration_closed_refusals_still_apply_with_the_cabs_own_values()
    {
        await using var c = await TestClient.Start();
        var game = c.Rt.Server!.Context.Game;
        var card = FakeCard.Make(62);
        var a = new FakeCab("INUSE-A-SERIAL-0001");
        var b = new FakeCab("INUSE-B-SERIAL-0002");
        var pre = await game.HandleAsync(a.PreLoad(card), CancellationToken.None);
        var reg = await game.HandleAsync(a.Register(card, pre.PreLoadCard.SessionId), CancellationToken.None);
        Assert.Equal(Error.Success, reg.Error);
        await game.HandleAsync(a.PreLoad(card), CancellationToken.None);   // opens the card on cab A
        var denied = b.PreLoad(card); denied.PreLoadCard.IsCard = false;
        var r = await game.HandleAsync(denied, CancellationToken.None);
        Assert.Equal(Error.Success, r.Error);
        Assert.Equal(AcidError.AcidForbidden, r.PreLoadCard.AcidError);
    }

    // ---------- 2. Client card file missing ----------

    [Fact]
    public async Task A_missing_Client_card_file_warns_on_the_cab_row_and_never_rejects()
    {
        await using var c = await TestClient.Start();
        var dir = ParityFixtures.GameFolder(c.Dir, "MissingCab");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "serial=MISSING-CARD-SERIAL-1\r\n");
        var e = c.Rt.Games.Add(dir, "MissingCab");
        Assert.True(c.Rt.Games.State(e.Id).UseClientCard);
        foreach (var f in Directory.GetFiles(c.Dir, "*.card", SearchOption.AllDirectories)) File.Delete(f);
        Assert.True(c.Rt.Games.CabCards.ClientCardMissingForPcb(Redact.Serial("MISSING-CARD-SERIAL-1"), c.Rt.Games.List()));

        var game = c.Rt.Server!.Context.Game;
        var cab = new FakeCab("MISSING-CARD-SERIAL-1");
        var wire = FakeCard.Make(63);
        var r = await game.HandleAsync(cab.PreLoad(wire), CancellationToken.None);
        Assert.Equal(Error.Success, r.Error);
        Assert.Equal(AcidError.AcidSuccess, r.PreLoadCard.AcidError);
        Assert.NotEmpty(r.PreLoadCard.SessionId);                // the card the cab sent is used
        Assert.Equal(CabCardWatch.ClientCardMissingLine, c.Rt.Parity.CardWatch.Refusal(Redact.Serial("MISSING-CARD-SERIAL-1"), true));
        Assert.Null(c.Rt.Parity.CardWatch.Refusal(Redact.Serial("MISSING-CARD-SERIAL-1"), false));
        foreach (var line in new[] { CabCardWatch.ClientCardMissingLine, CabCardWatch.NoCardDataLine })
        {
            Assert.DoesNotContain("rollback", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("card.ini", line, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Watch_keeps_the_missing_file_line_until_the_cab_reboots_or_a_request_finds_the_file()
    {
        var w = new CabCardWatch();
        w.Note("pcbAAAA", CardEventKind.Registered);
        w.Note("pcbAAAA", CardEventKind.Requested);
        w.Note("pcbAAAA", CardEventKind.ClientCardMissing);
        w.Note("pcbAAAA", CardEventKind.Accepted);
        Assert.Equal(CabCardWatch.ClientCardMissingLine, w.Refusal("pcbAAAA", true));
        w.Note("pcbAAAA", CardEventKind.Requested);   // next request: the file is back, so no new "missing" follows
        Assert.Null(w.Refusal("pcbAAAA", true));
        w.Note("pcbAAAA", CardEventKind.NoCardData);
        Assert.Equal(CabCardWatch.NoCardDataLine, w.Refusal("pcbAAAA", true));
        w.Note("pcbAAAA", CardEventKind.Accepted);
        Assert.Null(w.Refusal("pcbAAAA", true));
    }

    // ---------- 3. failed request message in the log ----------

    [Fact]
    public async Task Failed_requests_carry_the_servers_message_text_and_log_it_without_card_values()
    {
        await using var c = await TestClient.Start();
        var game = c.Rt.Server!.Context.Game;
        var cab = new FakeCab("LOGMSG-SERIAL-0001");
        var bad = await game.HandleAsync(cab.Load("0123456789abcdef0123456789abcdef", 1), CancellationToken.None);
        Assert.Equal(Error.ErrTokenExpire, bad.Error);
        var msg = GameEndpoint.FailureMessage(bad);
        Assert.NotEqual("none", msg);
        Assert.Equal(bad.ErrorMsg, msg);
        Assert.DoesNotContain("0123456789abcdef", msg);
        Assert.Equal("none", GameEndpoint.FailureMessage(new Response()));
        Assert.Equal("ab", GameEndpoint.FailureMessage(new Response { ErrorMsg = "a\r\nb".Replace("\r\n", "") }));
        Assert.True(GameEndpoint.FailureMessage(new Response { ErrorMsg = new string('x', 500) }).Length <= 80);
        Assert.DoesNotContain('\n', GameEndpoint.FailureMessage(new Response { ErrorMsg = "line one\nline two\t" }));
    }

    // ---------- 4. log export ----------

    [Fact]
    public void Export_masks_the_Server_value_but_keeps_loopback()
    {
        Assert.Equal("127.0.0.1:28082", ClientLogExport.MaskServer("127.0.0.1:28082"));
        Assert.Equal("localhost:28080", ClientLogExport.MaskServer("localhost:28080"));
        Assert.Equal("(another PC):28080", ClientLogExport.MaskServer("203.0.113.9:28080"));
        Assert.Equal("(not set)", ClientLogExport.MaskServer(""));
        Assert.DoesNotContain("203.0.113.9", ClientLogExport.MaskServer("203.0.113.9:28080"));
    }

    [Fact]
    public void Export_system_info_lists_each_cabs_server_and_menu_settings_without_card_ids_or_other_ips()
    {
        var st = new GameFolderState("Cab 1", @"C:\g", true, true, true, true, true, null, 1, "203.0.113.9:28080", "203.0.113.9", "203.0.113.9", "203.0.113.9", true,
            "1", "0", "1920x1080", "60", 0, 0, null, new Dictionary<string, string?>(), new Dictionary<string, string?>(), null, false)
        {
            Id = "abc", HasClientCard = true, UseClientCard = true, ClientCardMasked = "12345678…ABCD",
            DevOptions = new DevMenuOptions(5, 1, 1, 7, 8, 0, 3), UseGamePad = 1,
            TestMenuValues = new Dictionary<string, int?> { ["freePlay"] = 1, ["missing"] = null },
        };
        var lines = ClientLogExport.CabSettingsLines(st, _ => false);
        var text = string.Join("\n", lines);
        Assert.Contains("config.ini Server=(another PC):28080 (NOT a port this Client opens)", text);
        Assert.Contains("debug6=1", text);
        Assert.Contains("useGamePad=1", text);
        Assert.Contains("freePlay=1", text);
        Assert.DoesNotContain("missing=", text);
        Assert.DoesNotContain("203.0.113.9", text);
        Assert.DoesNotContain("12345678", text);

        var o = new LogExportOptions { Range = "all", IncludeRender = false, RedactIps = true, MaxMb = 50 };
        var cabs = new[] { new LogExportCab("Cab 1", "abc", @"C:\g", null, "Windows (native)", Settings: lines) };
        var info = ClientLogExport.SystemInfoText(cabs, o, DateTimeOffset.Now, null, "0.1.0");
        Assert.Contains("Cab settings:", info);
        Assert.Contains("config.ini Server=(another PC):28080", info);
        Assert.Contains("test menu: useGamePad=1", info);
    }

    // ---------- 5. stale port ----------

    [Fact]
    public async Task A_closed_cab_with_no_saved_server_on_a_port_the_Client_does_not_open_is_pointed_at_the_main_port()
    {
        await using var c = await TestClient.Start();
        var main = c.Rt.Server!.Context.GameListen!.IPEndPoint!.Port;
        var stale = FreePort();
        var dir = ParityFixtures.GameFolder(c.Dir, "StaleCab");
        File.WriteAllText(Path.Combine(dir, "config.ini"), "[config]\r\nServer=127.0.0.1:" + stale + "\r\n");
        var e = c.Rt.Games.Add(dir, "StaleCab");
        Assert.True(string.IsNullOrEmpty(c.Rt.Games.Find(e.Id).MatchServerId));
        Assert.True(c.Rt.Parity.Match.PointsAtClosedPort(c.Rt.Games.Find(e.Id)));
        Assert.Contains(e.Id, (await c.Get("api/op/cabs"))["stalePorts"]!.AsArray().Select(x => x!.GetValue<string>()));

        c.Rt.Parity.Match.MigrateClosed();
        Assert.Equal("127.0.0.1:" + main, c.Rt.Games.State(e.Id).Server);
        Assert.False(c.Rt.Parity.Match.PointsAtClosedPort(c.Rt.Games.Find(e.Id)));
        Assert.Empty((await c.Get("api/op/cabs"))["stalePorts"]!.AsArray());
    }

    [Fact]
    public async Task A_cab_pointed_at_another_PC_is_never_called_stale_or_rewritten()
    {
        await using var c = await TestClient.Start();
        var dir = ParityFixtures.GameFolder(c.Dir, "RemoteCab");
        File.WriteAllText(Path.Combine(dir, "config.ini"), "[config]\r\nServer=203.0.113.9:28082\r\n");
        var e = c.Rt.Games.Add(dir, "RemoteCab");
        Assert.False(c.Rt.Parity.Match.PointsAtClosedPort(c.Rt.Games.Find(e.Id)));
        c.Rt.Parity.Match.MigrateClosed();
        Assert.Equal("203.0.113.9:28082", c.Rt.Games.State(e.Id).Server);
    }

    [Fact]
    public async Task The_Fix_button_repoints_the_cab_and_the_warning_line_is_plain()
    {
        await using var c = await TestClient.Start();
        var main = c.Rt.Server!.Context.GameListen!.IPEndPoint!.Port;
        var dir = ParityFixtures.GameFolder(c.Dir, "FixCab");
        File.WriteAllText(Path.Combine(dir, "config.ini"), "[config]\r\nServer=127.0.0.1:" + FreePort() + "\r\n");
        var e = c.Rt.Games.Add(dir, "FixCab");
        Assert.Equal("This cab points at a port the Client isn't listening on.", CabMatchBook.StalePortLine);
        Assert.DoesNotContain("rollback", CabMatchBook.StalePortLine, StringComparison.OrdinalIgnoreCase);
        var r = await c.Post("api/op/cabs/fix-port", new { name = e.Id });
        Assert.True(r["fixedPort"]!.GetValue<bool>());
        Assert.Equal("127.0.0.1:" + main, c.Rt.Games.State(e.Id).Server);
        var again = await c.Post("api/op/cabs/fix-port", new { name = e.Id });
        Assert.False(again["fixedPort"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_this_PC_port_with_something_listening_is_not_healed_or_flagged()
    {
        await using var c = await TestClient.Start();
        var busy = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        busy.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)busy.LocalEndpoint).Port;
            Assert.True(CabGamePorts.SomethingListens(port));
            var dir = ParityFixtures.GameFolder(c.Dir, "LivePortCab");
            File.WriteAllText(Path.Combine(dir, "config.ini"), "[config]\r\nServer=127.0.0.1:" + port + "\r\n");
            var e = c.Rt.Games.Add(dir, "LivePortCab");
            Assert.False(c.Rt.Parity.Match.PointsAtClosedPort(c.Rt.Games.Find(e.Id)));
            Assert.DoesNotContain(e.Id, (await c.Get("api/op/cabs"))["stalePorts"]!.AsArray().Select(x => x!.GetValue<string>()));
            c.Rt.Parity.Match.MigrateClosed();
            Assert.Equal("127.0.0.1:" + port, c.Rt.Games.State(e.Id).Server);
            busy.Stop();
            Assert.False(CabGamePorts.SomethingListens(port));
            Assert.True(c.Rt.Parity.Match.PointsAtClosedPort(c.Rt.Games.Find(e.Id)));
            c.Rt.Parity.Match.MigrateClosed();
            Assert.Equal("127.0.0.1:" + c.Rt.Server!.Context.GameListen!.IPEndPoint!.Port, c.Rt.Games.State(e.Id).Server);
        }
        finally { try { busy.Stop(); } catch (ObjectDisposedException) { } }
    }
}
