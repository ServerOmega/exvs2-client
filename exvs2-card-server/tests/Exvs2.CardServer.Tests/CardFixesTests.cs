using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Protocol.Game;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-05] Card fixes: the card-reader check (read only), the "no card read yet" timer, plain refusal lines, and ending
/// stale card sessions on Swap and Undo. The Client never writes, backs up or replaces card.ini here.
/// </summary>
public class CardFixesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cardfix-" + Guid.NewGuid().ToString("N"));
    public CardFixesTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private string Folder(string name, bool exe = true, bool reader = true)
    {
        var d = Path.Combine(_root, name); Directory.CreateDirectory(d);
        if (exe) File.WriteAllBytes(Path.Combine(d, "vsac29_Release.exe"), Array.Empty<byte>());
        if (reader) File.WriteAllBytes(Path.Combine(d, "bngrw.dll"), Array.Empty<byte>());
        return d;
    }
    private static void Ini(string folder, string text) => File.WriteAllText(Path.Combine(folder, "card.ini"), text);
    private static string[] Files(string folder) => Directory.GetFiles(folder).Select(Path.GetFileName).OrderBy(x => x).ToArray()!;

    // ---------- 1. card reader check ----------

    [Fact]
    public void Placeholder_card_ini_is_invalid_and_a_real_card_is_ok()
    {
        var d = Folder("placeholder");
        Ini(d, "[card]\r\naccessCode=123\r\nchipId=314159\r\n");   // the real player case
        Assert.Equal(CardReaderCheck.Status.Invalid, CardReaderCheck.Inspect(d));
        Assert.Equal(CardReaderCheck.NoCardLine, CardReaderCheck.Line(CardReaderCheck.Inspect(d)));

        var good = Folder("good");
        CardIdentity.Generate().WriteFolder(good);
        Assert.Equal(CardReaderCheck.Status.Ok, CardReaderCheck.Inspect(good));
        Assert.Null(CardReaderCheck.Line(CardReaderCheck.Inspect(good)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("this is not an ini file at all")]
    [InlineData("[card]\r\naccessCode=\r\nchipId=\r\n")]
    [InlineData("[other]\r\naccessCode=12345678901234567890\r\nchipId=0123456789ABCDEF0123456789ABCDEF\r\n")]
    public void Empty_or_unparseable_card_ini_is_unreadable(string text)
    {
        var d = Folder("junk"); Ini(d, text);
        Assert.Equal(CardReaderCheck.Status.Unreadable, CardReaderCheck.Inspect(d));
    }

    [Fact]
    public void Binary_garbage_card_ini_is_flagged_without_throwing()
    {
        var d = Folder("garbage");
        File.WriteAllBytes(Path.Combine(d, "card.ini"), new byte[] { 0xFF, 0xFE, 0x00, 0x01, 0x80, 0x81, 0x00 });
        Assert.Contains(CardReaderCheck.Inspect(d), new[] { CardReaderCheck.Status.Unreadable, CardReaderCheck.Status.Invalid });
    }

    [Fact]
    public void Missing_card_ini_is_flagged_and_a_missing_folder_is_never_a_problem()
    {
        var d = Folder("nocard");
        Assert.Equal(CardReaderCheck.Status.NoCard, CardReaderCheck.Inspect(d));
        Assert.Equal(CardReaderCheck.Status.Unknown, CardReaderCheck.Inspect(Path.Combine(_root, "not-there")));
        Assert.Equal(CardReaderCheck.Status.Unknown, CardReaderCheck.Inspect(null));
        Assert.Null(CardReaderCheck.Line(CardReaderCheck.Status.Unknown));
    }

    [Fact]
    public void Reader_dll_is_flagged_only_when_clearly_absent_from_a_game_folder()
    {
        var game = Folder("noreader", reader: false);
        CardIdentity.Generate().WriteFolder(game);
        Assert.Equal(CardReaderCheck.Status.NoReader, CardReaderCheck.Inspect(game));
        Assert.Equal(CardReaderCheck.NoReaderLine, CardReaderCheck.Line(CardReaderCheck.Status.NoReader));

        // not a game folder (no exe): don't guess
        var other = Folder("notgame", exe: false, reader: false);
        CardIdentity.Generate().WriteFolder(other);
        Assert.Equal(CardReaderCheck.Status.Ok, CardReaderCheck.Inspect(other));

        // a game folder with some reader file present is never judged, whatever it is
        var third = Folder("thirdparty");
        File.WriteAllText(Path.Combine(third, "bngrw.dll"), "some other reader");
        CardIdentity.Generate().WriteFolder(third);
        Assert.Equal(CardReaderCheck.Status.Ok, CardReaderCheck.Inspect(third));
    }

    [Fact]
    public void The_check_never_writes_backs_up_or_changes_any_file()
    {
        var cases = new Dictionary<string, string?>
        {
            ["placeholder"] = "[card]\r\naccessCode=123\r\nchipId=314159\r\n",
            ["empty"] = "",
            ["valid"] = CardIdentity.Generate().ToIni(),
            ["missing"] = null,
        };
        foreach (var (name, text) in cases)
        {
            var d = Folder(name);
            if (text is not null) Ini(d, text);
            var filesBefore = Files(d);
            var bytesBefore = text is null ? null : File.ReadAllBytes(Path.Combine(d, "card.ini"));
            var stampBefore = text is null ? default : File.GetLastWriteTimeUtc(Path.Combine(d, "card.ini"));
            CardReaderCheck.Inspect(d);
            Assert.Equal(filesBefore, Files(d));           // no card.ini.bak-*, no new card.ini
            if (bytesBefore is not null)
            {
                Assert.Equal(bytesBefore, File.ReadAllBytes(Path.Combine(d, "card.ini")));
                Assert.Equal(stampBefore, File.GetLastWriteTimeUtc(Path.Combine(d, "card.ini")));
            }
        }
    }

    [Fact]
    public void Row_line_picks_refusal_then_reader_then_no_card_seen_and_shows_no_card_values()
    {
        Assert.Equal(CabCardWatch.InUseLine, CardReaderCheck.RowLine(CabCardWatch.InUseLine, CardReaderCheck.Status.Invalid, true));
        Assert.Equal(CardReaderCheck.NoCardLine, CardReaderCheck.RowLine(null, CardReaderCheck.Status.Invalid, true));
        Assert.Equal(CabCardWatch.NoCardSeenLine, CardReaderCheck.RowLine(null, CardReaderCheck.Status.Ok, true));
        Assert.Null(CardReaderCheck.RowLine(null, CardReaderCheck.Status.Ok, false));
        Assert.Null(CardReaderCheck.RowLine(null, CardReaderCheck.Status.Unknown, false));
        foreach (var line in new[] { CardReaderCheck.NoCardLine, CardReaderCheck.NoReaderLine, CabCardWatch.InUseLine, CabCardWatch.ClosedLine, CabCardWatch.NoCardSeenLine })
        {
            Assert.DoesNotContain("card.ini", line, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("•", line);
        }
    }

    // ---------- 3. no card seen ----------

    [Fact]
    public void No_card_seen_after_about_60_seconds_while_running_and_clears_on_a_card_request()
    {
        var t = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        var w = new CabCardWatch(() => t);
        const string pcb = "pcb-abcd";
        Assert.False(w.NoCardSeen(pcb, true));                 // never heard from
        w.Note(pcb, CardEventKind.Registered);
        t += TimeSpan.FromSeconds(59);
        Assert.False(w.NoCardSeen(pcb, true));                 // not yet
        t += TimeSpan.FromSeconds(1);
        Assert.True(w.NoCardSeen(pcb, true));                  // 60 seconds, still running
        Assert.False(w.NoCardSeen(pcb, false));                // cab closed: no warning
        w.Note(pcb, CardEventKind.Requested);                  // a card request arrives
        Assert.False(w.NoCardSeen(pcb, true));
    }

    [Fact]
    public void A_new_boot_restarts_the_timer_and_a_cab_met_at_load_time_counts_from_then()
    {
        var t = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        var w = new CabCardWatch(() => t);
        w.Note("pcb-1", CardEventKind.Registered);
        w.Note("pcb-1", CardEventKind.Requested);
        t += TimeSpan.FromMinutes(5);
        w.Note("pcb-1", CardEventKind.Registered);             // rebooted: starts over
        Assert.False(w.NoCardSeen("pcb-1", true));
        t += TimeSpan.FromSeconds(61);
        Assert.True(w.NoCardSeen("pcb-1", true));

        w.Note("pcb-2", CardEventKind.Loaded);                 // booted before this Client started
        t += TimeSpan.FromSeconds(30);
        w.Note("pcb-2", CardEventKind.Loaded);                 // later game-data loads don't reset the timer
        t += TimeSpan.FromSeconds(31);
        Assert.True(w.NoCardSeen("pcb-2", true));

        w.Note(null, CardEventKind.Registered);                // unknown cab: ignored
        w.Note("pcb-", CardEventKind.Registered);
        Assert.False(w.NoCardSeen("pcb-", true));
    }

    // ---------- 4. refusal messages ----------

    [Fact]
    public void Refusal_lines_map_to_plain_text_and_clear_when_a_card_is_accepted_or_the_cab_reboots()
    {
        Assert.Equal("This card is already in use on another cab.", CabCardWatch.RefusalText(CardEventKind.RefusedInUse));
        Assert.Equal("This server isn't adding new cards right now.", CabCardWatch.RefusalText(CardEventKind.RefusedClosed));
        Assert.Null(CabCardWatch.RefusalText(CardEventKind.Accepted));
        Assert.Null(CabCardWatch.RefusalText(CardEventKind.Requested));

        var w = new CabCardWatch();
        w.Note("pcb-a", CardEventKind.Registered);
        w.Note("pcb-a", CardEventKind.Requested);
        w.Note("pcb-a", CardEventKind.RefusedInUse);
        Assert.Equal(CabCardWatch.InUseLine, w.Refusal("pcb-a", true));
        Assert.Null(w.Refusal("pcb-a", false));                 // cab closed
        Assert.Null(w.Refusal("pcb-b", true));                  // other cab
        w.Note("pcb-a", CardEventKind.RefusedClosed);
        Assert.Equal(CabCardWatch.ClosedLine, w.Refusal("pcb-a", true));
        w.Note("pcb-a", CardEventKind.Accepted);
        Assert.Null(w.Refusal("pcb-a", true));
        w.Note("pcb-a", CardEventKind.RefusedInUse);
        w.Note("pcb-a", CardEventKind.Registered);
        Assert.Null(w.Refusal("pcb-a", true));
    }

    [Fact]
    public async Task Game_service_reports_in_use_and_closed_refusals_and_acceptance()
    {
        var events = new List<(string Pcb, CardEventKind Kind)>();
        await using var s = await TestServer.Start();
        s.Ctx.Game.CardEvent += (p, k) => events.Add((p, k));
        var cab = new FakeCab("CARD-FIX-CAB-0001");
        var pcb = Redact.Serial(cab.Serial);
        var card = FakeCard.Make(61);
        await s.Send(cab.RegisterPcb());
        await s.Send(cab.Load("0123456789abcdef0123456789abcdef", 1));   // not an event source, only checks nothing breaks

        // a brand-new card is accepted (the game may register it)
        var pre = await s.Send(cab.PreLoad(card));
        Assert.Equal(AcidError.AcidSuccess, pre.PreLoadCard.AcidError);
        Assert.Contains((pcb, CardEventKind.Registered), events);
        Assert.Contains((pcb, CardEventKind.Requested), events);
        Assert.Equal(CardEventKind.Accepted, events.Last().Kind);

        // the same card open on another cab is refused as in use
        var (rec, _) = s.Ctx.Cards.Create(CardKeys.Derive(card.AccessCode, card.ChipId), s.Ctx.Config.Config);
        s.Ctx.Cards.OpenSession(rec.CardId, null, "pcb-other", TimeSpan.FromMinutes(30));
        var denied = await s.Send(cab.PreLoad(card));
        Assert.Equal(AcidError.AcidForbidden, denied.PreLoadCard.AcidError);
        Assert.Equal(CardEventKind.RefusedInUse, events.Last().Kind);
        Assert.Equal(pcb, events.Last().Pcb);

        // the cab's own events never carry a card id or serial: only the redacted tag
        Assert.All(events, e => Assert.DoesNotContain(cab.Serial, e.Pcb));
    }

    [Fact]
    public async Task Game_service_reports_a_registration_closed_refusal()
    {
        var cfg = TestServer.BaseConfig();
        cfg.Cards.AllowRegistration = false;
        await using var s = await TestServer.Start(cfg);
        var events = new List<CardEventKind>();
        s.Ctx.Game.CardEvent += (_, k) => events.Add(k);
        var pre = await s.Send(new FakeCab("CARD-FIX-CAB-0002").PreLoad(FakeCard.Make(62)));
        Assert.Equal(AcidError.AcidForbidden, pre.PreLoadCard.AcidError);
        Assert.Equal(new[] { CardEventKind.Requested, CardEventKind.RefusedClosed }, events);
    }

    [Fact]
    public async Task A_throwing_listener_never_breaks_a_card_request()
    {
        await using var s = await TestServer.Start();
        s.Ctx.Game.CardEvent += (_, _) => throw new InvalidOperationException("boom");
        var pre = await s.Send(new FakeCab("CARD-FIX-CAB-0003").PreLoad(FakeCard.Make(63)));
        Assert.Equal(AcidError.AcidSuccess, pre.PreLoadCard.AcidError);
    }

    // ---------- 5. clear stale sessions on Swap and Undo ----------

    private sealed class Idle : ICabRunningCheck { public string? RunningIn(string f) => null; }

    private (CardSwapper Svc, List<GameFolderEntry> Folders, List<CardIdentity> Ended, string DataDir) Swapper(Func<CardIdentity, int>? end = null)
    {
        var folders = new List<GameFolderEntry>();
        var p = Path.Combine(_root, "CabA"); Directory.CreateDirectory(p);
        CardIdentity.Generate().WriteFolder(p);
        folders.Add(new GameFolderEntry { Id = "caba", Name = "CabA", Path = p });
        var ended = new List<CardIdentity>();
        var data = Path.Combine(_root, "data");
        var svc = new CardSwapper(data, () => folders, new Idle(), endSessions: end ?? (c => { ended.Add(c); return 1; }));
        return (svc, folders, ended, data);
    }

    [Fact]
    public void Swap_ends_sessions_for_the_old_and_the_new_card_and_leaves_card_ini_alone()
    {
        var (svc, folders, ended, data) = Swapper();
        var old = CardIdentity.Generate();
        new CabCardStore(data).Assign("caba", old);
        var (v, fresh) = svc.AddRandom("Spare");
        var iniBefore = File.ReadAllBytes(Path.Combine(folders[0].Path, "card.ini"));
        svc.Swap("caba", v.Id);
        Assert.Equal(2, ended.Count);
        Assert.Contains(ended, c => c.SameCard(old));
        Assert.Contains(ended, c => c.SameCard(fresh));
        Assert.Equal(iniBefore, File.ReadAllBytes(Path.Combine(folders[0].Path, "card.ini")));
        Assert.Equal(new[] { "card.ini" }, Files(folders[0].Path));   // no backup, no extra file
    }

    [Fact]
    public void Undo_ends_sessions_for_both_cards_too()
    {
        var (svc, _, ended, data) = Swapper();
        var old = CardIdentity.Generate();
        new CabCardStore(data).Assign("caba", old);
        var (v, fresh) = svc.AddRandom("Spare");
        svc.Swap("caba", v.Id);
        ended.Clear();
        svc.Undo("caba");
        Assert.Equal(2, ended.Count);
        Assert.Contains(ended, c => c.SameCard(old));
        Assert.Contains(ended, c => c.SameCard(fresh));
    }

    [Fact]
    public void A_refused_swap_ends_nothing_and_a_failing_session_clear_does_not_undo_the_swap()
    {
        var (svc, _, ended, data) = Swapper();
        // refused: unknown saved card
        Assert.Throws<GameFolderException>(() => svc.Swap("caba", "nope"));
        Assert.Throws<GameFolderException>(() => svc.Undo("caba"));
        Assert.Empty(ended);

        var (svc2, _, _, data2) = Swapper(_ => throw new IOException("db busy"));
        var (v, fresh) = svc2.AddRandom("Spare");
        svc2.Swap("caba", v.Id);
        Assert.Equal(fresh.Masked, svc2.Cabs().Single().Masked);
        _ = data; _ = data2;
    }

    [Fact]
    public async Task Swap_and_undo_end_open_sessions_on_the_card_server()
    {
        await using var c = await TestClient.Start();
        var ctx = c.Rt.Server!.Context;
        var dir = ParityFixtures.GameFolder(c.Dir, "CabSwap");
        var entry = c.Rt.Games.Add(dir, "CabSwap");
        var old = CardIdentity.Generate();
        c.Rt.Games.CabCards.Assign(entry.Id, old);
        var svc = new CardSwapper(c.Data, () => c.Rt.Games.List(), new Idle(), store: c.Rt.Games.CabCards, endSessions: x => ClientMultiCab.EndSessionsOf(ctx, x));
        var (v, fresh) = svc.AddRandom("Spare");
        long Make(CardIdentity id, string pcb)
        {
            var (rec, _) = ctx.Cards.Create(CardKeys.Derive(id.AccessCode, id.ChipId), ctx.Config.Config);
            ctx.Cards.OpenSession(rec.CardId, null, pcb, TimeSpan.FromMinutes(30));
            return rec.CardId;
        }
        var oldId = Make(old, "pcb-left"); var newId = Make(fresh, "pcb-right");
        Assert.NotNull(ctx.Cards.ActiveCabinet(oldId)); Assert.NotNull(ctx.Cards.ActiveCabinet(newId));
        svc.Swap(entry.Id, v.Id);
        Assert.Null(ctx.Cards.ActiveCabinet(oldId)); Assert.Null(ctx.Cards.ActiveCabinet(newId));

        ctx.Cards.OpenSession(oldId, null, "pcb-left", TimeSpan.FromMinutes(30));
        ctx.Cards.OpenSession(newId, null, "pcb-right", TimeSpan.FromMinutes(30));
        svc.Undo(entry.Id);
        Assert.Null(ctx.Cards.ActiveCabinet(oldId)); Assert.Null(ctx.Cards.ActiveCabinet(newId));

        // a card the server has never seen has nothing to end
        Assert.Equal(0, ClientMultiCab.EndSessionsOf(ctx, CardIdentity.Generate()));
    }

    // ---------- 6. Cards in cabs text ----------

    [Fact]
    public async Task Cards_in_cabs_says_the_picked_card_is_the_one_the_client_uses_and_never_claims_card_ini_or_a_backup()
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.SetupComplete = true;
        var html = await c.Http.GetStringAsync("cabs");
        Assert.Contains("A running cab uses the new card the next time it reads a card.", html);
        Assert.DoesNotContain("card.ini is backed up", html);
    }

    // ---------- the Client's own cab rows ----------

    [Fact]
    public async Task Cabs_api_and_home_show_the_plain_card_line_for_a_cab_the_game_cannot_read_a_card_in()
    {
        await using var c = await TestClient.Start();
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CabLine");
        File.WriteAllBytes(Path.Combine(dir, "bngrw.dll"), Array.Empty<byte>());
        // [2026-12-06 integrity gate] this empty reader is a local test reader here, so the cab passes the check and the card line shows
        File.WriteAllText(Path.Combine(c.Data, CardReaderTrust.OverrideFileName), "[\"" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Array.Empty<byte>())).ToLowerInvariant() + "\"]");
        File.WriteAllText(Path.Combine(dir, "card.ini"), "[card]\r\naccessCode=123\r\nchipId=314159\r\n");
        var bytes = File.ReadAllBytes(Path.Combine(dir, "card.ini"));
        var entry = c.Rt.Games.Add(dir, "CabLine");
        var cabs = await c.Get("api/op/cabs");
        Assert.Equal(CardReaderCheck.NoCardLine, cabs["cardLines"]![entry.Id]!.GetValue<string>());
        var home = await c.Get("api/op/client/home");
        var row = home["cabs"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == entry.Id)!;
        Assert.Equal(CardReaderCheck.NoCardLine, row["cardLine"]!.GetValue<string>());
        // nothing was written: the placeholder file is byte-for-byte what the player had, and no backup or new file appeared
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(dir, "card.ini")));
        Assert.DoesNotContain(Directory.GetFiles(dir).Select(Path.GetFileName), f => f!.StartsWith("card.ini.", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_new_card_read_ends_the_previous_card_session_on_the_same_cab_and_reports_sign_in()
    {
        await using var s = await TestServer.Start();
        var signed = new List<string>();
        s.Ctx.Game.CardSignedIn = (p, uid) => signed.Add(uid);
        var cab = new FakeCab("CARD-FIX-CAB-0002");
        await s.Send(cab.RegisterPcb());
        var a = FakeCard.Make(71); var b = FakeCard.Make(72);
        var (ra, _) = s.Ctx.Cards.Create(CardKeys.Derive(a.AccessCode, a.ChipId), s.Ctx.Config.Config);
        var (rb, _) = s.Ctx.Cards.Create(CardKeys.Derive(b.AccessCode, b.ChipId), s.Ctx.Config.Config);
        Assert.Equal(AcidError.AcidSuccess, (await s.Send(cab.PreLoad(a))).PreLoadCard.AcidError);
        Assert.Contains(s.Ctx.Cards.OpenSessions(), x => x.CardId == ra.CardId);
        // the player changes cards between games: the next read signs in the new card, and the old one's session ends
        Assert.Equal(AcidError.AcidSuccess, (await s.Send(cab.PreLoad(b))).PreLoadCard.AcidError);
        Assert.DoesNotContain(s.Ctx.Cards.OpenSessions(), x => x.CardId == ra.CardId);
        Assert.Contains(s.Ctx.Cards.OpenSessions(), x => x.CardId == rb.CardId);
        // so card A can be used on another cab right away
        var cab2 = new FakeCab("CARD-FIX-CAB-0003");
        await s.Send(cab2.RegisterPcb());
        Assert.Equal(AcidError.AcidSuccess, (await s.Send(cab2.PreLoad(a))).PreLoadCard.AcidError);
        Assert.Equal(new[] { ra.Uid, rb.Uid, ra.Uid }, signed);
    }
}
