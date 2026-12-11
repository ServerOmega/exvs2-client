using System.Collections.Concurrent;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-12-08 presence] A cab reads its matchmaking server once, when it boots. After a live server switch a cab that was
/// already running keeps searching on the server it booted with, so its player-list status has to be reported to that same
/// server until the cab is closed. Otherwise the new server shows the player as idle while the old one lists a nameless
/// "Searching" row. This remembers, per game folder, the server a running cab booted with (the one in use when the switch
/// happened) and lets it go once that cab is no longer running. In memory only; the URL and secret never leave this Client.
/// </summary>
public sealed class CabMatchPins
{
    // Reference identity keeps a delayed process-down check from removing a newer boot's binding.
    private sealed class Binding(string url, string secret)
    {
        public readonly (string Url, string Secret) Target = (url, secret);
    }
    private readonly ConcurrentDictionary<string, Binding> _byFolder = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _byFolder.Count;

    /// <summary>A cab that is running now booted with <paramref name="url"/>. The first pin per folder wins (it is the older, truer one).</summary>
    public void Pin(string folder, string? url, string? secret)
    {
        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(secret)) return;
        _byFolder.TryAdd(folder, new(url, secret));
    }

    /// <summary>A new cabinet registration supersedes its previous boot even if no process-down poll ran between them.</summary>
    public void Registered(string folder, string? url, string? secret)
    {
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(secret))
            _byFolder.TryRemove(folder, out _);
        else
            _byFolder[folder] = new(url, secret);
    }

    /// <summary>Drops the pin of every folder whose cab is no longer running (a new start reads the current server).</summary>
    public void Release(Func<string, bool> isRunning)
    {
        foreach (var pin in _byFolder.ToList())
        {
            bool running;
            try { running = isRunning(pin.Key); } catch (Exception) { running = true; }   // can't tell: keep it, the next check decides
            if (!running) _byFolder.TryRemove(pin);
        }
    }

    /// <summary>The server a card's cab booted with, when it is still running under an older server than the current one.</summary>
    public (string Url, string Secret)? For(IEnumerable<string> foldersOfCard)
    {
        foreach (var f in foldersOfCard)
            if (_byFolder.TryGetValue(f, out var t)) return t.Target;
        return null;
    }

    public void Clear() => _byFolder.Clear();
}
