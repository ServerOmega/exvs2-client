using System.Text.Json;
using Exvs2.CardServer.Core.Security.Secrets;

namespace Exvs2.CardServer.Web;

internal enum ResearchSendStatus { Accepted, Retry, Refused, Unsupported }
internal sealed record ResearchSendResult(ResearchSendStatus Status, TimeSpan? RetryAfter = null);

internal sealed class ResearchOutbox : IAsyncDisposable
{
    internal const int MaxItems = 256;
    internal static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    internal sealed record Item(string ObservationKey, string ReportId, long CardId, string PreferenceEpoch,
        string Destination, string Capability, string Body, long At)
    {
        public int Tries { get; set; }
        public long Next { get; set; }
        public long ExpiresAt { get; init; }
    }

    private sealed class State
    {
        public List<Item> Items { get; set; } = new();
        public Dictionary<string, long> Done { get; set; } = new();
    }

    private readonly string _path;
    private readonly Func<long, string, bool> _allowed;
    private readonly Func<Item, CancellationToken, Task<ResearchSendResult>> _send;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private CancellationTokenSource _requests = new();
    private State _state;
    private Task? _loop;
    internal Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;
    internal int Pending { get { lock (_gate) return _state.Items.Count; } }

    internal ResearchOutbox(string dataDir, Func<long, string, bool> allowed,
        Func<Item, CancellationToken, Task<ResearchSendResult>> send, Action<string> log)
    {
        _path = Path.Combine(dataDir, "research-outbox.json");
        _allowed = allowed; _send = send; _log = log;
        try
        {
            if (File.Exists(_path) && new FileInfo(_path).Length > 8 * 1024 * 1024) throw new JsonException();
            _state = File.Exists(_path)
                ? JsonSerializer.Deserialize<State>(File.ReadAllText(_path)) ?? throw new JsonException()
                : new();
            if (_state.Items is null || _state.Done is null || _state.Items.Count > MaxItems ||
                _state.Items.Any(i => i is null || !Valid(i)))
                throw new JsonException();
            if (Prune()) Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _state = new();
            _log("Research outbox could not be read; no stored reports will be sent.");
        }
    }

    internal bool Enqueue(Item item)
    {
        lock (_gate)
        {
            if (!_allowed(item.CardId, item.PreferenceEpoch)) return false;
            if (!Valid(item)) throw new ArgumentException("Research summary has invalid bounded metadata.", nameof(item));
            Prune();
            if (_state.Done.ContainsKey(item.ObservationKey) || _state.Items.Any(x => x.ObservationKey == item.ObservationKey)) return false;
            if (_state.Items.Count >= MaxItems)
            {
                _log("Research outbox is full; the new summary was not queued.");
                return false;
            }
            _state.Items.Add(item);
            try { Save(); }
            catch { _state.Items.Remove(item); throw; }
            return true;
        }
    }

    internal void Start() => _loop ??= LoopAsync();

    internal async Task PurgeAsync(long? cardId = null)
    {
        lock (_gate)
        {
            _requests.Cancel();
            _state.Items.RemoveAll(x => cardId is null || x.CardId == cardId);
            Save();
        }
        await _sending.WaitAsync();
        try
        {
            lock (_gate)
            {
                _requests.Dispose();
                _requests = new();
            }
        }
        finally { _sending.Release(); }
    }

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await SendDueAsync(_stop.Token);
                await Task.Delay(TimeSpan.FromSeconds(15), _stop.Token);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log("Research outbox could not be saved; uploads paused until the next retry.");
                try { await Task.Delay(TimeSpan.FromSeconds(30), _stop.Token); }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { break; }
            }
        }
    }

    internal async Task SendDueAsync(CancellationToken ct = default)
    {
        await _sending.WaitAsync(ct);
        try
        {
            List<Item> due;
            lock (_gate)
            {
                if (Prune()) Save();
                due = _state.Items.Where(x => x.Next <= Now().ToUnixTimeSeconds()).ToList();
            }
            foreach (var item in due)
            {
                Task<ResearchSendResult> sending;
                using var request = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token, _requests.Token);
                try
                {
                    lock (_gate)
                    {
                        if (!_state.Items.Contains(item) || !_allowed(item.CardId, item.PreferenceEpoch)) continue;
                        request.Token.ThrowIfCancellationRequested();
                        sending = _send(item, request.Token);
                    }
                    var result = await sending;
                    lock (_gate)
                    {
                        if (!_state.Items.Contains(item)) continue;
                        if (result.Status != ResearchSendStatus.Retry)
                        {
                            var removed = result.Status == ResearchSendStatus.Unsupported
                                ? _state.Items.Where(x => x.Destination == item.Destination).ToList()
                                : new List<Item> { item };
                            foreach (var x in removed)
                            {
                                _state.Items.Remove(x);
                                _state.Done[x.ObservationKey] = Now().ToUnixTimeSeconds();
                            }
                            if (result.Status != ResearchSendStatus.Accepted)
                                _log(result.Status == ResearchSendStatus.Unsupported
                                    ? "This server does not support research uploads; the summary was skipped."
                                    : "The server refused a research summary; it will not be retried.");
                        }
                        else
                        {
                            item.Tries++;
                            if (item.Tries == 1) _log("Research upload was not acknowledged; the same summary will retry with bounded backoff.");
                            var seconds = Math.Min(600, 15 * Math.Pow(2, Math.Min(item.Tries - 1, 6)));
                            var wait = result.RetryAfter is { } retry ? Math.Clamp(retry.TotalSeconds, 15, 3600)
                                : seconds + Random.Shared.NextDouble() * seconds / 4;
                            item.Next = Now().AddSeconds(wait).ToUnixTimeSeconds();
                        }
                        Save();
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_stop.IsCancellationRequested) { }
            }
        }
        finally { _sending.Release(); }
    }

    private bool Prune()
    {
        var cut = (Now() - MaxAge).ToUnixTimeSeconds();
        var removed = _state.Items.RemoveAll(i => i.At < cut || (i.ExpiresAt > 0 && i.ExpiresAt <= Now().ToUnixTimeSeconds()) ||
            !_allowed(i.CardId, i.PreferenceEpoch));
        if (removed > 0) _log("Expired or opted-out research summaries were removed.");
        var done = _state.Done.Where(kv => kv.Value >= cut).OrderByDescending(kv => kv.Value).Take(MaxItems * 4).ToDictionary(kv => kv.Key, kv => kv.Value);
        var changed = removed > 0 || done.Count != _state.Done.Count;
        _state.Done = done;
        return changed;
    }

    private void Save() => OwnerOnlyFile.WriteAllText(_path, JsonSerializer.Serialize(_state));

    private static bool Valid(Item item) => item.CardId > 0 && ResearchProtocol.Id(item.ReportId) &&
        item.ObservationKey is { Length: > 0 and <= 128 } && item.PreferenceEpoch is { Length: > 0 and <= 128 } &&
        ResearchProtocol.Origin(item.Destination) == item.Destination && item.Destination is not null &&
        ResearchProtocol.Capability(item.Capability) && item.Body is { Length: > 0 and <= 8192 } && item.At > 0;

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        lock (_gate) _requests.Cancel();
        if (_loop is not null) await _loop;
        await _sending.WaitAsync();
        _sending.Release();
        _requests.Dispose();
        _stop.Dispose();
    }
}
