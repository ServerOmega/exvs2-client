using System.Net;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Local.Net;

/// <summary>One choice in a cab's address dropdown. Kind: lan, thispc, lm or current.</summary>
public sealed record KnownIp(string Ip, string Label, string Kind);

/// <summary>
/// [2026-12-03] The addresses a cab can be given from its settings, built from what this PC really has right now: each network
/// address (this PC's main one first), a few "only this computer" loopback addresses for local-only cabs, the address the stand-in
/// LM uses, and the cab's current value. Nothing is hardcoded but the loopback range the Client already uses for local cabs.
/// Labels are plain words; the address itself is shown after them.
/// </summary>
public static class KnownCabIps
{
    public const int LoopbackSlots = 4;

    public static IReadOnlyList<KnownIp> Build(IReadOnlyList<LmLanCandidate> adapters, string? lmIp, string? currentPcbIp, IEnumerable<string> otherCabIps)
    {
        var others = new HashSet<string>(otherCabIps.Select(Norm).Where(x => x.Length > 0), StringComparer.Ordinal);
        var lm = Norm(lmIp);
        var cur = Norm(currentPcbIp);
        var list = new List<KnownIp>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        string Tail(string ip) => (ip == lm ? " · same as the stand-in LM" : "") + (others.Contains(ip) ? " · used by another cab" : "");
        void Add(string ip, string label, string kind) { if (seen.Add(ip)) list.Add(new KnownIp(ip, label + (kind is "lm" ? "" : Tail(ip)), kind)); }

        var usable = LmLanPick.WithoutVpn(adapters).Where(LmLanPick.Usable).GroupBy(c => c.Address.ToString()).Select(g => g.First()).ToList();
        var primary = LanSetupHint.PrimaryOf(usable.Where(c => !LmLanPick.IsVirtual(c)).ToList()) ?? LanSetupHint.PrimaryOf(usable);
        var ordered = usable.OrderBy(c => primary is not null && c.Address.Equals(primary.Address) ? 0 : 1)
            .ThenBy(LmLanPick.IsVirtual).ThenBy(c => c.Interface, StringComparer.Ordinal).ThenBy(c => c.Order).ThenBy(c => Num(c.Address)).ToList();
        var perIface = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in ordered)
        {
            perIface[c.Interface] = perIface.GetValueOrDefault(c.Interface) + 1;
            var n = perIface[c.Interface];
            var what = LmLanPick.IsVirtual(c) ? $"{c.Interface}, VPN/virtual" : n == 1 ? c.Interface : $"{c.Interface}, extra address";
            Add(c.Address.ToString(), $"This PC ({what})", "lan");
        }

        for (var i = 0; i < LoopbackSlots; i++)
        {
            var ip = "127.0.0." + (3 + i);
            if (ip != cur && others.Contains(ip)) continue;
            Add(ip, $"Only this computer (cab {i + 1})", "thispc");
        }

        if (lm.Length > 0 && !seen.Contains(lm)) Add(lm, "Same as the stand-in LM", "lm");
        if (cur.Length > 0 && !seen.Contains(cur)) Add(cur, "Current setting", "current");
        return list;
    }

    static string Norm(string? ip) => LmLanPick.ParseV4(ip)?.ToString() ?? "";
    static uint Num(IPAddress a) { var b = a.GetAddressBytes(); return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3]; }
}
