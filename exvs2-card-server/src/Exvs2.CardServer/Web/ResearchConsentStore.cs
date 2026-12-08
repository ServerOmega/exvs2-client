using System.Text.Json;
using Exvs2.CardServer.Core.Security.Secrets;

namespace Exvs2.CardServer.Web;

internal sealed class ResearchConsentStore
{
    internal sealed record Consent(bool Enabled, string Epoch, long Since);
    private sealed class State
    {
        public Consent Default { get; set; } = new(true, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        public Dictionary<long, Consent> Cards { get; set; } = new();
    }
    private readonly string _path;
    private readonly object _gate = new();
    private State _state;

    internal ResearchConsentStore(string dataDir, Action<string> warn)
    {
        _path = Path.Combine(dataDir, "research-consent.json");
        try
        {
            _state = File.Exists(_path)
                ? JsonSerializer.Deserialize<State>(File.ReadAllText(_path)) ?? throw new JsonException()
                : new();
            if (_state.Default is null || _state.Cards is null || _state.Cards.Values.Any(c => c is null)) throw new JsonException();
            if (!File.Exists(_path)) OwnerOnlyFile.WriteAllText(_path, JsonSerializer.Serialize(_state));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _state = new State { Default = new(false, "", long.MaxValue) };
            warn("Research preferences could not be read; research is off until a preference is saved again.");
        }
    }

    internal Consent Get(long cardId)
    {
        lock (_gate) return _state.Cards.GetValueOrDefault(cardId) ?? _state.Default;
    }

    internal void Set(long cardId, bool enabled, DateTimeOffset now)
    {
        lock (_gate)
        {
            var next = new State { Default = _state.Default, Cards = new(_state.Cards) };
            var old = next.Cards.GetValueOrDefault(cardId) ?? next.Default;
            next.Cards[cardId] = enabled == old.Enabled ? old : new(enabled, Guid.NewGuid().ToString("N"), now.ToUnixTimeMilliseconds());
            OwnerOnlyFile.WriteAllText(_path, JsonSerializer.Serialize(next));
            _state = next;
        }
    }
}
