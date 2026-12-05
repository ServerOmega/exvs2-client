using System.Text.Json;
using Exvs2.CardServer.AdminProto.Json;

namespace Exvs2.CardServer.AdminProto.Audit;

/// <param name="Actor">"owner" (the card's owner, signed in) or "operator" (the server's admin token).</param>
public sealed record AuditEntry(
    string Id, DateTimeOffset At, string Actor, string Client, string Action, IReadOnlyList<int> CardIds, string Summary,
    IReadOnlyList<FieldChange> Changes, IReadOnlyList<object> Outcomes, string Result);

/// <summary>
/// Append-only audit of every apply (successful or refused). One JSON line per entry in <c>audit.jsonl</c> when a data
/// directory is set. Callers must pass already-redacted changes: no tokens, chip ids, access codes or invitation codes.
/// </summary>
public sealed class AuditLog
{
    private readonly string? _path;
    private readonly List<AuditEntry> _entries = new();
    private readonly object _gate = new();

    public AuditLog(string? path)
    {
        _path = path;
        if (_path is not null && File.Exists(_path))
            foreach (var line in File.ReadLines(_path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try { if (JsonSerializer.Deserialize<AuditEntry>(line, ReadOptions) is { } e) _entries.Add(e); }
                catch (JsonException) { /* a torn last line after a crash: skip it */ }
            }
    }

    private static readonly JsonSerializerOptions ReadOptions = new(AdminJson.Options) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip };

    public AuditEntry Append(AuditEntry entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
            if (_path is not null)
                File.AppendAllText(_path, JsonSerializer.Serialize(entry, AdminJson.Options) + "\n");
            return entry;
        }
    }

    public IReadOnlyList<AuditEntry> Query(int? cardId, int limit)
    {
        lock (_gate)
            return _entries.Where(e => cardId is null || e.CardIds.Contains(cardId.Value))
                .Reverse().Take(Math.Clamp(limit, 1, 500)).ToList();
    }
}
