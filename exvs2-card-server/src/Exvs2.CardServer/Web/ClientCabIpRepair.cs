using System.Net;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;

namespace Exvs2.CardServer.Web;

/// <summary>
/// Shared auto-repair for cab and LM addresses, and the one-line mismatch between a running
/// stand-in LM and what each game folder still has in its ini files.
/// The Game folders page, Cabs, and Multi-cab IPs must all use these folder files as the source
/// of truth. The stand-in LM status line uses the bound address and can disagree until repair runs.
/// </summary>
internal static class ClientCabIpRepair
{
    /// <summary>Move loopback, missing, invalid, or off-adapter cab (and a single-cab LM) addresses onto this PC. Null if nothing changed.</summary>
    public static string? Apply(ClientRuntime rt)
    {
        try
        {
            var present = CabIpRepair.PresentFrom(rt.AutoNetwork.PlanningAdapters());
            var lmIps = new List<string?> { rt.Lm.Status().LanIp, rt.Settings.Lm.LanIp };
            var r = CabIpAutoFix.Run(rt.Games, lmIps, present, m => rt.Log.Info("netip", m), m => rt.Log.Warn("netip", m));
            return r.Line;
        }
        catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException)
        {
            rt.Log.Warn("netip", "Couldn't give every cab its own address: " + ex.Message);
            return null;
        }
    }

    /// <summary>Folders whose cab or LM IP is loopback, or whose LM IP is not the stand-in LM's bound address (when it is bound).
    /// [2026-12-08] A bound address this PC no longer has is not compared: the stand-in moves to the cabs' LM address by itself,
    /// and the banner must not blame a cab's config for the stand-in's stale address.</summary>
    public static List<string> Mismatch(ClientRuntime rt, string? bound)
    {
        var off = new List<string>();
        if (!string.IsNullOrWhiteSpace(bound) && !BoundOnThisPc(bound)) bound = null;
        foreach (var g in rt.Games.List())
        {
            try
            {
                var s = rt.Games.State(g.Name);
                var bits = new List<string>();
                if (IsLoopback(s.PcbIp)) bits.Add("cab " + s.PcbIp!.Trim());
                if (IsLoopback(s.LmIp)) bits.Add("LM " + s.LmIp!.Trim());
                else if (!string.IsNullOrWhiteSpace(bound) && LmLanPick.ParseV4(s.LmIp) is { } ip && ip.ToString() != bound)
                    bits.Add("LM " + ip);
                if (bits.Count > 0) off.Add(g.Name + " (" + string.Join(", ", bits) + ")");
            }
            catch (Exception ex) when (ex is GameFolderException or IOException or UnauthorizedAccessException) { }
        }
        return off;
    }

    public static string? Line(IReadOnlyList<string> mismatch, string? bound)
        => mismatch.Count == 0 ? null
            : (mismatch.Count == 1 ? mismatch[0] : string.Join("; ", mismatch))
              + " still uses a folder address the game cannot bind"
              + (string.IsNullOrWhiteSpace(bound) ? "." : ", not the stand-in LM address " + bound + ".");

    static bool IsLoopback(string? ip) => LmLanPick.ParseV4(ip) is { } a && IPAddress.IsLoopback(a);

    /// <summary>True when the stand-in's bound address is on this PC (or loopback, or this PC lists no address at all).</summary>
    internal static bool BoundOnThisPc(string? bound) => BoundOnThisPc(bound, SafeLocal());

    internal static bool BoundOnThisPc(string? bound, IReadOnlyCollection<string> local)
    {
        if (LmLanPick.ParseV4(bound) is not { } b || IPAddress.IsLoopback(b) || local.Count == 0) return true;
        return local.Contains(b.ToString());
    }

    static IReadOnlyCollection<string> SafeLocal()
    {
        try { return LmLanPick.EnumerateCached().Where(LmLanPick.Usable).Select(a => a.Address.ToString()).ToHashSet(StringComparer.Ordinal); }
        catch (Exception) { return Array.Empty<string>(); }
    }
}
