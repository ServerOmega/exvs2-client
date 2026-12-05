using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Local.Input;

public enum BindKind { Keyboard, Controller }

/// <summary>One INI section the game's input hook reads, and its SnowLauncher.ini mirror (if any).</summary>
public sealed record BindSectionInfo(string Id, string File, string Section, BindKind Kind, string Label, string SnowSection);

/// <summary>
/// The binding layout of an EXVS2 IB game folder, as found on the operator's cabs (docs/INPUT-BINDS.md):
/// <c>config.ini</c> <c>[keyboard]</c>, <c>[controller]</c>, <c>[controller-1]</c>, <c>[xinput]</c> and
/// <c>lmnfig.ini</c> <c>[keyboard]</c>. The hook reads <c>Up/Down/Left/Right</c> (keyboard only), <c>A/B/C/D</c>,
/// <c>Start</c>, <c>Coin</c>, <c>Card</c>, <c>Test</c>, <c>Service</c>, <c>Kill</c>. Values are comma-separated lists:
/// Windows virtual-key names for keyboards, 1-based button numbers for controllers. Combo buttons (A+B …) are not
/// keys of their own: one key listed under both <c>A</c> and <c>B</c> presses both.
/// </summary>
public static class InputBindLayout
{
    public static readonly BindSectionInfo[] Sections =
    {
        new("cab-keyboard", GameFolderService.ConfigIni, "keyboard", BindKind.Keyboard, "Cab keyboard", "Game_Client_Keyboard"),
        new("cab-controller", GameFolderService.ConfigIni, "controller", BindKind.Controller, "Cab controller", "Game_Controller"),
        new("cab-controller-1", GameFolderService.ConfigIni, "controller-1", BindKind.Controller, "Cab second controller", "Game_Controller_1"),
        new("lm-keyboard", GameFolderService.LmIni, "keyboard", BindKind.Keyboard, "LM keyboard", "Game_LM_Keyboard"),
    };

    public const string SnowIni = "SnowLauncher.ini";

    /// <summary>Hook keys, in the order the page shows them.</summary>
    public static readonly string[] Directions = { "Up", "Down", "Left", "Right" };
    public static readonly string[] Faces = { "A", "B", "C", "D" };
    public static readonly string[] Combos = { "AB", "BC", "AC", "ABC" };
    public static readonly string[] Menu = { "Start", "Coin", "Card", "Test", "Service", "Kill" };

    public static IReadOnlyList<string> Actions(BindKind k) =>
        (k == BindKind.Keyboard ? Directions : Array.Empty<string>()).Concat(Faces).Concat(Combos).Concat(Menu).ToArray();

    /// <summary>Hook keys actually stored in the INI (combos are folded into A/B/C).</summary>
    public static IReadOnlyList<string> HookKeys(BindKind k) =>
        (k == BindKind.Keyboard ? Directions : Array.Empty<string>()).Concat(Faces).Concat(Menu).ToArray();

    /// <summary>A keyboard key the hook can't do without (a blank value can stop the hook from reading the section).</summary>
    public static bool Required(BindKind k, string action) =>
        k == BindKind.Keyboard && action is not ("Service" or "AB" or "BC" or "AC" or "ABC");

    /// <summary>Controller Mode values seen in real folders (blank = the hook's default DirectInput path).</summary>
    public static readonly string[] ControllerModes = { "", "directinput", "xinput-native" };

    public const int MaxButton = 128;

    public static StringComparer Cmp(BindKind k) => k == BindKind.Keyboard ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Splits an INI value into tokens (blank parts dropped, duplicates dropped, first-seen order).</summary>
    public static List<string> Split(string? value, BindKind k)
    {
        var l = new List<string>();
        if (string.IsNullOrWhiteSpace(value)) return l;
        var seen = new HashSet<string>(Cmp(k));
        foreach (var raw in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var t = Canonical(raw, k) ?? raw;
            if (seen.Add(t)) l.Add(t);
        }
        return l;
    }

    /// <summary>The spelling we write for one token, or null when the game can't take it.</summary>
    public static string? Canonical(string token, BindKind k)
    {
        token = token.Trim();
        if (k == BindKind.Keyboard)
        {
            if (token.Equals("Enter", StringComparison.OrdinalIgnoreCase)) return "Return";
            return GameOptions.KeyNames.FirstOrDefault(n => n.Equals(token, StringComparison.OrdinalIgnoreCase));
        }
        return int.TryParse(token, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= MaxButton
            ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
    }

    public static bool SameSet(IEnumerable<string> a, IEnumerable<string> b, BindKind k) =>
        new HashSet<string>(a, Cmp(k)).SetEquals(new HashSet<string>(b, Cmp(k)));

    /// <summary>
    /// Splits the hook's A/B/C/D lists into face buttons and combos: a key in A, B and C is A+B+C; in two of them the
    /// matching pair; otherwise it stays on its face button. Order is kept from the INI.
    /// </summary>
    public static Dictionary<string, List<string>> Derive(IReadOnlyDictionary<string, List<string>> hook, BindKind k)
    {
        var c = Cmp(k);
        List<string> L(string key) => hook.TryGetValue(key, out var v) ? v : new();
        var a = L("A"); var b = L("B"); var cc = L("C");
        bool In(List<string> l, string t) => l.Contains(t, c);
        var all = a.Concat(b).Concat(cc).Distinct(c).ToList();
        var r = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var key in HookKeys(k).Concat(Combos)) r[key] = new();
        foreach (var t in all)
        {
            var (ia, ib, ic) = (In(a, t), In(b, t), In(cc, t));
            var slot = (ia, ib, ic) switch { (true, true, true) => "ABC", (true, true, false) => "AB", (false, true, true) => "BC", (true, false, true) => "AC", (true, _, _) => "A", (_, true, _) => "B", _ => "C" };
            r[slot].Add(t);
        }
        foreach (var key in HookKeys(k).Where(x => x is not ("A" or "B" or "C"))) r[key] = L(key).ToList();
        return r;
    }

    /// <summary>Folds combos back into the hook's A/B/C lists (face, then AB/AC/ABC for A; face, AB, BC, ABC for B; face, AC, BC, ABC for C).</summary>
    public static Dictionary<string, List<string>> Expand(IReadOnlyDictionary<string, List<string>> actions, BindKind k)
    {
        var c = Cmp(k);
        List<string> L(string key) => actions.TryGetValue(key, out var v) ? v : new();
        List<string> Cat(params string[] keys) => keys.SelectMany(L).Distinct(c).ToList();
        var r = new Dictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["A"] = Cat("A", "AB", "AC", "ABC"),
            ["B"] = Cat("B", "AB", "BC", "ABC"),
            ["C"] = Cat("C", "AC", "BC", "ABC"),
        };
        foreach (var key in HookKeys(k).Where(x => x is not ("A" or "B" or "C"))) r[key] = L(key).Distinct(c).ToList();
        return r;
    }

    /// <summary>Keys bound to more than one action (combos count as one action). Not an error: Coin and Card often share a button.
    /// <paramref name="allow"/> changes the wording to "triggers" (the Controls page shows that as info, not a warning).</summary>
    public static List<string> Shared(IReadOnlyDictionary<string, List<string>> actions, BindKind k, bool allow = false)
    {
        var by = new Dictionary<string, List<string>>(Cmp(k));
        foreach (var (act, list) in actions)
            foreach (var t in list) { if (!by.TryGetValue(t, out var l)) by[t] = l = new(); if (!l.Contains(act)) l.Add(act); }
        var verb = allow ? "triggers" : "is bound to";
        return by.Where(kv => kv.Value.Count > 1).Select(kv => $"{kv.Key} {verb} {string.Join(" and ", kv.Value.Select(Label))}").ToList();
    }

    /// <summary>
    /// Keys the page lists on a face button and on a combo, or on two face buttons. The INI can't store those as two
    /// different binds: a key under A and B is A+B, and on the next load it shows only as the combo.
    /// </summary>
    public static List<string> ComboFolds(IReadOnlyDictionary<string, List<string>> actions, BindKind k)
    {
        var after = Derive(Expand(actions, k), k);
        var c = Cmp(k);
        var r = new List<string>();
        foreach (var t in actions.SelectMany(kv => kv.Value).Distinct(c))
        {
            var beforeActs = actions.Where(kv => kv.Value.Contains(t, c)).Select(kv => kv.Key).ToList();
            var afterActs = after.Where(kv => kv.Value.Contains(t, c)).Select(kv => kv.Key).ToList();
            if (beforeActs.Count == 0 || new HashSet<string>(beforeActs, StringComparer.Ordinal).SetEquals(afterActs)) continue;
            r.Add($"{t} on {string.Join(" and ", beforeActs.Select(Label))} is stored as {string.Join(" and ", afterActs.Select(Label))} (the key is listed under each of those buttons), so after save it will show only under {string.Join(" and ", afterActs.Select(Label))}");
        }
        return r;
    }

    public static string Label(string action) => action switch { "AB" => "A+B", "BC" => "B+C", "AC" => "A+C", "ABC" => "A+B+C", _ => action };

    /// <summary>The SnowLauncher.ini key for an action (its sections store face buttons and combos separately).</summary>
    public static string SnowKey(string action) => action switch
    {
        "A" or "B" or "C" or "D" or "AB" or "BC" or "AC" or "ABC" => "Button" + action,
        _ => action,
    };
}
