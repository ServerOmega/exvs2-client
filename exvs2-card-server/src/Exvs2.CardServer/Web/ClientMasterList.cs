using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-19] Optional master list source for the server browser (exvs2-lobbies docs/MASTER-SERVER.md). The operator
/// sets a master server URL (empty = off, the default); the Servers page then shows that master's public list and can
/// add any listed server to this PC's own list with one click. Nothing is fetched while the URL is empty. The list is
/// fetched by this program (not the browser), cached for a few seconds, size-capped and cleaned before it is shown.
/// [2026-11-20 F1] Several masters (exvs2-lobbies docs/FEDERATION.md "F1 as built"): each is fetched in parallel with a
/// 3 s timeout; rows are merged by match address (phase-1 ids differ per master, so ids become aliases); the newest
/// copy (highest seq, then lastSeen) wins; nothing is summed. After any good fetch the merged list is written to
/// data/masterlist.cache.json; when every master fails, that cache is shown with its age, so the list is never empty
/// while a cache exists. One master (an old master_list.json with "url") works exactly as before.
/// </summary>
public sealed class ClientMasterList
{
    public const int MaxBytes = 1 << 20, MaxRows = 500, CacheSeconds = 15, MaxMasters = 5;
    public static readonly TimeSpan PerMasterTimeout = TimeSpan.FromSeconds(3);

    /// <summary>"url" = the first master (kept so an older Client still reads the file); "masters" = all of them.</summary>
    public sealed class Stored
    {
        [JsonPropertyName("url")] public string Url { get; set; } = "";
        [JsonPropertyName("masters")] public List<string>? Masters { get; set; }
    }

    public sealed class Lm
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("maxCabs")] public int MaxCabs { get; set; }
    }

    /// <summary>[2026-11-20] The listed server's connection-filter policy (policy only, never player data).</summary>
    public sealed class ConnFilter
    {
        [JsonPropertyName("enabled")] public bool Enabled { get; set; }
        [JsonPropertyName("verifiedWired")] public bool VerifiedWired { get; set; }
        [JsonPropertyName("widenAfterSeconds")] public int WidenAfterSeconds { get; set; }
        [JsonPropertyName("bars")] public bool Bars { get; set; }
        [JsonPropertyName("widenSteps")] public int[]? WidenSteps { get; set; }
        [JsonPropertyName("allowNeverWiden")] public bool AllowNeverWiden { get; set; }
        [JsonPropertyName("maxPairRttMs")] public int MaxPairRttMs { get; set; }

        /// <summary>Same limits as the master: off unless enabled, at most 4 ascending steps of 1-3600 s, RTT cap 0-1000.</summary>
        public static ConnFilter? Clean(ConnFilter? c)
        {
            if (c is null || !c.Enabled) return null;
            var steps = (c.WidenSteps ?? Array.Empty<int>()).Where(x => x is >= 1 and <= 3600).Distinct().Order().Take(4).ToArray();
            return new ConnFilter
            {
                Enabled = true, VerifiedWired = c.VerifiedWired, WidenAfterSeconds = Math.Clamp(c.WidenAfterSeconds, 0, 3600), Bars = c.Bars,
                WidenSteps = steps, AllowNeverWiden = c.AllowNeverWiden, MaxPairRttMs = Math.Clamp(c.MaxPairRttMs, 0, 1000),
            };
        }
    }

    public sealed class Row
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("region")] public string Region { get; set; } = "";
        [JsonPropertyName("description")] public string Description { get; set; } = "";
        [JsonPropertyName("matchUrl")] public string MatchUrl { get; set; } = "";
        /// <summary>[2026-11-27 plan §9.8] Optional advertised HTTPS match URL. When present and public, Sanitize prefers it over a plain-HTTP matchUrl.</summary>
        [JsonPropertyName("httpsUrl")] public string? HttpsUrl { get; set; }
        [JsonPropertyName("version")] public string Version { get; set; } = "";
        [JsonPropertyName("gameVersion")] public string GameVersion { get; set; } = "";
        [JsonPropertyName("online")] public int Online { get; set; }
        [JsonPropertyName("searching")] public int Searching { get; set; }
        [JsonPropertyName("inMatch")] public int InMatch { get; set; }
        [JsonPropertyName("verified")] public bool Verified { get; set; }
        [JsonPropertyName("lms")] public List<Lm> Lms { get; set; } = new();
        [JsonPropertyName("connFilter")] public ConnFilter? ConnFilter { get; set; }
        /// <summary>[2026-12-10 bars] The listed server's master-list connFilter as sent, kept even when its connection filter is
        /// off (ConnFilter above drops those). Only used as the fallback for "does this server measure bars" when the server's
        /// /players doesn't say. Policy only, never player data.</summary>
        [JsonPropertyName("connFilterListed")] public ConnFilter? ConnFilterListed { get; set; }
        /// <summary>[2026-11-20 region] Fixed region tag or "" (docs/REGIONS.md).</summary>
        [JsonPropertyName("regionCode")] public string RegionCode { get; set; } = "";
        [JsonPropertyName("lastSeen")] public DateTime? LastSeen { get; set; }
        /// <summary>[F2] Descriptor sequence; 0 until servers publish descriptors.</summary>
        [JsonPropertyName("seq")] public long Seq { get; set; }
        /// <summary>[F1] Other ids the same server has on other masters.</summary>
        [JsonPropertyName("aliases")] public List<string> Aliases { get; set; } = new();
        /// <summary>[F1] How many masters list this server.</summary>
        [JsonPropertyName("sources")] public int Sources { get; set; } = 1;
        /// <summary>[2026-11-20 card sign-in] The server's relay hub (host, port, key fingerprint, card sign-in), or null.</summary>
        [JsonPropertyName("hub")] public HubRow? Hub { get; set; }
        /// <summary>[2026-12-08 cross-match links] Which listed servers this one cross-matches with. Null = the master doesn't say
        /// (older master or server): the Client shows nothing, never "own players only".</summary>
        [JsonPropertyName("crossMatch")] public CrossMatchRow? CrossMatch { get; set; }
    }

    /// <summary>[2026-12-08 cross-match links] The master's link info for one server: <c>Group</c> and <c>With</c> are ids from that
    /// master's own list. After a fetch they are also resolved to match-address keys (<c>GroupKey</c>, <c>WithKeys</c>), the same
    /// for every master, so merged lists and the player's saved rows line up.</summary>
    public sealed class CrossMatchRow
    {
        [JsonPropertyName("group")] public string Group { get; set; } = "";
        [JsonPropertyName("with")] public List<string> With { get; set; } = new();
        [JsonPropertyName("groupKey")] public string GroupKey { get; set; } = "";
        [JsonPropertyName("withKeys")] public List<string> WithKeys { get; set; } = new();

        public const int MaxWith = 32;

        public static CrossMatchRow? Clean(CrossMatchRow? c) => c is null ? null : new CrossMatchRow
        {
            Group = ClientMasterList.Clean(c.Group, 40),
            With = (c.With ?? new()).Select(x => ClientMasterList.Clean(x, 40)).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).Take(MaxWith).ToList(),
            GroupKey = ClientMasterList.Clean(c.GroupKey, 260),
            WithKeys = (c.WithKeys ?? new()).Select(x => ClientMasterList.Clean(x, 260)).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxWith).ToList(),
        };
    }

    /// <summary>[2026-12-08 cross-match links] Turns each row's master-local ids into match-address keys. Run on one master's rows
    /// right after they are cleaned (before lists are merged). A link to a server the list doesn't show is dropped.</summary>
    public static void ResolveLinks(List<Row> rows)
    {
        var keyOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in rows) if (r.Id.Length > 0 && MergeKey(r).Length > 0) keyOf[r.Id] = MergeKey(r);
        foreach (var r in rows)
        {
            if (r.CrossMatch is not { } c) continue;
            var own = MergeKey(r);
            c.WithKeys = c.With.Select(id => keyOf.GetValueOrDefault(id)).Where(k => k is { Length: > 0 } && !string.Equals(k, own, StringComparison.OrdinalIgnoreCase))
                .Select(k => k!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            c.GroupKey = c.Group.Length == 0 ? ""
                : keyOf.GetValueOrDefault(c.Group) ?? c.WithKeys.Append(own).Min(StringComparer.OrdinalIgnoreCase)!;
        }
    }

    /// <summary>[2026-11-20 card sign-in] A listed server's relay hub. Never a token: card sign-in gets passes from the server itself.</summary>
    public sealed class HubRow
    {
        [JsonPropertyName("host")] public string Host { get; set; } = "";
        [JsonPropertyName("port")] public int Port { get; set; } = 48100;
        [JsonPropertyName("cardSignin")] public bool CardSignin { get; set; }
        [JsonPropertyName("hubKey")] public string? HubKey { get; set; }

        public static HubRow? Clean(HubRow? h)
        {
            if (h is null || h.Port is < 1 or > 65535) return null;
            var host = (h.Host ?? "").Trim();
            if (host.Length is 0 or > 253 || Exvs2.CardServer.Local.Lm.LmSettings.HubHostProblem(host) is not null || host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || !Exvs2.CardServer.Core.Matchmaking.PublicAddress.IsPublicHost(host)) return null;   // [2026-11-27] no LAN / loopback hubs from a list
            var key = Exvs2.CardServer.Local.Lm.LmSettings.CardSigninKey(h.HubKey) ? h.HubKey : null;
            return new HubRow { Host = host, Port = h.Port, HubKey = key, CardSignin = h.CardSignin && key is not null };
        }
    }

    /// <summary>[F1] One master's outcome on the last fetch (shown on the page).</summary>
    public sealed record MasterStatus(string Url, bool Ok, string Message, int Count);

    private sealed class CacheFile
    {
        [JsonPropertyName("savedAt")] public DateTime SavedAt { get; set; }
        [JsonPropertyName("masters")] public List<string> Masters { get; set; } = new();
        [JsonPropertyName("servers")] public List<Row> Servers { get; set; } = new();
    }

    private sealed class Reply
    {
        [JsonPropertyName("service")] public string? Service { get; set; }
        [JsonPropertyName("servers")] public List<Row>? Servers { get; set; }
    }

    /// <param name="Stale">[F1] Every master failed; <paramref name="Rows"/> come from the cache saved at <paramref name="FetchedAt"/>.</param>
    public sealed record Result(bool Ok, string Message, List<Row> Rows, DateTime? FetchedAt, bool Stale = false, IReadOnlyList<MasterStatus>? Masters = null);

    private readonly string _file, _cacheFile;
    private readonly HttpClient _http;
    private readonly object _gate = new();
    private (string Key, DateTime At, Result R)? _cache;

    public ClientMasterList(string dataDir, HttpMessageHandler? handler = null)
    {
        _file = Path.Combine(dataDir, "master_list.json");
        _cacheFile = Path.Combine(dataDir, "masterlist.cache.json");
        // [2026-11-20] older builds backed the cache up on every refresh (up to 20 .bak-web- files): keep only the newest
        AtomicSettings.PruneBackups(dataDir, "masterlist.cache.json", keep: 1);
        // [2026-12-08, from #15] a public master the player added is read through the guarded transport (connect only to a checked
        // public IP, no proxy); a master on this PC or the LAN keeps the normal transport
        _http = new HttpClient(handler ?? new PublicReadRouter(new SocketsHttpHandler { AllowAutoRedirect = false })) { Timeout = TimeSpan.FromSeconds(6) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("exvs2-client/1");
    }

    /// <summary>The first master ("" = off). Kept for older callers.</summary>
    public string Url => Masters.FirstOrDefault() ?? "";

    /// <summary>[F1] All masters, in order. An old file with only "url" reads as one master.</summary>
    public IReadOnlyList<string> Masters
    {
        get
        {
            try
            {
                if (!File.Exists(_file)) return Array.Empty<string>();
                var st = JsonSerializer.Deserialize<Stored>(File.ReadAllText(_file));
                var raw = st?.Masters is { Count: > 0 } m ? m : new List<string> { st?.Url ?? "" };
                return Dedupe(raw.Select(Normalize));
            }
            catch (Exception ex) when (ex is IOException or JsonException) { return Array.Empty<string>(); }
        }
    }

    private static List<string> Dedupe(IEnumerable<string?> urls) =>
        urls.Where(u => !string.IsNullOrEmpty(u)).Select(u => u!).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxMasters).ToList();

    /// <summary>"https://master.example.net" (a trailing /api/v1/servers is dropped). Null + 400 when not http(s).</summary>
    public static string? Normalize(string? raw)
    {
        var s = (raw ?? "").Trim().TrimEnd('/');
        if (s.Length == 0) return "";
        if (s.EndsWith("/api/v1/servers", StringComparison.OrdinalIgnoreCase)) s = s[..^"/api/v1/servers".Length];
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s;
        if (s.Length > 200 || !Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.UserInfo.Length > 0 || u.Query.Length > 0) return null;
        return u.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    internal void InvalidateForTests() { lock (_gate) _cache = null; }

    public void SetUrl(string? raw) => SetMasters(new[] { raw });

    /// <summary>[F1] Saves the list (empty = off). Any bad address = 400 and nothing saved.</summary>
    public void SetMasters(IEnumerable<string?> raw)
    {
        var list = new List<string>();
        foreach (var r in raw)
        {
            if (string.IsNullOrWhiteSpace(r)) continue;
            list.Add(Normalize(r) ?? throw new ApiException(400, "master_url", "Use an http(s) master server address, e.g. https://master.example.net."));
        }
        var masters = Dedupe(list);
        if (list.Distinct(StringComparer.OrdinalIgnoreCase).Count() > MaxMasters)
            throw new ApiException(400, "master_url", $"At most {MaxMasters} master servers.");
        AtomicSettings.Write(_file, JsonSerializer.Serialize(new Stored { Url = masters.FirstOrDefault() ?? "", Masters = masters }));
        lock (_gate) _cache = null;
    }

    /// <summary>[F1] "a, b" or one per line.</summary>
    public static IEnumerable<string> SplitList(string? text) =>
        (text ?? "").Split(new[] { '\n', '\r', ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static string Clean(string? s, int max)
    {
        var t = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length > max ? t[..max] : t;
    }

    public async Task<Result> FetchAsync(CancellationToken ct)
    {
        var masters = Masters;
        if (masters.Count == 0) return new(true, "", new(), null);
        var key = string.Join("\n", masters);
        lock (_gate)
            if (_cache is { } c && c.Key == key && (DateTime.UtcNow - c.At).TotalSeconds < CacheSeconds) return c.R;
        var results = await Task.WhenAll(masters.Select(m => FetchOne(m, ct)));
        var statuses = masters.Select((m, i) => new MasterStatus(m, results[i].Ok, results[i].Message, results[i].Rows.Count)).ToList();
        Result r;
        var good = results.Where(x => x.Ok).ToList();
        if (good.Count > 0)
        {
            var rows = Merge(good.Select(g => g.Rows));
            var now = DateTime.UtcNow;
            var msg = good.Count == masters.Count ? "" : $"{masters.Count - good.Count} of {masters.Count} master servers didn't answer; showing the others.";
            r = new(true, msg, rows, now, false, statuses);
            SaveCache(masters, rows, now);
        }
        else if (LoadCache(masters) is { } cached)
        {
            var mins = Math.Max(0, (int)(DateTime.UtcNow - cached.SavedAt).TotalMinutes);
            var msg = (masters.Count == 1 ? results[0].Message + " " : "No master server is answering. ")
                + $"Showing the list from {(mins == 0 ? "less than a minute" : mins == 1 ? "1 min" : mins + " min")} ago.";
            r = new(false, msg, cached.Servers, cached.SavedAt, true, statuses);
        }
        else r = new(false, masters.Count == 1 ? results[0].Message : "No master server is answering.", new(), null, false, statuses);
        lock (_gate) _cache = (key, DateTime.UtcNow, r);
        return r;
    }

    /// <summary>[F1] Match address key: phase-1 server ids are per master, the address is the same everywhere.</summary>
    public static string MergeKey(Row r) => ServerBook.Key(r.MatchUrl);

    /// <summary>[F1] One row per server: highest seq, then newest lastSeen, then the first master's copy. Ids seen on
    /// other masters become aliases; sources = how many masters list it. Totals are never added up.</summary>
    public static List<Row> Merge(IEnumerable<List<Row>> perMaster)
    {
        var best = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
        var ids = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var count = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        foreach (var rows in perMaster)
        {
            var seenHere = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in rows)
            {
                var k = MergeKey(row);
                if (k.Length == 0) continue;
                if (!ids.TryGetValue(k, out var l)) { ids[k] = l = new(); order.Add(k); }
                if (row.Id.Length > 0 && !l.Contains(row.Id)) l.Add(row.Id);
                l.AddRange(row.Aliases.Where(a => a.Length > 0 && !l.Contains(a)));
                if (seenHere.Add(k)) count[k] = count.GetValueOrDefault(k) + 1;
                if (!best.TryGetValue(k, out var cur) || Newer(row, cur)) best[k] = row;
            }
        }
        return order.Take(MaxRows).Select(k =>
        {
            var b = best[k];
            var copy = JsonSerializer.Deserialize<Row>(JsonSerializer.Serialize(b))!;
            copy.Aliases = ids[k].Where(x => x != b.Id).Take(8).ToList();
            copy.Sources = count[k];
            return copy;
        }).ToList();
    }

    private static bool Newer(Row a, Row b) =>
        a.Seq != b.Seq ? a.Seq > b.Seq : (a.LastSeen ?? DateTime.MinValue) > (b.LastSeen ?? DateTime.MinValue);

    private void SaveCache(IReadOnlyList<string> masters, List<Row> rows, DateTime at)
    {
        try { AtomicSettings.Write(_cacheFile, JsonSerializer.Serialize(new CacheFile { SavedAt = at, Masters = masters.ToList(), Servers = rows }), backup: false); }   // a cache: no .bak-web- copies
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>[2026-12-08 cross-match links] The last good merged list when it is recent (never fetches, never a stale cache), else
    /// null. Link info goes out of date fast, so an old list shows no links rather than wrong ones.</summary>
    public IReadOnlyList<Row>? RecentRows(TimeSpan maxAge)
    {
        lock (_gate)
            if (_cache is { } c && c.R.Ok && !c.R.Stale && DateTime.UtcNow - c.At <= maxAge) return c.R.Rows;
        var masters = Masters;
        if (masters.Count == 0) return null;
        return LoadCache(masters) is { } f && DateTime.UtcNow - f.SavedAt <= maxAge ? f.Servers : null;
    }

    /// <summary>The name a master list last advertised for this matchmaking address, or null. Never fetches.</summary>
    public string? AdvertisedName(string? matchUrl)
    {
        if (string.IsNullOrWhiteSpace(matchUrl)) return null;
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ServerBook.Key(matchUrl) };
        if (ClientRuntime.NormalizeMatchUrl(matchUrl) is { } n) keys.Add(ServerBook.Key(n));
        bool Hit(Row r) => keys.Contains(ServerBook.Key(r.MatchUrl)) || (r.HttpsUrl is { Length: > 0 } h && keys.Contains(ServerBook.Key(h)));
        lock (_gate)
        {
            if (_cache is { } c)
            {
                var name = c.R.Rows.FirstOrDefault(Hit)?.Name;
                if (!string.IsNullOrWhiteSpace(name)) return name.Trim();
            }
        }
        try
        {
            if (!File.Exists(_cacheFile) || new FileInfo(_cacheFile).Length > 4 * MaxBytes) return null;
            var file = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(_cacheFile));
            var name = file?.Servers.FirstOrDefault(Hit)?.Name;
            return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The last good list, if it came from at least one of these masters.</summary>
    private CacheFile? LoadCache(IReadOnlyList<string> masters)
    {
        try
        {
            if (!File.Exists(_cacheFile) || new FileInfo(_cacheFile).Length > 4 * MaxBytes) return null;
            var c = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(_cacheFile));
            if (c is null || !c.Masters.Any(m => masters.Contains(m, StringComparer.OrdinalIgnoreCase))) return null;
            c.Servers = c.Servers.Take(MaxRows).Select(Sanitize).Where(x => x.MatchUrl.Length > 0 && x.Name.Length > 0).ToList();
            return c;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>[2026-12-10 bars] The connFilter object as listed, also when the filter is off; null when the master sent none.</summary>
    private static ConnFilter? ListedConn(ConnFilter? c) => c is null ? null : new ConnFilter
    {
        Enabled = c.Enabled, VerifiedWired = c.VerifiedWired, WidenAfterSeconds = Math.Clamp(c.WidenAfterSeconds, 0, 3600), Bars = c.Bars,
        AllowNeverWiden = c.AllowNeverWiden, MaxPairRttMs = Math.Clamp(c.MaxPairRttMs, 0, 1000),
    };

    /// <summary>[2026-12-10 bars] Looks a server up in the master list the Client last saw (cached, never fetches).
    /// Found = false: no master, no cached list, or the server isn't listed. Conn: its connFilter as listed (null = none sent).</summary>
    public (bool Found, ConnFilter? Conn) ListedConnFilter(string? matchUrl)
    {
        if (string.IsNullOrWhiteSpace(matchUrl)) return (false, null);
        var rows = RecentRows(TimeSpan.FromDays(7));
        if (rows is null) return (false, null);
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ServerBook.Key(matchUrl) };
        if (ClientRuntime.NormalizeMatchUrl(matchUrl) is { } n) keys.Add(ServerBook.Key(n));
        var hit = rows.FirstOrDefault(r => keys.Contains(ServerBook.Key(r.MatchUrl)) || (r.HttpsUrl is { Length: > 0 } h && keys.Contains(ServerBook.Key(h))));
        return hit is null ? (false, null) : (true, hit.ConnFilterListed ?? hit.ConnFilter);
    }

    private static Row Sanitize(Row x) => new()
    {
        Id = Clean(x.Id, 40), Name = Clean(x.Name, 40), Region = Clean(x.Region, 24), Description = Clean(x.Description, 160),
        MatchUrl = Exvs2.CardServer.Core.Matchmaking.PublicAddress.PublicUrlOrNull(ClientRuntime.PreferAdvertisedHttps(Clean(x.MatchUrl, 220), Clean(x.HttpsUrl ?? "", 220))) ?? "",   // [2026-11-27] listed servers must be public; prefer an advertised https:// URL
        HttpsUrl = Exvs2.CardServer.Core.Matchmaking.PublicAddress.PublicUrlOrNull(ClientRuntime.NormalizeMatchUrl(Clean(x.HttpsUrl ?? "", 220))) is { } hu && hu.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? hu : null,
        Version = Clean(x.Version, 48), GameVersion = Clean(x.GameVersion, 48),
        Online = Math.Max(0, x.Online), Searching = Math.Max(0, x.Searching), InMatch = Math.Max(0, x.InMatch), Verified = x.Verified,
        Lms = (x.Lms ?? new()).Take(32).Select(l => new Lm { Id = Clean(l.Id, 32), Name = Clean(l.Name, 40), MaxCabs = Math.Clamp(l.MaxCabs, 0, 16) }).ToList(),
        ConnFilter = ConnFilter.Clean(x.ConnFilter),
        ConnFilterListed = ListedConn(x.ConnFilterListed ?? x.ConnFilter),
        RegionCode = Exvs2.CardServer.Local.Parity.RegionCodes.Clean(x.RegionCode),
        LastSeen = x.LastSeen, Seq = Math.Max(0, x.Seq),
        Aliases = (x.Aliases ?? new()).Take(8).Select(a => Clean(a, 40)).Where(a => a.Length > 0).ToList(),
        Sources = Math.Clamp(x.Sources, 1, MaxMasters),
        Hub = HubRow.Clean(x.Hub),
        CrossMatch = CrossMatchRow.Clean(x.CrossMatch),
    };

    private async Task<Result> FetchOne(string url, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(PerMasterTimeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, url + "/api/v1/servers")
                .AsPublicRead(PublicReadHttp.IsPublicTarget(url));
            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!res.IsSuccessStatusCode) return new(false, $"The master server answered {(int)res.StatusCode}.", new(), null);
            await using var stream = await res.Content.ReadAsStreamAsync(cts.Token);
            using var ms = new MemoryStream();
            var buf = new byte[16384];
            int n;
            while ((n = await stream.ReadAsync(buf, cts.Token)) > 0) { ms.Write(buf, 0, n); if (ms.Length > MaxBytes) throw new InvalidDataException("too large"); }
            var reply = JsonSerializer.Deserialize<Reply>(ms.ToArray());
            if (reply?.Service != "exvs2-master" || reply.Servers is null) return new(false, "That address is not an EXVS2 master server.", new(), null);
            var rows = reply.Servers.Take(MaxRows).Select(x => { var r = Sanitize(x); r.Sources = 1; r.Aliases = new(); return r; })
                .Where(x => x.MatchUrl.Length > 0 && x.Name.Length > 0).ToList();
            ResolveLinks(rows);   // [2026-12-08 cross-match links] ids are this master's own: turn them into addresses before lists merge
            return new(true, "", rows, DateTime.UtcNow);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(false, "The master server didn't answer in time.", new(), null); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException or IOException) { return new(false, "Can't read the master server's list.", new(), null); }
    }

    public static void Map(WebApplication app, ClientRuntime rt, ClientMasterList list, Action<HttpContext> op, Action<HttpContext> write, Func<HttpContext, Task<Dictionary<string, string>>> body, MasterAutoList? autoList = null)
    {
        // [2026-11-20] servers.html loads this script; without the route the Master list section never drew (404).
        app.MapGet("/masterlist.js", () => ClientWeb.Static(ClientWeb.Asset("masterlist.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/api/op/servers/master", async (HttpContext h) =>
        {
            op(h);
            var r = await list.FetchAsync(h.RequestAborted);
            // [2026-12-08] the list just refreshed: list any new servers on the Servers tab too (no-op with no master)
            if (autoList is not null) { try { await autoList.RunAsync(h.RequestAborted); } catch (OperationCanceledException) { } }
            var mine = rt.Servers.List().Select(e => ServerBook.Key(e.MatchUrl)).ToHashSet();
            // [2026-12-12 server picker] what each row needs for a "Use this server" button: the saved row's id, and whether it is in use, next, or locked behind an invite
            var savedBy = new Dictionary<string, ServerBook.Entry>();
            foreach (var e in rt.Servers.List()) savedBy.TryAdd(ServerBook.Key(e.MatchUrl), e);
            var activeUrl = rt.Config.Config.Matchmaking.MatchUrl;
            var pendingUrl = rt.PendingMatchSwitch is null ? null : rt.SelectedMatchUrl();
            return Results.Json(new
            {
                url = list.Url, masters = list.Masters, ok = r.Ok, message = r.Message, fetchedAt = r.FetchedAt, stale = r.Stale,
                masterStatus = (r.Masters ?? Array.Empty<MasterStatus>()).Select(m => new { m.Url, m.Ok, m.Message, m.Count }),
                servers = r.Rows.Select(x => new
                {
                    x.Id, x.Name, x.Region, x.Description, x.MatchUrl, x.Version, x.GameVersion, x.Online, x.Searching, x.InMatch, x.Verified, x.Lms, x.ConnFilter,
                    x.RegionCode, x.LastSeen, x.Aliases, x.Sources, x.Hub,
                    // [2026-11-20 card sign-in] where this server signs hub passes: its own address (matchUrl without /match)
                    passUrl = x.Hub?.CardSignin == true ? Exvs2.CardServer.Local.Lm.LmSettings.NormalizePassUrl(x.MatchUrl) : null,
                    inMyList = mine.Contains(ServerBook.Key(x.MatchUrl)),
                    savedId = savedBy.TryGetValue(ServerBook.Key(x.MatchUrl), out var sv) ? sv.Id : null,
                    active = activeUrl.Length > 0 && ServerBook.Key(x.MatchUrl) == ServerBook.Key(activeUrl),
                    pending = pendingUrl is { Length: > 0 } && ServerBook.Key(x.MatchUrl) == ServerBook.Key(pendingUrl),
                    locked = sv is not null && rt.TagKeys.AccessBlocked(sv.Id),
                }),
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        });
        app.MapPost("/api/op/servers/master", async (HttpContext h) =>
        {
            op(h); write(h);
            var b = await body(h);
            // [F1] "masters" = one per line (or comma separated); the older "url" field still sets a single master
            var raw = b.TryGetValue("masters", out var many) ? SplitList(many) : (IEnumerable<string?>)new[] { b.GetValueOrDefault("url") };
            list.SetMasters(await rt.PreferMasterUrlsOnAddAsync(raw, h.RequestAborted));
            rt.Log.Info("client", list.Url.Length == 0 ? "Master list turned off." : $"Master list: {list.Masters.Count} master server(s) saved.");
            return Results.Json(new { ok = true, url = list.Url, masters = list.Masters });
        });
        // [2026-11-23] Setup / Servers: add every listed server to the browser (idempotent). Optional activate
        // makes a pick the live matchmaking server when none is set.
        app.MapPost("/api/op/servers/master/import", async (HttpContext h) =>
        {
            op(h); write(h);
            var b = await body(h);
            var fetched = await list.FetchAsync(h.RequestAborted);
            if (list.Masters.Count == 0)
                return Results.Json(EmptyImport(false, "No master server saved: type the matchmaking address below instead."));
            if (!fetched.Ok && !fetched.Stale)
                return Results.Json(EmptyImport(false, string.IsNullOrWhiteSpace(fetched.Message) ? "The master server didn't answer." : fetched.Message));
            var hasCard = false;
            try { hasCard = (rt.Server?.Context.Cards.CardCount() ?? 0) > 0; } catch { }
            var prefer = (b.GetValueOrDefault("preferRegion") ?? "").Trim();
            var wantActivate = string.Equals(b.GetValueOrDefault("activate"), "true", StringComparison.OrdinalIgnoreCase);
            var cur = rt.SelectedMatchUrl();
            var r = MasterListImport.Run(rt.Servers, fetched.Rows, hasCard, cur, prefer, wantActivate ? id => { rt.UseServer(id); return true; } : null);
            try { rt.DedupSavedServers(); } catch { }
            // HTTPS is automatic: a listed server that answers on HTTPS is saved on HTTPS right away, not at the next start
            try { await rt.RefreshAutoHttpsAsync(h.RequestAborted); } catch (Exception ex) when (ex is ApiException or IOException or OperationCanceledException) { }
            return Results.Json(new
            {
                ok = true,
                message = fetched.Message,
                stale = fetched.Stale,
                hasCard = r.HasCard,
                added = r.Added, already = r.Already, failed = r.Failed,
                picked = r.Picked, pick = r.Pick, pickRegion = r.PickRegion, activated = r.Activated,
                hub = r.Hub,
            }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        });
    }

    private static object EmptyImport(bool ok, string message) => new
    {
        ok, message, stale = false, hasCard = false,
        added = Array.Empty<object>(), already = Array.Empty<object>(), failed = Array.Empty<object>(),
        picked = (object?)null, pick = (string?)null, pickRegion = (string?)null, activated = false,
        hub = (object?)null,
    };
}
