using Exvs2.CardServer.Core.Security.Secrets;
using System.Security.Cryptography;
using System.Text.Json;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>
/// The server browser's list of matchmaking servers (data/servers.json) and one online tag secret per server
/// (data/server-secrets/&lt;id&gt;.secret, 0600). Secrets are write-only: the API only ever says whether one is saved.
/// "Use this server" makes a row active: its match URL goes into cardserver.json and its own secret becomes the
/// live tag.secret. A server with no saved secret gets no secret at all, so one server's secret is never sent to another.
/// </summary>
public sealed class ServerBook
{
    public sealed class Entry
    {
        public string Id { get; set; } = "";
        public string Label { get; set; } = "";
        public string MatchUrl { get; set; } = "";
        public string? Region { get; set; }
        /// <summary>auto (default), https, or http. Missing in older files is auto: re-check HTTPS at startup and on failure.</summary>
        public string HttpsMode { get; set; } = HttpsFirst.ModeAuto;
        /// <summary>The id a master list gave this server, when it came from one. Lets a re-import find the same server even if its address changed.</summary>
        public string? ServerId { get; set; }
        /// <summary>[2026-12-08] True while this row was only listed automatically from a master list the player added and the
        /// player has never used, edited, favorited or keyed it. Such a row can be hidden again when its master drops it.</summary>
        public bool AutoListed { get; set; }
        /// <summary>[2026-12-08] An auto-listed row its master no longer lists: hidden from every list, never deleted. It returns
        /// (same id, same favorite star) if a master lists the server again.</summary>
        public bool Unlisted { get; set; }
        /// <summary>[2026-12-08] The player removed this auto-listed row: it stays hidden even if a master still lists it, until they add it again.</summary>
        public bool Dismissed { get; set; }
        /// <summary>[2026-12-08] When a fresh, complete master fetch last listed this row (UTC).</summary>
        public DateTime? LastListed { get; set; }
    }

    /// <summary>Most rows the player sees at once (manual and auto-listed together).</summary>
    public const int MaxRows = 50;
    /// <summary>Most hidden auto-listed rows kept; older ones beyond this are dropped (they hold no key, choice or edit).</summary>
    public const int MaxHidden = 50;

    private readonly string _file, _secretDir, _aliasFile;
    private readonly object _gate = new();
    public ServerBook(string dataDir)
    {
        _file = Path.Combine(dataDir, "servers.json");
        _secretDir = Path.Combine(dataDir, "server-secrets");
        _aliasFile = Path.Combine(dataDir, "servers.merged.json");
    }

    /// <summary>The rows the player sees: every saved row except auto-listed ones their master dropped (<see cref="Entry.Unlisted"/>).</summary>
    public List<Entry> List() => Load().Where(e => !e.Unlisted).ToList();

    /// <summary>Every row in servers.json, hidden ones included. Anything that saves the file must start from this, so a hidden row is never lost.</summary>
    private List<Entry> Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_file)) return new();
            try
            {
                var list = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(_file), ClientSettings.Json) ?? new();
                foreach (var e in list) e.HttpsMode = HttpsFirst.NormalizeMode(e.HttpsMode);
                return list;
            }
            catch (JsonException) { return new(); }
        }
    }

    private void Save(List<Entry> list) { lock (_gate) AtomicSettings.Write(_file, JsonSerializer.Serialize(list, ClientSettings.Json)); }

    /// <summary>
    /// A server's identity for de-duplication: host, path and the http/https port pair, so the plain-HTTP address and
    /// its HTTPS twin (usual 28090 and 28443, or 80 and 443) are the same server. Not the address as written.
    /// </summary>
    public static string Key(string matchUrl)
    {
        var url = ClientRuntime.NormalizeMatchUrl(matchUrl) ?? matchUrl;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return url.ToLowerInvariant();
        var port = u.Port;
        if (u.Scheme == Uri.UriSchemeHttps)
            port = port == ClientRuntime.DefaultMatchmakerHttpsPort ? ClientRuntime.DefaultMatchmakerPort : port == 443 ? 80 : port;
        return $"{u.Host}:{port}{u.AbsolutePath.TrimEnd('/')}".ToLowerInvariant();
    }

    private static string Exact(string? matchUrl) => (ClientRuntime.NormalizeMatchUrl(matchUrl ?? "") ?? matchUrl ?? "").ToLowerInvariant();

    /// <summary>The row for this address: the one written exactly like it, else the same server on the other scheme.</summary>
    public Entry? FindByUrl(string? matchUrl)
    {
        if (string.IsNullOrWhiteSpace(matchUrl)) return null;
        var list = List();
        var exact = Exact(matchUrl);
        return list.FirstOrDefault(e => Exact(e.MatchUrl) == exact) ?? list.FirstOrDefault(e => Key(e.MatchUrl) == Key(matchUrl));
    }

    private static Entry? FindSame(List<Entry> list, string url, string? serverId)
    {
        var exact = Exact(url);
        var key = Key(url);
        return list.FirstOrDefault(e => Exact(e.MatchUrl) == exact) ?? list.FirstOrDefault(e => Key(e.MatchUrl) == key)
            ?? (string.IsNullOrWhiteSpace(serverId) ? null : list.FirstOrDefault(e => string.Equals(e.ServerId, serverId, StringComparison.Ordinal)));
    }

    public Entry Get(string id) => List().FirstOrDefault(e => e.Id == id) ?? throw new ApiException(404, "server", "No such server in the list.");

    public Entry Add(string matchUrl, string? label, string? region = null, string? httpsMode = null, string? serverId = null)
    {
        var url = ClientRuntime.NormalizeMatchUrl(matchUrl);
        if (string.IsNullOrEmpty(url)) throw new ApiException(400, "match_url", "Use an http(s) matchmaking address, e.g. host:28090.");
        label = Clean(label) ?? new Uri(url).Host;
        var mode = HttpsFirst.NormalizeMode(httpsMode);
        lock (_gate)
        {
            var list = Load();
            // The same server on its other scheme is the same row: its key, invite registration and favorite stay with it.
            if (FindSame(list, url, serverId) is { } have)
            {
                if (!string.IsNullOrWhiteSpace(label)) have.Label = label;
                if (Clean(region) is { } r) have.Region = r;
                if (httpsMode is not null) have.HttpsMode = mode;
                if (string.IsNullOrEmpty(have.ServerId) && !string.IsNullOrWhiteSpace(serverId)) have.ServerId = serverId;
                have.AutoListed = false; have.Unlisted = false; have.Dismissed = false;   // the player added it themselves: it is theirs now
                Save(list); return have;
            }
            if (list.Count(x => !x.Unlisted) >= MaxRows) throw new ApiException(400, "too_many", "The server list is full (50).");
            var e = new Entry { Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(), Label = label, MatchUrl = url, Region = Clean(region), HttpsMode = mode, ServerId = string.IsNullOrWhiteSpace(serverId) ? null : serverId };
            list.Add(e); Save(list); return e;
        }
    }

    /// <summary>
    /// [2026-11-23] Add this address+port if it is not already in the list. An existing row keeps the label the
    /// operator already set (and its region, unless that was empty). Used when importing a master list.
    /// </summary>
    public Entry Ensure(string matchUrl, string? label, string? region, out bool added, string? serverId = null)
    {
        var url = ClientRuntime.NormalizeMatchUrl(matchUrl);
        if (string.IsNullOrEmpty(url)) throw new ApiException(400, "match_url", "Use an http(s) matchmaking address, e.g. host:28090.");
        label = Clean(label) ?? new Uri(url).Host;
        lock (_gate)
        {
            var list = Load();
            if (FindSame(list, url, serverId) is { } have)
            {
                added = false;
                var dirty = false;
                if (have.Unlisted) { have.Unlisted = false; have.Dismissed = false; dirty = true; }   // the operator loaded the master list again: list it
                if (string.IsNullOrWhiteSpace(have.Region) && Clean(region) is { } r) { have.Region = r; dirty = true; }
                if (string.IsNullOrEmpty(have.ServerId) && !string.IsNullOrWhiteSpace(serverId)) { have.ServerId = serverId; dirty = true; }
                if (dirty) Save(list);
                return have;
            }
            if (list.Count(x => !x.Unlisted) >= MaxRows) throw new ApiException(400, "too_many", "The server list is full (50).");
            var e = new Entry { Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(), Label = label, MatchUrl = url, Region = Clean(region), ServerId = string.IsNullOrWhiteSpace(serverId) ? null : serverId };
            list.Add(e); Save(list);
            added = true;
            return e;
        }
    }

    /// <summary>One server a master list advertises (already cleaned by <see cref="ClientMasterList"/>: public address, HTTPS preferred when advertised).</summary>
    public sealed record Listed(string MatchUrl, string Name, string? Region, string? Id);

    /// <summary>What one <see cref="AutoList"/> pass changed.</summary>
    public sealed record AutoListResult(int Added, int Relisted, int Updated, int Hidden, int Skipped)
    {
        public bool Changed => Added + Relisted + Updated + Hidden > 0;
    }

    /// <summary>
    /// [2026-12-08] List every server a master list advertises, with no click. Pure listing: nothing is activated, no key is
    /// requested and no card data is sent. A server already in the book (same address, its HTTP/HTTPS twin, or the same
    /// master id) is never added twice. A row the player owns (typed, used, edited, keyed) is never changed. A row that was
    /// only auto-listed follows its master (name, region, a changed address). When <paramref name="complete"/> (every master
    /// answered with a fresh list), an auto-listed row that no master lists any more and was last listed more than
    /// <paramref name="grace"/> ago is hidden (<see cref="Entry.Unlisted"/>), unless <paramref name="isKept"/> says the
    /// player relies on it. Nothing is deleted, except the oldest hidden rows beyond <see cref="MaxHidden"/>.
    /// </summary>
    public AutoListResult AutoList(IEnumerable<Listed> listed, bool complete, DateTime nowUtc, TimeSpan grace, Func<Entry, bool> isKept)
    {
        lock (_gate)
        {
            var all = Load();
            var seen = new HashSet<Entry>();
            int added = 0, relisted = 0, updated = 0, hidden = 0, skipped = 0;
            var dirty = false;
            foreach (var row in listed)
            {
                var url = ClientRuntime.NormalizeMatchUrl(row.MatchUrl ?? "");
                if (string.IsNullOrEmpty(url)) continue;
                var id = string.IsNullOrWhiteSpace(row.Id) ? null : row.Id;
                var name = SafeLabel(row.Name);
                var region = SafeLabel(row.Region);
                var have = FindSame(all, url, id);
                if (have is null)
                {
                    if (all.Count(x => !x.Unlisted) >= MaxRows) { skipped++; continue; }
                    var e = new Entry
                    {
                        Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(), Label = name ?? new Uri(url).Host, MatchUrl = url, Region = region,
                        ServerId = id, AutoListed = true, LastListed = nowUtc,
                    };
                    all.Add(e); seen.Add(e); added++; dirty = true;
                    continue;
                }
                seen.Add(have);
                if (string.IsNullOrEmpty(have.ServerId) && id is not null) { have.ServerId = id; dirty = true; }
                if (!have.AutoListed || have.Dismissed) continue;   // the player's own row (only its master id may be learned), or one they removed
                if (have.LastListed != nowUtc) { have.LastListed = nowUtc; dirty = true; }
                if (have.Unlisted) { have.Unlisted = false; relisted++; dirty = true; }
                var changed = false;
                if (name is not null && have.Label != name) { have.Label = name; changed = true; }
                if (region is not null && have.Region != region) { have.Region = region; changed = true; }
                // the master moved the server: follow it, unless that address is already another row's
                if (Key(have.MatchUrl) != Key(url) && !all.Any(x => x != have && Key(x.MatchUrl) == Key(url))) { have.MatchUrl = url; changed = true; }
                if (changed) updated++;
            }
            if (complete)
            {
                foreach (var e in all)
                {
                    if (!e.AutoListed || e.Unlisted || seen.Contains(e)) continue;
                    if (e.LastListed is { } last && nowUtc - last <= grace) continue;
                    if (isKept(e)) continue;
                    e.Unlisted = true; hidden++; dirty = true;
                }
                var extra = all.Where(e => e.Unlisted && e.AutoListed).OrderBy(e => e.Dismissed).ThenBy(e => e.LastListed ?? DateTime.MinValue).SkipLast(MaxHidden).ToList();
                if (extra.Count > 0) { all.RemoveAll(e => extra.Contains(e)); dirty = true; }
            }
            if (dirty) Save(all);
            return new AutoListResult(added, relisted, updated, hidden, skipped);
        }
    }

    /// <summary>The player used, favorited or otherwise chose this row: it stops being a mere auto-listing and is never hidden.</summary>
    public bool MarkKept(string id)
    {
        lock (_gate)
        {
            var all = Load();
            var e = all.FirstOrDefault(x => x.Id == id);
            if (e is null || (!e.AutoListed && !e.Unlisted)) return false;
            e.AutoListed = false; e.Unlisted = false; e.Dismissed = false;
            Save(all);
            return true;
        }
    }

    private static string? SafeLabel(string? s)
    {
        s = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        if (s.Length == 0) return null;
        return s.Length > 40 ? s[..40] : s;
    }

    /// <param name="matchUrl">New address, or null to keep it. Another row with the same address is refused. The caller
    /// refuses an address change on the active server (cardserver.json would no longer match the row).</param>
    public void Update(string id, string? label, string? region, string? matchUrl = null, string? httpsMode = null)
    {
        lock (_gate)
        {
            var list = Load();
            var e = list.FirstOrDefault(x => x.Id == id) ?? throw new ApiException(404, "server", "No such server in the list.");
            if (!string.IsNullOrWhiteSpace(matchUrl))
            {
                var url = ClientRuntime.NormalizeMatchUrl(matchUrl);
                if (string.IsNullOrEmpty(url)) throw new ApiException(400, "match_url", "Use an http(s) matchmaking address, e.g. host:28090.");
                if (list.Any(x => x.Id != id && Key(x.MatchUrl) == Key(url))) throw new ApiException(409, "duplicate", "Another server in the list already uses that address.");
                e.MatchUrl = url;
            }
            if (Clean(label) is { } l) { e.Label = l; e.AutoListed = false; }   // a name the player typed is theirs, never replaced by the master's
            if (region is not null) { e.Region = Clean(region); e.AutoListed = false; }
            if (httpsMode is not null) e.HttpsMode = HttpsFirst.NormalizeMode(httpsMode);
            Save(list);
        }
    }

    /// <summary>
    /// [2026-11-23] Collapse saved-server rows that are the same server: same address+port, or the plain-HTTP and HTTPS
    /// addresses of one server (<see cref="Key"/>). The survivor is the row in use, else the one cabs already reference,
    /// else the one that holds a key, else the HTTPS one, else the first. Its key is never dropped: a key held only by a
    /// retired row moves to the survivor. A custom label is kept (a host-only or empty label on the survivor is
    /// replaced with a better name from a duplicate). The survivor keeps the address the live config uses
    /// (<paramref name="activeUrl"/>), otherwise it takes the HTTPS address unless a row was set to plain HTTP.
    /// Retired ids are remembered (<see cref="IdAliases"/>) so favorites made on a retired row follow the survivor.
    /// Returns retired id → survivor id (and the retired label) so callers can repoint cab references.
    /// </summary>
    public IReadOnlyList<Merge> MergeDuplicates(string? preferId = null, IReadOnlyCollection<string>? referencedIds = null, string? activeUrl = null)
    {
        var refs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in referencedIds ?? Array.Empty<string>())
            if (!string.IsNullOrWhiteSpace(id)) refs[id] = refs.GetValueOrDefault(id) + 1;
        lock (_gate)
        {
            var list = Load();
            var changes = new List<Merge>();
            foreach (var g in list.GroupBy(e => Key(e.MatchUrl)).Where(g => g.Count() > 1).ToList())
            {
                var members = g.ToList();
                var survivor = PickSurvivor(members, preferId, refs);
                var others = members.Where(m => m.Id != survivor.Id).ToList();
                // A row that holds an own key hands it over before one that holds a pasted secret.
                foreach (var other in others.OrderByDescending(o => HasSecret(o.Id) && Exvs2.CardServer.Core.Matchmaking.TagKeyClient.IsOwnKey(ReadSecret(o.Id))).ToList())
                {
                    if (BetterLabel(other.Label, survivor.Label, survivor.MatchUrl)) survivor.Label = other.Label;
                    if (string.IsNullOrWhiteSpace(survivor.Region) && !string.IsNullOrWhiteSpace(other.Region)) survivor.Region = other.Region;
                    if (string.IsNullOrEmpty(survivor.ServerId) && !string.IsNullOrEmpty(other.ServerId)) survivor.ServerId = other.ServerId;
                    if (HttpsFirst.NormalizeMode(survivor.HttpsMode) == HttpsFirst.ModeAuto && HttpsFirst.NormalizeMode(other.HttpsMode) != HttpsFirst.ModeAuto)
                        survivor.HttpsMode = HttpsFirst.NormalizeMode(other.HttpsMode);
                    if (!HasSecret(survivor.Id) && HasSecret(other.Id)) MoveSecret(other.Id, survivor.Id);
                    else DeleteSecret(other.Id);
                    changes.Add(new Merge(other.Id, survivor.Id, other.Label, survivor.Label));
                    RememberAlias(other.Id, survivor.Id);
                }
                survivor.AutoListed = members.All(m => m.AutoListed);
                survivor.Unlisted = members.All(m => m.Unlisted);
                survivor.Dismissed = survivor.Unlisted && members.All(m => m.Dismissed || !m.AutoListed);
                if (members.Select(m => m.LastListed).Max() is { } seen) survivor.LastListed = seen;
                survivor.MatchUrl = SurvivorUrl(members, survivor, activeUrl);
                list.RemoveAll(x => others.Any(o => o.Id == x.Id));
            }
            if (changes.Count > 0) Save(list);
            return changes;
        }
    }

    public sealed record Merge(string FromId, string ToId, string? FromLabel, string ToLabel);

    private static string SurvivorUrl(List<Entry> members, Entry survivor, string? activeUrl)
    {
        // the row in use keeps the exact address the live config has, so the two stay in agreement
        if (!string.IsNullOrWhiteSpace(activeUrl) && Key(activeUrl) == Key(survivor.MatchUrl)
            && ClientRuntime.NormalizeMatchUrl(activeUrl) is { Length: > 0 } live) return live;
        var https = members.Select(m => m.MatchUrl).FirstOrDefault(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        var http = members.Select(m => m.MatchUrl).FirstOrDefault(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase));
        if (HttpsFirst.NormalizeMode(survivor.HttpsMode) == HttpsFirst.ModeHttp) return http ?? HttpsFirst.HttpCandidate(survivor.MatchUrl) ?? survivor.MatchUrl;
        return https ?? survivor.MatchUrl;
    }

    private Entry PickSurvivor(List<Entry> members, string? preferId, Dictionary<string, int> refs)
    {
        if (preferId is { Length: > 0 } && members.FirstOrDefault(m => m.Id == preferId) is { } active) return active;
        var referenced = members.Where(m => refs.ContainsKey(m.Id)).OrderByDescending(m => refs[m.Id]).ToList();
        if (referenced.Count > 0) return referenced[0];
        return members.OrderByDescending(m => HasSecret(m.Id)).ThenByDescending(m => m.MatchUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)).First();
    }

    /// <summary>Retired row id → the row that took over, for favorites kept in the browser. Saved next to the list.</summary>
    public IReadOnlyDictionary<string, string> IdAliases()
    {
        lock (_gate)
        {
            try { return File.Exists(_aliasFile) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_aliasFile)) ?? new() : new(); }
            catch (Exception ex) when (ex is JsonException or IOException) { return new Dictionary<string, string>(); }
        }
    }

    private void RememberAlias(string fromId, string toId)
    {
        var map = new Dictionary<string, string>(IdAliases());
        foreach (var k in map.Where(kv => kv.Value == fromId).Select(kv => kv.Key).ToList()) map[k] = toId;
        map[fromId] = toId;
        try { AtomicSettings.Write(_aliasFile, JsonSerializer.Serialize(map)); } catch (IOException) { }
    }

    /// <summary>True when <paramref name="candidate"/> should replace <paramref name="have"/> so a custom name is not lost.</summary>
    internal static bool BetterLabel(string? candidate, string? have, string matchUrl)
    {
        if (IsGenericLabel(candidate, matchUrl)) return false;
        return IsGenericLabel(have, matchUrl);
    }

    internal static bool IsGenericLabel(string? label, string matchUrl)
    {
        var t = (label ?? "").Trim();
        if (t.Length == 0 || t.Equals("local", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            var url = ClientRuntime.NormalizeMatchUrl(matchUrl) ?? matchUrl;
            if (Uri.TryCreate(url, UriKind.Absolute, out var u) && t.Equals(u.Host, StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch (UriFormatException) { }
        return false;
    }

    private void MoveSecret(string fromId, string toId)
    {
        var from = SecretPath(fromId); var to = SecretPath(toId);
        if (!File.Exists(from)) return;
        Directory.CreateDirectory(_secretDir);
        // The sealed value is bound to its file name, so re-seal under the new name instead of renaming.
        if (!File.Exists(to) && SecretFiles.ReadText(from) is { } v) SecretFiles.WriteText(to, v);
        SecretFiles.Delete(from);
    }

    private void DeleteSecret(string id)
    {
        SecretFiles.Delete(SecretPath(id));
    }

    public void Remove(string id)
    {
        lock (_gate)
        {
            var list = Load();
            if (list.FirstOrDefault(e => e.Id == id) is not { } gone) throw new ApiException(404, "server", "No such server in the list.");
            // a row only a master put there is hidden, not deleted: otherwise the next refresh would list it again (and its id/favorite would change)
            if (gone.AutoListed) { gone.Unlisted = true; gone.Dismissed = true; }
            else list.Remove(gone);
            Save(list);
            SecretFiles.Delete(SecretPath(id));
        }
    }

    private string SecretPath(string id)
    {
        if (id.Length is 0 or > 32 || !id.All(Uri.IsHexDigit)) throw new ApiException(400, "server", "Bad server id.");
        return Path.Combine(_secretDir, id + ".secret");
    }

    public bool HasSecret(string id) => File.Exists(SecretPath(id)) && new FileInfo(SecretPath(id)).Length > 0;

    public void SetSecret(string id, string secret)
    {
        secret = secret.Trim();
        if (secret.Length is 0 or > 4096 || secret.Any(char.IsControl)) throw new ApiException(400, "secret", "Paste the tag secret (1-4096 characters, one line).");
        Get(id);
        SecretFiles.WriteText(SecretPath(id), secret);
    }

    public void ClearSecret(string id) => SecretFiles.Delete(SecretPath(id));

    /// <summary>The saved secret for a server, only for copying into the live secret file. Never returned by the API or logged.</summary>
    internal string? ReadSecret(string id) => HasSecret(id) ? SecretFiles.ReadText(SecretPath(id)) : null;

    /// <summary>Every saved secret file, for the one-time move into the secret store.</summary>
    internal IEnumerable<string> SecretFilePaths() => Directory.Exists(_secretDir) ? Directory.EnumerateFiles(_secretDir, "*.secret") : Array.Empty<string>();

    private static string? Clean(string? s)
    {
        s = s?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (s.Any(char.IsControl)) throw new ApiException(400, "label", "Labels can't contain control characters.");
        return s.Length > 40 ? s[..40] : s;
    }
}
