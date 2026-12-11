using System.Net;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Local.Net;

/// <summary>What Add folder should write for the new folder's addresses, so a copied install never keeps a leftover
/// LM or cab address. <see cref="Write"/> false = leave the files and show <see cref="Note"/> with a Quick start Fix.</summary>
public sealed record FolderAutoAddressPlan(bool Write, LmNetworkMode Mode, int Seat, string PcbIp, string LmIp, string Server,
    bool SetLmAddress, string? Note);

/// <summary>
/// [2026-12-02 item 1] Pure decision for Add folder: which LM, cab address, seat and card server the new folder gets.
/// The LM the other folders already use wins when it's actually on this PC. With no usable LM yet (first run, or a
/// copied folder whose LM address isn't on this PC), one cab shares this PC's network address. Loopback 127.0.0.x is
/// never written (the game cannot bind those addresses). A LAN setup that would need a new adapter address is left to
/// Quick start (one admin prompt). No server names or addresses are hardcoded.
/// </summary>
public static class FolderAutoAddress
{
    public const string NeedsQuickStart = "This cab needs its own network address. Open Quick start to finish.";

    public static bool IsLoopback(string? ip) => LmLanPick.ParseV4(ip) is { } a && IPAddress.IsLoopback(a);

    /// <summary>The LM address the Client should keep: the saved stand-in address when it's usable here, else the one the
    /// other listed folders agree on when it's usable here, else null (pick a fresh "Only this computer" setup).</summary>
    public static string? CurrentLm(string? savedLanIp, IEnumerable<QuickFolderIn> others, IReadOnlyCollection<string> localIps)
    {
        bool Usable(string? ip) => LmLanPick.ParseV4(ip) is { } a && localIps.Contains(a.ToString());
        if (!LmLanPick.IsAuto(savedLanIp) && Usable(savedLanIp)) return LmLanPick.ParseV4(savedLanIp)!.ToString();
        var agreed = others.Select(o => LmLanPick.ParseV4(o.LmIp)?.ToString()).Where(x => x is not null).Distinct().ToList();
        return agreed.Count == 1 && Usable(agreed[0]) ? agreed[0] : null;
    }

    public static FolderAutoAddressPlan Plan(QuickFolderIn added, IReadOnlyList<QuickFolderIn> others,
        IReadOnlyList<LmLanCandidate> adapters, string? savedLanIp, int cardServerPort)
    {
        adapters = LmLanPick.WithoutVpn(adapters);
        var local = adapters.Where(LmLanPick.Usable).Select(c => c.Address.ToString()).ToHashSet(StringComparer.Ordinal);
        var current = CurrentLm(savedLanIp, others, local);
        var mode = others.Count == 0 ? LmNetworkMode.SingleIp : LmNetworkMode.Lan;
        var all = others.Append(added).ToList();
        var plan = LmQuickStart.Plan(all, adapters, $"{LmQuickStart.ThisPcHost}:{cardServerPort}", mode);
        var mine = plan.Folders.LastOrDefault(f => string.Equals(f.Path, added.Path, StringComparison.OrdinalIgnoreCase));
        if (mine is null || plan.Problems.Count > 0 || string.IsNullOrEmpty(plan.LmIp))
            return new(false, mode, added.Seat ?? 1, added.PcbIp ?? "", added.LmIp ?? "", plan.Server, false, NeedsQuickStart);
        // Never move the LM the other folders use; and a LAN address that isn't on this PC needs Quick start's admin step.
        var lmMoves = current is not null && !string.Equals(current, plan.LmIp, StringComparison.Ordinal);
        var needsAdd = mode == LmNetworkMode.Lan && (!local.Contains(mine.PcbIp) || plan.AddressesToAdd.Contains(plan.LmIp));
        if (lmMoves || needsAdd)
            return new(false, mode, mine.Seat, mine.PcbIp, plan.LmIp, plan.Server, false, NeedsQuickStart);
        return new(true, mode, mine.Seat, mine.PcbIp, plan.LmIp, plan.Server, current is null, null);
    }
}
