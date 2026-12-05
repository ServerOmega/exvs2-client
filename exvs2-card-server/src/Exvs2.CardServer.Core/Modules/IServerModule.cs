namespace Exvs2.CardServer.Core.Modules;

/// <summary>
/// Extension point for optional modules hosted in the same process, such as a future stand-in LM. A module gets its
/// own config section and lifetime, and talks to the card server only through the services passed to it; it never
/// touches the card database directly. No module is built yet (docs/ARCHITECTURE.md "Modules").
/// </summary>
public interface IServerModule
{
    /// <summary>Short id, also the config section name (e.g. "standinLm").</summary>
    string Name { get; }
    Task StartAsync(ModuleContext context, CancellationToken ct);
    Task StopAsync(CancellationToken ct);
}

/// <summary>What a module may use. Deliberately small; grows only when a module needs something.</summary>
public sealed record ModuleContext(string DataDir, Microsoft.Extensions.Logging.ILoggerFactory Logs, System.Text.Json.Nodes.JsonObject? Config);
