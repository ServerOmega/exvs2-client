using System.Net;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Local.Net;

/// <summary>
/// [2026-12-03] The one plain line a new player reads to know how the stand-in LM is set up:
/// "This computer, one cab" (the cab and the LM share this PC's LAN address), "Only this computer" (loopback),
/// "LAN (own address)", or "not running". Pure; it never contains an address.
/// </summary>
public static class LmModeLine
{
    public const string Single = "Stand-in LM: This computer, one cab (shares this PC's LAN address)";
    public const string ThisPc = "Stand-in LM: Only this computer";
    public const string Lan = "Stand-in LM: LAN (own address)";
    public const string LanShared = "Stand-in LM: LAN (shares one cab's address)";
    public const string NotRunning = "Stand-in LM: not running";
    public const string Split = "Stand-in LM: the cab and the LM are on different networks. Set up the game folder again in Setup.";

    /// <summary>kind is one of single, thispc, lan, split, off, none (no line: Official, Lite or Custom LM).</summary>
    public sealed record Line(string Kind, string Text);

    /// <param name="mode">local or relay is the built-in stand-in; anything else gets no line, off gets "not running".</param>
    /// <param name="running">The stand-in is up and bound to <paramref name="boundIp"/>.</param>
    /// <param name="cabIps">Each listed cab folder's PCB address from config.ini.</param>
    public static Line Compute(string mode, bool running, string? boundIp, IReadOnlyList<string?> cabIps)
    {
        var m = (mode ?? "").Trim().ToLowerInvariant();
        if (m == "off") return new("off", NotRunning);
        if (m is not ("local" or "relay")) return new("none", "");
        if (!running) return new("off", NotRunning);
        if (LmLanPick.ParseV4(boundIp) is not { } bound) return new("none", "");   // one LM per cab: no single address to describe
        var cabs = cabIps.Select(LmLanPick.ParseV4).OfType<IPAddress>().ToList();
        var lmLoop = IPAddress.IsLoopback(bound);
        if (cabs.Any(c => IPAddress.IsLoopback(c) != lmLoop)) return new("split", Split);
        if (lmLoop) return new("thispc", ThisPc);
        if (cabs.Count == 1 && cabs[0].Equals(bound)) return new("single", Single);
        if (cabs.Count(c => c.Equals(bound)) == 1) return new("lan", LanShared);   // [2026-12-05] several cabs, the LM shares one's address
        return new("lan", Lan);
    }
}
