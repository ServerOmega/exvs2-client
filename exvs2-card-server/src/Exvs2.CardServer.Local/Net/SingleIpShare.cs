namespace Exvs2.CardServer.Local.Net;

/// <summary>
/// [2026-12-03] Single IP without admin: one cab and the stand-in LM on this PC's ordinary network address, with no extra
/// address and no system change. On Windows the stand-in binds the wildcard address with SO_REUSEADDR next to the cab's
/// own bind (nothing to write in the cab). On Linux (Wine/Proton) the cab's UDP 49000 bind can't be shared, so the hook
/// key <see cref="HookKey"/> makes the cab also send its LM discovery to <see cref="AltPort"/>, where the stand-in listens.
/// </summary>
public static class SingleIpShare
{
    public const string HookKey = "LmDiscoveryAltPort";
    public const ushort AltPort = 49001;

    /// <summary>True where the cab runs under Wine/Proton and needs the hook key (Linux and other non-Windows hosts).</summary>
    public static bool NeedsHookKey(bool windows) => !windows;
    public static bool NeedsHookKey() => NeedsHookKey(OperatingSystem.IsWindows());

    /// <summary>The discovery port the stand-in listens on when it shares the cab's address: 0 (the game's own, shared) on Windows.</summary>
    public static ushort StandInAltPort(bool windows) => NeedsHookKey(windows) ? AltPort : (ushort)0;

    /// <summary>Whether a hook ini value turns the copy on (any port other than 0 / 49000 / blank).</summary>
    public static bool HookKeyOn(string? value) =>
        ushort.TryParse((value ?? "").Trim(), out var p) && p != 0 && p != 49000;

    public const string WaitingForCab = "Press Play. This turns green once your cab finds the LM.";
    public const string CabFound = "Your cab found the stand-in LM on this PC's network address.";
    public const string NoHookKey = "The cab isn't set to reach the LM on this PC's address yet. Press Fix.";
    public const string NoCabHello = "Your cab is running but hasn't found the LM. Close the cab, press Fix, then Play again.";
    /// <summary>[2026-12-14] The card server did see the cab, so the game is up; the LM never heard it.</summary>
    public const string NoCabHelloReached = "Your cab reached the Client but hasn't found the LM. Close the cab, press Fix, then Play again.";
    public const string NoCabHelloVpnTip = "If it still fails, turn off any VPN and allow vsac29_Release.exe and exvs2-client.exe through Windows Firewall on both Private and Public networks.";
    public static string NoLmHello(bool windows) => windows ? NoCabHelloReached + " " + NoCabHelloVpnTip : NoCabHelloReached;
}
