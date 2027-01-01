using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Exvs2.CardServer.Local.Net;

/// <summary>Result of one helper process (nmcli, ip, ping, pkexec).</summary>
public sealed record ProcResult(int ExitCode, string Stdout, string Stderr);

/// <summary>Runs a helper process. Production uses <see cref="LmAddressSetup.RunProcess"/>; tests pass a fake.</summary>
public delegate Task<ProcResult> ProcRunner(string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct);

/// <summary>What the LM address setup did. <see cref="Method"/> is networkmanager, pkexec or manual.</summary>
public sealed record LmAddressOutcome(bool Ok, string Method, bool Persistent, bool Live, string Message, string? Detail = null, string? Command = null, string? BackupFile = null, string? Address = null)
{
    /// <summary>[2026-12-02 auto network] The NetworkManager connection that was changed (networkmanager method only).</summary>
    public string? Connection { get; init; }
    /// <summary>[2026-12-02 auto network] Every address this change wrote into that connection (the new ones, and the main
    /// address when it had to be pinned first), so exactly those can be taken back when the network is gone.</summary>
    public IReadOnlyList<string> Written { get; init; } = Array.Empty<string>();
}

/// <summary>
/// [2026-11-28] Linux: give the LM its own IPv4 on the cab's network without sudo. The cab binds this PC's main address,
/// so the LM needs a second one (the cab shows 21-01 if they share one).
/// 1. NetworkManager (nmcli, which talks D-Bus; a normal desktop user is allowed to change their own connection): adds
///    the address to the active connection's static list, keeps <c>ipv4.method</c> as it was and re-applies the device.
///    The address then survives reboots and Wi-Fi reconnects. The connection's current address stays FIRST in the list.
///    That matters: Linux uses the first address of a subnet as the source of broadcasts, and the cab's discovery
///    broadcast must keep coming from the cab's own address. With the LM's address first the LM sees "itself" and
///    the cab shows 21-01.
/// 2. No NetworkManager (or it refuses): <c>pkexec ip addr add</c> (one system password prompt; lasts until reboot).
/// 3. Neither: the exact commands to run by hand.
/// A backup of the connection's settings is written before any change. Callers must only run this with no cab running:
/// re-applying the device can briefly drop network connections, including the LM's.
/// </summary>
public static class LmAddressSetup
{
    public const string DoneNm = "Added {0} to \"{1}\" in NetworkManager. It stays after a reboot or Wi-Fi reconnect. A backup of the connection's settings is in {2}.";
    public const string DonePkexec = "NetworkManager couldn't be used, so {0} was added with a system password prompt instead. It lasts until you reboot or reconnect.";
    public const string SavedNotLive = "Saved {0} in NetworkManager but it isn't applied yet. It takes effect when the connection reconnects.";
    public const string Manual = "The address couldn't be added automatically. Run this in a terminal, then press Start LM:";
    public const string SourceWrong = "Added {0}, but this PC then used it as the source of the cab's broadcasts, which makes the cab show 21-01, so the change was undone and the connection is back as it was. Add the address by hand with the command below instead.";
    public const string AlreadyHere = "This PC already has {0}.";
    public const string Warning =
        "Applying adds the address to your network connection and can briefly drop network connections, including the LM's. Close your cabs first; the Client won't do it while a cab is running.";

    /// <summary>Pick a free address on the primary's subnet. <paramref name="inUse"/> is asked about each candidate (ping / neighbour table); at most 12 are asked.</summary>
    public static async Task<IPAddress?> PickFreeAsync(IPAddress primary, int prefix, IReadOnlyCollection<IPAddress> used, Func<IPAddress, Task<bool>> inUse)
    {
        var taken = used.ToHashSet();
        for (var i = 0; i < 12; i++)
        {
            var c = LanSetupHint.SuggestSecondary(primary, prefix, taken);
            if (c is null) return null;
            if (!await inUse(c)) return c;
            taken.Add(c);
        }
        return null;
    }

    /// <summary>True when something on the LAN answers for this address (ping out of the adapter, or a live neighbour entry).</summary>
    public static async Task<bool> AddressInUseAsync(IPAddress ip, string iface, ProcRunner run, CancellationToken ct = default)
    {
        try
        {
            var ping = await run("ping", new[] { "-c", "1", "-W", "1", "-I", iface, ip.ToString() }, TimeSpan.FromSeconds(4), ct);
            if (ping.ExitCode == 0) return true;
            var neigh = await run("ip", new[] { "neigh", "show", ip.ToString(), "dev", iface }, TimeSpan.FromSeconds(3), ct);
            foreach (var line in neigh.Stdout.Split('\n'))
                if (line.Contains("lladdr", StringComparison.Ordinal) && !line.Contains("FAILED", StringComparison.Ordinal)) return true;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or OperationCanceledException or TimeoutException) { }
        return false;
    }

    /// <param name="iface">Network interface (wlan0, enp3s0).</param>
    /// <param name="primary">This PC's current main address on it (the cab's).</param>
    /// <param name="lm">The address to add for the LM.</param>
    /// <param name="hasAddress">Asks the OS whether the interface now has an address (tests fake it).</param>
    public static Task<LmAddressOutcome> ApplyAsync(string iface, IPAddress primary, IPAddress lm, int prefix, string backupDir,
        ProcRunner run, Func<string, IPAddress, bool> hasAddress, DateTime? now = null, CancellationToken ct = default) =>
        ApplyManyAsync(iface, primary, new[] { lm }, prefix, backupDir, run, hasAddress, now, ct);

    /// <summary>
    /// [2026-11-28] Same as <see cref="ApplyAsync"/> for several addresses at once (Multi-cab IPs on Linux: one per extra cab).
    /// One NetworkManager change and one re-apply for all of them; addresses the interface already has are skipped.
    /// </summary>
    public static async Task<LmAddressOutcome> ApplyManyAsync(string iface, IPAddress primary, IReadOnlyList<IPAddress> adds, int prefix, string backupDir,
        ProcRunner run, Func<string, IPAddress, bool> hasAddress, DateTime? now = null, CancellationToken ct = default, bool allowPrompt = true)
    {
        var tag = new NmTag();
        var o = await ApplyManyCoreAsync(iface, primary, adds, prefix, backupDir, run, hasAddress, now, ct, allowPrompt, tag);
        return tag.Connection is null ? o : o with { Connection = tag.Connection, Written = tag.Written };
    }

    private sealed class NmTag { public string? Connection; public IReadOnlyList<string> Written = Array.Empty<string>(); }

    private static async Task<LmAddressOutcome> ApplyManyCoreAsync(string iface, IPAddress primary, IReadOnlyList<IPAddress> adds, int prefix, string backupDir,
        ProcRunner run, Func<string, IPAddress, bool> hasAddress, DateTime? now, CancellationToken ct, bool allowPrompt, NmTag tag)
    {
        var want = adds.Where(a => !hasAddress(iface, a)).Distinct().ToList();
        var addr = string.Join(", ", (want.Count == 0 ? adds : want).Select(a => a.ToString()));
        var ipCmd = string.Join(" && ", want.Select(a => $"sudo ip addr add {a}/{prefix} dev {iface} noprefixroute"));
        if (want.Count == 0) return new(true, "none", true, true, string.Format(AlreadyHere, addr), null, null, null, addr);
        bool AllHere() => want.All(a => hasAddress(iface, a));
        string? conn = null, backup = null, nmNote = null;
        try
        {
            var plan = await PlanNmAsync(iface, primary, want, prefix, run, ct);
            if (plan.Note is not null) nmNote = plan.Note;
            else
            {
                conn = plan.Connection;
                tag.Connection = conn;
                tag.Written = WrittenBy(plan.Original, plan.NewList);
                Directory.CreateDirectory(backupDir);
                backup = Path.Combine(backupDir, "nm-" + Safe(conn!) + "-bak-" + (now ?? DateTime.Now).ToString("yyyyMMdd-HHmmss") + ".txt");
                await File.WriteAllTextAsync(backup, plan.Settings, ct);
                var mod = await run("nmcli", new[] { "connection", "modify", conn!, "ipv4.addresses", plan.NewList }, TimeSpan.FromSeconds(20), ct);
                if (mod.ExitCode != 0) nmNote = "NetworkManager refused the change (" + First(mod.Stderr) + ").";
                else
                {
                    var re = await run("nmcli", new[] { "device", "reapply", iface }, TimeSpan.FromSeconds(30), ct);
                    var live = re.ExitCode == 0 && await WaitAsync(AllHere, ct);
                    if (live)
                    {
                        // One check that matters: the PC must still send the cab's broadcasts from the cab's own address.
                        if (await SourceIsWrongAsync(run, iface, primary, prefix, ct))
                        {
                            await run("nmcli", new[] { "connection", "modify", conn!, "ipv4.addresses", plan.Original }, TimeSpan.FromSeconds(20), ct);
                            await run("nmcli", new[] { "device", "reapply", iface }, TimeSpan.FromSeconds(30), ct);
                            return new(false, "networkmanager", false, false, string.Format(SourceWrong, addr), "backup: " + backup, ipCmd, backup, addr);
                        }
                        return new(true, "networkmanager", true, true, string.Format(DoneNm, addr, conn, backup), null, null, backup, addr);
                    }
                    // Saved but not applied: try for it right now without waiting for a reconnect.
                    var why = re.ExitCode != 0 ? "reapply: " + First(re.Stderr) : "the address didn't show up";
                    var liveToo = allowPrompt && await AddLive(run, iface, want.Where(a => !hasAddress(iface, a)).ToList(), prefix, ct);
                    if (liveToo && await WaitAsync(AllHere, ct))
                        return new(true, "networkmanager", true, true, string.Format(DoneNm, addr, conn, backup), null, null, backup, addr);
                    return new(true, "networkmanager", true, false, string.Format(SavedNotLive, addr), why, ipCmd, backup, addr);
                }
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or TimeoutException)
        {
            nmNote = "NetworkManager isn't available (" + ex.Message + ").";
        }
        // Fallback: one polkit password prompt, lasts until reboot. Never from a background run (allowPrompt false).
        if (!allowPrompt) return new(false, "manual", false, false, Manual, nmNote, ipCmd, backup, addr);
        try
        {
            var pkOk = true;
            foreach (var one in want)
            {
                var pk = await run("pkexec", PkexecAdd(iface, new[] { one }, prefix), TimeSpan.FromSeconds(90), ct);
                if (pk.ExitCode != 0) { pkOk = false; nmNote += " The password prompt didn't add it" + (pk.ExitCode is 126 or 127 ? " (cancelled or unavailable)" : "") + "."; break; }
            }
            if (pkOk && await WaitAsync(AllHere, ct))
                return new(true, "pkexec", false, true, string.Format(DonePkexec, addr), nmNote, null, backup, addr);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or TimeoutException or InvalidOperationException) { nmNote += " No password prompt is available (" + ex.Message + ")."; }
        return new(false, "manual", false, false, Manual, nmNote, ipCmd, backup, addr);
    }

    /// <summary>One <c>pkexec sh -c</c> adding every address (a single password prompt); one address keeps the plain <c>pkexec ip addr add</c>.</summary>
    static bool SafeIface(string iface) =>
        iface.Length is > 0 and <= 32 && iface.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static IReadOnlyList<string> PkexecAdd(string iface, IReadOnlyList<IPAddress> addrs, int prefix)
    {
        if (!SafeIface(iface)) throw new InvalidOperationException("The network adapter name isn't safe to use.");
        return new[] { "ip", "addr", "add", $"{addrs[0]}/{prefix}", "dev", iface, "noprefixroute" };
    }

    public const string RemovedNm = "Removed {0} from \"{1}\" in NetworkManager. A backup of the connection's settings is in {2}.";
    public const string ManualRemove = "The addresses couldn't be removed automatically. Run this in a terminal:";
    public const string NothingToRemove = "Nothing to remove (already gone).";

    /// <summary>
    /// [2026-11-28] Multi-cab IPs Off on Linux: takes back exactly the addresses On added, from the active NetworkManager
    /// connection, and re-applies it. The connection's other addresses are never touched. An address that is only live (added with
    /// the password prompt) is removed with <c>pkexec ip addr del</c>. Same rule as On: only with no cab running.
    /// </summary>
    public static async Task<LmAddressOutcome> RemoveManyAsync(string iface, IReadOnlyList<IPAddress> remove, int prefix, string backupDir,
        ProcRunner run, Func<string, IPAddress, bool> hasAddress, DateTime? now = null, CancellationToken ct = default)
    {
        var addr = string.Join(", ", remove.Select(a => a.ToString()));
        string? backup = null, note = null;
        try
        {
            var act = await run("nmcli", new[] { "-t", "-f", "NAME,DEVICE", "connection", "show", "--active" }, TimeSpan.FromSeconds(10), ct);
            string? name = null;
            if (act.ExitCode == 0)
                foreach (var line in act.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                { var f = SplitEscaped(line.TrimEnd('\r')); if (f.Count >= 2 && f[1] == iface) { name = f[0]; break; } }
            if (name is not null)
            {
                var cur = await run("nmcli", new[] { "-t", "-f", "ipv4.addresses", "connection", "show", name }, TimeSpan.FromSeconds(10), ct);
                var addrs = "";
                foreach (var line in cur.Stdout.Split('\n'))
                    if (line.StartsWith("ipv4.addresses:", StringComparison.Ordinal)) { addrs = line["ipv4.addresses:".Length..].Trim(); if (addrs == "--") addrs = ""; }
                var list = addrs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                var drop = remove.Select(a => a.ToString()).ToHashSet();
                var keep = list.Where(a => !drop.Contains(a.Split('/')[0])).ToList();
                if (keep.Count != list.Count)
                {
                    var all = await run("nmcli", new[] { "connection", "show", name }, TimeSpan.FromSeconds(10), ct);
                    Directory.CreateDirectory(backupDir);
                    backup = Path.Combine(backupDir, "nm-" + Safe(name) + "-bak-" + (now ?? DateTime.Now).ToString("yyyyMMdd-HHmmss") + "-off.txt");
                    await File.WriteAllTextAsync(backup, all.Stdout, ct);
                    var mod = await run("nmcli", new[] { "connection", "modify", name, "ipv4.addresses", keep.Count == 0 ? "" : string.Join(", ", keep) }, TimeSpan.FromSeconds(20), ct);
                    if (mod.ExitCode != 0) note = "NetworkManager refused the change (" + First(mod.Stderr) + ").";
                    else await run("nmcli", new[] { "device", "reapply", iface }, TimeSpan.FromSeconds(30), ct);
                }
                if (note is null)
                {
                    var still = remove.Where(a => hasAddress(iface, a)).ToList();
                    if (still.Count > 0)
                    {
                        var delOk = SafeIface(iface);
                        foreach (var one in still)
                        {
                            if (!delOk) break;
                            var del = await run("pkexec", new[] { "ip", "addr", "del", $"{one}/{PrefixOf(list, one, prefix)}", "dev", iface }, TimeSpan.FromSeconds(90), ct);
                            if (del.ExitCode != 0) { delOk = false; break; }
                        }
                        if (!delOk) note = "The addresses are still on the adapter (the password prompt didn't remove them).";
                    }
                    if (note is null) return new(true, "networkmanager", true, true, backup is null ? NothingToRemove : string.Format(RemovedNm, addr, name, backup), null, null, backup, addr);
                }
            }
            else note ??= $"NetworkManager has no active connection on {iface}.";
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or TimeoutException)
        {
            note = "NetworkManager isn't available (" + ex.Message + ").";
        }
        var cmd = string.Join(" && ", remove.Select(a => $"sudo ip addr del {a}/{prefix} dev {iface}"));
        return new(false, "manual", false, false, ManualRemove, note, cmd, backup, addr);
    }

    /// <summary>The bare addresses in <paramref name="newList"/> that were not in <paramref name="original"/> (both "a/p, b/p" lists).</summary>
    internal static IReadOnlyList<string> WrittenBy(string original, string newList)
    {
        static List<string> Bare(string l) => l.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(x => x.Split('/')[0]).ToList();
        var was = Bare(original ?? "").ToHashSet();
        return Bare(newList ?? "").Where(a => !was.Contains(a)).ToList();
    }

    public const string RemovedStale = "Took back {0} from \"{1}\" in NetworkManager (a network you're no longer on). A backup of the connection's settings is in {2}.";

    /// <summary>
    /// [2026-12-02 auto network] Takes exactly <paramref name="remove"/> out of one NAMED NetworkManager connection (active or not;
    /// a Wi-Fi you're no longer on still carries what the Client added to it). The connection's other addresses are never
    /// touched and a backup is written first. <paramref name="reapplyIface"/> re-applies that adapter (only when the connection is the
    /// active one and nothing else is about to re-apply it). No prompt, no pkexec: a failure is a plain note and nothing changes.
    /// </summary>
    public static async Task<LmAddressOutcome> RemoveFromProfileAsync(string profile, IReadOnlyList<IPAddress> remove, string backupDir,
        ProcRunner run, string? reapplyIface, DateTime? now = null, CancellationToken ct = default)
    {
        var addr = string.Join(", ", remove.Select(a => a.ToString()));
        try
        {
            var cur = await run("nmcli", new[] { "-t", "-f", "ipv4.addresses", "connection", "show", profile }, TimeSpan.FromSeconds(10), ct);
            if (cur.ExitCode != 0) return new(false, "networkmanager", false, false, "Couldn't read the connection (" + First(cur.Stderr) + ").", null, null, null, addr);
            var addrs = "";
            foreach (var line in cur.Stdout.Split('\n'))
                if (line.StartsWith("ipv4.addresses:", StringComparison.Ordinal)) { addrs = line["ipv4.addresses:".Length..].Trim(); if (addrs == "--") addrs = ""; }
            var list = addrs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            var drop = remove.Select(a => a.ToString()).ToHashSet();
            var keep = list.Where(a => !drop.Contains(a.Split('/')[0])).ToList();
            if (keep.Count == list.Count) return new(true, "none", true, true, NothingToRemove, null, null, null, addr) { Connection = profile };
            var all = await run("nmcli", new[] { "connection", "show", profile }, TimeSpan.FromSeconds(10), ct);
            Directory.CreateDirectory(backupDir);
            var backup = Path.Combine(backupDir, "nm-" + Safe(profile) + "-bak-" + (now ?? DateTime.Now).ToString("yyyyMMdd-HHmmss") + "-off.txt");
            await File.WriteAllTextAsync(backup, all.Stdout, ct);
            var mod = await run("nmcli", new[] { "connection", "modify", profile, "ipv4.addresses", keep.Count == 0 ? "" : string.Join(", ", keep) }, TimeSpan.FromSeconds(20), ct);
            if (mod.ExitCode != 0)
                return new(false, "networkmanager", false, false, "NetworkManager refused the change (" + First(mod.Stderr) + ").", null, null, backup, addr) { Connection = profile };
            if (reapplyIface is not null) await run("nmcli", new[] { "device", "reapply", reapplyIface }, TimeSpan.FromSeconds(30), ct);
            return new(true, "networkmanager", true, reapplyIface is not null, string.Format(RemovedStale, addr, profile, backup), null, null, backup, addr) { Connection = profile };
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or TimeoutException)
        {
            return new(false, "networkmanager", false, false, "NetworkManager isn't available (" + ex.Message + ").", null, null, null, addr);
        }
    }

    private static string PrefixOf(IEnumerable<string> list, IPAddress a, int fallback = 24) =>
        list.FirstOrDefault(x => x.Split('/')[0] == a.ToString())?.Split('/').ElementAtOrDefault(1) ?? fallback.ToString();

    private sealed record NmPlan(string? Connection, string NewList, string Settings, string? Note, string Original = "");

    private static async Task<NmPlan> PlanNmAsync(string iface, IPAddress primary, IReadOnlyList<IPAddress> adds, int prefix, ProcRunner run, CancellationToken ct)
    {
        var act = await run("nmcli", new[] { "-t", "-f", "NAME,DEVICE", "connection", "show", "--active" }, TimeSpan.FromSeconds(10), ct);
        if (act.ExitCode != 0) return new(null, "", "", "NetworkManager isn't answering (" + First(act.Stderr) + ").");
        string? name = null;
        foreach (var line in act.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = SplitEscaped(line.TrimEnd('\r'));
            if (f.Count >= 2 && f[1] == iface) { name = f[0]; break; }
        }
        if (name is null) return new(null, "", "", $"NetworkManager has no active connection on {iface}.");
        var cur = await run("nmcli", new[] { "-t", "-f", "ipv4.method,ipv4.addresses", "connection", "show", name }, TimeSpan.FromSeconds(10), ct);
        if (cur.ExitCode != 0) return new(null, "", "", "Couldn't read the connection (" + First(cur.Stderr) + ").");
        string method = "", addrs = "";
        foreach (var line in cur.Stdout.Split('\n'))
        {
            var i = line.IndexOf(':');
            if (i < 0) continue;
            var k = line[..i]; var v = line[(i + 1)..].Trim();
            if (k == "ipv4.method") method = v; else if (k == "ipv4.addresses") addrs = v == "--" ? "" : v;
        }
        if (method is not ("auto" or "manual")) return new(null, "", "", $"The connection's IPv4 method is \"{method}\", which this can't extend.");
        var list = addrs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        string Bare(string s) => s.Split('/')[0];
        // Keep the cab's address first (see class comment): pin the current main address ahead of the new one.
        if (!list.Any(a => Bare(a) == primary.ToString())) list.Insert(0, $"{primary}/{prefix}");
        foreach (var add in adds) if (!list.Any(a => Bare(a) == add.ToString())) list.Add($"{add}/{prefix}");
        var all = await run("nmcli", new[] { "connection", "show", name }, TimeSpan.FromSeconds(10), ct);
        return new(name, string.Join(", ", list), all.Stdout, null, addrs);
    }

    /// <summary>True when <c>ip route get</c> for the subnet's broadcast says the source is some address other than the cab's.</summary>
    internal static async Task<bool> SourceIsWrongAsync(ProcRunner run, string iface, IPAddress primary, int prefix, CancellationToken ct)
    {
        try
        {
            var b = primary.GetAddressBytes();
            uint ip = (uint)((b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3]);
            uint mask = prefix >= 32 ? uint.MaxValue : uint.MaxValue << (32 - prefix);
            var bc = ip | ~mask;
            var bcast = new IPAddress(new[] { (byte)(bc >> 24), (byte)(bc >> 16), (byte)(bc >> 8), (byte)bc });
            var r = await run("ip", new[] { "-4", "route", "get", bcast.ToString(), "oif", iface }, TimeSpan.FromSeconds(5), ct);
            if (r.ExitCode != 0) return false;
            var m = System.Text.RegularExpressions.Regex.Match(r.Stdout, @"\bsrc (\d+\.\d+\.\d+\.\d+)");
            return m.Success && m.Groups[1].Value != primary.ToString();
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or TimeoutException) { return false; }
    }

    private static async Task<bool> AddLive(ProcRunner run, string iface, IReadOnlyList<IPAddress> addrs, int prefix, CancellationToken ct)
    {
        if (addrs.Count == 0) return true;
        try { return (await run("pkexec", PkexecAdd(iface, addrs, prefix), TimeSpan.FromSeconds(90), ct)).ExitCode == 0; }
        catch (Exception ex) when (ex is Win32Exception or IOException or TimeoutException) { return false; }
    }

    private static async Task<bool> WaitAsync(Func<bool> done, CancellationToken ct)
    {
        for (var i = 0; i < 20; i++)
        {
            if (done()) return true;
            await Task.Delay(250, ct);
        }
        return done();
    }

    /// <summary>nmcli -t escapes ':' and '\' in values with a backslash.</summary>
    internal static List<string> SplitEscaped(string line)
    {
        var res = new List<string>(); var sb = new StringBuilder();
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '\\' && i + 1 < line.Length) { sb.Append(line[++i]); continue; }
            if (line[i] == ':') { res.Add(sb.ToString()); sb.Clear(); continue; }
            sb.Append(line[i]);
        }
        res.Add(sb.ToString());
        return res;
    }

    private static string First(string s) => (s ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "no details";
    private static string Safe(string s) => new(s.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());

    /// <summary>Does this PC's interface carry the address right now?</summary>
    public static bool HostHasAddress(string iface, IPAddress ip)
    {
        try
        {
            return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.Name == iface)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Any(u => u.Address.Equals(ip));
        }
        catch (System.Net.NetworkInformation.NetworkInformationException) { return false; }
    }

    /// <summary>Production process runner: no shell, captured output, hard timeout, system bus address repaired when a parent left it dangling.</summary>
    public static async Task<ProcResult> RunProcess(string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = false, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["LC_ALL"] = "C";
        var bus = Environment.GetEnvironmentVariable("DBUS_SYSTEM_BUS_ADDRESS");
        if (bus is { Length: > 0 } && bus.StartsWith("unix:path=", StringComparison.Ordinal) && !File.Exists(bus["unix:path=".Length..]))
            psi.Environment.Remove("DBUS_SYSTEM_BUS_ADDRESS");
        using var p = Process.Start(psi) ?? throw new IOException("couldn't start " + file);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var o = p.StandardOutput.ReadToEndAsync(cts.Token); var e = p.StandardError.ReadToEndAsync(cts.Token);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch (InvalidOperationException) { } if (ct.IsCancellationRequested) throw; throw new TimeoutException(file + " took too long"); }
        return new(p.ExitCode, await o, await e);
    }
}
