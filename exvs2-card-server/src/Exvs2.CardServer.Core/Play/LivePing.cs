namespace Exvs2.CardServer.Core.Play;

/// <summary>
/// [2026-11-21 live ping] One seat's current ping for the Current room page. <see cref="Source"/> is
/// <c>game</c> (P2P, from a local hook file or a Client report on the matchmaker) or <c>server</c>
/// (RTT to the matchmaker, a fallback). <see cref="Ms"/> null = unknown (the page shows a dash).
/// </summary>
public readonly record struct LivePing(int? Ms, int? MaxMs, LivePingSource Source)
{
    public static readonly LivePing Unknown = new(null, null, LivePingSource.None);

    public static string Word(LivePingSource s) => s switch { LivePingSource.Game => "game", LivePingSource.Server => "server", _ => "" };

    public static LivePingSource ParseSource(string? s) => (s ?? "").Trim().ToLowerInvariant() switch
    {
        "game" => LivePingSource.Game,
        "server" => LivePingSource.Server,
        _ => LivePingSource.None,
    };

    /// <summary>Keep the worse (higher) P2P sample when two local hooks report the same seat.</summary>
    public static LivePing Worse(LivePing a, LivePing b)
    {
        if (a.Source == LivePingSource.None) return b;
        if (b.Source == LivePingSource.None) return a;
        if (a.Source == LivePingSource.Game && b.Source != LivePingSource.Game) return a;
        if (b.Source == LivePingSource.Game && a.Source != LivePingSource.Game) return b;
        var ms = a.Ms is null ? b.Ms : b.Ms is null ? a.Ms : Math.Max(a.Ms.Value, b.Ms.Value);
        var max = a.MaxMs is null ? b.MaxMs : b.MaxMs is null ? a.MaxMs : Math.Max(a.MaxMs.Value, b.MaxMs.Value);
        return new(ms, max, a.Source);
    }

    /// <summary>Game P2P wins over a server-only sample. Either side may be unknown.</summary>
    public static LivePing Prefer(LivePing game, LivePing server) =>
        game.Ms is not null && game.Source == LivePingSource.Game ? game :
        server.Ms is not null ? server with { Source = LivePingSource.Server } : game.Ms is not null ? game : Unknown;

    public static int? ClampMs(int? v) => v is >= 0 and <= 5000 ? v : null;
}

public enum LivePingSource { None, Game, Server }
