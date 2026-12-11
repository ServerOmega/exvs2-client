using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-21] Card "in use" locks (card_sessions) end as soon as that cab is gone: when its process exits,
/// when the Client starts and the cab is not running, or when the card is ended normally. Two running cabs
/// still cannot load the same card.
/// </summary>
public static class CabSessions
{
    /// <summary>True when this session's cabinet is gone and the lock should be cleared.</summary>
    public static bool ShouldEnd(string pcb, IReadOnlyDictionary<string, bool> folderRunningByPcb, bool anyCabRunning)
    {
        if (string.IsNullOrEmpty(pcb)) return !anyCabRunning;
        if (folderRunningByPcb.TryGetValue(pcb, out var running)) return !running;
        return !anyCabRunning;
    }

    /// <summary>Ends sessions for the cabinet that lived in this game folder (by redacted serial and, if known, by card id).</summary>
    public static int EndForFolder(ClientRuntime rt, string folderPath, ServerContext? ctx = null)
    {
        ctx ??= rt.Server?.Context;
        if (ctx is null || string.IsNullOrWhiteSpace(folderPath)) return 0;
        var n = 0;
        var cardIds = new List<long>();
        try
        {
            foreach (var tag in GameFolderService.PcbTags(folderPath))
            {
                cardIds.AddRange(ctx.Cards.OpenSessions().Where(x => x.Pcb == tag).Select(x => x.CardId).OfType<long>());
                n += ctx.Cards.EndSessionsByPcb(tag);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { }
        try
        {
            var ip = GameFolderService.ReadPcbIp(folderPath);
            var key = CabMatchLookup.Normalize(ip);
            if (key is not null && rt.Parity.CabCards.TryGetValue(key, out var cc))
            {
                cardIds.Add(cc.CardId);
                n += ctx.Cards.EndSessions(cc.CardId);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { }
        if (n > 0) rt.Log.Info("cards", $"Ended {n} card session(s) after a cab closed.");
        // [2026-12-09 auto team sync] the cab is closed: the cards that were in it get their new teams now
        if (cardIds.Count > 0 && rt.TeamSync is { } teamSync) _ = Task.Run(() => teamSync(cardIds.Distinct().ToList(), CancellationToken.None));
        return n;
    }

    /// <summary>On Client / card-server start: drop sessions whose cabinet is not running. If no cab is running, drop all of them.</summary>
    public static int EndStale(ClientRuntime rt, ServerContext? ctx = null)
    {
        ctx ??= rt.Server?.Context;
        if (ctx is null) return 0;
        var sessions = ctx.Cards.OpenSessions();
        if (sessions.Count == 0) return 0;

        var runningByPcb = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var anyRunning = false;
        foreach (var g in rt.Games.List())
        {
            var running = false;
            try { running = !string.IsNullOrWhiteSpace(rt.Games.State(g.Id).Running); }
            catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException) { }
            if (running) anyRunning = true;
            try
            {
                foreach (var tag in GameFolderService.PcbTags(g.Path)) runningByPcb[tag] = running || (runningByPcb.TryGetValue(tag, out var was) && was);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { }
        }

        var n = 0;
        foreach (var pcb in sessions.Select(s => s.Pcb).Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!ShouldEnd(pcb, runningByPcb, anyRunning)) continue;
            n += ctx.Cards.EndSessionsByPcb(pcb);
        }
        if (n > 0) rt.Log.Info("cards", $"Ended {n} leftover card session(s) for cabs that are not running.");
        return n;
    }
}
