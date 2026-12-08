using System.Security.Cryptography;
using Exvs2.CardServer.Core.Cards;
using System.Text.Json;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Security.Secrets;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-05] Card history ("Your cards"): every card a cab has used is kept here before anything changes it, so a card
/// is never silently lost. Swapped out, replaced, new random, imported from a game folder or a backup file: each distinct
/// card is one entry. The index (card-vault/index.json) holds only a label, the masked tail, dates and where the card came
/// from. Access code and chip id are sealed per card (card-vault/&lt;id&gt;.card, same sealing as the per-cab Client cards).
/// Entries are matched by the card's server identity (uid), so remembering a card twice never makes a duplicate, and
/// restoring one gives back the same identity, stats and pilot id. Removing hides an entry (Archived); nothing here deletes
/// a card. The game folder's card.ini is only ever read.
/// </summary>
public sealed class CardVault
{
    public const string DirName = "card-vault";
    public const string IndexFile = "index.json";

    /// <summary>Where a card came from (kept as a list: one card can arrive several ways).</summary>
    public static class Sources
    {
        public const string NewRandom = "new-random";
        public const string SwappedOut = "swapped-out";
        public const string Assigned = "assigned";
        public const string Replaced = "replaced";
        public const string GameFolder = "game-folder";
        public const string SavedList = "saved-list";
        public const string Backup = "backup-file";
        public const string Restored = "restored";
        public const string Migrated = "migrated";
    }

    public sealed class Entry
    {
        public string Id { get; set; } = "";
        public string Label { get; set; } = "";
        public string Masked { get; set; } = "";
        /// <summary>Server identity (derived, not the access code). Used to spot the same card.</summary>
        public string Uid { get; set; } = "";
        public DateTimeOffset FirstSeen { get; set; }
        /// <summary>[2026-12-05] When this card was made, if we know it (a new Client card, or a date from a backup file). Never guessed.</summary>
        public DateTimeOffset? Created { get; set; }
        public DateTimeOffset? LastUsed { get; set; }
        public string? LastCab { get; set; }
        public List<string> Sources { get; set; } = new();
        public bool Archived { get; set; }
        /// <summary>When true, My card sign-in hides this card. The card stays in Your cards and cab files are not changed.</summary>
        public bool HiddenFromSignIn { get; set; }
        /// <summary>Shares an access code or chip id with another entry but is a different card (the server would clash).</summary>
        public bool Clash { get; set; }
        /// <summary>Content hash of the card.ini text this entry was read from (only for game-folder entries).</summary>
        public string? FolderHash { get; set; }
        /// <summary>[2026-12-07] The one-time check that sets an older card's in-game name from this label has been settled (done, or nothing to do).</summary>
        public bool NameChecked { get; set; }
    }

    /// <summary>What a page may see: no access code, no chip id, no uid.</summary>
    public sealed record View(string Id, string Label, string Masked, DateTimeOffset FirstSeen, DateTimeOffset? LastUsed, string? LastCab,
        IReadOnlyList<string> Sources, bool Archived, bool Clash, string Uid = "", DateTimeOffset? Created = null, bool HiddenFromSignIn = false);

    public sealed record Remembered(Entry Entry, bool Added);

    sealed class SecretPayload { public string AccessCode { get; set; } = ""; public string ChipId { get; set; } = ""; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _dir, _index;
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _now;

    public CardVault(string dataDir, Func<DateTimeOffset>? now = null)
    {
        _dir = Path.Combine(dataDir, DirName);
        _index = Path.Combine(_dir, IndexFile);
        Directory.CreateDirectory(_dir);
        _now = now ?? (() => DateTimeOffset.Now);
    }

    public string Folder => _dir;

    string SecretPath(string id) => Path.Combine(_dir, id + ".card");

    List<Entry> Load()
    {
        if (!File.Exists(_index)) return new();
        try { return JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(_index), Json) ?? new(); }
        catch (JsonException) { throw new GameFolderException("Your saved card list is damaged (card-vault/index.json). It was left as it is."); }
    }

    void Save(List<Entry> list)
    {
        var tmp = _index + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(list, Json));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, _index, overwrite: true);
    }

    static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    public static string CleanLabel(string? s)
    {
        var t = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length > 40 ? t[..40] : t;
    }

    CardIdentity? ReadSecret(string id)
    {
        var raw = SecretFiles.ReadText(SecretPath(id));
        if (raw is null) return null;
        try
        {
            var p = JsonSerializer.Deserialize<SecretPayload>(raw, Json);
            if (p is null) return null;
            var c = new CardIdentity(p.AccessCode, p.ChipId);
            return c.Valid ? c : null;
        }
        catch (JsonException) { return null; }
    }

    void WriteSecret(string id, CardIdentity card) =>
        SecretFiles.WriteText(SecretPath(id), JsonSerializer.Serialize(new SecretPayload { AccessCode = CardIdentity.Norm(card.AccessCode), ChipId = CardIdentity.Norm(card.ChipId) }, Json));

    public static string UidOf(CardIdentity card) => CardKeys.Derive(CardIdentity.Norm(card.AccessCode), CardIdentity.Norm(card.ChipId)).Uid;

    /// <summary>
    /// Keep <paramref name="card"/> in the history (call this BEFORE the card leaves a cab or a list). The same card again only
    /// adds the source and refreshes dates. Throws only when the card can't be written, so callers can stop the change.
    /// </summary>
    public Remembered Remember(CardIdentity card, string source, string? label = null, string? cab = null, bool used = false, string? folderHash = null, DateTimeOffset? created = null)
    {
        if (!card.Valid) throw new GameFolderException("That card isn't in the format the game reads.");
        var uid = UidOf(card);
        lock (_gate)
        {
            var list = Load();
            var hit = list.FirstOrDefault(e => e.Uid == uid);
            var now = _now();
            if (hit is not null)
            {
                if (!hit.Sources.Contains(source)) hit.Sources.Add(source);
                if (string.IsNullOrWhiteSpace(hit.Label) && CleanLabel(label) is { Length: > 0 } l) hit.Label = l;
                if (used) { hit.LastUsed = now; hit.LastCab = cab ?? hit.LastCab; }
                else if (cab is not null) hit.LastCab ??= cab;
                if (folderHash is not null) hit.FolderHash = folderHash;
                if (hit.Created is null && created is { } known && known != default) hit.Created = known;
                if (ReadSecret(hit.Id) is null) WriteSecret(hit.Id, card);   // sealed file lost: put it back
                Save(list);
                return new(hit, false);
            }
            var clash = false;
            foreach (var e in list)
                if (ReadSecret(e.Id) is { } other && other.SameCard(card)) { clash = true; e.Clash = true; }
            var entry = new Entry
            {
                Id = NewId(), Label = CleanLabel(label), Masked = card.Masked, Uid = uid, FirstSeen = now,
                Created = created is { } given && given != default ? given : source is Sources.NewRandom or Sources.SavedList ? now : null,
                LastUsed = used ? now : null, LastCab = cab, Sources = new() { source }, Clash = clash, FolderHash = folderHash,
            };
            WriteSecret(entry.Id, card);
            list.Add(entry);
            Save(list);
            return new(entry, true);
        }
    }

    /// <summary>Stamp "last used" for this card (a cab started with it, or the card server saw it sign in).</summary>
    /// <summary>[2026-12-05] A kept card signed in on a cab (by its derived uid). Unknown uids are ignored (nothing to keep).</summary>
    public bool MarkUsedUid(string uid, string? cab)
    {
        if (string.IsNullOrEmpty(uid)) return false;
        lock (_gate)
        {
            var list = Load();
            var hit = list.FirstOrDefault(e => e.Uid == uid);
            if (hit is null) return false;
            hit.LastUsed = _now();
            if (cab is not null) hit.LastCab = cab;
            Save(list);
            return true;
        }
    }

    public void MarkUsed(CardIdentity card, string? cab)
    {
        if (!card.Valid) return;
        var uid = UidOf(card);
        lock (_gate)
        {
            var list = Load();
            var hit = list.FirstOrDefault(e => e.Uid == uid);
            if (hit is null) { Remember(card, Sources.Assigned, cab: cab, used: true); return; }
            hit.LastUsed = _now();
            if (cab is not null) hit.LastCab = cab;
            Save(list);
        }
    }

    public IReadOnlyList<View> List(bool includeArchived = false)
    {
        lock (_gate)
            return Load().Where(e => includeArchived || !e.Archived)
                .OrderByDescending(e => e.LastUsed ?? e.FirstSeen)
                .Select(ToView).ToList();
    }

    static View ToView(Entry e) => new(e.Id, string.IsNullOrWhiteSpace(e.Label) ? "Card " + e.Masked.Replace("•", "").Trim() : e.Label,
        e.Masked, e.FirstSeen, e.LastUsed, e.LastCab, e.Sources.ToList(), e.Archived, e.Clash, e.Uid, e.Created, e.HiddenFromSignIn);

    /// <summary>
    /// [2026-12-05] Date to show as Created: the earliest real evidence we have (a stored date, vault add time,
    /// card-server registration, or first session). Unknown only when none of those exist. Never invents a date.
    /// </summary>
    public static DateTimeOffset? CreatedOf(Entry e, DateTimeOffset? profileCreated = null, DateTimeOffset? firstSession = null) =>
        CreatedOf(e.Created, e.Sources, profileCreated, e.FirstSeen, firstSession);

    public static DateTimeOffset? CreatedOf(DateTimeOffset? stored, IEnumerable<string>? sources, DateTimeOffset? profileCreated = null, DateTimeOffset? firstSeen = null, DateTimeOffset? firstSession = null)
    {
        if (stored is { } known && known != default) return known;
        DateTimeOffset? earliest = null;
        void Offer(DateTimeOffset? d)
        {
            if (d is { } t && t != default && (earliest is null || t < earliest)) earliest = t;
        }
        Offer(profileCreated);
        Offer(firstSeen);
        Offer(firstSession);
        return earliest;
    }

    /// <summary>Store a computed Created date when the entry has none and we have real evidence. Returns how many were filled.</summary>
    public int FillMissingCreated(Func<Entry, DateTimeOffset?> evidence)
    {
        lock (_gate)
        {
            var list = Load();
            var n = 0;
            foreach (var e in list)
            {
                if (e.Created is { } have && have != default) continue;
                var d = evidence(e);
                if (d is { } t && t != default) { e.Created = t; n++; }
            }
            if (n > 0) Save(list);
            return n;
        }
    }

    /// <summary>
    /// [2026-12-07] The one name to show for a card: the in-game name (the card server's player name) whenever the player has
    /// one. The list label is only a stand-in for a card the server doesn't know yet, or whose in-game name is still the default
    /// "PILOT" (an older card that was named only in the Client).
    /// </summary>
    public static string DisplayLabel(string? label, string? profile, IEnumerable<string>? sources)
    {
        var name = string.IsNullOrWhiteSpace(label) ? "" : label.Trim();
        var p = IsPlaceholderName(profile) || profile!.Trim() == "(no name)" ? null : profile!.Trim();
        if (p is not null) return p;
        return name.Length == 0 ? "Card" : name;
    }

    /// <summary>The name a card should be registered with when the game registers it, if the player already named it here
    /// (a card that isn't on the card server yet). Null for a made-up default label, or one the game's name rule refuses.</summary>
    public string? PendingName(string? uid)
    {
        if (string.IsNullOrEmpty(uid)) return null;
        lock (_gate)
        {
            var e = Load().FirstOrDefault(x => x.Uid == uid);
            if (e is null || IsDefaultLabel(e.Label)) return null;
            return PlayerNames.TryClean(e.Label, out var clean, out _) ? clean : null;
        }
    }

    /// <summary>The default in-game name is not a name the player chose.</summary>
    public static bool IsPlaceholderName(string? name) =>
        string.IsNullOrWhiteSpace(name) || name.Trim().Equals("PILOT", StringComparison.OrdinalIgnoreCase);

    /// <summary>Empty, the default in-game name, or a label the Client made up (cab card, "Card •••• xxxx").</summary>
    public static bool IsDefaultLabel(string? label)
    {
        var s = (label ?? "").Trim();
        if (s.Length == 0 || IsPlaceholderName(s) || GenericLabel(s)) return true;
        if (s.Equals("Card", StringComparison.OrdinalIgnoreCase) || s.Equals("New card", StringComparison.OrdinalIgnoreCase)) return true;
        if (s.StartsWith("Card ", StringComparison.OrdinalIgnoreCase) && (s.Contains('•') || s.Contains("....", StringComparison.Ordinal) || s.Contains("••••", StringComparison.Ordinal))) return true;
        return false;
    }

    /// <summary>[2026-12-07] Keeps the list name the same as the in-game name: a real in-game name (anything but the default
    /// "PILOT") becomes the list name, whether it was set in the Client, in the web card editor or by a first registration.
    /// Returns true when the list name changed.</summary>
    public bool TryAdoptPilotName(string? uid, string? pilotName)
    {
        var name = CleanLabel(pilotName);
        if (string.IsNullOrEmpty(uid) || name.Length == 0 || IsPlaceholderName(name)) return false;
        lock (_gate)
        {
            var list = Load();
            var e = list.FirstOrDefault(x => x.Uid == uid);
            if (e is null || e.Label == name) return false;
            e.Label = name;
            Save(list);
            return true;
        }
    }

    public static bool GenericLabel(string? label)
    {
        var s = (label ?? "").Trim();
        return s.EndsWith(" card (before swap)", StringComparison.OrdinalIgnoreCase)
            || s.EndsWith(" game folder card", StringComparison.OrdinalIgnoreCase)
            || (s.EndsWith(" card", StringComparison.OrdinalIgnoreCase) && s.IndexOf(' ') >= 0);
    }

    /// <summary>Merge index rows that are the same card (same server uid). History (sources, dates, labels) is kept on
    /// the older row. Secret files are not deleted.</summary>
    public int MergeSameCards()
    {
        lock (_gate)
        {
            var list = Load();
            var byUid = list.Where(e => !string.IsNullOrEmpty(e.Uid)).GroupBy(e => e.Uid, StringComparer.Ordinal).Where(g => g.Count() > 1).ToList();
            if (byUid.Count == 0) return 0;
            var drop = new HashSet<string>(StringComparer.Ordinal);
            foreach (var g in byUid)
            {
                var keep = g.OrderBy(e => e.FirstSeen).ThenBy(e => e.Id, StringComparer.Ordinal).First();
                foreach (var e in g.Where(x => x.Id != keep.Id))
                {
                    foreach (var src in e.Sources) if (!keep.Sources.Contains(src)) keep.Sources.Add(src);
                    if (keep.Created is null) keep.Created = e.Created;
                    else if (e.Created is { } c && c < keep.Created) keep.Created = c;
                    if (e.LastUsed is { } u && (keep.LastUsed is null || u > keep.LastUsed)) { keep.LastUsed = u; if (e.LastCab is not null) keep.LastCab = e.LastCab; }
                    if (GenericLabel(keep.Label) && !GenericLabel(e.Label) && !string.IsNullOrWhiteSpace(e.Label)) keep.Label = e.Label;
                    if (e.Clash) keep.Clash = true;
                    if (keep.FolderHash is null) keep.FolderHash = e.FolderHash;
                    drop.Add(e.Id);
                }
            }
            list.RemoveAll(e => drop.Contains(e.Id));
            Save(list);
            return drop.Count;
        }
    }

    /// <summary>Entries whose one-time in-game name check isn't settled yet, with the card (in this process only; never returned to a page).</summary>
    public IReadOnlyList<(Entry Entry, CardIdentity Card)> UnsettledNames()
    {
        lock (_gate)
            return Load().Where(e => !e.NameChecked && !e.Archived).Select(e => (e, ReadSecret(e.Id))).Where(x => x.Item2 is not null).Select(x => (x.e, x.Item2!)).ToList();
    }

    public void MarkNameChecked(string id)
    {
        lock (_gate)
        {
            var list = Load();
            var e = list.FirstOrDefault(x => x.Id == id);
            if (e is null || e.NameChecked) return;
            e.NameChecked = true;
            Save(list);
        }
    }

    public Entry? Get(string id) { lock (_gate) return Load().FirstOrDefault(e => e.Id == id); }

    public Entry? Find(CardIdentity card)
    {
        if (!card.Valid) return null;
        var uid = UidOf(card);
        lock (_gate) return Load().FirstOrDefault(e => e.Uid == uid);
    }

    /// <summary>The card itself, for restore, backup and the hook handoff only. Never returned to a page.</summary>
    public CardIdentity? Identity(string id) { lock (_gate) return ReadSecret(id); }

    /// <summary>Every kept card with its secrets (for a backup file). Archived cards are included: they're still yours.</summary>
    public IReadOnlyList<(Entry Entry, CardIdentity Card)> All()
    {
        lock (_gate)
            return Load().Select(e => (e, ReadSecret(e.Id))).Where(x => x.Item2 is not null).Select(x => (x.e, x.Item2!)).ToList();
    }

    public void Rename(string id, string? label)
    {
        lock (_gate)
        {
            var list = Load();
            var e = list.FirstOrDefault(x => x.Id == id) ?? throw new GameFolderException("That card isn't in your list.");
            e.Label = CleanLabel(label);
            Save(list);
        }
    }

    /// <summary>Hide (or show again) a card. The card stays kept; nothing is deleted.</summary>
    public void SetArchived(string id, bool archived)
    {
        lock (_gate)
        {
            var list = Load();
            var e = list.FirstOrDefault(x => x.Id == id) ?? throw new GameFolderException("That card isn't in your list.");
            e.Archived = archived;
            Save(list);
        }
    }

    /// <summary>
    /// Hide matching cards from the My card sign-in list only. Your cards and cab files are not changed.
    /// When more than one kept card shares the same masked id, <paramref name="whenSeveral"/> picks which ones;
    /// if it matches none, nothing is hidden.
    /// </summary>
    public int HideFromSignIn(string? masked, Func<Entry, bool>? whenSeveral = null)
    {
        if (string.IsNullOrWhiteSpace(masked)) return 0;
        var want = masked.Trim();
        lock (_gate)
        {
            var list = Load();
            var matches = list.Where(e => !e.Archived && !e.HiddenFromSignIn && string.Equals(e.Masked, want, StringComparison.Ordinal)).ToList();
            if (matches.Count == 0) return 0;
            IEnumerable<Entry> pick = matches;
            if (matches.Count > 1 && whenSeveral is not null)
            {
                var labeled = matches.Where(whenSeveral).ToList();
                if (labeled.Count == 0) return 0;
                pick = labeled;
            }
            var n = 0;
            foreach (var e in pick)
            {
                e.HiddenFromSignIn = true;
                n++;
            }
            if (n > 0) Save(list);
            return n;
        }
    }

    /// <summary>Hide every matching kept card from the My card sign-in list. Your cards and cab files are not changed.</summary>
    public int HideFromSignInWhere(Func<Entry, bool> match)
    {
        lock (_gate)
        {
            var list = Load();
            var n = 0;
            foreach (var e in list)
            {
                if (e.Archived || e.HiddenFromSignIn || !match(e)) continue;
                e.HiddenFromSignIn = true;
                n++;
            }
            if (n > 0) Save(list);
            return n;
        }
    }

    /// <summary>A successful sign-in puts the card back on the My card sign-in list. Does not change Your cards or cab files.</summary>
    public int ShowOnSignIn(string? accessCode, string? chipId = null)
    {
        if (string.IsNullOrWhiteSpace(accessCode)) return 0;
        var access = CardIdentity.Norm(accessCode);
        var chip = string.IsNullOrWhiteSpace(chipId) ? null : CardIdentity.Norm(chipId);
        lock (_gate)
        {
            var list = Load();
            var n = 0;
            foreach (var e in list)
            {
                if (!e.HiddenFromSignIn) continue;
                if (ReadSecret(e.Id) is not { Valid: true } ident) continue;
                if (!string.Equals(CardIdentity.Norm(ident.AccessCode), access, StringComparison.Ordinal)) continue;
                if (chip is not null && !string.Equals(CardIdentity.Norm(ident.ChipId), chip, StringComparison.Ordinal)) continue;
                e.HiddenFromSignIn = false;
                n++;
            }
            if (n > 0) Save(list);
            return n;
        }
    }

    // ---------------- game folder card.ini (read only) ----------------

    public static string? FolderHashOf(string folder)
    {
        var f = Path.Combine(folder, CardIdentity.FileName);
        try
        {
            if (!File.Exists(f)) return null;
            using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(s))[..16];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Keep a copy of the game folder's card.ini card (read only: the file is never written, renamed, re-dated or locked).
    /// A file that changed since the last look becomes its own entry; the earlier card stays. Returns true when a new card
    /// was added. Placeholder or broken files are skipped.
    /// </summary>
    public bool SnapshotFolder(string folder, string cabName)
    {
        var card = CardIdentity.ReadFolder(folder);
        if (card is null || !card.Valid) return false;
        var hash = FolderHashOf(folder);
        return Remember(card, Sources.GameFolder, label: cabName + " game folder card", cab: cabName, folderHash: hash).Added;
    }

    // ---------------- one-time move of the older lists ----------------

    /// <summary>
    /// Bring the older card lists into the history: the saved card list, each cab's Client card and its Undo card. Safe to
    /// run every start (the same card never becomes two entries). The old files are left exactly as they are.
    /// </summary>
    public int Migrate(IEnumerable<(string Label, CardIdentity Card)> savedList, IEnumerable<(string Cab, CardIdentity? Current, CardIdentity? Previous)> cabs)
    {
        var added = 0;
        foreach (var (label, card) in savedList)
            if (card.Valid && Remember(card, Sources.SavedList, label: label).Added) added++;
        foreach (var (cab, cur, prev) in cabs)
        {
            if (cur is { Valid: true } && Remember(cur, Sources.Migrated, label: cab + " card", cab: cab).Added) added++;
            if (prev is { Valid: true } && Remember(prev, Sources.SwappedOut, label: cab + " card (before swap)", cab: cab).Added) added++;
        }
        return added;
    }
}
