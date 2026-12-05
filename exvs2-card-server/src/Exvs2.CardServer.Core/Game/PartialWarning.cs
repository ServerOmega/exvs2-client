using System.Collections.Concurrent;
using Exvs2.CardServer.Protocol.Game;
using Microsoft.Extensions.Logging;

namespace Exvs2.CardServer.Core.Game;

/// <summary>
/// One WARN line per method per boot (one instance per card server start) when a reply is only partly filled in
/// (<see cref="Coverage.Partial"/>), so it shows under "Warnings and errors" in the window and web UI.
/// </summary>
public sealed class PartialWarning
{
    private readonly ConcurrentDictionary<MethodType, byte> _warned = new();
    private readonly IReadOnlyDictionary<MethodType, Coverage> _table;

    public PartialWarning(IReadOnlyDictionary<MethodType, Coverage>? table = null) => _table = table ?? GameService.Table;

    public bool Once(MethodType type, ILogger log)
    {
        if (!_table.TryGetValue(type, out var c) || c != Coverage.Partial) return false;
        if (!_warned.TryAdd(type, 0)) return false;
        log.LogWarning("The reply to {Method} is only partly filled in by this server version (coverage=Partial). If the game misbehaves right after it, report it.", type.ToString());
        return true;
    }
}
