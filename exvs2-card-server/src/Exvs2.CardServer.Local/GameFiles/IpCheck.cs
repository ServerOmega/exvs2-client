namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>Read-only address checks for one game folder (Game folders page). Messages never contain the addresses
/// themselves. Nothing here changes an adapter: adding an IP to Windows is left to the operator.</summary>
public static class IpCheck
{
    public sealed record Result(string Level, string Text);

    public static List<Result> Check(string? pcbIp, string? lmIp, IReadOnlyCollection<string> thisPc, string? builtInLmIp, bool builtInLmRunning, IEnumerable<string?> otherCabPcbIps)
        => Check(pcbIp, lmIp, thisPc, builtInLmIp, builtInLmRunning, otherCabPcbIps, realLm: true, snowLmIp: null);

    /// <param name="lmIp">lmnfig.ini [config] IpAddress: the REAL LM's own address (its config file), not where the cab
    /// looks for the LM. [2026-11-19] Only checked when <paramref name="realLm"/> (built-in LM off, or "another LM or
    /// relay is already running"); with the built-in LM it's irrelevant and gets no warning.</param>
    /// <param name="snowLmIp">SnowLauncher.ini [Game_Config] LM_IpAddress, if that file has it.</param>
    public static List<Result> Check(string? pcbIp, string? lmIp, IReadOnlyCollection<string> thisPc, string? builtInLmIp, bool builtInLmRunning, IEnumerable<string?> otherCabPcbIps,
        bool realLm, string? snowLmIp)
    {
        var r = new List<Result>();
        static string N(string? s) => (s ?? "").Trim();
        bool Local(string ip) => thisPc.Any(a => a == ip);
        var pcb = N(pcbIp); var lm = N(lmIp); var snow = N(snowLmIp);
        if (pcb == "") r.Add(new("warn", "config.ini has no cab (PCB) IP."));
        else if (!GameOptions.IsIPv4(pcb)) r.Add(new("bad", "The cab (PCB) IP in config.ini isn't an IPv4 address."));
        else if (!Local(pcb)) r.Add(new("warn", "The cab (PCB) IP isn't an address of this PC right now. The cab binds it, so it must be an address of this PC before you start the cab. Press Use this PC's address to point it at one this PC already has (previewed and backed up first)."));
        if (realLm)
        {
            if (lm == "") r.Add(new("warn", "lmnfig.ini has no real LM IP."));
            else if (!GameOptions.IsIPv4(lm)) r.Add(new("bad", "The real LM IP in lmnfig.ini isn't an IPv4 address."));
            else
            {
                if (lm == pcb) r.Add(new("bad", "The cab IP and the real LM IP are the same. The LM needs its own address, or the cab can't connect (21-01)."));
                if (builtInLmRunning && GameOptions.IsIPv4(N(builtInLmIp)) && N(builtInLmIp) != lm)
                    r.Add(new("warn", "The real LM's address in lmnfig.ini differs from the address the built-in LM is using."));
                else if (!Local(lm)) r.Add(new("info", "The real LM IP isn't an address of this PC. Fine if the LM runs on another PC."));
                if (snow != "" && GameOptions.IsIPv4(snow) && snow != lm)
                    r.Add(new("warn", "SnowLauncher.ini's LM_IpAddress differs from the real LM IP in lmnfig.ini. SnowLauncher may write its value back when it starts the game."));
            }
        }
        if (pcb != "" && otherCabPcbIps.Any(o => N(o) == pcb)) r.Add(new("bad", "Another game folder uses the same cab (PCB) IP. Each cab needs its own address."));
        if (r.Count == 0) r.Add(new("ok", realLm
            ? "Addresses look right: the cab IP is on this PC and the real LM IP is separate" + (builtInLmRunning ? " and matches the built-in LM." : ".")
            : "Addresses look right: the cab IP is on this PC" + (builtInLmRunning ? " and the built-in LM is running." : ".")));
        return r;
    }
}
