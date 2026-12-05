using System.Net;
using System.Text.Json;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Local.Net;

/// <summary>What Multi-cab IPs On added on Linux, so Off takes back exactly that. data/multicab-ips-linux.json.</summary>
public sealed class LinuxMultiCabState
{
    public bool On { get; set; }
    public DateTimeOffset At { get; set; }
    public string Adapter { get; set; } = "";
    public int Prefix { get; set; } = 24;
    public List<string> Added { get; set; } = new();
}

/// <summary>
/// [2026-11-28] Multi-cab IPs on Linux. Every cab binds its own config.ini IpAddress, and on Linux an address the PC doesn't have
/// can't be bound at all, so cabs 2..N never came up. This plans which cab addresses are missing from this PC's LAN adapter (only
/// ones on the same subnet as the PC's main address can be added) and keeps the state file for Off. The change itself is
/// <see cref="LmAddressSetup.ApplyManyAsync"/> (NetworkManager, no sudo; the main address stays first in the list).
/// </summary>
public static class LinuxMultiCabIps
{
    public const string StateFile = "multicab-ips-linux.json";
    public const string NotValid = "{0} is not a valid IPv4 address.";
    public const string OffNetwork = "{0} is not on this PC's network ({1}), so it can't be added to the adapter. Give the cab an address on that network (Game folders → Network).";
    public const string Duplicate = "{0} is used by more than one cab. Each cab needs its own address.";
    public const string NothingToAdd = "Nothing to add: every cab address is already on this PC.";
    public const string NoLan = "This PC has no usable LAN address to add the cab addresses to.";
    public const string CabRunning = "Close your cabs first. Changing this PC's addresses can briefly drop network connections, including the LM's, so it is only done when no cab is running.";
    public const string NotOn = "Multi-cab IPs aren't on, so there is nothing to take back.";
    public const string LinuxNote = "These addresses are added to your network connection in NetworkManager (no password normally) and stay after a reboot until you turn this off.";

    public sealed record Row(string Folder, string Ip, int? Seat, string Role, string State, string Note);
    public sealed record PlanView(IReadOnlyList<Row> Rows, IReadOnlyList<string> ToAdd, IReadOnlyList<string> Problems, IReadOnlyList<string> Notes, string? Adapter, string? Primary, int Prefix, bool SingleCab = false);

    public static string StatePath(string dataDir) => Path.Combine(dataDir, StateFile);

    public static LinuxMultiCabState LoadState(string dataDir)
    {
        try { return File.Exists(StatePath(dataDir)) ? JsonSerializer.Deserialize<LinuxMultiCabState>(File.ReadAllText(StatePath(dataDir)), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    public static void SaveState(string dataDir, LinuxMultiCabState s)
    {
        Directory.CreateDirectory(dataDir);
        var tmp = StatePath(dataDir) + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        File.Move(tmp, StatePath(dataDir), true);
    }

    /// <summary>Which cab/LM addresses this PC has, which can be added, and why not otherwise.</summary>
    public static PlanView Plan(IReadOnlyList<CabIpNeed> needs, IReadOnlyList<LmLanCandidate> adapters, LinuxMultiCabState state)
    {
        var problems = new List<string>(); var notes = new List<string>(); var rows = new List<Row>(); var toAdd = new List<string>();
        var usable = adapters.Where(LmLanPick.Usable).ToList();
        var primary = LanSetupHint.PrimaryOf(usable);
        var onPc = adapters.Select(a => a.Address.ToString()).ToHashSet();
        var single = MultiCabIps.IsSingleCab(needs);
        // [2026-12-04] A shared cab address never blocks: CabIpRepair gives the later cab its own before this plan is made.
        if (primary is null && !single) problems.Add(NoLan);
        var prefix = primary is { PrefixLength: > 0 and <= 32 } ? primary.PrefixLength : 24;
        foreach (var n in needs)
        {
            var ip = n.Ip.Trim();
            var parsed = LmLanPick.ParseV4(ip);
            string st, note = "";
            if (parsed is null) { st = "bad"; note = string.Format(NotValid, ip); problems.Add(note); }
            else if (onPc.Contains(ip)) st = state.On && state.Added.Contains(ip) ? "added" : "present";
            else if (primary is not null && SameSubnet(primary.Address, parsed, prefix)) { st = "missing"; if (!toAdd.Contains(ip)) toAdd.Add(ip); }
            else if (single)
            {
                st = "present";
                note = MultiCabIps.SingleCabNote;
            }
            else
            {
                st = "bad";
                note = string.Format(OffNetwork, ip, primary is null ? "?" : SubnetText(primary.Address, prefix));
                problems.Add(note);
            }
            rows.Add(new(n.Folder, ip, n.Seat, n.Role, st, note));
        }
        if (single) { problems.Clear(); toAdd.Clear(); notes.Insert(0, MultiCabIps.SingleCabNote); }
        else if (toAdd.Count == 0 && problems.Count == 0 && needs.Count > 0) notes.Add(NothingToAdd);
        if (!single) notes.Add(LinuxNote);
        return new(rows, toAdd, problems, notes, primary?.Interface, primary?.Address.ToString(), prefix, single);
    }

    public static bool SameSubnet(IPAddress a, IPAddress b, int prefix)
    {
        var x = a.GetAddressBytes(); var y = b.GetAddressBytes();
        if (x.Length != 4 || y.Length != 4) return false;
        uint ux = (uint)((x[0] << 24) | (x[1] << 16) | (x[2] << 8) | x[3]), uy = (uint)((y[0] << 24) | (y[1] << 16) | (y[2] << 8) | y[3]);
        var mask = prefix >= 32 ? uint.MaxValue : prefix <= 0 ? 0u : uint.MaxValue << (32 - prefix);
        return (ux & mask) == (uy & mask);
    }

    public static string SubnetText(IPAddress a, int prefix)
    {
        var x = a.GetAddressBytes();
        uint u = (uint)((x[0] << 24) | (x[1] << 16) | (x[2] << 8) | x[3]);
        var mask = prefix >= 32 ? uint.MaxValue : prefix <= 0 ? 0u : uint.MaxValue << (32 - prefix);
        var n = u & mask;
        return $"{n >> 24}.{(n >> 16) & 255}.{(n >> 8) & 255}.{n & 255}/{prefix}";
    }
}
