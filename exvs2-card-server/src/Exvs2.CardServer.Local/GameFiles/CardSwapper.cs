using System.Globalization;
using Exvs2.CardServer.Core.Cards;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>One card in the saved list. The secrets stay in the data folder's saved-cards.json (owner-only file where the
/// OS supports it); <see cref="CardSwapper"/> never returns them, only <see cref="SavedCardView"/>.</summary>
public sealed class SavedCard
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public string AccessCode { get; set; } = "";
    public string ChipId { get; set; } = "";
    public DateTimeOffset Added { get; set; }
    [JsonIgnore] public CardIdentity Card => new(AccessCode, ChipId);
}

/// <summary>What a page may see of a saved card: label, masked id and which cab has it now.</summary>
public sealed record SavedCardView(string Id, string Label, string Masked, string? InCab);
/// <summary>A cab's card slot on the Cabs page.</summary>
public sealed record CabCardView(string Id, string Name, string? Masked, string? SavedId, string? SavedLabel, string? Running, bool CanUndo, string? UndoMasked);
public sealed record CardSwapResult(string Message, string? Backup);

/// <summary>
/// [2026-11-21, updated 2026-11-30] Card swapper: a saved card list and a per-cab picker. A swap assigns the picked
/// card as that cab's Client-owned card (in Client storage), only while that cab is closed, never when another cab
/// already has the Client card, and keeps the previous Client assignment so Undo can put it back. It never writes
/// card.ini. Removing a card from the list never touches the card server: its stats, name and history stay there and
/// come back if the card is added again.
/// </summary>
public sealed class CardSwapper
{
    public const string ListFile = "saved-cards.json";
    public const string BackupTag = ".bak-swap-";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _file;
    private readonly Func<IReadOnlyList<GameFolderEntry>> _folders;
    private readonly ICabRunningCheck _running;
    private readonly Func<CardIdentity, bool> _onServer;
    private readonly CabCardStore _store;
    private readonly Func<CardIdentity, int>? _endSessions;
    private readonly Func<CardIdentity, string?>? _nameOf;
    private readonly object _gate = new();
    static readonly object SwapGate = new();
    private readonly bool _knowsServer;

    /// <param name="nameOf">The card's in-game name from the card server (null or the default "PILOT" when it has none): the list shows
    /// that name, so there is one name per card. The saved label is only the stand-in until then.</param>
    /// <param name="onServer">True when the card server already has this card (used only for new random cards).</param>
    public CardSwapper(string dataDir, Func<IReadOnlyList<GameFolderEntry>> folders, ICabRunningCheck running, Func<CardIdentity, bool>? onServer = null, Func<DateTime>? now = null, CabCardStore? store = null,
        Func<CardIdentity, int>? endSessions = null, Func<CardIdentity, string?>? nameOf = null)
    { _nameOf = nameOf; _file = Path.Combine(dataDir, ListFile); _folders = folders; _running = running; _onServer = onServer ?? (_ => false); _knowsServer = onServer is not null; _ = now; _store = store ?? new CabCardStore(dataDir); _endSessions = endSessions; }

    /// <summary>[2026-12-05] After a successful swap or undo, end every open card session for the card that left and the card
    /// that arrived, so an old "already in use" lock can't refuse either one. A failure here never undoes the swap.</summary>
    private void EndSessionsFor(params CardIdentity?[] cards)
    {
        if (_endSessions is null) return;
        foreach (var c in cards)
        {
            if (c is null) continue;
            try { _endSessions(c); } catch (Exception) { /* the swap already succeeded; stale sessions also expire */ }
        }
    }

    /// <summary>[2026-12-05] " This card has no profile…" when the card server doesn't know this card (only when it can tell).</summary>
    private string NoProfileNote(CardIdentity card)
    {
        if (!_knowsServer) return "";
        try { return _onServer(card) ? "" : " This card has no profile on this card server yet, so the game treats it as a new card."; }
        catch (Exception) { return ""; }
    }

    // ---- saved list ----
    public List<SavedCard> Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_file)) return new();
            try { return JsonSerializer.Deserialize<List<SavedCard>>(File.ReadAllText(_file), Json) ?? new(); }
            catch (JsonException) { throw new GameFolderException($"{ListFile} is damaged; fix or remove it."); }
        }
    }

    private void Save(List<SavedCard> list)
    {
        lock (_gate)
        {
            // [2026-12-05] every card that joins or leaves this list is kept in the card history first (never lost)
            if (_store.Vault is { } vault)
            {
                var before = Load();
                foreach (var s in before.Where(o => !list.Any(n => n.Card.SameCard(o.Card))).Concat(list.Where(n => !before.Any(o => o.Card.SameCard(n.Card)))))
                    if (s.Card.Valid) vault.Remember(s.Card, CardVault.Sources.SavedList, label: s.Label, created: s.Added != default ? s.Added : null);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, Json));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, _file, overwrite: true);
        }
    }

    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
    private static string CleanLabel(string? s, string fallback)
    {
        var t = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (t.Length > 40) t = t[..40];
        return t.Length == 0 ? fallback : t;
    }

    private IEnumerable<(GameFolderEntry Folder, CardIdentity? Card)> CabCards() => _folders().Select(f => (f, ActiveCard(f)));

    /// <summary>The one name for a saved card: its in-game name, else the saved label.</summary>
    private string Shown(SavedCard s)
    {
        string? n = null;
        try { n = _nameOf?.Invoke(s.Card); } catch (Exception) { }
        return PlayerNames.IsDefault(n) ? s.Label : n!.Trim();
    }

    public IReadOnlyList<SavedCardView> List()
    {
        var cabs = CabCards().ToList();
        return Load().Select(s => new SavedCardView(s.Id, Shown(s), s.Card.Masked, cabs.FirstOrDefault(c => c.Card is { } k && k.SameCard(s.Card)).Folder?.Name)).ToList();
    }

    public IReadOnlyList<CabCardView> Cabs()
    {
        var saved = Load();
        return _folders().Select(f =>
        {
            var c = ActiveCard(f);
            var s = c is null ? null : saved.FirstOrDefault(x => x.Card.SameCard(c));
            var canUndo = _store.CanUndo(f.Id);
            return new CabCardView(f.Id, f.Name, c?.Masked, s?.Id, s is null ? null : Shown(s), _running.RunningIn(f.Path), canUndo, canUndo ? _store.Get(f.Id)?.PreviousMasked : null);
        }).ToList();
    }

    CardIdentity? ActiveCard(GameFolderEntry f)
    {
        var e = _store.Get(f.Id);
        if (e is { UseClientCard: true }) return _store.Identity(f.Id);
        return CardIdentity.ReadFolder(f.Path);
    }

    private GameFolderEntry Folder(string idOrName) =>
        _folders().FirstOrDefault(f => f.Id == idOrName) ?? _folders().FirstOrDefault(f => string.Equals(f.Name, idOrName, StringComparison.OrdinalIgnoreCase))
        ?? throw new GameFolderException("No such game folder.");

    /// <summary>Saves the card that is in this cab now (no change to the cab).</summary>
    public SavedCardView AddCurrent(string folder, string? label)
    {
        var f = Folder(folder);
        var c = ActiveCard(f) ?? throw new GameFolderException($"{f.Name} has no Client card or card.ini with a card in it.");
        var list = Load();
        if (list.FirstOrDefault(x => x.Card.SameCard(c)) is { } have) return new(have.Id, have.Label, c.Masked, f.Name);
        var s = new SavedCard { Id = NewId(), Label = CleanLabel(label, f.Name + " card"), AccessCode = CardIdentity.Norm(c.AccessCode), ChipId = CardIdentity.Norm(c.ChipId), Added = DateTimeOffset.Now };
        list.Add(s); Save(list);
        return new(s.Id, s.Label, c.Masked, f.Name);
    }

    /// <summary>True when any cab, the saved list or the card server has this card.</summary>
    public bool Taken(CardIdentity c) => CabCards().Any(x => x.Card is { } k && k.SameCard(c)) || Load().Any(x => x.Card.SameCard(c)) || _onServer(c);

    /// <summary>A new random card, unique against every cab, the saved list and the card server; saved in the list.</summary>
    public (SavedCardView View, CardIdentity Card) AddRandom(string? label)
    {
        var c = CardIdentity.Generate(Taken);
        var list = Load();
        var s = new SavedCard { Id = NewId(), Label = CleanLabel(label, "New saved entry"), AccessCode = c.AccessCode, ChipId = c.ChipId, Added = DateTimeOffset.Now };
        list.Add(s); Save(list);
        return (new(s.Id, s.Label, c.Masked, null), c);
    }

    /// <summary>[2026-12-02 item 3] Saves a card the old-server import just made under a new identity, so its owner can put
    /// it in a cab (Swap). Same sealed list as every saved card; the page only ever sees the masked id.</summary>
    public SavedCardView AddMinted(string? label, CardIdentity c)
    {
        var list = Load();
        if (list.FirstOrDefault(x => x.Card.SameCard(c)) is { } have) return new(have.Id, have.Label, c.Masked, null);
        var s = new SavedCard { Id = NewId(), Label = CleanLabel(label, "Imported card"), AccessCode = CardIdentity.Norm(c.AccessCode), ChipId = CardIdentity.Norm(c.ChipId), Added = DateTimeOffset.Now };
        list.Add(s); Save(list);
        return new(s.Id, s.Label, c.Masked, null);
    }

    public void Rename(string id, string? label)
    {
        var list = Load();
        var s = list.FirstOrDefault(x => x.Id == id) ?? throw new GameFolderException("That card isn't in the list.");
        s.Label = CleanLabel(label, s.Label); Save(list);
    }

    /// <summary>[2026-12-07] Sets the saved label of this card (every entry that is this card), so the list name matches its in-game name.</summary>
    public void RenameCard(CardIdentity card, string label)
    {
        var list = Load();
        var any = false;
        foreach (var s in list.Where(x => x.Card.SameCard(card))) { if (s.Label != label) { s.Label = label; any = true; } }
        if (any) Save(list);
    }

    /// <summary>Removes the card from this list only. The card server keeps the card and everything on it.</summary>
    public void Remove(string id)
    {
        var list = Load();
        if (list.RemoveAll(x => x.Id == id) == 0) throw new GameFolderException("That card isn't in the list.");
        Save(list);
    }

    /// <summary>Default saved labels are "{folder} card" or "{folder} card (before swap)". Null when the label is not one of those.</summary>
    public static string? FolderHintFromLabel(string? label)
    {
        var t = (label ?? "").Trim();
        if (t.Length == 0) return null;
        const string before = " card (before swap)";
        const string card = " card";
        if (t.EndsWith(before, StringComparison.OrdinalIgnoreCase)) t = t[..^before.Length].Trim();
        else if (t.EndsWith(card, StringComparison.OrdinalIgnoreCase)) t = t[..^card.Length].Trim();
        else return null;
        return t.Length == 0 ? null : t;
    }

    /// <summary>True when this saved card came from a cab or game folder that is no longer in the Client's folder list,
    /// and is not currently in a remaining cab. Used only to hide or forget remembered sign-ins; never deletes card data.</summary>
    public static bool IsFromRemovedCab(string label, string? inCab, IEnumerable<GameFolderEntry> folders)
    {
        var list = folders as IList<GameFolderEntry> ?? folders.ToList();
        bool known(string? name) => !string.IsNullOrWhiteSpace(name) && list.Any(f =>
            string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f.Id, name, StringComparison.OrdinalIgnoreCase));
        if (known(inCab)) return false;
        var hint = FolderHintFromLabel(label);
        return hint is not null && !known(hint);
    }

    /// <summary>Drops a remembered sign-in by its masked id and label. Does not touch the card server or any cab folder.</summary>
    public int RemoveFromSignInList(string? masked, string? label)
    {
        if (string.IsNullOrWhiteSpace(masked) || string.IsNullOrWhiteSpace(label)) return 0;
        var wantMask = masked.Trim();
        var wantLabel = label.Trim();
        var list = Load();
        var n = list.RemoveAll(x => string.Equals(x.Label, wantLabel, StringComparison.Ordinal) && string.Equals(x.Card.Masked, wantMask, StringComparison.Ordinal));
        if (n > 0) Save(list);
        return n;
    }

    /// <summary>Drops every remembered sign-in whose cab or game folder is gone. Does not touch the card server or any cab folder.</summary>
    public int RemoveFromRemovedCabs()
    {
        var folders = _folders();
        var cabs = CabCards().ToList();
        var list = Load();
        var n = list.RemoveAll(x =>
        {
            var inCab = cabs.FirstOrDefault(c => c.Card is { } k && k.SameCard(x.Card)).Folder?.Name;
            return IsFromRemovedCab(x.Label, inCab, folders);
        });
        if (n > 0) Save(list);
        return n;
    }

    // ---- swap / undo ----
    public CardSwapResult Swap(string folder, string cardId)
    {
        lock (SwapGate) return SwapCore(folder, cardId);
    }

    CardSwapResult SwapCore(string folder, string cardId)
    {
        var f = Folder(folder);
        // [2026-12-05] a running cab can change cards like a real cab: the game in progress keeps its card, and the new one
        // is used at the next card read (its sessions end when the next card signs in, not now)
        var live = _running.RunningIn(f.Path) is not null;
        var list = Load();
        var s = list.FirstOrDefault(x => x.Id == cardId) ?? throw new GameFolderException("That card isn't in the list.");
        var card = s.Card;
        if (!card.Valid) throw new GameFolderException("That saved card isn't in the format the game reads.");
        // If this cab has no Client card yet, remember the folder card (read only) as the starting assignment
        // so it is kept in the list and Undo can put it back. The folder file is not written.
        if (_store.Identity(f.Id) is null && CardIdentity.ReadFolder(f.Path) is { Valid: true } folderCard)
            _store.Assign(f.Id, folderCard);
        var current = _store.Identity(f.Id);
        if (current is not null && current.SameCard(card))
        {
            _store.SetUseClientCard(f.Id, true);
            return new($"{f.Name} already has {s.Label} ({card.Masked}).", null);
        }
        if (_folders().Where(o => o.Id != f.Id).FirstOrDefault(o => ActiveCard(o) is { } k && k.SameCard(card)) is { } other)
            throw new GameFolderException($"{s.Label} ({card.Masked}) is already in {other.Name}. One card can only be in one cab at a time.");
        // keep the card that's leaving: it goes in the list if it isn't there yet, so it is never lost
        if (current is not null && current.Valid && !list.Any(x => x.Card.SameCard(current)))
        {
            list.Add(new SavedCard { Id = NewId(), Label = CleanLabel(f.Name + " card (before swap)", "Card"), AccessCode = CardIdentity.Norm(current.AccessCode), ChipId = CardIdentity.Norm(current.ChipId), Added = DateTimeOffset.Now });
            Save(list);
        }
        _store.Assign(f.Id, card);
        if (live) EndSessionsFor(card); else EndSessionsFor(current, card);
        return new($"{f.Name} now has {s.Label} ({card.Masked}) as its Client card. The folder's card.ini was not changed." + (current is null ? "" : $" The previous Client card ({current.Masked}) is kept for Undo and in the list.") + NoProfileNote(card) + (live ? " " + CabCardStore.LiveNote : ""), null);
    }

    /// <summary>Puts back the previous Client card assignment (same checks as a swap). Does not write card.ini.</summary>
    public CardSwapResult Undo(string folder)
    {
        var f = Folder(folder);
        var live = _running.RunningIn(f.Path) is not null;
        var incoming = _store.PreviousIdentity(f.Id) ?? throw new GameFolderException($"{f.Name} has no Client card swap to undo.");
        if (_folders().Where(o => o.Id != f.Id).FirstOrDefault(o => ActiveCard(o) is { } k && k.SameCard(incoming)) is { } other)
            throw new GameFolderException($"The previous card ({incoming.Masked}) is in {other.Name} now. Swap that cab first.");
        var leaving = _store.Identity(f.Id);
        var masked = _store.UndoAssign(f.Id);
        if (live) EndSessionsFor(incoming); else EndSessionsFor(leaving, incoming);
        return new($"{f.Name} has its previous Client card back ({masked}). The folder's card.ini was not changed." + NoProfileNote(incoming) + (live ? " " + CabCardStore.LiveNote : ""), null);
    }

    public static string? LatestBackup(string folder)
    {
        try
        {
            var legacy = Directory.EnumerateFiles(folder, CardIdentity.FileName + BackupTag + "*").OrderByDescending(x => x, StringComparer.Ordinal).FirstOrDefault();
            if (legacy is not null) return legacy;
            var single = Path.Combine(folder, CardIdentity.FileName + SidecarBackup.Suffix);
            return File.Exists(single) ? single : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException) { return null; }
    }

    private static CardIdentity? ReadBackup(string file)
    {
        try
        {
            var doc = IniText.Parse(File.ReadAllBytes(file));
            var a = doc.Get("card", "accessCode"); var c = doc.Get("card", "chipId");
            return string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(c) ? null : new CardIdentity(a.Trim(), c.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
