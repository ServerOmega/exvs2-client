using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core.Config;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// [2026-12-08 ranks-badges] A card's place on the matchmaker's class solo / class team boards, for the top-class point
/// rank in the card reply (PreLoadCard top_point_rank_solo / top_point_rank_team).
/// POST {tagUrl}/leaderboard/position { "key": board key } with X-Tag-Secret, the same base and header as the leaderboard
/// snapshot. The matchmaker answers with the number its board page shows for that card (0 = not on the ranked board).
/// No matchmaker, no secret, a matchmaker without this call (404), a timeout or any error = no position; never throws.
/// Answers are kept briefly so a card read never waits on the network twice in a row.
/// </summary>
public sealed class BoardPositions
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(30);
    private const int MaxCached = 2000;

    private readonly HttpMessageHandler? _handler;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Entry> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task<Position?>> _inflight = new(StringComparer.Ordinal);

    public BoardPositions(HttpMessageHandler? handler = null)
    {
        _handler = handler;
        _http = MmHttp.Client(handler ?? PilotProofSigner.Wrap(MmHttp.Signed(MmHttp.Handler())), Timeout);
    }

    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    /// <summary>Internal log line (no keys, no addresses).</summary>
    public Action<string>? Log { get; set; }

    /// <summary>Rank 0 = no position.</summary>
    public readonly record struct Side(uint Rank, uint Ranked);
    public sealed record Position(Side Solo, Side Team);

    private sealed record Entry(Position? Value, DateTimeOffset Until);

    /// <summary>The cached position when fresh; otherwise asks the matchmaker (bounded by <see cref="Timeout"/>).
    /// Null = no answer (not configured, failed, or a failure cached for a short while).</summary>
    public async Task<Position?> Get(MatchmakingConfig mm, string? secret, string? boardKey, CancellationToken ct = default)
    {
        var tag = mm.EffectiveTagUrl();
        if (string.IsNullOrWhiteSpace(tag) || string.IsNullOrWhiteSpace(secret) || string.IsNullOrWhiteSpace(boardKey)) return null;
        var ck = tag.TrimEnd('/') + "|" + boardKey;
        var now = Now();
        if (_cache.TryGetValue(ck, out var e) && e.Until > now) return e.Value;
        var task = _inflight.GetOrAdd(ck, _ => Fetch(tag.TrimEnd('/'), secret.Trim(), boardKey, ck));
        try { return await task.WaitAsync(Timeout + TimeSpan.FromMilliseconds(250), ct); }
        catch (Exception) { return null; }
    }

    private async Task<Position?> Fetch(string tag, string secret, string boardKey, string ck)
    {
        Position? got = null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, tag + "/leaderboard/position")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { key = boardKey }), Encoding.UTF8, "application/json"),
            };
            req.Headers.TryAddWithoutValidation("X-Tag-Secret", secret);
            using var cts = new CancellationTokenSource(Timeout);
            using var resp = await _http.SendAsync(req, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                await using var s = await resp.Content.ReadAsStreamAsync(cts.Token);
                using var doc = await JsonDocument.ParseAsync(s, cancellationToken: cts.Token);
                got = new Position(Read(doc.RootElement, "solo"), Read(doc.RootElement, "team"));
            }
        }
        catch (Exception ex)
        {
            try { Log?.Invoke("leaderboard position not read: " + ex.GetType().Name); } catch { }
        }
        finally
        {
            if (_cache.Count >= MaxCached) _cache.Clear();
            _cache[ck] = new Entry(got, Now() + (got is null ? RetryAfterFailure : FreshFor));
            _inflight.TryRemove(ck, out _);
        }
        return got;
    }

    private static Side Read(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var s) || s.ValueKind != JsonValueKind.Object) return default;
        uint U(string n) => s.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetUInt32(out var u) ? u : 0;
        return new Side(U("rank"), U("ranked"));
    }
}
