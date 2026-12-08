using System.ComponentModel;
using System.Diagnostics;
using Exvs2.CardServer.Core;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

internal sealed record ResearchCabContext(string ClientVersion, string? HookVersion, string? HookBuild,
    string? SettingsFingerprint, int? NetcodeProtocol, bool? NetActive,
    string? SettingsSha256 = null, string HookIdentitySource = "unknown", string ConfigurationSource = "unavailable",
    string? PlayerRegion = null, string? Connection = null);

internal static class ResearchMatchCapture
{
    internal static ResearchCabContext Read(ClientRuntime rt, long cardId)
    {
        var region = RegionCodes.Clean(rt.Parity.ShownRegion(cardId));
        var connection = rt.Parity.ConnStatus.TryGetValue(cardId, out var conn)
            ? ClientParity.Shown(conn, "unknown") : "unknown";
        region = region.Length == 0 ? null : region;
        connection = connection is "wired" or "wifi" ? connection : "unknown";
        var matches = rt.Games.List().Where(g => rt.Parity.CardsInFolder(g.Path).Contains(cardId)).Take(2).ToList();
        if (matches.Count != 1) return new(BuildInfo.Display, null, null, null, null, null, PlayerRegion: region, Connection: connection);
        var folder = matches[0].Path;
        var trust = rt.Parity.Cabs.Hooks;
        var sha = HookTrust.CachedHashOf(Path.Combine(folder, ExeFingerprints.HookDllName))?.ToLowerInvariant();
        var known = sha is not null && (trust.Official(sha) || trust.DevOverride(sha));
        var live = HookLiveStats.Read(folder, DateTimeOffset.UtcNow);
        var loaded = known && LoadedHookMatches(folder, live?.ProcessId);
        var build = HookPolicy.NetReport(trust, new[] { folder }, rt.Hooks.ShippedDirectory);
        string? settings = null;
        string? fingerprint = null;
        var iniPath = Path.Combine(folder, HookDllSettings.IniName);
        if (known && File.Exists(iniPath))
        {
            var ini = IniText.Parse(File.ReadAllBytes(iniPath));
            settings = NetcodeFingerprint.ResearchHash(ini, sha);
            fingerprint = settings is null ? null : NetcodeFingerprint.Of(ini, sha);
        }
        return new(BuildInfo.Display, loaded && build.Version.Length > 0 ? build.Version : null,
            loaded ? sha : null, fingerprint,
            loaded && build.Net.Known ? build.Net.Proto : null, live?.Status?.Active, settings,
            loaded ? "loaded-dll" : "unknown", settings is null ? "unavailable" : "configured",
            region, connection);
    }

    private static bool LoadedHookMatches(string folder, int? pid)
    {
        if (!OperatingSystem.IsWindows() || pid is null) return false;
        try
        {
            using var process = Process.GetProcessById(pid.Value);
            if (!string.Equals(process.MainModule?.FileName, GameExeTrust.CabPath(folder), StringComparison.OrdinalIgnoreCase)) return false;
            return process.Modules.Cast<ProcessModule>().Any(module => string.Equals(module.FileName,
                Path.Combine(folder, ExeFingerprints.HookDllName), StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException or NotSupportedException)
        { return false; }
    }
}
