using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Protocol.Game;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-30] Client-owned per-cab cards: mint, sealed store, remap, switch-back, local-stat copy. Never writes card.ini.</summary>
public class CabClientCardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cabcard-" + Guid.NewGuid().ToString("N"));
    public CabClientCardTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private static void WriteIni(string folder, string access, string chip) =>
        File.WriteAllText(Path.Combine(folder, CardIdentity.FileName), $"[card]\r\naccessCode={access}\r\nchipId={chip}\r\n");

    [Fact]
    public void Store_mints_assigns_and_undoes_without_writing_the_folder_file()
    {
        var data = Path.Combine(_root, "data");
        var folder = Path.Combine(_root, "cab");
        Directory.CreateDirectory(folder);
        var existing = CardIdentity.Generate();
        existing.WriteFolder(folder);
        var before = File.ReadAllText(Path.Combine(folder, "card.ini"));
        var store = new CabCardStore(data);
        var id = "abcd1234abcd";
        var note = store.EnsureMinted(id);
        Assert.Contains("card.ini", note, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(before, File.ReadAllText(Path.Combine(folder, "card.ini")));
        var first = store.Identity(id)!;
        Assert.True(first.Valid);
        Assert.False(first.SameCard(existing));
        Assert.True(store.Get(id)!.UseClientCard);
        Assert.Null(store.EnsureMinted(id)); // already there

        var spare = CardIdentity.Generate();
        store.Assign(id, spare);
        Assert.Equal(spare.Masked, store.Get(id)!.Masked);
        Assert.True(store.CanUndo(id));
        Assert.Equal(first.Masked, store.Get(id)!.PreviousMasked);
        store.UndoAssign(id);
        Assert.True(store.Identity(id)!.SameCard(first));
        Assert.Equal(before, File.ReadAllText(Path.Combine(folder, "card.ini")));
    }

    [Fact]
    public void Copy_local_stats_leaves_the_source_and_public_identity_alone()
    {
        var data = Path.Combine(_root, "data");
        var store = new CabCardStore(data);
        var id = "ffff1111eeee";
        store.EnsureMinted(id);
        var client = store.Identity(id)!;
        var folderCard = new CardIdentity("00000000000000000001", "ABCDEF0123456789ABCDEF0123456789");
        var db = MigrationTests.NewDb();
        var cards = new CardStore(db);
        var cfg = new ServerConfig();
        var (src, _) = cards.Create(CardKeys.Derive(folderCard.AccessCode, folderCard.ChipId), cfg);
        cards.Update(src.CardId, c => { c.Name = "Local Pilot"; c.User.PlayerName = "Local Pilot"; c.SyncColumns(); return true; });
        src = cards.FindByUid(CardKeys.Derive(folderCard.AccessCode, folderCard.ChipId).Uid)!;
        Assert.True(store.CopyLocalStats(id, folderCard, cards, cfg));
        var neu = cards.FindByUid(CardKeys.Derive(client.AccessCode, client.ChipId).Uid)!;
        var old = cards.FindByUid(src.Uid)!;
        Assert.Equal("Local Pilot", neu.Name);
        Assert.Equal("Local Pilot", old.Name);
        Assert.NotEqual(old.Uid, neu.Uid);
        Assert.NotEqual(old.PilotId, neu.PilotId);
        Assert.NotEqual(old.Key, neu.Key);
        Assert.Equal("shared-card-migrate", neu.Origin);
        Assert.True(store.Get(id)!.Linked);
    }

    [Fact]
    public async Task PreLoad_uses_the_client_card_until_switch_back()
    {
        await using var c = await TestClient.Start();
        var dir = ParityFixtures.GameFolder(c.Dir, "RemapCab");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "serial=REMAP-SERIAL-0001\r\n");
        var folderCard = CardIdentity.Generate();
        folderCard.WriteFolder(dir);
        var before = File.ReadAllText(Path.Combine(dir, "card.ini"));
        var added = c.Rt.Games.Add(dir, "RemapCab");
        var client = c.Rt.Games.CabCards.Identity(added.Id)!;
        Assert.False(client.SameCard(folderCard));
        Assert.True(c.Rt.Games.State(added.Id).UseClientCard);

        var game = c.Rt.Server!.Context.Game;
        var cab = new FakeCab("REMAP-SERIAL-0001");
        var wire = new FakeCard(folderCard.AccessCode, folderCard.ChipId);
        var pre = await game.HandleAsync(cab.PreLoad(wire), CancellationToken.None);
        Assert.Equal(Error.Success, pre.Error);
        uint pilot;
        if (pre.PreLoadCard.IsNewCard)
        {
            var reg = await game.HandleAsync(cab.Register(wire, pre.PreLoadCard.SessionId), CancellationToken.None);
            Assert.Equal(Error.Success, reg.Error);
            pilot = reg.RegisterCard.PilotId;
        }
        else pilot = pre.PreLoadCard.AmId;
        var rec = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(client.AccessCode, client.ChipId).Uid)!;
        Assert.Equal(rec.PilotId, pilot);
        Assert.Null(c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(folderCard.AccessCode, folderCard.ChipId).Uid));
        Assert.Equal(before, File.ReadAllText(Path.Combine(dir, "card.ini")));

        c.Rt.Games.SetUseClientCard(added.Id, false);
        var preFolder = await game.HandleAsync(cab.PreLoad(wire), CancellationToken.None);
        Assert.Equal(Error.Success, preFolder.Error);
        uint folderPilot;
        if (preFolder.PreLoadCard.IsNewCard)
        {
            var reg = await game.HandleAsync(cab.Register(wire, preFolder.PreLoadCard.SessionId), CancellationToken.None);
            folderPilot = reg.RegisterCard.PilotId;
        }
        else folderPilot = preFolder.PreLoadCard.AmId;
        var folderRec = c.Rt.Server!.Context.Cards.FindByUid(CardKeys.Derive(folderCard.AccessCode, folderCard.ChipId).Uid)!;
        Assert.Equal(folderRec.PilotId, folderPilot);
        Assert.NotEqual(rec.PilotId, folderPilot);
        Assert.Equal(before, File.ReadAllText(Path.Combine(dir, "card.ini")));
    }
}
