using System.Text;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// The game's hidden Development settings menu (開発用設定) through the bngrw.dll that is already in the game folder.
/// That DLL reads <c>[devmenu] EnableFullDevMenu</c> from config.ini (lmnfig.ini for the LM) at start; when it is true the
/// DLL makes the game's dev-menu dongle check return on, so the menu appears as the last Test menu item. No game file
/// other than the ini is changed and the DLL is never loaded or run here: it is only scanned for the key name.
/// See docs/research/devmenu.md.
/// </summary>
public static class DevMenuSupport
{
    public const string Section = "devmenu", Key = "EnableFullDevMenu", DllName = "bngrw.dll";

    /// <summary>debugParams the DLL forces on when the full dev menu is OFF, which come from testmode_pcb.json when it is ON.</summary>
    public static readonly (int Index, string Label)[] ForcedWhenOff =
    {
        (6, "#6 connect during ALL.Net maintenance (JST 2-7)"),
        (27, "#27 no error when PCB1/2 are absent"),
    };

    public static string DebugParamKey(int i) => $".TestModeParam.debugParam.debugParams.[{i}]";
    public const string WanGroupKey = ".TestModeParam.debugParam.wanMatchingGroupId";
    public const string LanGroupKey = ".TestModeParam.debugParam.lanMatchingGroupId";
    public const string KeyDelayKey = ".TestModeParam.debugParam.keyDelay";
    /// <summary>[2026-12-15] The input latency (keyDelay) every Game folder and Cab is put back to each time the Client starts: 4 frames,
    /// the value the game's own testmode_pcb.json has before anyone edits it (the game's stock setting).</summary>
    public const int KeyDelayDefault = 4;
    public static readonly string InputDelayLockKey = DebugParamKey(3);
    public const string InitWinstreakKey = ".TestModeParam.debugParam.initWinstreakCount";
    public const string RouteBattleStageKey = ".TestModeParam.debugParam.routeBattleStageNum";

    /// <summary>Verified testmode_pcb.json values the Game folders / Cabs Dev menu options panel can preview and save.</summary>
    public static readonly (string Key, string Setting, int Min, int Max)[] EditableOptions =
    {
        (KeyDelayKey, "Input latency (keyDelay, frames)", 0, 16),
        (DebugParamKey(6), "#6 connect during ALL.Net maintenance (JST 2-7)", 0, 1),
        (DebugParamKey(27), "#27 no error when PCB 1/2 are absent", 0, 1),
        (WanGroupKey, "Online matching ID (wanMatchingGroupId)", 0, 9999),
        (LanGroupKey, "LAN matching ID (lanMatchingGroupId)", 0, 9999),
        (InitWinstreakKey, "Initial win streak (initWinstreakCount)", 0, 99),
        (RouteBattleStageKey, "CPU route stage count (routeBattleStageNum)", 0, 99),
    };

    /// <summary>True when the folder's bngrw.dll contains the config key, false when it doesn't, null when there is no bngrw.dll.
    /// Uses <see cref="CachedFileHash"/> (size and time), shared with the hash sent in presence and log exports, so a
    /// status poll and a presence heartbeat read the file at most once until it changes.</summary>
    public static bool? DllKnowsKey(string folder)
    {
        try
        {
            var hit = CachedFileHash.Probe(Path.Combine(folder, DllName), Encoding.ASCII.GetBytes(Key));
            if (hit is null) return null;
            if (hit.Value.TooBig) return false;
            return hit.Value.Found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static bool Contains(ReadOnlySpan<byte> hay, ReadOnlySpan<byte> needle) => hay.IndexOf(needle) >= 0;

    /// <summary>The ini value as on/off, using the DLL's own words (true/1/yes/on, false/0/no/off). Missing = off.</summary>
    public static bool IsOn(string? v) => v is not null && (v.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on");
}
