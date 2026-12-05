using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Security.Secrets;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-11-30] Per-cab Client-owned card identities, stored in the Client data directory (never in the game folder).
/// Access and chip stay in a sealed secret file (DPAPI, Secret Service, or the key-file fallback). Metadata is a
/// sibling JSON with only a masked id and flags. The folder's card.ini is never written.
/// </summary>
public sealed class CabCardStore
{
    /// <summary>[2026-12-05] Shown when a running cab's card changes: like a real cab, the change applies at the next card read.</summary>
    public const string LiveNote = "The new card is used the next time the cab reads a card.";

    public const string MetaFile = "cab-cards.json";
    public const string SecretDir = "cab-cards";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _meta, _dir;
    private readonly object _gate = new();

    public CabCardStore(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        _meta = Path.Combine(dataDir, MetaFile);
        _dir = Path.Combine(dataDir, SecretDir);
        Directory.CreateDirectory(_dir);
    }

    /// <summary>Public facts about one cab's Client card. Never includes access or chip.</summary>
    public sealed class Entry
    {
        public string FolderId { get; set; } = "";
        /// <summary>When true, this Client remaps that cab's card login to the stored card.</summary>
        public bool UseClientCard { get; set; } = true;
        /// <summary>Local stats were copied from the folder card onto this identity (the source row is unchanged).</summary>
        public bool Linked { get; set; }
        public DateTimeOffset Created { get; set; }
        public string Masked { get; set; } = "";
        public string? PreviousMasked { get; set; }
    }

    sealed class SecretPayload
    {
        public string AccessCode { get; set; } = "";
        public string ChipId { get; set; } = "";
    }

    string SecretPath(string id) => Path.Combine(_dir, id + ".card");
    string PrevPath(string id) => Path.Combine(_dir, id + ".prev.card");

    List<Entry> LoadMeta()
    {
        if (!File.Exists(_meta)) return new();
        try { return JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(_meta), Json) ?? new(); }
        catch (JsonException) { throw new GameFolderException($"{MetaFile} is damaged; fix or remove it."); }
    }

    void SaveMeta(List<Entry> list)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_meta)!);
        var tmp = _meta + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(list, Json));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, _meta, overwrite: true);
    }

    void WriteSecret(string path, CardIdentity card)
    {
        if (!card.Valid) throw new GameFolderException("That card isn't in the format the game reads.");
        var payload = JsonSerializer.Serialize(new SecretPayload { AccessCode = CardIdentity.Norm(card.AccessCode), ChipId = CardIdentity.Norm(card.ChipId) }, Json);
        SecretFiles.WriteText(path, payload);
    }

    CardIdentity? ReadSecret(string path)
    {
        var raw = SecretFiles.ReadText(path);
        if (raw is null) return null;
        try
        {
            var p = JsonSerializer.Deserialize<SecretPayload>(raw, Json);
            if (p is null || string.IsNullOrWhiteSpace(p.AccessCode) || string.IsNullOrWhiteSpace(p.ChipId)) return null;
            var c = new CardIdentity(p.AccessCode, p.ChipId);
            return c.Valid ? c : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>[2026-12-05] Card history. When set, every card is kept there before a mint, swap or undo changes this cab.</summary>
    public CardVault? Vault { get; set; }
    /// <summary>[2026-12-05] Folder id to the cab's display name (labels and "last cab" in the history).</summary>
    public Func<string, string?>? CabNameFor { get; set; }

    string CabName(string folderId) { try { return CabNameFor?.Invoke(folderId) ?? folderId; } catch (Exception) { return folderId; } }

    /// <summary>Keep a card in the history first. A failure stops the change, so a card is never lost silently.</summary>
    void Keep(CardIdentity? card, string source, string folderId, string? label = null)
    {
        if (card is null || !card.Valid || Vault is null) return;
        Vault.Remember(card, source, label: label, cab: CabName(folderId));
    }

    public Entry? Get(string folderId)
    {
        lock (_gate) return LoadMeta().FirstOrDefault(e => e.FolderId == folderId);
    }

    /// <summary>The stored identity, or null. For remap and assignment only; never returned to a page.</summary>
    public CardIdentity? Identity(string folderId)
    {
        lock (_gate) return ReadSecret(SecretPath(folderId));
    }

    public bool Taken(CardIdentity card, string? exceptId = null)
    {
        lock (_gate)
        {
            foreach (var e in LoadMeta())
            {
                if (exceptId is not null && e.FolderId == exceptId) continue;
                if (ReadSecret(SecretPath(e.FolderId)) is { } c && c.SameCard(card)) return true;
            }
            return false;
        }
    }

    /// <summary>Mint a unique Client card when this folder has none. Null when one is already stored or the id is bad.</summary>
    /// <summary>Optional name for the next minted Client card (from Setup). Used once, then cleared.</summary>
    public string? NextMintLabel { get; set; }

    public string? TakeMintLabel()
    {
        var s = string.IsNullOrWhiteSpace(NextMintLabel) ? null : CardVault.CleanLabel(NextMintLabel);
        NextMintLabel = null;
        return string.IsNullOrEmpty(s) ? null : s;
    }

    public string? EnsureMinted(string folderId, Func<CardIdentity, bool>? taken = null)
    {
        if (!OkId(folderId)) throw new GameFolderException("No game folder with that name.");
        lock (_gate)
        {
            var list = LoadMeta();
            if (list.Any(e => e.FolderId == folderId) && ReadSecret(SecretPath(folderId)) is not null) return null;
            var card = CardIdentity.Generate(c => (taken?.Invoke(c) ?? false) || TakenLocked(list, c, folderId));
            Keep(card, CardVault.Sources.NewRandom, folderId, TakeMintLabel() ?? (CabName(folderId) + " card"));
            WriteSecret(SecretPath(folderId), card);
            list.RemoveAll(e => e.FolderId == folderId);
            list.Add(new Entry { FolderId = folderId, UseClientCard = true, Linked = false, Created = DateTimeOffset.UtcNow, Masked = card.Masked });
            SaveMeta(list);
            return "A new Client card was made for this cab. The folder's card.ini was not changed.";
        }
    }

    bool TakenLocked(List<Entry> list, CardIdentity card, string? exceptId)
    {
        foreach (var e in list)
        {
            if (exceptId is not null && e.FolderId == exceptId) continue;
            if (ReadSecret(SecretPath(e.FolderId)) is { } c && c.SameCard(card)) return true;
        }
        return false;
    }

    /// <summary>Replace this cab's Client card with <paramref name="card"/>, keeping the previous one for Undo. Does not write card.ini.</summary>
    public void Assign(string folderId, CardIdentity card)
    {
        if (!OkId(folderId)) throw new GameFolderException("No game folder with that name.");
        if (!card.Valid) throw new GameFolderException("That card isn't in the format the game reads.");
        lock (_gate)
        {
            var list = LoadMeta();
            var prev = ReadSecret(SecretPath(folderId));
            if (prev is not null && prev.SameCard(card))
            {
                var have = list.FirstOrDefault(e => e.FolderId == folderId);
                if (have is not null) { have.UseClientCard = true; SaveMeta(list); }
                return;
            }
            // [2026-12-05] the Undo slot holds one card; the one it held and the one leaving are kept in the history first
            Keep(ReadSecret(PrevPath(folderId)), CardVault.Sources.SwappedOut, folderId);
            Keep(prev, CardVault.Sources.SwappedOut, folderId);
            Keep(card, CardVault.Sources.Assigned, folderId);
            if (prev is not null) WriteSecret(PrevPath(folderId), prev);
            else if (File.Exists(PrevPath(folderId))) SecretFiles.Delete(PrevPath(folderId));
            WriteSecret(SecretPath(folderId), card);
            var e = list.FirstOrDefault(x => x.FolderId == folderId);
            if (e is null)
            {
                e = new Entry { FolderId = folderId, Created = DateTimeOffset.UtcNow };
                list.Add(e);
            }
            e.UseClientCard = true;
            e.Linked = false;
            e.Masked = card.Masked;
            e.PreviousMasked = prev?.Masked;
            SaveMeta(list);
        }
    }

    /// <summary>Restore the previous Client card assignment. Returns the masked id now in use, or null if there was none.</summary>
    public string? UndoAssign(string folderId)
    {
        lock (_gate)
        {
            var prev = ReadSecret(PrevPath(folderId)) ?? throw new GameFolderException("This cab has no Client card swap to undo.");
            var current = ReadSecret(SecretPath(folderId));
            Keep(current, CardVault.Sources.SwappedOut, folderId);
            Keep(prev, CardVault.Sources.Restored, folderId);
            WriteSecret(SecretPath(folderId), prev);
            if (current is not null) WriteSecret(PrevPath(folderId), current);
            else SecretFiles.Delete(PrevPath(folderId));
            var list = LoadMeta();
            var e = list.FirstOrDefault(x => x.FolderId == folderId);
            if (e is null)
            {
                e = new Entry { FolderId = folderId, Created = DateTimeOffset.UtcNow };
                list.Add(e);
            }
            e.UseClientCard = true;
            e.Masked = prev.Masked;
            e.PreviousMasked = current?.Masked;
            e.Linked = false;
            SaveMeta(list);
            return prev.Masked;
        }
    }

    public bool CanUndo(string folderId)
    {
        lock (_gate) return ReadSecret(PrevPath(folderId)) is not null;
    }

    /// <summary>The previous Client card kept for Undo, or null. For assignment only; never returned to a page.</summary>
    public CardIdentity? PreviousIdentity(string folderId)
    {
        lock (_gate) return ReadSecret(PrevPath(folderId));
    }


    public void SetUseClientCard(string folderId, bool on)
    {
        lock (_gate)
        {
            var list = LoadMeta();
            var e = list.FirstOrDefault(x => x.FolderId == folderId) ?? throw new GameFolderException("This cab has no Client card yet.");
            if (ReadSecret(SecretPath(folderId)) is null) throw new GameFolderException("This cab has no Client card yet.");
            e.UseClientCard = on;
            SaveMeta(list);
        }
    }

    /// <summary>Copy this Client's local game data from the folder card onto the Client card. Never changes the source or a public board row.</summary>
    public bool CopyLocalStats(string folderId, CardIdentity? folderCard, CardStore cards, ServerConfig cfg)
    {
        if (folderCard is null || !folderCard.Valid) return false;
        lock (_gate)
        {
            var client = ReadSecret(SecretPath(folderId)) ?? throw new GameFolderException("This cab has no Client card yet.");
            CardRecord? src;
            try { src = cards.FindByUid(CardKeys.Derive(folderCard.AccessCode, folderCard.ChipId).Uid); }
            catch (ArgumentException) { return false; }
            if (src is null) return false;
            var destKeys = CardKeys.Derive(client.AccessCode, client.ChipId);
            if (destKeys.Uid == src.Uid) return false; // same identity: nothing to copy
            if (cards.FindByUid(destKeys.Uid) is { } already)
            {
                // Already created: refresh game data from the source, keep the new identity.
                cards.Update(already.CardId, c =>
                {
                    c.Name = src.Name;
                    c.Profile = src.Profile.Clone();
                    c.User = src.User.Clone();
                    c.LoadCard = src.LoadCard.Clone();
                    c.LastPlayedAt = src.LastPlayedAt;
                    c.PilotId = already.PilotId;
                    c.SyncColumns();
                    return true;
                });
            }
            else cards.CopyGameDataToNewIdentity(destKeys, src, cfg);
            var list = LoadMeta();
            var e = list.FirstOrDefault(x => x.FolderId == folderId);
            if (e is not null) { e.Linked = true; SaveMeta(list); }
            return true;
        }
    }

    /// <summary>The Client card to use for this redacted PCB tag, or null when override is off or the cab is unknown.</summary>
    public ClientCardOverride? OverrideForPcb(string pcb, IEnumerable<GameFolderEntry> folders)
    {
        if (string.IsNullOrEmpty(pcb) || pcb == "pcb-") return null;
        foreach (var f in folders)
        {
            if (!GameFolderService.IsPcbOf(f.Path, pcb)) continue;   // [2026-12-05] prefix + serial, as the game sends it
            lock (_gate)
            {
                var e = LoadMeta().FirstOrDefault(x => x.FolderId == f.Id);
                if (e is null || !e.UseClientCard) return null;
                var card = ReadSecret(SecretPath(f.Id));
                if (card is null) return null;
                return new ClientCardOverride(CardKeys.Derive(card.AccessCode, card.ChipId), CardIdentity.Norm(card.AccessCode));
            }
        }
        return null;
    }

    /// <summary>
    /// [2026-12-05] True when "use Client card" is on for this redacted PCB tag but the cab's Client card file is missing or can't
    /// be used. Feeds only a cab-row warning and a log line; the game request itself is never refused for it.
    /// </summary>
    public bool ClientCardMissingForPcb(string pcb, IEnumerable<GameFolderEntry> folders)
    {
        if (string.IsNullOrEmpty(pcb) || pcb == "pcb-") return false;
        foreach (var f in folders)
        {
            var tag = GameFolderService.RedactedSerial(f.Path);
            if (tag is null || !string.Equals(tag, pcb, StringComparison.Ordinal)) continue;
            lock (_gate)
            {
                var e = LoadMeta().FirstOrDefault(x => x.FolderId == f.Id);
                if (e is null || !e.UseClientCard) return false;
                var card = ReadSecret(SecretPath(f.Id));
                return card is null || !card.Valid;
            }
        }
        return false;
    }

    static bool OkId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 64 && id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
}

