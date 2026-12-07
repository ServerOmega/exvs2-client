namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>One plain line about an out-of-date Client or hook, and what its Update button does:
/// <see cref="HookFreshness.FixHook"/> (installs the current hook in the Client, one click) or <see cref="HookFreshness.FixUpdates"/>
/// (opens the Client's update page).</summary>
public sealed record OutOfDateNotice(string Message, string Fix);

/// <summary>
/// [2026-12-05 hook lock] Is this PC behind? Matchmakers only put cabs on the exact same hook build together, so an old hook (or an old
/// Client, which ships an old hook) means fewer or no matches. Reads only cached update status and local files: never the network.
/// </summary>
public static class HookFreshness
{
    public const string ClientMessage = "Your EXVS2 Client is out of date, so you may not get matched with other players.";
    public const string HookMessage = "Your online play files are out of date, so you may not get matched with other players.";
    public const string BothMessage = "Your Client and online play files are out of date, so you may not get matched with other players.";
    public const string FixedMessage = "Online play files updated. Cabs use them the next time they start.";
    public const string FixHook = "hook";
    public const string FixUpdates = "updates";

    /// <summary>Game folders whose hook is an older official build than the one this Client ships (the SHA-256 is in
    /// <paramref name="olderOfficial"/> and isn't <paramref name="shippedSha"/>). A test hook override, a missing hook or a DLL that isn't
    /// ours is never "out of date" (Play and the online check handle those). Unreadable folders are skipped.</summary>
    public static IReadOnlyList<string> StaleFolders(IEnumerable<string> folders, string? shippedSha, IEnumerable<string> olderOfficial, Func<string, bool>? devOverride = null)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(shippedSha)) return list;
        var older = new HashSet<string>(olderOfficial, StringComparer.OrdinalIgnoreCase);
        older.Remove(shippedSha);
        foreach (var f in folders)
        {
            if (string.IsNullOrWhiteSpace(f)) continue;
            try
            {
                var sha = HookTrust.HashOf(Path.Combine(f, ExeFingerprints.HookDllName));
                if (sha is null || sha.Equals(shippedSha, StringComparison.OrdinalIgnoreCase)) continue;
                if (devOverride?.Invoke(sha) == true) continue;
                if (older.Contains(sha)) list.Add(f);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return list;
    }

    /// <summary>The notice from the cached Client and hook-only update status (either may be null: no updater in this copy).</summary>
    public static OutOfDateNotice? FromStatus(Update.UpdateStatus? client, Update.HookUpdateStatus? hook, int staleFolders, bool forPlay)
    {
        var clientBehind = client is { State: Update.UpdateState.Available or Update.UpdateState.Downloading or Update.UpdateState.Ready, Available: not null };
        var hookReady = hook is { State: Update.HookUpdateState.Ready };
        var hookAvail = hook is { State: Update.HookUpdateState.Available or Update.HookUpdateState.Downloading };
        return Decide(clientBehind, hookReady, hookAvail, staleFolders, forPlay);
    }

    /// <summary>
    /// The notice to show, or null when nothing is behind. <paramref name="clientBehind"/>: the cached update check found a newer Client.
    /// <paramref name="hookUpdateReady"/> / <paramref name="hookUpdateAvailable"/>: a newer hook-only release is downloaded / found.
    /// <paramref name="staleFolders"/>: game folders still on an older hook than this Client ships. Before Play those are left out,
    /// because Play itself puts the current hook in every closed cab it starts.
    /// </summary>
    public static OutOfDateNotice? Decide(bool clientBehind, bool hookUpdateReady, bool hookUpdateAvailable, int staleFolders, bool forPlay)
    {
        var hookBehind = hookUpdateReady || hookUpdateAvailable || (!forPlay && staleFolders > 0);
        if (!clientBehind && !hookBehind) return null;
        var msg = clientBehind && hookBehind ? BothMessage : clientBehind ? ClientMessage : HookMessage;
        var fix = clientBehind || (hookUpdateAvailable && !hookUpdateReady) ? FixUpdates : FixHook;
        return new(msg, fix);
    }
}
