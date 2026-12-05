namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>One running cab that is playing without a card (its folder id and display name).</summary>
public sealed record NoCardCab(string Id, string Name);

/// <summary>
/// Remembers when each cab first looked like it was in a match with no card, so <see cref="NoCardWarning.Collect"/>
/// can wait out a short grace (the game can take a few seconds to finish a card login after a mode is picked).
/// </summary>
public sealed class NoCardWatch
{
    private readonly Dictionary<string, DateTimeOffset> _since = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="flagged"/> has been true for at least <paramref name="grace"/>.</summary>
    public bool Ready(string id, DateTimeOffset now, TimeSpan grace, bool flagged)
    {
        if (!flagged)
        {
            _since.Remove(id);
            return false;
        }
        if (!_since.ContainsKey(id)) _since[id] = now;
        return now - _since[id] >= grace;
    }
}

/// <summary>
/// [2026-11-24] Warn when a running cab plays a match with no card loaded. Without a card the game greys out Class and
/// Mix Match ("Online battles require a verified card registered with VS. Mobile"), which is easy to miss, e.g. after
/// a test-menu reset drops the cab on the "resume interrupted time rental" screen and Start is pressed.
/// The card state comes from hook 1.3.0-dev16's live file ("card" in the net block, Trace on). With an older hook, or
/// Trace off, the state is unknown and nothing is shown, so this can never warn about a cab it can't see.
/// [2026-11-25] Collect waits <see cref="DefaultGrace"/> so a swipe that is still logging in is not warned about.
/// </summary>
public static class NoCardWarning
{
    /// <summary>How long a cab may look card-less in a match before the Client shows the warning (20 seconds).</summary>
    public static readonly TimeSpan DefaultGrace = TimeSpan.FromSeconds(20);

    /// <summary>Match setup, battle and results phases of the hook (attract, menus and idle are -1/0/1).</summary>
    public static bool InMatch(int phase) => phase is >= 2 and <= 7;

    /// <summary>True when this running cab's fresh live file says a match is on and no card is loaded. Instant: no grace.</summary>
    public static bool Warn(bool running, HookLiveSnap? snap) =>
        running && snap is { Net.Card: false } && InMatch(snap.Phase);

    /// <summary>Cabs to warn about, in the order given. <paramref name="read"/> defaults to reading each folder's live file.
    /// <paramref name="grace"/> defaults to <see cref="DefaultGrace"/>; pass <see cref="TimeSpan.Zero"/> for the old instant list.
    /// Pass a long-lived <paramref name="watch"/> so the grace survives across polls.</summary>
    public static IReadOnlyList<NoCardCab> Collect(IEnumerable<(string Id, string Name, string Folder, bool Running)> cabs, DateTimeOffset now,
        Func<string, DateTimeOffset, HookLiveSnap?>? read = null, TimeSpan? grace = null, NoCardWatch? watch = null)
    {
        read ??= HookLiveStats.Read;
        watch ??= new NoCardWatch();
        var wait = grace ?? DefaultGrace;
        var list = new List<NoCardCab>();
        foreach (var c in cabs)
        {
            if (!c.Running) continue;
            HookLiveSnap? snap;
            try { snap = read(c.Folder, now); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { snap = null; }
            if (watch.Ready(c.Id, now, wait, Warn(c.Running, snap))) list.Add(new NoCardCab(c.Id, c.Name));
        }
        return list;
    }

    /// <summary>One plain sentence for the Client window and the web UI, or null when there is nothing to warn about.</summary>
    public static string? Message(IReadOnlyList<NoCardCab> cabs)
    {
        if (cabs.Count == 0) return null;
        var names = cabs.Count == 1 ? cabs[0].Name : string.Join(", ", cabs.Take(cabs.Count - 1).Select(c => c.Name)) + " and " + cabs[^1].Name;
        return $"{names} {(cabs.Count == 1 ? "is" : "are")} playing without a card, so Class and Mix Match are off. "
             + "Touch the card at the attract screen. If online stays greyed out, restart that cab.";
    }
}
