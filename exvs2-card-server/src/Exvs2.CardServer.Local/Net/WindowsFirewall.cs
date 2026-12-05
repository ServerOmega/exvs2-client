namespace Exvs2.CardServer.Local.Net;

/// <summary>[2026-11-30] Read-only look at whether Windows already allows the LM's UDP ports. Tests pass a snapshot;
/// production may be unknown (the Client never requires admin just to look).</summary>
public sealed record WindowsFirewallSnapshot(bool Available, bool HasLmAllow, string? Detail = null);

public sealed record WindowsFirewallHint(bool LikelyBlocked, bool Unknown, IReadOnlyList<string> Commands, string Message, string? RuleName = null)
{
    public static readonly WindowsFirewallHint None = new(false, false, Array.Empty<string>(), "");
}

/// <summary>
/// [2026-11-30] Windows firewall helper for the stand-in LM's UDP ports (48000 and 49000–49015). The Client never
/// runs these commands itself; Quick start can apply them through one already-elevated helper prompt after a confirm.
/// </summary>
public static class WindowsFirewall
{
    public const string RuleName = "EXVS2 Client LM UDP";
    public const int SessionPort = LinuxFirewall.SessionPort, DiscoveryPort = LinuxFirewall.DiscoveryPort, DiscoverySeats = LinuxFirewall.DiscoverySeats;

    public const string BlockedMessage =
        "This PC's firewall may block the LM's UDP ports (48000 and 49000–49015). That can show as 21-31 after a cab starts. Confirm to add a scoped allow rule (the Client itself is not run as administrator).";
    public const string UnknownMessage =
        "This PC's firewall couldn't be checked. If a cab starts and the LM never hears it (21-31), confirm to add a scoped allow rule for the LM's UDP ports.";

    public static WindowsFirewallHint Inspect(WindowsFirewallSnapshot? snap, int sessionPort = SessionPort, int discoveryPort = DiscoveryPort, int seats = DiscoverySeats)
    {
        seats = seats is < 1 or > 16 ? DiscoverySeats : seats;
        var cmds = Commands(sessionPort, discoveryPort, discoveryPort + seats - 1);
        if (snap is null || !snap.Available) return new(false, true, cmds, UnknownMessage, RuleName);
        if (snap.HasLmAllow) return WindowsFirewallHint.None;
        return new(true, false, cmds, BlockedMessage, RuleName);
    }

    public static IReadOnlyList<string> Commands(int sessionPort = SessionPort, int discoveryPort = DiscoveryPort, int discLast = DiscoveryPort + DiscoverySeats - 1) =>
        new[]
        {
            $"New-NetFirewallRule -DisplayName '{RuleName}' -Direction Inbound -Action Allow -Protocol UDP -LocalPort {sessionPort},{discoveryPort}-{discLast} -Profile Private,Domain",
        };

    /// <summary>PowerShell for one elevated helper. Only fixed port numbers and the constant rule name go in.</summary>
    public static string ApplyScript(string resultFile, int sessionPort = SessionPort, int discoveryPort = DiscoveryPort, int seats = DiscoverySeats)
    {
        seats = seats is < 1 or > 16 ? DiscoverySeats : seats;
        var last = discoveryPort + seats - 1;
        var path = resultFile.Replace("'", "''");
        return string.Join("\n", new[]
        {
            "$ErrorActionPreference='Stop'",
            "$res=[ordered]@{ ok=$false; created=$false; errors=@() }",
            "try {",
            $"  if (Get-NetFirewallRule -DisplayName '{RuleName}' -ErrorAction SilentlyContinue) {{ $res.ok=$true }}",
            "  else {",
            $"    New-NetFirewallRule -DisplayName '{RuleName}' -Direction Inbound -Action Allow -Protocol UDP -LocalPort {sessionPort},{discoveryPort}-{last} -Profile Private,Domain | Out-Null",
            "    $res.ok=$true; $res.created=$true",
            "  }",
            "} catch { $res.errors += $_.Exception.Message }",
            $"$res | ConvertTo-Json -Compress | Set-Content -Encoding UTF8 -LiteralPath '{path}'",
            "",
        });
    }
}
