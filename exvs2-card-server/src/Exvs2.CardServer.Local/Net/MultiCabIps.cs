using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Exvs2.CardServer.Local.Net;

/// <summary>Runs PowerShell. <see cref="Run"/> is a normal process; <see cref="RunElevated"/> shows ONE UAC prompt.</summary>
public interface IPowerShell
{
    PsResult Run(string script, TimeSpan timeout);
    /// <summary>Runs a script file elevated and returns what it wrote to <paramref name="resultFile"/>.</summary>
    PsResult RunElevated(string scriptFile, string resultFile, TimeSpan timeout);
    /// <summary>Runs a script file elevated only if its SHA-256 matches <paramref name="expectedSha256"/>.</summary>
    PsResult RunElevated(string scriptFile, string resultFile, TimeSpan timeout, string? expectedSha256) => RunElevated(scriptFile, resultFile, timeout);
}
public sealed record PsResult(int ExitCode, string Output, bool Cancelled = false);

public sealed class WindowsPowerShell : IPowerShell
{
    /// <summary>Tests only: the admin step is declined without ever showing a UAC prompt (the test assembly sets this for every test).</summary>
    internal static bool NeverElevate { get; set; }

    public static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>Builds the elevated PowerShell command line: verifies the script file is not a reparse point and matches
    /// <paramref name="expectedSha256"/> before executing its bytes from memory, closing the TOCTOU window during UAC.</summary>
    public static string BuildElevatedArguments(string scriptFile, string expectedSha256)
    {
        var hash = (expectedSha256 ?? "").Trim().ToLowerInvariant();
        if (hash.Length != 64 || !hash.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
            throw new ArgumentException("expectedSha256 must be 64 lowercase hex characters.", nameof(expectedSha256));
        var qp = "'" + scriptFile.Replace("'", "''") + "'";
        var loader =
            "$ErrorActionPreference='Stop';" +
            $"$p={qp};" +
            "if((Get-Item -LiteralPath $p -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'refused reparse point'};" +
            "$b=[IO.File]::ReadAllBytes($p);" +
            "$h=[BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($b)).Replace('-','').ToLowerInvariant();" +
            $"if($h -ne '{hash}'){{throw 'script hash mismatch'}};" +
            "&([scriptblock]::Create([Text.Encoding]::UTF8.GetString($b).TrimStart([char]0xFEFF)))";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(loader));
        return $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}";
    }

    public PsResult Run(string script, TimeSpan timeout)
    {
        if (!OperatingSystem.IsWindows()) return new(1, "Multi-cab IPs work on Windows only.");
        var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8 };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes("[Console]::OutputEncoding=[Text.Encoding]::UTF8;" + script)) }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit((int)timeout.TotalMilliseconds)) { try { p.Kill(true); } catch { } return new(1, "PowerShell took too long."); }
        return new(p.ExitCode, o.Result + (p.ExitCode != 0 ? e.Result : ""));
    }

    public PsResult RunElevated(string scriptFile, string resultFile, TimeSpan timeout) =>
        RunElevated(scriptFile, resultFile, timeout, expectedSha256: null);

    public PsResult RunElevated(string scriptFile, string resultFile, TimeSpan timeout, string? expectedSha256)
    {
        if (!OperatingSystem.IsWindows()) return new(1, "Multi-cab IPs work on Windows only.");
        if (NeverElevate) return new(1, "", Cancelled: true);
        try { File.Delete(resultFile); } catch { }
        var hash = string.IsNullOrWhiteSpace(expectedSha256) ? Sha256Hex(File.ReadAllBytes(scriptFile)) : expectedSha256;
        var psi = new ProcessStartInfo("powershell.exe", BuildElevatedArguments(scriptFile, hash))
        { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        try
        {
            using var p = Process.Start(psi)!;
            if (!p.WaitForExit((int)timeout.TotalMilliseconds)) return new(1, "The admin step took too long.");
            return new(p.ExitCode, File.Exists(resultFile) ? File.ReadAllText(resultFile) : "");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return new(1, "", Cancelled: true); }   // UAC: No
    }
}

// ---------- model ----------
public sealed class NicAddress { public string Ip { get; set; } = ""; public int Prefix { get; set; } public bool SkipAsSource { get; set; } public string Origin { get; set; } = ""; public string State { get; set; } = ""; }
public sealed class NicInfo
{
    public int Index { get; set; }
    public string Alias { get; set; } = "";
    public string Guid { get; set; } = "";
    public bool Dhcp { get; set; }
    public bool Virtual { get; set; }
    public List<string> Gateway { get; set; } = new();
    public List<string> Dns { get; set; } = new();
    public List<NicAddress> Addresses { get; set; } = new();
    /// <summary>Addresses saved in Windows' persistent store (made by the user or another tool; never removed here).</summary>
    public List<string> Persistent { get; set; } = new();
}
/// <summary>One address a cab (or the LM) binds, from that folder's config.ini / lmnfig.ini.</summary>
public sealed record CabIpNeed(string Folder, string Ip, int? Seat, string Role);

/// <summary>What the Client changed, so Off undoes exactly that. data/multicab-ips.json.</summary>
public sealed class MultiCabState
{
    public bool On { get; set; }
    public DateTimeOffset At { get; set; }
    public string AdapterGuid { get; set; } = "";
    public int AdapterIndex { get; set; }
    public string AdapterAlias { get; set; } = "";
    public int Prefix { get; set; }
    public List<string> Added { get; set; } = new();
    public List<string> SkipFixed { get; set; } = new();
    public bool DhcpConverted { get; set; }
    /// <summary>[2026-11-30] True when On also wrote PersistentStore so the addresses stay after a reboot (Quick start).</summary>
    public bool Persist { get; set; }
    /// <summary>The adapter as it was before On (by adapter id): DHCP, addresses, gateway, DNS.</summary>
    public NicInfo? Snapshot { get; set; }
}

public sealed record IpRow(string Folder, string Ip, int? Seat, string Role, string State, string Note);
public sealed record IpPlan(string? Adapter, string? AdapterGuid, int? AdapterIndex, int Prefix, bool Dhcp, IReadOnlyList<IpRow> Rows,
    IReadOnlyList<string> ToAdd, IReadOnlyList<string> SkipFixCandidates, IReadOnlyList<string> Problems, IReadOnlyList<string> Notes,
    bool SingleCab = false)
{
    public bool CanTurnOn => !SingleCab && Problems.Count == 0 && ToAdd.Count > 0;
}


/// <summary>
/// [2026-11-21] "Multi-cab IPs": several cabs on one PC each bind their own IPv4 (config.ini IpAddress), so those
/// addresses must exist on the adapter. On adds only the missing ones with New-NetIPAddress -SkipAsSource $true
/// -PolicyStore ActiveStore (gone after a restart, so a crash can't leave the PC changed), after a ping and a Windows
/// duplicate-address check, through one elevated helper script (one UAC prompt). Off removes only what On added.
/// Addresses the user made are never removed. DHCP adapters need the experimental convert-to-static path.
/// </summary>
public sealed class MultiCabIps
{
    public const string StateFile = "multicab-ips.json";
    public const string RestoreTask = "EXVS2 Multi-cab IPs restore";
    public const string AdminDeclinedMessage = "Admin permission was declined; no IPs were changed.";
    public const string SingleCabNote = "A single-cab setup uses this PC's network address. Nothing is added or removed here.";
    public static bool IsSingleCab(IEnumerable<CabIpNeed> needs) => needs.Count(n => string.Equals(n.Role, "cab", StringComparison.OrdinalIgnoreCase)) < 2;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _dataDir;
    private readonly IPowerShell _ps;
    private readonly Func<DateTimeOffset> _now;

    public MultiCabIps(string dataDir, IPowerShell? ps = null, Func<DateTimeOffset>? now = null)
    { _dataDir = dataDir; _ps = ps ?? new WindowsPowerShell(); _now = now ?? (() => DateTimeOffset.Now); }

    private string StatePath => Path.Combine(_dataDir, StateFile);
    public MultiCabState LoadState()
    {
        try { return File.Exists(StatePath) ? JsonSerializer.Deserialize<MultiCabState>(File.ReadAllText(StatePath), Json) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }
    private void SaveState(MultiCabState s)
    {
        Directory.CreateDirectory(_dataDir);
        var tmp = StatePath + ".tmp"; File.WriteAllText(tmp, JsonSerializer.Serialize(s, Json)); File.Move(tmp, StatePath, true);
    }

    // ---------- read ----------
    public const string ReadScript = """
$ErrorActionPreference='SilentlyContinue'
$out = foreach($i in (Get-NetIPInterface -AddressFamily IPv4 | Where-Object { $_.ConnectionState -eq 'Connected' -and $_.InterfaceAlias -notlike 'Loopback*' })) {
  $ad = Get-NetAdapter -InterfaceIndex $i.ifIndex
  [pscustomobject]@{
    index = [int]$i.ifIndex; alias = "$($i.InterfaceAlias)"; guid = "$($ad.InterfaceGuid)"; dhcp = ("$($i.Dhcp)" -eq 'Enabled'); virtual = [bool]$ad.Virtual
    gateway = @(Get-NetRoute -InterfaceIndex $i.ifIndex -DestinationPrefix '0.0.0.0/0' | ForEach-Object { "$($_.NextHop)" })
    dns = @((Get-DnsClientServerAddress -InterfaceIndex $i.ifIndex -AddressFamily IPv4).ServerAddresses)
    addresses = @(Get-NetIPAddress -InterfaceIndex $i.ifIndex -AddressFamily IPv4 | ForEach-Object { [pscustomobject]@{ ip = "$($_.IPAddress)"; prefix = [int]$_.PrefixLength; skipAsSource = [bool]$_.SkipAsSource; origin = "$($_.PrefixOrigin)"; state = "$($_.AddressState)" } })
    persistent = @(Get-NetIPAddress -InterfaceIndex $i.ifIndex -AddressFamily IPv4 -PolicyStore PersistentStore | ForEach-Object { "$($_.IPAddress)" })
  }
}
ConvertTo-Json -InputObject @($out) -Depth 5 -Compress
""";

    public static List<NicInfo> ParseAdapters(string json)
    {
        json = (json ?? "").Trim();
        if (json.Length == 0) return new();
        using var d = JsonDocument.Parse(json);
        var arr = d.RootElement.ValueKind == JsonValueKind.Array ? d.RootElement.EnumerateArray().ToList() : new List<JsonElement> { d.RootElement };
        return arr.Select(e => JsonSerializer.Deserialize<NicInfo>(e.GetRawText(), Json)!).Where(n => n is not null).ToList();
    }

    static readonly object CacheMu = new();
    static (DateTime At, List<NicInfo> Nics)? _cache;

    /// <summary>
    /// [2026-12-05 settings freeze] For pages that only look: the adapters from the last read when it is under
    /// <paramref name="maxAge"/> old, so opening or refreshing Cabs does not run the PowerShell script every time. A read that
    /// fails is not remembered. Turning the addresses on or off always reads fresh (<see cref="ReadAdapters"/>).
    /// </summary>
    public List<NicInfo> ReadAdaptersCached(TimeSpan maxAge)
    {
        lock (CacheMu)
        {
            if (_cache is { } c && DateTime.UtcNow - c.At < maxAge) return c.Nics;
        }
        var nics = ReadAdapters();
        lock (CacheMu) _cache = (DateTime.UtcNow, nics);
        return nics;
    }

    /// <summary>Forget the remembered adapters (after the addresses were changed, or a test).</summary>
    public static void ForgetCachedAdapters() { lock (CacheMu) _cache = null; }

    public List<NicInfo> ReadAdapters()
    {
        var r = _ps.Run(ReadScript, TimeSpan.FromSeconds(30));
        if (r.ExitCode != 0) throw new InvalidOperationException("Couldn't read this PC's network adapters: " + r.Output.Trim());
        var nics = ParseAdapters(r.Output);
        lock (CacheMu) _cache = (DateTime.UtcNow, nics);
        return nics;
    }

    // ---------- plan (pure) ----------
    public static bool OnSubnet(IPAddress a, IPAddress b, int prefix)
    {
        if (prefix is < 1 or > 32) return false;
        var x = BitConverter.ToUInt32(a.GetAddressBytes().Reverse().ToArray()); var y = BitConverter.ToUInt32(b.GetAddressBytes().Reverse().ToArray());
        var m = prefix == 32 ? uint.MaxValue : ~(uint.MaxValue >> prefix);
        return (x & m) == (y & m);
    }
    public static IPAddress? V4(string? s) => IPAddress.TryParse((s ?? "").Trim(), out var a) && a.AddressFamily == AddressFamily.InterNetwork && s!.Trim().Split('.').Length == 4 ? a : null;

    public static IpPlan Plan(IReadOnlyList<CabIpNeed> needs, IReadOnlyList<NicInfo> nics, MultiCabState state, bool convertDhcp = false)
    {
        var problems = new List<string>(); var notes = new List<string>(); var rows = new List<IpRow>(); var toAdd = new List<string>();
        var valid = needs.Where(n => V4(n.Ip) is not null).ToList();
        foreach (var n in needs.Where(n => V4(n.Ip) is null)) rows.Add(new(n.Folder, n.Ip, n.Seat, n.Role, "bad", "Not an IPv4 address in the folder's ini file."));
        // [2026-12-04] Two cabs on one address never block this section: the Client gives the later cab its own address by itself
        // (CabIpRepair) before this plan is made, so a clash that is still here is only waiting for a game to close.
        // the adapter on the cabs' subnet: real before virtual, with a gateway first
        NicInfo? nic = null; int prefix = 24;
        foreach (var n in nics.OrderBy(n => n.Virtual).ThenByDescending(n => n.Gateway.Count > 0))
        {
            var hit = n.Addresses.FirstOrDefault(a => V4(a.Ip) is { } ip && valid.Any(v => OnSubnet(ip, V4(v.Ip)!, a.Prefix)));
            if (hit is not null) { nic = n; prefix = hit.Prefix; break; }
        }
        var present = nics.SelectMany(n => n.Addresses.Select(a => a.Ip)).ToHashSet();
        foreach (var n in valid)
        {
            var mine = state.On && state.Added.Contains(n.Ip);
            if (present.Contains(n.Ip)) rows.Add(new(n.Folder, n.Ip, n.Seat, n.Role, mine ? "added" : "present", mine ? "Added by the Client (gone after a restart)." : "Already on this PC (yours; never removed)."));
            else if (nic is null || !OnSubnet(V4(n.Ip)!, V4(nic.Addresses.First(a => a.Prefix == prefix).Ip)!, prefix))
                rows.Add(new(n.Folder, n.Ip, n.Seat, n.Role, IsSingleCab(needs) ? "present" : "bad",
                    IsSingleCab(needs) ? SingleCabNote : "No adapter on this PC is on that address's network."));
            else { rows.Add(new(n.Folder, n.Ip, n.Seat, n.Role, "missing", "Missing: On adds it.")); if (!toAdd.Contains(n.Ip)) toAdd.Add(n.Ip); }
        }
        var single = IsSingleCab(needs);
        if (nic is null && valid.Count > 0 && !single) problems.Add("No network adapter on this PC is on the cabs' network. Check the cab IPs in Game folders.");
        if (nic is not null && nic.Dhcp)
        {
            if (!convertDhcp) problems.Add($"{nic.Alias} gets its address from the router (DHCP). Windows can't add extra addresses next to DHCP. Use the experimental convert-to-static option, or give this PC a fixed address in Windows first.");
            else notes.Add("Experimental: the adapter is switched from DHCP to the same address as a fixed one, with the same gateway and DNS. The network drops for a few seconds. A startup task turns DHCP back on after a restart, and Off does it right away.");
            if (nic.Gateway.Count == 0 && convertDhcp) problems.Add("The adapter has no gateway to copy, so converting to a fixed address isn't safe.");
        }
        // SkipAsSource fix: keep exactly one address for normal traffic
        var skipFix = new List<string>();
        if (nic is not null)
        {
            var needIps = valid.Select(v => v.Ip).ToHashSet();
            var nonCab = nic.Addresses.FirstOrDefault(a => !needIps.Contains(a.Ip) && !a.SkipAsSource && a.Origin != "WellKnown");
            var keep = nonCab?.Ip ?? valid.Where(v => v.Role == "cab").OrderBy(v => v.Seat ?? 99).Select(v => v.Ip).FirstOrDefault(ip => nic.Addresses.Any(a => a.Ip == ip));
            skipFix = nic.Addresses.Where(a => a.Ip != keep && needIps.Contains(a.Ip) && !a.SkipAsSource && !(state.On && state.Added.Contains(a.Ip))).Select(a => a.Ip).ToList();
            if (skipFix.Count > 0) notes.Add($"Windows may use {string.Join(", ", skipFix)} for normal internet traffic. Optional fix: keep only {keep} for that.");
        }
        if (single)
        {
            problems.Clear();
            skipFix = new List<string>();
            notes = new List<string> { SingleCabNote };
        }
        else if (toAdd.Count == 0 && valid.Count > 0 && problems.Count == 0) notes.Add("Every cab IP is already on this PC. Nothing to add.");
        return new(nic?.Alias, nic?.Guid, nic?.Index, prefix, nic?.Dhcp ?? false, rows, toAdd, skipFix, problems, notes, single);
    }

    // ---------- scripts (only validated values go in) ----------
    private static string Q(IPAddress a) => "'" + a + "'";   // IPAddress.ToString() is digits and dots only
    private static string QPath(string p) => "'" + p.Replace("'", "''") + "'";

    /// <summary>Admin-only folder under %ProgramData% where the elevated script writes the SYSTEM startup restore script.</summary>
    public const string AdminRestoreFileName = "restore-dhcp.ps1";

    public static string OnScript(IpPlan plan, bool fixSkip, bool convertDhcp, NicInfo nic, string resultFile, string? restoreFile = null, bool persist = false)
    {
        var idx = nic.Index.ToString(CultureInfo.InvariantCulture); var pre = plan.Prefix.ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference='Stop'");
        sb.AppendLine("$res=[ordered]@{ added=@(); skipped=@(); fixed=@(); errors=@(); dhcpConverted=$false }");
        sb.AppendLine("$ping=[System.Net.NetworkInformation.Ping]::new()");
        if (convertDhcp && nic.Dhcp)
        {
            var cur = nic.Addresses.First(a => V4(a.Ip) is not null && a.Origin == "Dhcp");
            var gw = V4(nic.Gateway.FirstOrDefault()) ?? throw new InvalidOperationException("no gateway");
            var dns = nic.Dns.Select(V4).OfType<IPAddress>().Select(Q).ToList();
            // Write the startup restore script from inside the elevated step into an admin-only folder under %ProgramData%
            // (never the user-writable Client data folder), with inheritance disabled and SYSTEM + Administrators FullControl only.
            var restoreB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(RestoreScript(new MultiCabState
            {
                AdapterGuid = nic.Guid,
                AdapterIndex = nic.Index,
                Snapshot = nic,
                DhcpConverted = true,
            })));
            sb.AppendLine("try {");
            sb.AppendLine("  $rdParent = Join-Path $env:ProgramData 'Exvs2Client'");
            sb.AppendLine("  $rdDir = Join-Path $rdParent 'netip'");
            sb.AppendLine($"  $rdFile = Join-Path $rdDir {QPath(AdminRestoreFileName)}");
            sb.AppendLine("  foreach ($chk in @($rdParent, $rdDir, $rdFile)) { if ((Test-Path -LiteralPath $chk) -and ((Get-Item -LiteralPath $chk -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw ('refused reparse point: ' + $chk) } }");
            sb.AppendLine("  [IO.Directory]::CreateDirectory($rdDir) | Out-Null");
            sb.AppendLine("  $acl = [Security.AccessControl.DirectorySecurity]::new()");
            sb.AppendLine("  $acl.SetAccessRuleProtection($true, $false)");
            sb.AppendLine("  $inh = [Security.AccessControl.InheritanceFlags]'ContainerInherit,ObjectInherit'");
            sb.AppendLine("  $prop = [Security.AccessControl.PropagationFlags]::None");
            sb.AppendLine("  $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new('S-1-5-18'), [Security.AccessControl.FileSystemRights]::FullControl, $inh, $prop, [Security.AccessControl.AccessControlType]::Allow))");
            sb.AppendLine("  $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'), [Security.AccessControl.FileSystemRights]::FullControl, $inh, $prop, [Security.AccessControl.AccessControlType]::Allow))");
            sb.AppendLine("  Set-Acl -LiteralPath $rdDir -AclObject $acl");
            sb.AppendLine("  if (Test-Path -LiteralPath $rdFile) { Remove-Item -LiteralPath $rdFile -Force }");
            sb.AppendLine($"  [IO.File]::WriteAllBytes($rdFile, [Convert]::FromBase64String('{restoreB64}'))");
            sb.AppendLine("  $tr = 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File \"' + $rdFile + '\"'");
            sb.AppendLine($"  schtasks.exe /Create /TN {QPath(RestoreTask)} /SC ONSTART /RU SYSTEM /RL HIGHEST /F /TR $tr | Out-Null");
            sb.AppendLine($"  Set-NetIPInterface -InterfaceIndex {idx} -Dhcp Disabled");
            sb.AppendLine($"  New-NetIPAddress -InterfaceIndex {idx} -IPAddress {Q(V4(cur.Ip)!)} -PrefixLength {cur.Prefix.ToString(CultureInfo.InvariantCulture)} -DefaultGateway {Q(gw)} | Out-Null");
            if (dns.Count > 0) sb.AppendLine($"  Set-DnsClientServerAddress -InterfaceIndex {idx} -ServerAddresses @({string.Join(",", dns)})");
            sb.AppendLine("  $res.dhcpConverted=$true");
            sb.AppendLine("} catch { $res.errors += 'convert: ' + $_.Exception.Message }");
        }
        foreach (var ipS in plan.ToAdd)
        {
            var ip = Q(V4(ipS)!);
            sb.AppendLine("try {");
            sb.AppendLine($"  if ($ping.Send({ip}, 700).Status -eq 'Success') {{ $res.skipped += {ip} + ' (another device answers)' }}");
            sb.AppendLine("  else {");
            if (persist)
            {
                sb.AppendLine($"    New-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -PrefixLength {pre} -SkipAsSource $true -PolicyStore PersistentStore | Out-Null");
                sb.AppendLine($"    if (-not (Get-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -PolicyStore ActiveStore -ErrorAction SilentlyContinue)) {{ New-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -PrefixLength {pre} -SkipAsSource $true -PolicyStore ActiveStore | Out-Null }}");
            }
            else
                sb.AppendLine($"    New-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -PrefixLength {pre} -SkipAsSource $true -PolicyStore ActiveStore | Out-Null");
            sb.AppendLine("    Start-Sleep -Milliseconds 1500");
            sb.AppendLine($"    $st = \"$((Get-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -ErrorAction SilentlyContinue).AddressState)\"");
            sb.AppendLine($"    if ($st -eq 'Duplicate') {{ Remove-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -PolicyStore ActiveStore -Confirm:$false; $res.skipped += {ip} + ' (duplicate on the network)' }}");
            sb.AppendLine($"    else {{ $res.added += {ip} }}");
            sb.AppendLine("  }");
            sb.AppendLine($"}} catch {{ $res.errors += {ip} + ': ' + $_.Exception.Message }}");
        }
        if (fixSkip)
            foreach (var ipS in plan.SkipFixCandidates)
            {
                var ip = Q(V4(ipS)!);
                sb.AppendLine($"try {{ Set-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -SkipAsSource $true; $res.fixed += {ip} }} catch {{ $res.errors += {ip} + ': ' + $_.Exception.Message }}");
            }
        sb.AppendLine($"$res | ConvertTo-Json -Compress | Set-Content -Encoding UTF8 -LiteralPath {QPath(resultFile)}");
        return sb.ToString();
    }

    /// <summary>Removes only <paramref name="s"/>.Added (and never one that is now in the persistent store), puts SkipAsSource
    /// back, and runs the DHCP restore when On converted the adapter.</summary>
    public static string OffScript(MultiCabState s, string resultFile, string? restoreFile = null)
    {
        var idx = s.AdapterIndex.ToString(CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference='Stop'");
        sb.AppendLine("$res=[ordered]@{ removed=@(); kept=@(); errors=@() }");
        foreach (var ipS in s.Added)
        {
            if (V4(ipS) is not { } a) continue;
            var ip = Q(a);
            sb.AppendLine("try {");
            if (s.Persist)
            {
                sb.AppendLine($"  if (Get-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -PolicyStore PersistentStore -ErrorAction SilentlyContinue) {{ Remove-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -PolicyStore PersistentStore -Confirm:$false }}");
                sb.AppendLine($"  if (Get-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -PolicyStore ActiveStore -ErrorAction SilentlyContinue) {{ Remove-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -PolicyStore ActiveStore -Confirm:$false }}");
                sb.AppendLine($"  $res.removed += {ip}");
            }
            else
            {
                sb.AppendLine($"  if (Get-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -PolicyStore PersistentStore -ErrorAction SilentlyContinue) {{ $res.kept += {ip} }}");
                sb.AppendLine($"  elseif (Get-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -ErrorAction SilentlyContinue) {{ Remove-NetIPAddress -InterfaceIndex {idx} -IPAddress {ip} -PolicyStore ActiveStore -Confirm:$false; $res.removed += {ip} }}");
            }
            sb.AppendLine($"}} catch {{ $res.errors += {ip} + ': ' + $_.Exception.Message }}");
        }
        foreach (var ipS in s.SkipFixed)
            if (V4(ipS) is { } a)
                sb.AppendLine($"try {{ Set-NetIPAddress -InterfaceIndex {idx} -IPAddress {Q(a)} -SkipAsSource $false }} catch {{ $res.errors += {Q(a)} + ': ' + $_.Exception.Message }}");
        if (s.DhcpConverted)
        {
            // Inline the DHCP restore steps directly inside the verified elevated script instead of calling a user-writable file.
            sb.AppendLine("try {");
            foreach (var line in RestoreScript(s).Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                sb.AppendLine("  " + line);
            sb.AppendLine("} catch { $res.errors += 'dhcp: ' + $_.Exception.Message }");
        }
        sb.AppendLine($"$res | ConvertTo-Json -Compress | Set-Content -Encoding UTF8 -LiteralPath {QPath(resultFile)}");
        return sb.ToString();
    }

    /// <summary>Back to DHCP from the snapshot; also what the startup task runs (then it deletes itself).</summary>
    public static string RestoreScript(MultiCabState s)
    {
        var idx = s.AdapterIndex.ToString(CultureInfo.InvariantCulture);
        var snap = s.Snapshot ?? new NicInfo();
        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference='Continue'");
        sb.AppendLine($"$nic = Get-NetAdapter | Where-Object {{ \"$($_.InterfaceGuid)\" -eq {QPath(s.AdapterGuid)} }}");
        sb.AppendLine("if ($nic) { $i = $nic.ifIndex } else { $i = " + idx + " }");
        foreach (var a in snap.Addresses.Where(a => a.Origin == "Dhcp").Select(a => V4(a.Ip)).OfType<IPAddress>())
            sb.AppendLine($"Remove-NetIPAddress -InterfaceIndex $i -IPAddress {Q(a)} -Confirm:$false -ErrorAction SilentlyContinue");
        sb.AppendLine("Remove-NetRoute -InterfaceIndex $i -DestinationPrefix '0.0.0.0/0' -Confirm:$false -ErrorAction SilentlyContinue");
        sb.AppendLine("Set-NetIPInterface -InterfaceIndex $i -Dhcp Enabled");
        sb.AppendLine("Set-DnsClientServerAddress -InterfaceIndex $i -ResetServerAddresses");
        sb.AppendLine("ipconfig.exe /renew | Out-Null");
        sb.AppendLine($"schtasks.exe /Delete /TN {QPath(RestoreTask)} /F | Out-Null");
        sb.AppendLine($"Remove-Item -LiteralPath (Join-Path (Join-Path (Join-Path $env:ProgramData 'Exvs2Client') 'netip') {QPath(AdminRestoreFileName)}) -Force -ErrorAction SilentlyContinue");
        return sb.ToString();
    }

    // ---------- status / on / off ----------
    public sealed record Status(bool On, string? Adapter, IReadOnlyList<string> Added, IReadOnlyList<string> SkipFixed, bool DhcpConverted, DateTimeOffset? Since, string? Note);

    /// <summary>The switch's state, reconciled with the adapters: after a restart the ActiveStore addresses are gone, so
    /// the switch reads Off again by itself.</summary>
    public Status GetStatus(IReadOnlyList<NicInfo>? nics = null)
    {
        var s = LoadState();
        if (!s.On) return new(false, null, Array.Empty<string>(), Array.Empty<string>(), false, null, null);
        nics ??= ReadAdapters();
        var present = nics.SelectMany(n => n.Addresses.Select(a => a.Ip)).ToHashSet();
        var still = s.Added.Where(present.Contains).ToList();
        var dhcpBack = s.DhcpConverted && nics.Any(n => n.Guid == s.AdapterGuid && n.Dhcp);
        if (still.Count == 0 && (s.Added.Count > 0 || s.DhcpConverted) && (!s.DhcpConverted || dhcpBack))
        {
            SaveState(new MultiCabState());
            return new(false, null, Array.Empty<string>(), Array.Empty<string>(), false, null, "The PC restarted since On, so the added addresses are already gone.");
        }
        return new(true, s.AdapterAlias, still, s.SkipFixed, s.DhcpConverted, s.At, null);
    }

    private string Dir() { var d = Path.Combine(_dataDir, "netip"); Directory.CreateDirectory(d); return d; }

    public sealed record SwitchResult(bool Ok, bool Cancelled, string Message, IReadOnlyList<string> Added, IReadOnlyList<string> Skipped, IReadOnlyList<string> Errors);

    public SwitchResult TurnOn(IReadOnlyList<CabIpNeed> needs, bool fixSkip, bool convertDhcp, bool persist = false)
    {
        var nics = ReadAdapters();
        var cur = LoadState();
        if (cur.On && GetStatus(nics).On) return new(false, false, "Multi-cab IPs are already on. Turn them off first.", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
        var plan = Plan(needs, nics, new MultiCabState(), convertDhcp);
        if (plan.Problems.Count > 0) return new(false, false, string.Join(" ", plan.Problems), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
        if (plan.ToAdd.Count == 0 && !(fixSkip && plan.SkipFixCandidates.Count > 0)) return new(true, false, "Every cab IP is already on this PC. Nothing changed.", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
        var nic = nics.First(n => n.Index == plan.AdapterIndex);
        var dir = Dir(); var stamp = _now().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var result = Path.Combine(dir, $"on-{stamp}.result.json"); var script = Path.Combine(dir, $"on-{stamp}.ps1");
        // the snapshot is saved BEFORE anything changes, so Off and the startup task always know the way back
        var state = new MultiCabState { On = true, At = _now(), AdapterGuid = nic.Guid, AdapterIndex = nic.Index, AdapterAlias = nic.Alias, Prefix = plan.Prefix, Snapshot = nic, DhcpConverted = false };
        SaveState(state);
        var scriptBytes = Encoding.UTF8.GetBytes(OnScript(plan, fixSkip, convertDhcp && nic.Dhcp, nic, result, persist: persist));
        var scriptSha = WindowsPowerShell.Sha256Hex(scriptBytes);
        File.WriteAllBytes(script, scriptBytes);
        var r = _ps.RunElevated(script, result, TimeSpan.FromMinutes(2), scriptSha); ForgetCachedAdapters();
        if (r.Cancelled) { SaveState(new MultiCabState()); return new(false, true, AdminDeclinedMessage, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>()); }
        var (added, skipped, fixedL, errors, conv) = ParseResult(r.Output);
        state.Added = added; state.SkipFixed = fixedL; state.DhcpConverted = conv; state.Persist = persist && added.Count > 0;
        state.On = added.Count > 0 || fixedL.Count > 0 || conv;
        SaveState(state.On ? state : new MultiCabState());
        var msg = added.Count > 0
            ? (persist ? $"Added {string.Join(", ", added)} (they stay after a reboot)." : $"Added {string.Join(", ", added)} until the next restart.")
            : "No address was added.";
        if (skipped.Count > 0) msg += " Skipped: " + string.Join("; ", skipped) + ".";
        if (errors.Count > 0) msg += " Problems: " + string.Join("; ", errors) + ".";
        return new(errors.Count == 0, false, msg, added, skipped, errors);
    }

    public SwitchResult TurnOff()
    {
        var s = LoadState();
        if (!s.On) return new(true, false, "Multi-cab IPs are already off.", Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
        var dir = Dir(); var stamp = _now().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var result = Path.Combine(dir, $"off-{stamp}.result.json"); var script = Path.Combine(dir, $"off-{stamp}.ps1");
        var scriptBytes = Encoding.UTF8.GetBytes(OffScript(s, result));
        var scriptSha = WindowsPowerShell.Sha256Hex(scriptBytes);
        File.WriteAllBytes(script, scriptBytes);
        var r = _ps.RunElevated(script, result, TimeSpan.FromMinutes(2), scriptSha); ForgetCachedAdapters();
        if (r.Cancelled) return new(false, true, AdminDeclinedMessage, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>());
        var removed = new List<string>(); var kept = new List<string>(); var errors = new List<string>();
        try
        {
            using var d = JsonDocument.Parse(string.IsNullOrWhiteSpace(r.Output) ? "{}" : r.Output.Trim().TrimStart('\uFEFF'));
            removed = Strs(d.RootElement, "removed"); kept = Strs(d.RootElement, "kept"); errors = Strs(d.RootElement, "errors");
        }
        catch (JsonException) { errors.Add("The admin step gave no result."); }
        if (errors.Count == 0) SaveState(new MultiCabState());
        var msg = removed.Count > 0 ? $"Removed {string.Join(", ", removed)}." : "Nothing to remove (already gone).";
        if (kept.Count > 0) msg += $" Kept {string.Join(", ", kept)}: it was made permanent in Windows since.";
        if (s.DhcpConverted) msg += " DHCP is back on.";
        if (errors.Count > 0) msg += " Problems: " + string.Join("; ", errors) + ". The switch stays On so you can try again.";
        return new(errors.Count == 0, false, msg, Array.Empty<string>(), removed, errors);
    }

    private static List<string> Strs(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return new();
        if (v.ValueKind == JsonValueKind.String) return new() { v.GetString()! };
        return v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList() : new();
    }

    public static (List<string> Added, List<string> Skipped, List<string> Fixed, List<string> Errors, bool Converted) ParseResult(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json.Trim().TrimStart('\uFEFF'));
            var r = d.RootElement;
            var conv = r.TryGetProperty("dhcpConverted", out var c) && c.ValueKind == JsonValueKind.True;
            // only addresses that parse as IPv4 are trusted as "added"
            return (Strs(r, "added").Where(x => V4(x) is not null).ToList(), Strs(r, "skipped"), Strs(r, "fixed").Where(x => V4(x) is not null).ToList(), Strs(r, "errors"), conv);
        }
        catch (JsonException) { return (new(), new(), new(), new() { "The admin step gave no result." }, false); }
    }
}
