using System.Security.Cryptography;
using System.Text;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Net;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>Public discovery never writes the saved book, acquires keys or selects a matchmaker.</summary>
public sealed class ClientServerCatalog
{
    public const int MaxDiscovered = 50, RefreshSeconds = 15, Concurrency = 4;
    public sealed record Entry(ServerBook.Entry Server, bool Saved, string[] Sources, bool Stale)
    {
        public string Id => Server.Id;
        public string Label => Server.Label;
        public string MatchUrl => Server.MatchUrl;
        public string? Region => Server.Region;
        public string HttpsMode => Server.HttpsMode;
    }
    public sealed record Sample(MatchmakerStatus Status, RemotePlayers Players);
    public sealed record View(IReadOnlyList<Entry> Entries, IReadOnlyDictionary<string, Sample> Samples, string Message);
    private readonly ServerBook _book;
    public ClientMasterList Masters { get; }
    private readonly PlayerListClient _savedPlayers, _publicPlayers;
    private readonly MatchmakerProbe _savedProbe, _publicProbe;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (string Key, DateTime At, View View)? _cache;
    private int _offset;

    public ClientServerCatalog(ServerBook book, ClientMasterList masters,
        HttpMessageHandler? publicHandler = null, HttpMessageHandler? savedHandler = null)
    {
        _book = book; Masters = masters;
        _savedPlayers = new PlayerListClient(MmHttp.PublicRead(savedHandler ?? new SocketsHttpHandler
            { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }, 256 * 1024));
        _publicPlayers = new PlayerListClient(MmHttp.PublicRead(publicHandler ?? PublicDiscoveryHttp.Handler(), 256 * 1024));
        _publicProbe = new MatchmakerProbe(MmHttp.PublicRead(publicHandler ?? PublicDiscoveryHttp.Handler(), 64 * 1024)) { RecordAdvertisedStun = false };
        _savedProbe = new MatchmakerProbe(MmHttp.PublicRead(savedHandler ?? new SocketsHttpHandler
            { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }, 64 * 1024)) { RecordAdvertisedStun = false };
    }

    public static string DiscoveredId(string url) =>
        "discovered-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ServerBook.Key(url))))[..24].ToLowerInvariant();

    public async Task<(List<Entry> Entries, string Message)> ListAsync(CancellationToken ct)
    {
        var result = await Masters.FetchAsync(ct);
        var saved = _book.List();
        var found = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in saved)
            found.TryAdd(ServerBook.Key(e.MatchUrl), new(e, true, Array.Empty<string>(), false));
        foreach (var r in result.Rows.Take(MaxDiscovered))
        {
            if (!PublicDiscoveryHttp.AllowedUrl(r.MatchUrl, allowHttp: true)) continue;
            var key = ServerBook.Key(r.MatchUrl);
            var sources = r.MasterSources.ToArray();
            if (found.TryGetValue(key, out var existing))
                found[key] = existing with { Sources = sources, Stale = result.Stale };
            else found[key] = new(new ServerBook.Entry
            {
                Id = DiscoveredId(r.MatchUrl), Label = r.Name, Region = r.Region, MatchUrl = r.MatchUrl,
                HttpsMode = HttpsFirst.TypedHttps(r.MatchUrl) ? HttpsFirst.ModeHttps : HttpsFirst.ModeAuto,
            }, false, sources, result.Stale);
        }
        var message = result.Message;
        if (result.Rows.Count > MaxDiscovered) message += $" Showing the first {MaxDiscovered} discovered servers.";
        return (found.Values.ToList(), message.Trim());
    }

    public async Task<Entry> ResolveAsync(string id, CancellationToken ct)
    {
        var (entries, _) = await ListAsync(ct);
        return entries.FirstOrDefault(e => e.Id == id || DiscoveredId(e.MatchUrl) == id)
            ?? throw new ApiException(404, "server", "This server is no longer listed. Refresh the browser.");
    }

    public async Task<ServerBook.Entry> SaveAsync(string id, CancellationToken ct)
    {
        var entry = await ResolveAsync(id, ct);
        if (entry.Saved) return entry.Server;
        if (!PublicDiscoveryHttp.AllowedUrl(entry.MatchUrl))
            throw new ApiException(409, "discovery_https", "This discovered server has no public HTTPS address. Add it manually to configure plain HTTP explicitly.");
        // Do not trust a catalog's arbitrary server ID to overwrite another saved service.
        return _book.Ensure(entry.MatchUrl, entry.Label, entry.Region, out _);
    }

    public IReadOnlyDictionary<string, string> Aliases(IEnumerable<Entry> entries)
    {
        var aliases = new Dictionary<string, string>(_book.IdAliases());
        foreach (var e in entries.Where(e => e.Saved)) aliases[DiscoveredId(e.MatchUrl)] = e.Id;
        return aliases;
    }

    public async Task<View> ReadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var (entries, message) = await ListAsync(ct);
            var key = System.Text.Json.JsonSerializer.Serialize(entries) + message;
            if (_cache is { } cache && cache.Key == key && DateTime.UtcNow - cache.At < TimeSpan.FromSeconds(RefreshSeconds))
                return cache.View;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var slots = new SemaphoreSlim(Concurrency);
            var ordered = entries.Skip(_offset % Math.Max(1, entries.Count)).Concat(entries.Take(_offset % Math.Max(1, entries.Count))).ToArray();
            var samples = await Task.WhenAll(ordered.Select(async entry =>
            {
                var entered = false;
                try
                {
                    await slots.WaitAsync(timeout.Token); entered = true;
                    if (!entry.Saved && !PublicDiscoveryHttp.AllowedUrl(entry.MatchUrl))
                        return (entry.Id, Unavailable("Public discovery reads require HTTPS. Add this server manually to configure plain HTTP explicitly."));
                    var probe = entry.Saved ? _savedProbe : _publicProbe;
                    var players = entry.Saved ? _savedPlayers : _publicPlayers;
                    var statusTask = probe.CheckAsync(entry.MatchUrl, timeout.Token);
                    var playersTask = players.FetchAsync(entry.MatchUrl, timeout.Token);
                    await Task.WhenAll(statusTask, playersTask);
                    var status = await statusTask;
                    if (status.State == MatchState.Online && status.Version is null && status.Online is null && status.Searching is null && status.InMatch is null)
                        status = new(MatchState.NotSet, "This server didn't return compatible public status details.", null, null, status.CheckedAt);
                    return (entry.Id, new Sample(status, await playersTask));
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { return (entry.Id, Unavailable("Public list refresh reached its time limit; it retries automatically.")); }
                finally { if (entered) slots.Release(); }
            }));
            ct.ThrowIfCancellationRequested();
            _offset += Concurrency;
            var view = new View(entries, samples.ToDictionary(s => s.Id, s => s.Item2), message);
            _cache = (key, DateTime.UtcNow, view);
            return view;
        }
        finally { _gate.Release(); }
    }

    private static Sample Unavailable(string message) => new(
        new(MatchState.NotSet, message, null, null, DateTimeOffset.UtcNow),
        new("unavailable", message, Array.Empty<PlayerRow>()));
}
