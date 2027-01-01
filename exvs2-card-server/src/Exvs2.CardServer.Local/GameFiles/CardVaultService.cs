namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-05] "Your cards": restore a kept card to a cab, and build or read a backup file. Restore follows the swap
/// rules (the cab must be closed; one card is in one cab at a time) and goes through the per-cab store, so the card that
/// leaves is kept in the history too. A restored card is the same pair, so the card server sees the same identity:
/// no duplicate row, no stat reset, same pilot id. The game folder's card.ini is never written.
/// </summary>
public sealed class CardVaultService
{
    private readonly CardVault _vault;
    private readonly CabCardStore _store;
    private readonly Func<IReadOnlyList<GameFolderEntry>> _folders;
    private readonly ICabRunningCheck _running;
    private readonly Func<CardIdentity, int>? _endSessions;

    public CardVaultService(CardVault vault, CabCardStore store, Func<IReadOnlyList<GameFolderEntry>> folders, ICabRunningCheck running, Func<CardIdentity, int>? endSessions = null)
    { _vault = vault; _store = store; _folders = folders; _running = running; _endSessions = endSessions; }

    public CardVault Vault => _vault;

    CardIdentity? ActiveCard(GameFolderEntry f)
    {
        var e = _store.Get(f.Id);
        if (e is { UseClientCard: true }) return _store.Identity(f.Id);
        return CardIdentity.ReadFolder(f.Path);
    }

    /// <summary>Which cab has this kept card now (display name), or null.</summary>
    public string? InCab(string vaultId)
    {
        var card = _vault.Identity(vaultId);
        if (card is null) return null;
        return _folders().FirstOrDefault(f => ActiveCard(f) is { } k && k.SameCard(card))?.Name;
    }

    static readonly object RestoreGate = new();

    public string Restore(string folderIdOrName, string vaultId)
    {
        lock (RestoreGate) return RestoreCore(folderIdOrName, vaultId);
    }

    string RestoreCore(string folderIdOrName, string vaultId)
    {
        var f = _folders().FirstOrDefault(x => x.Id == folderIdOrName) ?? _folders().FirstOrDefault(x => x.Name == folderIdOrName)
            ?? throw new GameFolderException("No game folder with that name.");
        var live = _running.RunningIn(f.Path) is not null;   // [2026-12-05] allowed: used at the cab's next card read
        var entry = _vault.Get(vaultId) ?? throw new GameFolderException("That card isn't in your list.");
        var card = _vault.Identity(vaultId) ?? throw new GameFolderException("That card couldn't be read on this PC.");
        var name = string.IsNullOrWhiteSpace(entry.Label) ? card.Masked : entry.Label;
        var current = _store.Identity(f.Id);
        if (current is not null && current.SameCard(card) && _store.Get(f.Id) is { UseClientCard: true })
            return $"{f.Name} already uses {name}.";
        if (_folders().Where(o => o.Id != f.Id).FirstOrDefault(o => ActiveCard(o) is { } k && k.SameCard(card)) is { } other)
            throw new GameFolderException($"{name} is in {other.Name} now. One card can only be in one cab at a time.");
        if (current is not null && current.SameCard(card)) _store.SetUseClientCard(f.Id, true);
        else _store.Assign(f.Id, card);
        _vault.Remember(card, CardVault.Sources.Restored, cab: f.Name);
        foreach (var c in live ? new[] { card } : new[] { current, card })
            if (c is not null && _endSessions is not null) { try { _endSessions(c); } catch (Exception) { } }
        return $"{f.Name} now uses {name}. Its stats are kept. The game folder card.ini was not changed." + (live ? " " + CabCardStore.LiveNote : "");
    }

    /// <summary>Cards for a backup file (every kept card, archived ones too).</summary>
    public CardBackupFile.Payload BackupPayload(Func<IReadOnlyCollection<string>, string?>? serverData, Func<string, DateTimeOffset?>? serverCreated = null)
    {
        var all = _vault.All();
        var p = new CardBackupFile.Payload
        {
            Cards = all.Select(x => new CardBackupFile.Card
            {
                Label = x.Entry.Label, AccessCode = x.Card.AccessCode, ChipId = x.Card.ChipId,
                FirstSeen = x.Entry.FirstSeen, LastUsed = x.Entry.LastUsed, Created = CardVault.CreatedOf(x.Entry, serverCreated?.Invoke(x.Entry.Uid)),
                Sources = x.Entry.Sources.ToList(), Archived = x.Entry.Archived,
            }).ToList(),
        };
        if (serverData is not null) p.ServerData = serverData(all.Select(x => x.Entry.Uid).ToHashSet(StringComparer.Ordinal));
        return p;
    }

    public sealed record ImportPlan(int Total, int New, int AlreadyHere, int Clashes, IReadOnlyList<string> ClashLabels, bool HasStats);

    /// <summary>What importing would do (nothing is changed).</summary>
    public ImportPlan Plan(CardBackupFile.Payload p)
    {
        int fresh = 0, have = 0, clash = 0; var labels = new List<string>();
        var mine = _vault.All();
        var seen = new List<CardIdentity>();
        foreach (var c in p.Cards)
        {
            var id = c.Identity;
            if (!id.Valid) { clash++; labels.Add(Label(c)); continue; }
            var uid = CardVault.UidOf(id);
            if (mine.Any(m => m.Entry.Uid == uid) || seen.Any(s => CardVault.UidOf(s) == uid)) { have++; continue; }
            if (mine.Any(m => m.Card.SameCard(id)) || seen.Any(s => s.SameCard(id))) { clash++; labels.Add(Label(c)); continue; }
            seen.Add(id); fresh++;
        }
        return new(p.Cards.Count, fresh, have, clash, labels, p.ServerData is { Length: > 0 });
    }

    static string Label(CardBackupFile.Card c) => string.IsNullOrWhiteSpace(c.Label) ? CardIdentity.Mask(c.AccessCode) : c.Label;

    /// <summary>Adds the new cards to the list (same cards are skipped, clashing ones are left out). Returns how many were added.</summary>
    public int Import(CardBackupFile.Payload p)
    {
        var added = 0;
        var mine = _vault.All();
        foreach (var c in p.Cards)
        {
            var id = c.Identity;
            if (!id.Valid) continue;
            var uid = CardVault.UidOf(id);
            if (mine.All(m => m.Entry.Uid != uid) && mine.Any(m => m.Card.SameCard(id))) continue;   // a different card with a shared id: not imported
            var r = _vault.Remember(id, CardVault.Sources.Backup, label: c.Label, created: c.Created);
            if (r.Added) { added++; if (c.Archived) _vault.SetArchived(r.Entry.Id, true); mine = _vault.All(); }
        }
        return added;
    }
}
