using System.Collections.Concurrent;

namespace Exvs2.CardServer.Core.Game;

/// <summary>[2026-12-05] What a cab did with a card, as the game service saw it. Never carries a card id or a cab serial.</summary>
public enum CardEventKind
{
    /// <summary>The cab booted (RegisterPcb).</summary>
    Registered,
    /// <summary>The cab asked for game data (LoadGameData). Only used to start the timer for a cab that booted before this Client.</summary>
    Loaded,
    /// <summary>The game sent a card request (PreLoadCard).</summary>
    Requested,
    /// <summary>The card was accepted (known card or a new one the game may register).</summary>
    Accepted,
    /// <summary>The card is already open on another cab.</summary>
    RefusedInUse,
    /// <summary>The card is new and this server is not adding new cards.</summary>
    RefusedClosed,
    /// <summary>"Use Client card" is on for this cab but its Client card file is missing; the card the cab sent is used instead.</summary>
    ClientCardMissing,
    /// <summary>The card request carried no card data at all, so there was nothing to use.</summary>
    NoCardData,
}

/// <summary>
/// [2026-12-05] Per-cab card facts for the Cabs page, keyed by the redacted PCB tag the game service already uses:
/// when the cab came up, whether any card request has arrived since, and the last refusal. Pure and clock-injected so the
/// 60 second "no card seen" rule and the refusal lines are tested without a game. Holds no card ids and no serials.
/// </summary>
public sealed class CabCardWatch
{
    /// <summary>How long a running cab may sit without a card request before the page says the game isn't reading a card.</summary>
    public static readonly TimeSpan NoCardAfter = TimeSpan.FromSeconds(60);

    public const string InUseLine = "This card is already in use on another cab.";
    public const string ClosedLine = "This server isn't adding new cards right now.";
    public const string ClientCardMissingLine = "This cab's Client card file is missing, so the card it sent is used.";
    public const string NoCardDataLine = "The game sent a card request with no card in it.";
    public const string NoCardSeenLine = "No card has been read on this cab yet. If you tapped one, the game isn't reading it.";

    private sealed class Cab
    {
        public DateTimeOffset Up;
        public bool CardSeen;
        public CardEventKind? Refusal;
        public bool ClientCardMissing;
    }

    private readonly ConcurrentDictionary<string, Cab> _cabs = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _now;

    public CabCardWatch(Func<DateTimeOffset>? now = null) { _now = now ?? (() => DateTimeOffset.UtcNow); }

    public void Note(string? pcb, CardEventKind kind)
    {
        if (string.IsNullOrEmpty(pcb) || pcb == "pcb-") return;
        switch (kind)
        {
            case CardEventKind.Registered:
                _cabs[pcb] = new Cab { Up = _now() };   // a fresh boot starts over: timer, seen flag and any old refusal
                break;
            case CardEventKind.Loaded:
                _cabs.TryAdd(pcb, new Cab { Up = _now() });
                break;
            case CardEventKind.Requested:
                _cabs.AddOrUpdate(pcb, _ => new Cab { Up = _now(), CardSeen = true }, (_, c) => { c.CardSeen = true; c.ClientCardMissing = false; return c; });
                break;
            case CardEventKind.Accepted:
                _cabs.AddOrUpdate(pcb, _ => new Cab { Up = _now(), CardSeen = true }, (_, c) => { c.CardSeen = true; c.Refusal = null; return c; });
                break;
            case CardEventKind.ClientCardMissing:
                _cabs.AddOrUpdate(pcb, _ => new Cab { Up = _now(), ClientCardMissing = true }, (_, c) => { c.ClientCardMissing = true; return c; });
                break;
            case CardEventKind.RefusedInUse:
            case CardEventKind.RefusedClosed:
            case CardEventKind.NoCardData:
                _cabs.AddOrUpdate(pcb, _ => new Cab { Up = _now(), CardSeen = true, Refusal = kind }, (_, c) => { c.CardSeen = true; c.Refusal = kind; return c; });
                break;
        }
    }

    /// <summary>True when this cab is running, came up at least <see cref="NoCardAfter"/> ago, and no card request has arrived since.</summary>
    public bool NoCardSeen(string? pcb, bool running)
    {
        if (!running || string.IsNullOrEmpty(pcb) || !_cabs.TryGetValue(pcb, out var c)) return false;
        return !c.CardSeen && _now() - c.Up >= NoCardAfter;
    }

    /// <summary>The plain refusal line for this cab's last card request, or null (none, or a card was accepted since).</summary>
    public string? Refusal(string? pcb, bool running)
    {
        if (!running || string.IsNullOrEmpty(pcb) || !_cabs.TryGetValue(pcb, out var c)) return null;
        if (c.Refusal is { } k) return RefusalText(k);
        return c.ClientCardMissing ? ClientCardMissingLine : null;
    }

    public static string? RefusalText(CardEventKind kind) => kind switch
    {
        CardEventKind.RefusedInUse => InUseLine,
        CardEventKind.RefusedClosed => ClosedLine,
        CardEventKind.NoCardData => NoCardDataLine,
        _ => null,
    };
}
