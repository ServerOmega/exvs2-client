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

    /// <summary>True when the folder's bngrw.dll contains the config key, false when it doesn't, null when there is no bngrw.dll.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Len, DateTime Stamp, bool Knows)> DllMemo = new(StringComparer.OrdinalIgnoreCase);

    public static bool? DllKnowsKey(string folder)
    {
        var p = Path.Combine(folder, DllName);
        var info = new FileInfo(p);
        if (!info.Exists) return null;
        if (info.Length > 64L * 1024 * 1024) return false;
        // [2026-12-05 settings freeze] The DLL was read in full on every folder state (several times per status answer). The
        // answer only changes with the file, so it is kept by size and time.
        var stamp = info.LastWriteTimeUtc;
        if (DllMemo.TryGetValue(p, out var m) && m.Len == info.Length && m.Stamp == stamp) return m.Knows;
        var knows = Contains(File.ReadAllBytes(p), Encoding.ASCII.GetBytes(Key));
        DllMemo[p] = (info.Length, stamp, knows);
        return knows;
    }

    internal static bool Contains(ReadOnlySpan<byte> hay, ReadOnlySpan<byte> needle) => hay.IndexOf(needle) >= 0;

    /// <summary>The ini value as on/off, using the DLL's own words (true/1/yes/on, false/0/no/off). Missing = off.</summary>
    public static bool IsOn(string? v) => v is not null && (v.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "on");
}
