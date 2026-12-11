using Exvs2.CardServer.Local.GameFiles;
using Exvs2LmStandin.Config;

namespace Exvs2.CardServer.Local.Net;

/// <summary>
/// [2026-12-04] Applies <see cref="CabIpRepair"/> to the listed game folders: only the affected cab's config.ini IpAddress is written
/// (Game folders' own save: a timestamped .bak-web- backup first, the file's CRLF and no-BOM form kept, every other line untouched,
/// Undo works). A cab whose game is running is left alone and the line says it moves once the game is closed.
/// </summary>
public static class CabIpAutoFix
{
    public sealed record Result(string? Line, IReadOnlyList<CabIpMove> Moved);

    public static Result Run(GameFolderService games, IEnumerable<string?> lmIps, IReadOnlyList<PresentIp> present, Action<string>? info = null, Action<string>? warn = null)
    {
        var all = new List<GameFolderState>();
        foreach (var e in games.List())
        {
            try { var s = games.State(e.Name); if (s.Exists && s.HasConfigIni) all.Add(s); }
            catch (GameFolderException) { }
        }
        var cabs = all.Select(s => new RepairCab(s.Name, s.PcbIp, s.Terminal)).ToList();
        var lm = all.Select(s => s.LmIp).Concat(lmIps).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()).ToList();
        var plan = CabIpRepair.Plan(cabs, lm, present);
        if (!plan.Any) return new(null, Array.Empty<CabIpMove>());
        var presentSet = present.Select(p => CabIpRepair.Valid(p.Ip)?.ToString()).OfType<string>().ToHashSet(StringComparer.Ordinal);
        // [2026-12-09] VPN-range addresses are never offered for a cab or LM while this PC has an ordinary one.
        if (presentSet.Any(x => !CabIpRepair.IsVpnAddress(x))) presentSet.RemoveWhere(CabIpRepair.IsVpnAddress);
        var done = new List<CabIpMove>(); var waiting = new List<string>();
        foreach (var m in plan.Moves)
        {
            var st = all.First(s => s.Name == m.Name);
            if (st.Running is not null) { waiting.Add(string.Format(CabIpRepair.WaitingForGame, m.Name, m.SharedWith ?? "another cab")); continue; }
            try
            {
                var edit = new GameFolderEdit { PcbIp = m.To };
                // Loopback or invalid LM: move it. A single cab also shares this PC address when the LM is not on an adapter.
                // Several cabs keep a dedicated LAN LM that is simply not in the present set (Multi-cab IPs adds it).
                var lmNow = (st.LmIp ?? "").Trim();
                var lmBroken = string.IsNullOrEmpty(lmNow) || CabIpRepair.Valid(lmNow) is null;
                if (lmBroken || CabIpRepair.IsVpnAddress(lmNow) || (all.Count == 1 && !presentSet.Contains(lmNow)))
                    edit.LmIp = all.Count == 1 ? m.To : (PreferLm(presentSet, all, lmIps, m.To));
                var pv = games.Preview(st.Id, edit);
                if (pv.Rows.Count == 0) continue;
                var r = games.Apply(pv.Id);
                if (!r.Ok) { warn?.Invoke($"{m.Name}: couldn't move the cab to its own address: {r.Message}"); continue; }
                info?.Invoke(m.Why == "vpn"
                    ? $"{m.Name}: the cab was on a VPN address (Radmin, Hamachi or similar), so it was moved to this PC's real network address; a backup of config.ini was made."
                    : $"{m.Name}: cab IP changed to its own free address ({m.Why}); a backup of config.ini was made.");
                done.Add(m);
            }
            catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
            { warn?.Invoke($"{m.Name}: couldn't move the cab to its own address: {ex.Message}"); }
        }
        return new(CabIpRepair.Line(new CabIpRepairPlan(done, waiting)), done);
    }

    /// <summary>Several cabs: a dedicated LM on this PC that is not any cab's address (saved or bound first, then any unused present IP).</summary>
    static string PreferLm(HashSet<string> present, List<GameFolderState> all, IEnumerable<string?> lmIps, string fallback)
    {
        var cabIps = all.Select(s => (s.PcbIp ?? "").Trim()).ToHashSet(StringComparer.Ordinal);
        foreach (var x in lmIps)
        {
            var ip = CabIpRepair.Valid(x)?.ToString();
            if (ip is not null && present.Contains(ip) && !cabIps.Contains(ip)) return ip;
        }
        return present.FirstOrDefault(p => !cabIps.Contains(p)) ?? fallback;
    }
}
