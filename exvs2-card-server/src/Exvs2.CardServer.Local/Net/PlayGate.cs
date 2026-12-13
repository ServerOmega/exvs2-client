using System.Net;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Local.Net;

/// <param name="LmFile">False when the folder has no lmnfig.ini at all. The cab never reads that file (it finds the LM by broadcast),
/// so a folder without it has no LM address to check and is not held back.</param>
/// <param name="Id">The folder's id (null in pure tests).</param>
public sealed record PlayGateCab(string Name, string? PcbIp, string? LmIp, bool LmFile = true, string? Id = null);

public enum PlayGateKind { LmMissing, LmNotHere, LmDiffers, CabNotHere }

/// <summary>One cab's problem. The three LM kinds are repaired by the Client itself (it writes the stand-in LM's address into that
/// cab's lmnfig.ini); a cab address that isn't on this PC is the network repair's job.</summary>
public sealed record PlayGateProblem(PlayGateCab Cab, PlayGateKind Kind, string Message)
{
    public bool LmRepairable => Kind != PlayGateKind.CabNotHere;
}

/// <summary>Play stopped before a cab started because its addresses can't work. The message is one plain line; the page
/// offers one Fix button (rewrite this PC's game-folder addresses).</summary>
public sealed class PlayGateException(string message) : Exception(message)
{
    public const string Code = "fix_addresses";
}

/// <summary>
/// [2026-12-02 item 2] Pre-Play check for the built-in stand-in LM: every cab's LM address must actually be on this PC (loopback 127.0.0.x other than an address this PC lists
/// does not count) and match the address the stand-in is using, and every cab's own address must be on this PC. Otherwise
/// the game starts and fails later with a generic communication error. Pure, so it's tested without a game.
/// </summary>
public static class PlayGate
{
    static bool OnThisPc(string? ip, IReadOnlyCollection<string> local) =>
        LmLanPick.ParseV4(ip) is { } a && local.Contains(a.ToString());

    public static string LmNotHere(string cab) => $"{cab} is still set to an LM address that isn't on this PC. Press Fix, then Play again.";
    public static string LmDiffers(string cab) => $"{cab} is set to a different LM address than the stand-in LM uses. Press Fix, then Play again.";
    public static string CabNotHere(string cab) => $"{cab} is set to a cab address that isn't on this PC. Press Fix, then Play again.";
    public static string NoLmAddress(string cab) => $"{cab} has no LM address yet. Press Fix, then Play again.";

    /// <summary>Every cab's first problem, in cab order (one per cab).</summary>
    public static IReadOnlyList<PlayGateProblem> Problems(IEnumerable<PlayGateCab> cabs, IReadOnlyCollection<string> localIps, string? lmBound)
    {
        var bound = LmLanPick.ParseV4(lmBound)?.ToString();
        // [2026-12-08] A stand-in address this PC no longer has is stale, not a cab problem: the stand-in follows the cabs' LM
        // address by itself, so don't stop Play with "a different LM address" that names a dead address.
        if (bound is not null && localIps.Count > 0 && !IPAddress.IsLoopback(IPAddress.Parse(bound)) && !localIps.Contains(bound)) bound = null;
        var list = new List<PlayGateProblem>();
        foreach (var c in cabs)
        {
            PlayGateProblem? p = null;
            if (c.LmFile)
            {
                var lm = LmLanPick.ParseV4(c.LmIp)?.ToString();
                if (lm is null) p = new(c, PlayGateKind.LmMissing, NoLmAddress(c.Name));
                else if (!OnThisPc(lm, localIps)) p = new(c, PlayGateKind.LmNotHere, LmNotHere(c.Name));
                else if (bound is not null && !string.Equals(bound, lm, StringComparison.Ordinal)) p = new(c, PlayGateKind.LmDiffers, LmDiffers(c.Name));
            }
            if (p is null && LmLanPick.ParseV4(c.PcbIp) is not null && !OnThisPc(c.PcbIp, localIps)) p = new(c, PlayGateKind.CabNotHere, CabNotHere(c.Name));
            if (p is not null) list.Add(p);
        }
        return list;
    }

    /// <summary>The first problem as one line, or null when every cab can reach the LM.</summary>
    public static string? Check(IEnumerable<PlayGateCab> cabs, IReadOnlyCollection<string> localIps, string? lmBound)
        => Problems(cabs, localIps, lmBound).FirstOrDefault()?.Message;
}
