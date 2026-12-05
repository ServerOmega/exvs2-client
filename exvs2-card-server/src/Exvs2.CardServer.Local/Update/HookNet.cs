namespace Exvs2.CardServer.Local.Update;

/// <summary>
/// [2026-12-02 version compatibility] One hook build's netcode protocol. <see cref="Proto"/> is the protocol it speaks
/// (1, 2, 3 …; 0 = not known); <see cref="Min"/>..<see cref="Max"/> is the range of protocols it can still play against.
/// Two builds can be in the same match when each one's own protocol is inside the other's range.
/// </summary>
public readonly record struct HookNet(int Proto, int Min, int Max)
{
    public static readonly HookNet Unknown = new(0, 0, 0);
    public bool Known => Proto > 0;

    /// <summary>Clamps to something sane: 0 = unknown, otherwise 1..1000 with Min ≤ Proto ≤ Max (Min/Max default to Proto).</summary>
    public static HookNet Make(int proto, int? min = null, int? max = null)
    {
        if (proto <= 0 || proto > 1000) return Unknown;
        var lo = Math.Clamp(min is > 0 ? min.Value : proto, 1, proto);
        var hi = Math.Clamp(max is > 0 ? max.Value : proto, proto, 1000);
        return new(proto, lo, hi);
    }

    /// <summary>True when both builds know their protocol and each is inside the other's range.</summary>
    public static bool Compatible(HookNet a, HookNet b) => !a.Known || !b.Known || (b.Proto >= a.Min && b.Proto <= a.Max && a.Proto >= b.Min && a.Proto <= b.Max);

    /// <summary>What one Client with several game folders offers: every folder's build has to be able to play whoever it meets,
    /// so the window is the overlap of all of them and the protocol is the lowest. <see cref="Conflict"/> = no overlap
    /// (two cabs of this Client could not play each other).</summary>
    public static (HookNet Net, bool Conflict) Combine(IEnumerable<HookNet> builds)
    {
        var known = builds.Where(b => b.Known).ToList();
        if (known.Count == 0) return (Unknown, false);
        var proto = known.Min(b => b.Proto);
        var lo = known.Max(b => b.Min);
        var hi = known.Min(b => b.Max);
        if (lo > hi) return (new HookNet(proto, proto, proto), true);
        return (new HookNet(proto, Math.Min(lo, proto), Math.Max(hi, proto)), false);
    }
}

/// <summary>What this Client tells a matchmaker about its hook: the build's version text and netcode protocol window.</summary>
public sealed record HookNetReport(string Version, HookNet Net, bool Conflict)
{
    public static readonly HookNetReport None = new("", HookNet.Unknown, false);
    public bool Any => Version.Length > 0 || Net.Known;
}
