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
    }

    private readonly string _file, _secretDir, _aliasFile;
    private readonly object _gate = new();
    public ServerBook(string dataDir)
    {
        _file = Path.Combine(dataDir, "servers.json");
        _secretDir = Path.Combine(dataDir, "server-secrets");
        _aliasFile = Path.Combine(dataDir, "servers.merged.json");
    }

    public List<Entry> List()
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
            var list = List();
            // The same server on its other scheme is the same row: its key, invite registration and favorite stay with it.
            if (FindSame(list, url, serverId) is { } have)
            {
                if (!string.IsNullOrWhiteSpace(label)) have.Label = label;
                if (Clean(region) is { } r) have.Region = r;
                if (httpsMode is not null) have.HttpsMode = mode;
                if (string.IsNullOrEmpty(have.ServerId) && !string.IsNullOrWhiteSpace(serverId)) have.ServerId = serverId;
                Save(list); return have;
            }
            if (list.Count >= 50) throw new ApiException(400, "too_many", "The server list is full (50).");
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
            var list = List();
            if (FindSame(list, url, serverId) is { } have)
            {
                added = false;
                var dirty = false;
                if (string.IsNullOrWhiteSpace(have.Region) && Clean(region) is { } r) { have.Region = r; dirty = true; }
                if (string.IsNullOrEmpty(have.ServerId) && !string.IsNullOrWhiteSpace(serverId)) { have.ServerId = serverId; dirty = true; }
                if (dirty) Save(list);
                return have;
            }
            if (list.Count >= 50) throw new ApiException(400, "too_many", "The server list is full (50).");
            var e = new Entry { Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(), Label = label, MatchUrl = url, Region = Clean(region), ServerId = string.IsNullOrWhiteSpace(serverId) ? null : serverId };
            list.Add(e); Save(list);
            added = true;
            return e;
        }
    }

    /// <param name="matchUrl">New address, or null to keep it. Another row with the same address is refused. The caller
    /// refuses an address change on the active server (cardserver.json would no longer match the row).</param>
    public void Update(string id, string? label, string? region, string? matchUrl = null, string? httpsMode = null)
    {
        lock (_gate)
        {
            var list = List();
            var e = list.FirstOrDefault(x => x.Id == id) ?? throw new ApiException(404, "server", "No such server in the list.");
            if (!string.IsNullOrWhiteSpace(matchUrl))
            {
                var url = ClientRuntime.NormalizeMatchUrl(matchUrl);
                if (string.IsNullOrEmpty(url)) throw new ApiException(400, "match_url", "Use an http(s) matchmaking address, e.g. host:28090.");
                if (list.Any(x => x.Id != id && Key(x.MatchUrl) == Key(url))) throw new ApiException(409, "duplicate", "Another server in the list already uses that address.");
                e.MatchUrl = url;
            }
            if (Clean(label) is { } l) e.Label = l;
            if (region is not null) e.Region = Clean(region);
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
            var list = List();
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
            var list = List();
            if (list.RemoveAll(e => e.Id == id) == 0) throw new ApiException(404, "server", "No such server in the list.");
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
