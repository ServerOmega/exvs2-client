using System.Net;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-05] Your cards (card history, restore, backup file) and the hook card handoff. card.ini is only read.</summary>
public class CardVaultTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cardvault-" + Guid.NewGuid().ToString("N"));
    public CardVaultTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private sealed class Busy : ICabRunningCheck { public HashSet<string> Running = new(); public string? RunningIn(string f) => Running.Contains(CabRunningCheck.Norm(f)) ? "running" : null; }

    string Data => Path.Combine(_root, "data");

    (List<GameFolderEntry> Folders, CabCardStore Store, CardVault Vault) Setup(int cabs = 2)
    {
        var folders = new List<GameFolderEntry>();
        for (var i = 1; i <= cabs; i++)
        {
            var p = Path.Combine(_root, "cab" + i); Directory.CreateDirectory(p);
            folders.Add(new GameFolderEntry { Id = $"{i:000000000000}", Name = "Cab " + i, Path = p });
        }
        var store = new CabCardStore(Data);
        var vault = new CardVault(Data);
        store.Vault = vault;
        store.CabNameFor = id => folders.FirstOrDefault(f => f.Id == id)?.Name;
        return (folders, store, vault);
    }

    [Fact]
    public void Remember_dedupes_by_server_identity_and_flags_a_clash()
    {
        var vault = new CardVault(Data);
        var a = CardIdentity.Generate();
        Assert.True(vault.Remember(a, CardVault.Sources.NewRandom, label: "Main").Added);
        Assert.False(vault.Remember(new CardIdentity(a.AccessCode.ToLowerInvariant(), a.ChipId.ToLowerInvariant()), CardVault.Sources.SwappedOut).Added);
        var only = Assert.Single(vault.List());
        Assert.Equal("Main", only.Label);
        Assert.Contains(CardVault.Sources.SwappedOut, only.Sources);

        // same access code, different chip: a different card that would clash on the server
        var clash = new CardIdentity(a.AccessCode, CardIdentity.Generate().ChipId);
        Assert.True(vault.Remember(clash, CardVault.Sources.Backup).Added);
        Assert.All(vault.List(), v => Assert.True(v.Clash));

        // the index never holds the card itself
        var index = File.ReadAllText(Path.Combine(Data, CardVault.DirName, CardVault.IndexFile));
        Assert.DoesNotContain(a.AccessCode, index);
        Assert.DoesNotContain(a.ChipId, index);
    }

    [Fact]
    public void Every_card_a_cab_used_is_kept_across_mint_swaps_and_undo()
    {
        var (folders, store, vault) = Setup(1);
        var id = folders[0].Id;
        store.EnsureMinted(id);
        var first = store.Identity(id)!;
        var second = CardIdentity.Generate();
        var third = CardIdentity.Generate();
        store.Assign(id, second);
        store.Assign(id, third);   // the Undo slot now holds only "second"; "first" must still be kept
        store.UndoAssign(id);
        foreach (var c in new[] { first, second, third })
            Assert.NotNull(vault.Find(c));
        Assert.Equal(3, vault.List().Count);
        Assert.Equal("Cab 1", vault.Find(first)!.LastCab);
    }

    [Fact]
    public void Removing_a_saved_card_keeps_it_in_the_history()
    {
        var (folders, store, vault) = Setup(1);
        var swapper = new CardSwapper(Data, () => folders, new Busy(), store: store);
        var (view, card) = swapper.AddRandom("Spare");
        swapper.Remove(view.Id);
        Assert.Empty(swapper.Load());
        var kept = vault.Find(card);
        Assert.NotNull(kept);
        Assert.Equal("Spare", kept!.Label);
        Assert.True(vault.Identity(kept.Id)!.SameCard(card));
    }

    [Fact]
    public void Folder_card_ini_is_copied_read_only_and_a_changed_file_is_a_new_entry()
    {
        var (folders, _, vault) = Setup(1);
        var f = folders[0];
        var ini = Path.Combine(f.Path, "card.ini");
        var a = CardIdentity.Generate();
        File.WriteAllText(ini, a.ToIni());
        var stamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(ini, stamp);
        var bytes = File.ReadAllBytes(ini);
        Assert.True(vault.SnapshotFolder(f.Path, f.Name));
        Assert.False(vault.SnapshotFolder(f.Path, f.Name));   // same card: no duplicate
        Assert.Equal(bytes, File.ReadAllBytes(ini));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(ini));
        Assert.Single(Directory.GetFiles(f.Path));            // nothing written next to it

        var b = CardIdentity.Generate();
        File.WriteAllText(ini, b.ToIni());
        Assert.True(vault.SnapshotFolder(f.Path, f.Name));
        Assert.NotNull(vault.Find(a));
        Assert.NotNull(vault.Find(b));
        Assert.Contains(CardVault.Sources.GameFolder, vault.Find(b)!.Sources);

        // placeholder files are skipped
        File.WriteAllText(ini, "[card]\r\naccessCode=123\r\nchipId=314159\r\n");
        Assert.False(vault.SnapshotFolder(f.Path, f.Name));
    }

    [Fact]
    public void Migrate_is_safe_to_run_again()
    {
        var (folders, store, vault) = Setup(1);
        store.Vault = null;   // older data, made before the history existed
        store.EnsureMinted(folders[0].Id);
        store.Assign(folders[0].Id, CardIdentity.Generate());
        var saved = new[] { ("Old", CardIdentity.Generate()) };
        var cabs = new[] { (folders[0].Name, store.Identity(folders[0].Id), store.PreviousIdentity(folders[0].Id)) };
        Assert.Equal(3, vault.Migrate(saved, cabs));
        Assert.Equal(0, vault.Migrate(saved, cabs));
        Assert.Equal(3, vault.List().Count);
    }

    [Fact]
    public void Restore_puts_a_kept_card_back_with_the_same_identity_and_keeps_the_leaving_card()
    {
        var (folders, store, vault) = Setup(2);
        store.EnsureMinted(folders[0].Id);
        store.EnsureMinted(folders[1].Id);
        var old = store.Identity(folders[0].Id)!;
        store.Assign(folders[0].Id, CardIdentity.Generate());
        var current = store.Identity(folders[0].Id)!;
        var busy = new Busy();
        var ended = new List<string>();
        var svc = new CardVaultService(vault, store, () => folders, busy, c => { ended.Add(c.Masked); return 0; });
        var oldId = vault.Find(old)!.Id;

        // [2026-12-05] a running cab can change cards: used at its next card read; the game in progress keeps its session
        busy.Running.Add(CabRunningCheck.Norm(folders[0].Path));
        var live = svc.Restore(folders[0].Id, oldId);
        Assert.Contains(CabCardStore.LiveNote, live);
        Assert.True(store.Identity(folders[0].Id)!.SameCard(old));
        Assert.Equal(new[] { old.Masked }, ended);   // only the incoming card's stale sessions end, not the card being played
        var curId = vault.Find(current)!.Id;
        svc.Restore(folders[0].Id, curId);
        busy.Running.Clear(); ended.Clear();

        var msg = svc.Restore(folders[0].Id, oldId);
        Assert.Contains("stats are kept", msg);
        Assert.DoesNotContain(CabCardStore.LiveNote, msg);
        Assert.True(store.Identity(folders[0].Id)!.SameCard(old));
        Assert.Equal(CardKeys.Derive(old.AccessCode, old.ChipId).Uid, CardVault.UidOf(store.Identity(folders[0].Id)!));
        Assert.NotNull(vault.Find(current));
        Assert.Equal(2, ended.Count);

        // a card that is in another cab can't be restored here too
        var other = vault.Find(store.Identity(folders[1].Id)!)!.Id;
        Assert.Throws<GameFolderException>(() => svc.Restore(folders[0].Id, other));
        Assert.False(File.Exists(Path.Combine(folders[0].Path, "card.ini")));
    }

    [Fact]
    public void Backup_file_round_trips_with_and_without_a_password()
    {
        var p = new CardBackupFile.Payload { Cards = { new() { Label = "Main", AccessCode = CardIdentity.Generate().AccessCode, ChipId = CardIdentity.Generate().ChipId } }, ServerData = "x" };
        var plain = CardBackupFile.Write(p, null);
        var text = System.Text.Encoding.UTF8.GetString(plain);
        Assert.Contains(CardBackupFile.PlainWarning, text);
        Assert.Contains(p.Cards[0].AccessCode, text);
        Assert.False(CardBackupFile.IsEncrypted(plain));
        Assert.Equal(p.Cards[0].ChipId, CardBackupFile.Read(plain, null).Cards[0].ChipId);

        var locked = CardBackupFile.Write(p, "hunter2!", iterations: 2000);
        var ltext = System.Text.Encoding.UTF8.GetString(locked);
        Assert.DoesNotContain(p.Cards[0].AccessCode, ltext);
        Assert.True(CardBackupFile.IsEncrypted(locked));
        var need = Assert.Throws<CardBackupFile.BackupException>(() => CardBackupFile.Read(locked, null));
        Assert.True(need.NeedsPassword);
        Assert.Throws<CardBackupFile.BackupException>(() => CardBackupFile.Read(locked, "wrong"));
        var back = CardBackupFile.Read(locked, "hunter2!");
        Assert.Equal(p.Cards[0].AccessCode, back.Cards[0].AccessCode);
        Assert.Equal("x", back.ServerData);
        Assert.Throws<CardBackupFile.BackupException>(() => CardBackupFile.Read("{\"format\":\"other\"}"u8.ToArray(), null));
    }

    [Fact]
    public void Import_adds_new_cards_skips_ones_already_here_and_leaves_out_clashes()
    {
        var (folders, store, vault) = Setup(1);
        var have = CardIdentity.Generate();
        vault.Remember(have, CardVault.Sources.NewRandom, label: "Have");
        var svc = new CardVaultService(vault, store, () => folders, new Busy());
        var fresh = CardIdentity.Generate();
        var clash = new CardIdentity(have.AccessCode, CardIdentity.Generate().ChipId);
        var p = new CardBackupFile.Payload { Cards = {
            new() { Label = "Have", AccessCode = have.AccessCode, ChipId = have.ChipId },
            new() { Label = "Fresh", AccessCode = fresh.AccessCode, ChipId = fresh.ChipId, Archived = true },
            new() { Label = "Clash", AccessCode = clash.AccessCode, ChipId = clash.ChipId } } };
        var plan = svc.Plan(p);
        Assert.Equal((3, 1, 1, 1), (plan.Total, plan.New, plan.AlreadyHere, plan.Clashes));
        Assert.Equal(1, svc.Import(p));
        Assert.Equal(0, svc.Import(p));
        Assert.Null(vault.Find(clash));
        Assert.True(vault.Find(fresh)!.Archived);
    }

    [Fact]
    public async Task Backup_with_stats_moves_only_your_cards_and_keeps_pilot_and_identity()
    {
        await using var a = await TestServer.Start();
        await using var b = await TestServer.Start();
        var cab = new FakeCab();
        var mine = CardIdentity.Generate();
        var other = CardIdentity.Generate();
        var (_, pilot) = await cab.Login(a, new FakeCard(mine.AccessCode, mine.ChipId));
        await cab.Login(a, new FakeCard(other.AccessCode, other.ChipId));

        var (folders, store, vault) = Setup(1);
        vault.Remember(mine, CardVault.Sources.Assigned, label: "Mine");
        var svc = new CardVaultService(vault, store, () => folders, new Busy());
        var payload = svc.BackupPayload(uids =>
        {
            var set = uids.ToHashSet(StringComparer.Ordinal);
            var w = new StringWriter();
            CardExchange.Export(a.Ctx.Cards, "test", w, includeUid: set.Contains);
            return w.ToString();
        });
        var file = CardBackupFile.Write(payload, "pw-123456", iterations: 2000);
        var read = CardBackupFile.Read(file, "pw-123456");
        var rep = CardExchange.Import(b.Ctx.Cards, new StringReader(read.ServerData!), "backup", dryRun: false);
        Assert.Equal(1, rep.Imported);
        var moved = b.Ctx.Cards.FindByUid(CardKeys.Derive(mine.AccessCode, mine.ChipId).Uid)!;
        Assert.Equal(pilot, moved.PilotId);
        Assert.Null(b.Ctx.Cards.FindByUid(CardKeys.Derive(other.AccessCode, other.ChipId).Uid));
        var (_, pilotB) = await cab.Login(b, new FakeCard(mine.AccessCode, mine.ChipId));
        Assert.Equal(pilot, pilotB);
        Assert.Equal(1, b.Ctx.Cards.CardCount());   // no duplicate row after the login
    }

    [Fact]
    public void Handoff_tokens_are_one_time_bound_to_a_cab_and_expire()
    {
        var now = DateTimeOffset.Parse("2026-12-05T10:00:00Z");
        var h = new CardHandoff(() => now, TimeSpan.FromMinutes(1));
        var env = h.Issue("cab-a", 28080);
        Assert.StartsWith("127.0.0.1:28080/", env);
        var token = CardHandoff.TokenOf(env)!;
        Assert.Equal(32, token.Length);
        Assert.Null(h.Redeem("not-a-token"));
        Assert.Equal("cab-a", h.Redeem(token));
        Assert.Null(h.Redeem(token));   // used once

        var late = CardHandoff.TokenOf(h.Issue("cab-b", 28080))!;
        now = now.AddMinutes(2);
        Assert.Null(h.Redeem(late));

        var revoked = h.Issue("cab-c", 28080);
        h.Revoke(revoked);
        Assert.Null(h.Redeem(CardHandoff.TokenOf(revoked)));
        Assert.Equal(0, h.Pending);
    }

    [Theory]
    [InlineData("127.0.0.1:28080", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("localhost:28080", true)]
    [InlineData("http://127.0.0.1:28080/", true)]
    [InlineData("192.0.2.10:28080", true)]
    [InlineData("127.0.0.1:9999", false)]
    [InlineData("203.0.113.7:28080", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Handoff_only_for_cabs_pointed_at_this_client(string? server, bool want)
    {
        var mine = new[] { IPAddress.Parse("192.0.2.10") };
        Assert.Equal(want, CardHandoff.ServerIsThisClient(server, 28080, () => mine));
    }

    [Fact]
    public void Launch_carries_the_handoff_on_windows_and_through_flatpak()
    {
        var extra = new Dictionary<string, string> { [CardHandoff.EnvVar] = "127.0.0.1:28080/" + new string('a', 32) };
        var win = CabLaunch.Compose(_root, "vsac29_Release.exe", null, null, windows: true, extraEnv: extra).Psi;
        Assert.Equal(extra[CardHandoff.EnvVar], win.Environment[CardHandoff.EnvVar]);
        var linux = new LinuxRunner { Kind = RunnerKind.Wine, RunnerPath = "/usr/bin/wine", PrefixPath = Path.Combine(_root, "pfx") };
        var lx = CabLaunch.Compose(_root, "vsac29_Release.exe", linux, null, windows: false, which: _ => null, extraEnv: extra).Psi;
        Assert.Equal(extra[CardHandoff.EnvVar], lx.Environment[CardHandoff.EnvVar]);
        var fp = CabLaunch.Compose(_root, "vsac29_Release.exe", linux, null, windows: false, which: _ => null, spawnOnHost: true, extraEnv: extra).Psi;
        Assert.Contains("--env=" + CardHandoff.EnvVar + "=" + extra[CardHandoff.EnvVar], fp.ArgumentList);
    }
    private sealed class NoneRunning : ICabRunningCheck { public string? RunningIn(string f) => null; }

    [Fact]
    public void Use_my_Client_card_in_this_cab_is_on_by_default_and_off_stops_the_handoff_and_writes_ClientCard_0()
    {
        var (folders, _, _) = Setup(2);
        var set = new HookCardSetting(Data);
        Assert.True(set.On(folders[0].Id));
        Assert.True(set.On(folders[1].Id));
        var hooks = new HookDllSettings(new NoneRunning(), Path.Combine(_root, "ship"));
        var ini = Path.Combine(folders[0].Path, HookDllSettings.IniName);
        File.WriteAllText(ini, "[hook]\r\nEnabled=1\r\nClientCard=1\r\n");

        var msg = set.Apply(folders[0], false, hooks);
        Assert.Contains("reads card.ini", msg);
        Assert.False(set.On(folders[0].Id));
        Assert.True(set.On(folders[1].Id));
        Assert.False(new HookCardSetting(Data).On(folders[0].Id));            // kept across restarts
        Assert.Contains("ClientCard=0", File.ReadAllText(ini));
        Assert.Contains("Enabled=1", File.ReadAllText(ini));
        Assert.DoesNotContain("'", msg);
        Assert.False(CardHandoff.Wanted(true, true, set.On(folders[0].Id), "127.0.0.1:28080", 28080));
        Assert.True(CardHandoff.Wanted(true, true, set.On(folders[1].Id), "127.0.0.1:28080", 28080));

        Assert.Contains("uses your Client card", set.Apply(folders[0], true, hooks));
        Assert.True(set.On(folders[0].Id));
        Assert.Contains("ClientCard=1", File.ReadAllText(ini));
        Assert.True(CardHandoff.Wanted(true, true, set.On(folders[0].Id), "127.0.0.1:28080", 28080));
        Assert.False(CardHandoff.Wanted(false, true, true, "127.0.0.1:28080", 28080));
        Assert.False(CardHandoff.Wanted(true, false, true, "127.0.0.1:28080", 28080));
    }

    [Fact]
    public void Turning_the_Client_card_off_is_kept_even_when_the_hook_ini_cannot_be_written()
    {
        var (folders, _, _) = Setup(1);
        var set = new HookCardSetting(Data);
        var gone = new GameFolderEntry { Id = folders[0].Id, Name = folders[0].Name, Path = Path.Combine(_root, "missing-cab") };
        set.Apply(gone, false, new HookDllSettings(new NoneRunning(), Path.Combine(_root, "ship")));
        Assert.False(set.On(folders[0].Id));
        set.Apply(gone, true, null);
        Assert.True(set.On(folders[0].Id));
    }
    [Fact]
    public void The_game_sends_prefix_plus_serial_and_the_Client_card_override_still_finds_the_cab()
    {
        var (folders, store, _) = Setup(2);
        File.WriteAllText(Path.Combine(folders[0].Path, "config.ini"), "[config]\r\nserial=ab1C\r\n");
        File.WriteAllText(Path.Combine(folders[1].Path, "config.ini"), "[config]\r\nserial=TEST-SERIAL-LONG-0001\r\n");
        var card = CardIdentity.Generate();
        store.Assign(folders[0].Id, card);
        var sent = Exvs2.CardServer.Core.Security.Redact.Serial("28951428ab1C");   // what the game puts in its requests
        Assert.Contains(sent, GameFolderService.PcbTags(folders[0].Path));
        Assert.True(GameFolderService.IsPcbOf(folders[0].Path, sent));
        Assert.False(GameFolderService.IsPcbOf(folders[1].Path, sent));
        var o = store.OverrideForPcb(sent, folders);
        Assert.NotNull(o);
        Assert.Equal(CardKeys.Derive(card.AccessCode, card.ChipId).Uid, o!.Value.Keys.Uid);
        Assert.NotNull(store.OverrideForPcb(Exvs2.CardServer.Core.Security.Redact.Serial("28951128ab1C"), folders));
        Assert.Null(store.OverrideForPcb(Exvs2.CardServer.Core.Security.Redact.Serial("28951428zz9Z"), folders));
        Assert.True(GameFolderService.IsPcbOf(folders[1].Path, Exvs2.CardServer.Core.Security.Redact.Serial("TEST-SERIAL-LONG-0001")));
        File.WriteAllText(Path.Combine(folders[0].Path, "config.ini"), "[config]\r\nserial=ab1C\r\nserialprefix=12345678\r\n");
        Assert.True(GameFolderService.IsPcbOf(folders[0].Path, Exvs2.CardServer.Core.Security.Redact.Serial("12345678ab1C")));
    }

    [Fact]
    public void A_never_played_Client_card_gives_way_to_the_folder_card_that_has_the_profile_once()
    {
        var (folders, store, vault) = Setup(3);
        var minted = new[] { CardIdentity.Generate(), CardIdentity.Generate(), CardIdentity.Generate() };
        var folderCards = new[] { CardIdentity.Generate(), CardIdentity.Generate(), CardIdentity.Generate() };
        for (var i = 0; i < 3; i++) store.Assign(folders[i].Id, minted[i]);
        // cab 1: classic case (folder card has the profile). cab 2: its Client card is really played. cab 3: neither has one.
        var known = new List<CardIdentity> { folderCards[0], minted[1], folderCards[1] };
        bool On(CardIdentity c) => known.Any(k => k.SameCard(c));
        CardIdentity? Read(string path) => folderCards[folders.FindIndex(f => f.Path == path)];

        var notes = FolderCardAdopt.Run(Data, folders, store, On, Read);
        Assert.Single(notes);
        Assert.True(store.Identity(folders[0].Id)!.SameCard(folderCards[0]));
        Assert.True(store.PreviousIdentity(folders[0].Id)!.SameCard(minted[0]));
        Assert.True(store.Identity(folders[1].Id)!.SameCard(minted[1]));
        Assert.True(store.Identity(folders[2].Id)!.SameCard(minted[2]));
        Assert.Contains(vault.List(), v => v.Uid == CardKeys.Derive(minted[0].AccessCode, minted[0].ChipId).Uid);
        Assert.DoesNotContain(minted[0].AccessCode, notes[0].Message);

        // once per cab: a fresh card picked on purpose later is left alone
        var fresh = CardIdentity.Generate();
        store.Assign(folders[0].Id, fresh);
        Assert.Empty(FolderCardAdopt.Run(Data, folders, store, On, Read));
        Assert.True(store.Identity(folders[0].Id)!.SameCard(fresh));
    }

    [Fact]
    public void Folder_card_adopt_waits_when_the_card_server_cant_be_read()
    {
        var (folders, store, _) = Setup(1);
        var minted = CardIdentity.Generate(); var folder = CardIdentity.Generate();
        store.Assign(folders[0].Id, minted);
        Assert.Empty(FolderCardAdopt.Run(Data, folders, store, _ => throw new IOException("db"), _ => folder));
        Assert.Single(FolderCardAdopt.Run(Data, folders, store, c => c.SameCard(folder), _ => folder));
        Assert.True(store.Identity(folders[0].Id)!.SameCard(folder));
    }

    [Fact]
    public void Handoff_hands_a_running_cab_one_next_token_at_a_time_and_a_new_start_drops_the_old_chain()
    {
        var now = DateTimeOffset.UtcNow;
        var h = new CardHandoff(() => now, TimeSpan.FromMinutes(1));
        var first = CardHandoff.TokenOf(h.Issue("cab-a", 28080))!;
        Assert.Equal("cab-a", h.Redeem(first));
        var next = h.IssueNext("cab-a");
        Assert.Matches("^[0-9a-f]{32}$", next);
        now += TimeSpan.FromHours(2);                       // a long attract loop: the next token still works
        Assert.Equal("cab-a", h.Redeem(next));
        Assert.Null(h.Redeem(next));                         // one use
        var n2 = h.IssueNext("cab-a");
        var other = h.IssueNext("cab-b");
        h.Issue("cab-a", 28080);                             // the cab started again
        Assert.Null(h.Redeem(n2));
        Assert.Equal("cab-b", h.Redeem(other));
        var n3 = h.IssueNext("cab-a");
        now += CardHandoff.NextLife + TimeSpan.FromMinutes(1);
        Assert.Null(h.Redeem(n3));
    }

    [Fact]
    public void Last_used_is_marked_by_sign_in_uid_only_for_kept_cards()
    {
        var vault = new CardVault(Data);
        var a = CardIdentity.Generate();
        vault.Remember(a, CardVault.Sources.Assigned, label: "Main");
        Assert.Null(vault.List().Single().LastUsed);
        Assert.True(vault.MarkUsedUid(CardVault.UidOf(a), "Cab 1"));
        var v = vault.List().Single();
        Assert.NotNull(v.LastUsed); Assert.Equal("Cab 1", v.LastCab);
        Assert.False(vault.MarkUsedUid(CardVault.UidOf(CardIdentity.Generate()), "Cab 1"));
        Assert.Single(vault.List());
    }

    [Fact]
    public void Created_is_kept_when_known_and_filled_from_the_earliest_real_evidence()
    {
        var now = new DateTimeOffset(2026, 12, 5, 11, 0, 0, TimeSpan.FromHours(-8));
        var vault = new CardVault(Data, () => now);
        var made = CardIdentity.Generate();
        Assert.Equal(now, vault.Remember(made, CardVault.Sources.NewRandom, label: "Made").Entry.Created);
        // a later remember does not move or invent the date
        vault.Remember(made, CardVault.Sources.Assigned, created: now.AddDays(1));
        Assert.Equal(now, vault.Find(made)!.Created);

        var folder = CardIdentity.Generate();
        var profile = new DateTimeOffset(2026, 11, 20, 11, 3, 0, TimeSpan.FromHours(-8));
        vault.Remember(folder, CardVault.Sources.GameFolder, label: "Folder");
        Assert.Null(vault.Find(folder)!.Created);                                        // stored date stays empty until evidence is applied
        Assert.Equal(profile, CardVault.CreatedOf(vault.Find(folder)!, profile));         // earlier registration wins over vault add time
        Assert.Equal(now, CardVault.CreatedOf(vault.Find(made)!, profile));              // a made card keeps its own earlier date, not a later profile date
        Assert.Equal(profile, CardVault.CreatedOf(new CardVault.Entry { Sources = { CardVault.Sources.Migrated }, FirstSeen = now }, profile));
        Assert.Equal(now, CardVault.CreatedOf(new CardVault.Entry { Sources = { CardVault.Sources.SavedList }, FirstSeen = now }, null)); // vault add time is real evidence
        Assert.Null(CardVault.CreatedOf(new CardVault.Entry { Sources = { CardVault.Sources.Migrated } }, null)); // no dates at all: Unknown

        var fromFile = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.FromHours(-8));
        var imported = CardIdentity.Generate();
        vault.Remember(imported, CardVault.Sources.Backup, label: "From file", created: fromFile);
        Assert.Equal(fromFile, vault.Find(imported)!.Created);

        var store = new CabCardStore(Data) { Vault = vault };
        var folders = new List<GameFolderEntry> { new() { Id = "000000000001", Name = "Cab 1", Path = Path.Combine(_root, "cab1") } };
        var svc = new CardVaultService(vault, store, () => folders, new Busy());
        var payload = svc.BackupPayload(null, uid => uid == CardVault.UidOf(folder) ? profile : null);
        var folderRow = payload.Cards.Single(c => c.Label == "Folder");
        var madeRow = payload.Cards.Single(c => c.Label == "Made");
        Assert.Equal(profile, folderRow.Created);
        Assert.Equal(now, madeRow.Created);
        Assert.DoesNotContain(made.AccessCode, File.ReadAllText(Path.Combine(Data, CardVault.DirName, CardVault.IndexFile)));

        // a backup file keeps Created, and an older file with no date stays Unknown
        var other = new CardVault(Path.Combine(_root, "other"));
        var otherSvc = new CardVaultService(other, new CabCardStore(Path.Combine(_root, "other")), () => folders, new Busy());
        Assert.Equal(3, otherSvc.Import(payload));
        Assert.Equal(fromFile, other.Find(imported)!.Created);
        Assert.Equal(now, other.Find(made)!.Created);
        Assert.Equal(profile, other.Find(folder)!.Created);  // the backup carried the folder card's profile date
        folderRow.Created = null;
        var again = new CardVault(Path.Combine(_root, "again"));
        new CardVaultService(again, new CabCardStore(Path.Combine(_root, "again")), () => folders, new Busy()).Import(new CardBackupFile.Payload { Cards = { folderRow } });
        Assert.Null(again.List().Single().Created);
        var importedAgain = again.Get(again.List().Single().Id)!;
        Assert.Equal(importedAgain.FirstSeen, CardVault.CreatedOf(importedAgain, null)); // no backup date: show when it was added to this vault
        Assert.Equal(1, again.FillMissingCreated(e => CardVault.CreatedOf(e, null)));
        Assert.Equal(importedAgain.FirstSeen, again.List().Single().Created);
    }

    [Fact]
    public void Preferred_name_skips_the_default_pilot_label()
    {
        Assert.True(CardVault.IsPlaceholderName(null));
        Assert.True(CardVault.IsPlaceholderName(""));
        Assert.True(CardVault.IsPlaceholderName("PILOT"));
        Assert.True(CardVault.IsPlaceholderName("pilot"));
        Assert.False(CardVault.IsPlaceholderName("Nice Nature"));
        Assert.Equal("Nice Nature", ClientCardSwitch.PreferredName("PILOT", "Nice Nature"));
        Assert.Equal("Sayla", ClientCardSwitch.PreferredName("Sayla", "Cab 3 game folder card"));
        Assert.Equal("asdfasdf", ClientCardSwitch.PreferredName(null, "asdfasdf"));
        Assert.Equal("PILOT", ClientCardSwitch.PreferredName("PILOT", null));
        Assert.Equal("Nice Nature", CardVault.DisplayLabel("Nice Nature", "PILOT", new[] { CardVault.Sources.NewRandom }));
        Assert.Equal("server", CardVault.DisplayLabel("Cab 1 game folder card", "server", new[] { CardVault.Sources.GameFolder }));
    }

    [Fact]
    public void Merge_same_cards_keeps_history_and_does_not_delete_secret_files()
    {
        var vault = new CardVault(Data);
        var card = CardIdentity.Generate();
        var older = vault.Remember(card, CardVault.Sources.GameFolder, label: "Cab 1 game folder card").Entry;
        vault.Remember(CardIdentity.Generate(), CardVault.Sources.NewRandom, label: "Other");
        var dir = Path.Combine(Data, CardVault.DirName);
        var secret = Path.Combine(dir, older.Id + ".card");
        Assert.True(File.Exists(secret));
        var index = Path.Combine(dir, CardVault.IndexFile);
        var list = System.Text.Json.JsonSerializer.Deserialize<List<CardVault.Entry>>(File.ReadAllText(index), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        var dup = new CardVault.Entry { Id = "dup000000001", Label = "Nice Nature", Masked = older.Masked, Uid = older.Uid, FirstSeen = older.FirstSeen.AddMinutes(1), Sources = { CardVault.Sources.SwappedOut }, Created = older.Created };
        list.Add(dup);
        File.WriteAllText(index, System.Text.Json.JsonSerializer.Serialize(list, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true }));
        File.WriteAllText(Path.Combine(dir, dup.Id + ".card"), File.ReadAllText(secret));
        var later = new CardVault(Data);
        Assert.Equal(3, later.List(includeArchived: true).Count);
        Assert.Equal(1, later.MergeSameCards());
        var kept = later.List();
        Assert.Equal(2, kept.Count);
        var merged = kept.Single(e => e.Masked == older.Masked);
        Assert.Equal("Nice Nature", merged.Label);
        Assert.Contains(CardVault.Sources.GameFolder, merged.Sources);
        Assert.Contains(CardVault.Sources.SwappedOut, merged.Sources);
        Assert.True(File.Exists(secret));
        Assert.True(File.Exists(Path.Combine(dir, dup.Id + ".card")), "the leftover secret file is kept");
    }

    [Fact]
    public void Auto_tap_is_off_until_turned_on_for_that_cab()
    {
        var s = new HookAutoTapSetting(Data);
        Assert.False(s.On("cab-1"));
        s.Set("cab-1", true);
        Assert.True(s.On("cab-1"));
        Assert.False(s.On("cab-2"));
        s.Set("cab-1", false);
        Assert.False(s.On("cab-1"));
        var note = s.Apply(new GameFolderEntry { Id = "cab-1", Name = "Cab 1", Path = Path.Combine(_root, "missing-cab") }, true, hooks: null);
        Assert.Contains("taps your Client card automatically", note);
        Assert.True(s.On("cab-1"));
    }

    [Fact]
    public async Task Backup_import_keeps_name_created_and_stats_and_does_not_duplicate()
    {
        await using var a = await TestServer.Start();
        await using var b = await TestServer.Start();
        var cab = new FakeCab();
        var mine = CardIdentity.Generate();
        var made = new DateTimeOffset(2026, 11, 20, 11, 3, 0, TimeSpan.FromHours(-8));
        var (_, pilot) = await cab.Login(a, new FakeCard(mine.AccessCode, mine.ChipId));
        var src = a.Ctx.Cards.FindByUid(CardVault.UidOf(mine))!;
        a.Ctx.Cards.Update(src.CardId, x => { x.User.PlayerName = "Nice Nature"; x.Name = "Nice Nature"; x.Profile.TotalWin = 12; x.Profile.TotalLose = 3; x.SyncColumns(); return true; });
        src = a.Ctx.Cards.FindByUid(CardVault.UidOf(mine))!;

        var (folders, store, vault) = Setup(1);
        vault.Remember(mine, CardVault.Sources.NewRandom, label: "Nice Nature", created: made);
        var svc = new CardVaultService(vault, store, () => folders, new Busy());
        var payload = svc.BackupPayload(uids =>
        {
            var w = new StringWriter();
            CardExchange.Export(a.Ctx.Cards, "test", w, includeUid: uids.Contains);
            return w.ToString();
        }, uid => a.Ctx.Cards.FindByUid(uid)?.CreatedAt);
        Assert.Equal(made, payload.Cards.Single().Created);

        var locked = CardBackupFile.Write(payload, "pw-test-1", iterations: 2000);
        var need = Assert.Throws<CardBackupFile.BackupException>(() => CardBackupFile.Read(locked, null));
        Assert.Equal("This backup is locked. Type its password.", need.Message);
        Assert.True(need.NeedsPassword);
        var wrong = Assert.Throws<CardBackupFile.BackupException>(() => CardBackupFile.Read(locked, "nope"));
        Assert.Equal("Wrong password, or the file is damaged.", wrong.Message);
        Assert.True(wrong.NeedsPassword);

        var read = CardBackupFile.Read(locked, "pw-test-1");
        var destDir = Path.Combine(_root, "dest-import");
        var destVault = new CardVault(destDir);
        var destSvc = new CardVaultService(destVault, new CabCardStore(destDir) { Vault = destVault }, () => folders, new Busy());
        Assert.Equal(1, destSvc.Import(read));
        var first = CardExchange.Import(b.Ctx.Cards, new StringReader(read.ServerData!), "backup", dryRun: false);
        Assert.Equal(1, first.Imported);
        var moved = b.Ctx.Cards.FindByUid(CardVault.UidOf(mine))!;
        Assert.Equal("Nice Nature", moved.Name);
        Assert.Equal(pilot, moved.PilotId);
        Assert.Equal((12u, 3u), (moved.Profile.TotalWin, moved.Profile.TotalLose));
        Assert.Equal(src.CreatedAt, moved.CreatedAt);
        Assert.Equal(made, destVault.Find(mine)!.Created);
        Assert.Equal(1, b.Ctx.Cards.CardCount());
        Assert.Equal("Nice Nature", ClientCardSwitch.PreferredName(moved.Name, destVault.Find(mine)!.Label));

        Assert.Equal(0, destSvc.Import(read));
        var again = CardExchange.Import(b.Ctx.Cards, new StringReader(read.ServerData!), "backup", dryRun: false);
        Assert.Equal(0, again.Imported);
        Assert.True(again.SkippedExisting >= 1);
        var after = b.Ctx.Cards.FindByUid(CardVault.UidOf(mine))!;
        Assert.Equal(12u, after.Profile.TotalWin);
        Assert.Equal(3u, after.Profile.TotalLose);
        Assert.Equal(pilot, after.PilotId);
        Assert.Equal("Nice Nature", after.Name);
        Assert.Equal(src.CreatedAt, after.CreatedAt);
        Assert.Equal(1, b.Ctx.Cards.CardCount());
        Assert.Single(destVault.List());
        Assert.Equal(made, destVault.Find(mine)!.Created);

        var plain = CardBackupFile.Write(payload, null);
        Assert.False(CardBackupFile.IsEncrypted(plain));
        Assert.Contains(CardBackupFile.PlainWarning, System.Text.Encoding.UTF8.GetString(plain));
        Assert.Equal(0, destSvc.Import(CardBackupFile.Read(plain, null)));
        Assert.Equal(1, b.Ctx.Cards.CardCount());

        var oldCard = CardIdentity.Generate();
        var oldJson = "{\"format\":\"exvs2-card-backup\",\"version\":1,\"createdAt\":\"2026-12-05T11:18:00-08:00\",\"encrypted\":false,\"cards\":1,\"hasStats\":false,\"payload\":{\"cards\":[{\"label\":\"Old File\",\"accessCode\":\"" + oldCard.AccessCode + "\",\"chipId\":\"" + oldCard.ChipId + "\",\"firstSeen\":\"2026-12-05T10:17:22-08:00\",\"sources\":[\"backup\"]}]}}";
        var oldRead = CardBackupFile.Read(System.Text.Encoding.UTF8.GetBytes(oldJson), null);
        Assert.Null(oldRead.Cards.Single().Created);
        Assert.Equal(1, destSvc.Import(oldRead));
        Assert.Equal("Old File", destVault.Find(oldCard)!.Label);
        Assert.Null(destVault.Find(oldCard)!.Created);
        Assert.Equal(2, destVault.List().Count);

        Assert.Equal("That isn't a card backup file.", Assert.Throws<CardBackupFile.BackupException>(() => CardBackupFile.Read("{\"format\":\"other\"}"u8.ToArray(), null)).Message);
        Assert.Equal("That isn't a card backup file.", Assert.Throws<CardBackupFile.BackupException>(() => CardBackupFile.Read("not-json"u8.ToArray(), null)).Message);
        Assert.Equal("That isn't a card backup file.", Assert.Throws<CardBackupFile.BackupException>(() => CardBackupFile.Read(Array.Empty<byte>(), null)).Message);
    }

    [Fact]
    public void TryAdoptPilotName_keeps_the_list_name_the_same_as_the_in_game_name()
    {
        var vault = new CardVault(Data);
        var a = CardIdentity.Generate();
        vault.Remember(a, CardVault.Sources.NewRandom, label: "Cab 1 card");
        Assert.True(CardVault.IsDefaultLabel("Cab 1 card"));
        Assert.True(CardVault.IsDefaultLabel("Card •••• 5458"));
        Assert.True(CardVault.IsDefaultLabel("PILOT"));
        Assert.False(CardVault.IsDefaultLabel("Nice Nature"));
        Assert.False(vault.TryAdoptPilotName(CardVault.UidOf(a), "PILOT"));
        Assert.Equal("Cab 1 card", vault.Find(a)!.Label);
        Assert.True(vault.TryAdoptPilotName(CardVault.UidOf(a), "Amuro"));
        Assert.Equal("Amuro", vault.Find(a)!.Label);
        // [2026-12-07] one name per card: a later in-game name change shows in the list too (same name again changes nothing)
        Assert.False(vault.TryAdoptPilotName(CardVault.UidOf(a), "Amuro"));
        Assert.True(vault.TryAdoptPilotName(CardVault.UidOf(a), "Char"));
        Assert.Equal("Char", vault.Find(a)!.Label);

        // the default in-game name never replaces a name the player chose
        var b = CardIdentity.Generate();
        vault.Remember(b, CardVault.Sources.NewRandom, label: "Nice Nature");
        Assert.False(vault.TryAdoptPilotName(CardVault.UidOf(b), "PILOT"));
        Assert.Equal("Nice Nature", vault.Find(b)!.Label);
        Assert.Equal("Nice Nature", ClientCardSwitch.PreferredName("PILOT", vault.Find(b)!.Label));
        Assert.Equal("Char", ClientCardSwitch.PreferredName("Char", vault.Find(a)!.Label));
    }

    [Fact]
    public void Setup_card_name_is_applied_to_the_first_new_card_and_a_blank_keeps_the_default()
    {
        static string Cab(string root, string name)
        {
            var p = Path.Combine(root, name);
            Directory.CreateDirectory(p);
            File.WriteAllText(Path.Combine(p, "vsac29_Release.exe"), "x");
            File.WriteAllText(Path.Combine(p, "config.ini"), "[server]\nIpAddress=127.0.0.1\n");
            return p;
        }
        var g = new GameFolderService(Data, new Busy());
        var a = g.Add(Cab(_root, "setup-cab1"), "Cab 1");
        var b = g.Add(Cab(_root, "setup-cab2"), "Cab 2");

        g.ApplySetupCardName("Nice Nature");
        var first = g.CabCards.Identity(a.Id) ?? throw new InvalidOperationException("first card was not minted");
        Assert.Equal("Nice Nature", g.Vault.Find(first)!.Label);
        Assert.Equal("Nice Nature", g.Vault.PendingName(CardVault.UidOf(first)));   // the game registers it under this name
        Assert.False(g.Vault.TryAdoptPilotName(CardVault.UidOf(first), "PILOT"));
        Assert.Equal("Nice Nature", g.Vault.Find(first)!.Label);

        g.ApplySetupCardName("");
        Assert.Equal("Nice Nature", g.Vault.Find(first)!.Label);
        var second = g.CabCards.Identity(b.Id)!;
        Assert.True(CardVault.IsDefaultLabel(g.Vault.Find(second)!.Label));
        Assert.True(g.Vault.TryAdoptPilotName(CardVault.UidOf(second), "Kamille"));
        Assert.Equal("Kamille", g.Vault.Find(second)!.Label);
    }
}
