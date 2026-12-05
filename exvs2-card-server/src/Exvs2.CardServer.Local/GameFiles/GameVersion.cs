using System.Text.RegularExpressions;
using Exvs2.CardServer.Core;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// The game version this Client reports to matchmaking servers and shows in the window and web UI.
/// <para>
/// Infinite Boost's exe is <c>vsac29_Release.exe</c>; the operator's test menu system info shows that build as
/// "GIB113-1-ST-MPRO-A30 (Build:106547)", i.e. IB 1.13 build 106547 (2026-11-19), reported as
/// <see cref="Ib113"/>. Other exe numbers are reported as "vNN" (no version number is invented for them).
/// </para>
/// <para>
/// TODO(game-version): the game itself reports m_GameVersion (major / minor / micro) with replay and result data
/// (ReplayStore already parses it). Once that is read from a real match, report that value instead of the
/// placeholder.
/// </para>
/// </summary>
public static partial class GameVersion
{
    /// <summary>IB 1.13, build 106547 (test menu). No spaces or brackets, so every matchmaker's version cleaning keeps it.</summary>
    public const string Ib113 = "IB-1.13-b106547";

    /// <summary>Used when no game folder is known yet, or its exe can't be read.</summary>
    public const string Placeholder = Ib113;

    [GeneratedRegex(@"^vsac(\d{1,3})_Release\.exe$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExeName();

    /// <summary>"vsac29_Release.exe" → "IB-1.13-b106547"; another "vsacNN_Release.exe" → "vNN". Null for anything else (including the LM exe).</summary>
    public static string? FromExeName(string? fileName)
    {
        var name = fileName ?? "";
        name = name[(name.LastIndexOfAny(new[] { '/', '\\' }) + 1)..];   // Windows paths on Linux too
        var m = ExeName().Match(name);
        if (!m.Success) return null;
        var n = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return n == 29 ? Ib113 : "v" + n;
    }

    /// <summary>From the first game folder that has a vsacNN_Release.exe; else <see cref="Placeholder"/>.</summary>
    public static string FromFolders(IEnumerable<string?> folders)
    {
        foreach (var f in folders)
        {
            if (string.IsNullOrWhiteSpace(f)) continue;
            try
            {
                if (!Directory.Exists(f)) continue;
                foreach (var exe in Directory.EnumerateFiles(f, "vsac*_Release.exe").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                    if (FromExeName(exe) is { } v) return v;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return Placeholder;
    }

    /// <summary>The operator's override (client-parity.json "gameVersion") if set and clean, else from the folders.</summary>
    public static string Resolve(string? overrideValue, IEnumerable<string?> folders) =>
        BuildInfo.CleanVersion(overrideValue) ?? FromFolders(folders);
}
