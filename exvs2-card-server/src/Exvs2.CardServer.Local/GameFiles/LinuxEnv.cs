using System.Text;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-11-28] How a Linux cab's environment and wrappers are put together from the global settings (Cabs › Linux launch)
/// and the cab's own. Plain variables: the cab's value wins over the global one. Two are merged instead of replaced:
/// <c>WINEDLLOVERRIDES</c> (per DLL: global, then the cab's variable, then the cab's Extra DLL overrides; the hook DLL's
/// <c>xinput9_1_0=n,b</c> is always kept) and <c>LD_PRELOAD</c> (the cab's libraries, then the global ones, no duplicates).
/// </summary>
public static class LinuxEnv
{
    public const string DllVar = "WINEDLLOVERRIDES";
    public const string PreloadVar = "LD_PRELOAD";
    /// <summary>The hook DLL (xinput9_1_0.dll in the game folder) must load instead of Wine's own, or the hook does nothing.</summary>
    public const string HookOverride = "xinput9_1_0=n,b";
    public static readonly string[] Windows = { "windowed", "borderless", "fullscreen" };
    public static readonly string[] Filters = { "", "linear", "nearest", "fsr", "nis", "pixel" };

    public static Dictionary<string, string> Effective(LinuxGlobal? global, LinuxRunner cab)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in global?.Env ?? new()) env[k] = v;
        foreach (var (k, v) in cab.Env) env[k] = v;
        var dll = MergeDllOverrides(Get(global?.Env, DllVar), Get(cab.Env, DllVar), cab.ExtraDllOverrides, HookOverride);
        if (dll.Length > 0) env[DllVar] = dll;
        var pre = MergePreload(Get(cab.Env, PreloadVar), Get(global?.Env, PreloadVar));
        if (pre.Length > 0) env[PreloadVar] = pre; else env.Remove(PreloadVar);
        return env;
    }

    /// <summary>
    /// [2026-12-13 fight sticks] Adds <c>PROTON_ENABLE_HIDRAW=0xVVVV/0xPPPP[,...]</c> for every connected pad that Proton would otherwise
    /// send through Wine's SDL layer (which renumbers its buttons in Xbox order) and that this user can open as /dev/hidraw. Nothing is
    /// added when the user already set PROTON_ENABLE_HIDRAW, PROTON_DISABLE_HIDRAW or PROTON_PREFER_SDL (<paramref name="isSet"/>, which
    /// should see the settings and the inherited environment), or when no such pad is plugged in. Returns the value added, or null.
    /// </summary>
    public static string? WithHidraw(Dictionary<string, string> env, Func<string, bool> isSet, Func<Exvs2.CardServer.Local.Input.HidrawPlan> plan)
    {
        if (isSet(Exvs2.CardServer.Local.Input.LinuxHidraw.EnableVar) || isSet(Exvs2.CardServer.Local.Input.LinuxHidraw.DisableVar) || isSet(Exvs2.CardServer.Local.Input.LinuxHidraw.PreferSdlVar)) return null;
        Exvs2.CardServer.Local.Input.HidrawPlan p;
        try { p = plan(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        var v = Exvs2.CardServer.Local.Input.LinuxHidraw.Value(p, isSet);
        if (v is not null) env[Exvs2.CardServer.Local.Input.LinuxHidraw.EnableVar] = v;
        return v;
    }

    private static string? Get(Dictionary<string, string>? d, string k) => d is not null && d.TryGetValue(k, out var v) ? v : null;

    public static bool EffectiveGameMode(LinuxGlobal? global, LinuxRunner cab) => cab.GameMode ?? global?.GameMode ?? false;
    public static GamescopeOptions? EffectiveGamescope(LinuxGlobal? global, LinuxRunner cab) => cab.Gamescope ?? global?.Gamescope;

    /// <summary>
    /// WINEDLLOVERRIDES lists, merged per DLL: a DLL keeps its first position and the last list that names it sets its mode.
    /// "a,b=n,b;c=" style entries are split per DLL ("a=n,b;b=n,b;c="). Names compare case-insensitively, like Wine.
    /// </summary>
    public static string MergeDllOverrides(params string?[] lists)
    {
        var order = new List<string>();
        var modes = new Dictionary<string, (string Name, string Mode)>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in lists)
            foreach (var (name, mode) in ParseDllOverrides(list))
            {
                if (!modes.ContainsKey(name)) order.Add(name);
                modes[name] = (modes.TryGetValue(name, out var had) ? had.Name : name, mode);
            }
        return string.Join(";", order.Select(n => modes[n].Name + "=" + modes[n].Mode));
    }

    public static IEnumerable<(string Name, string Mode)> ParseDllOverrides(string? list)
    {
        foreach (var raw in (list ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = raw.IndexOf('=');
            var names = eq < 0 ? raw : raw[..eq];
            var mode = eq < 0 ? "" : raw[(eq + 1)..].Replace(" ", "");
            foreach (var n in names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                yield return (n, mode);
        }
    }

    public static string MergePreload(params string?[] lists)
    {
        var parts = new List<string>();
        foreach (var l in lists)
            foreach (var p in (l ?? "").Split(new[] { ':', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                if (!parts.Contains(p, StringComparer.Ordinal)) parts.Add(p);
        return string.Join(":", parts);
    }

    /// <summary>
    /// [2026-11-28] A page save that didn't edit the variables (an older page posted <c>env: {}</c>) must not wipe the saved
    /// ones (the AMD fix's WINEDLLOVERRIDES, the shim's LD_PRELOAD): keep every saved variable, let the posted ones win,
    /// and merge WINEDLLOVERRIDES / LD_PRELOAD instead of replacing them.
    /// </summary>
    public static Dictionary<string, string> KeepSaved(Dictionary<string, string>? saved, Dictionary<string, string>? posted)
    {
        var env = new Dictionary<string, string>(saved ?? new(), StringComparer.Ordinal);
        foreach (var (k, v) in posted ?? new())
            env[k] = k == DllVar ? MergeDllOverrides(Get(saved, DllVar), v) : k == PreloadVar ? MergePreload(Get(saved, PreloadVar), v) : v;
        return env;
    }

    /// <summary>
    /// [2026-11-28 Linux tiler] These gamescope options sized for an Arrange tile: the output (window) size becomes the tile
    /// (-W/-H) and a plain window becomes borderless (-b), so the tiler only has to set the position. The game's own
    /// resolution (-w/-h) is left alone: blank keeps gamescope's default (the game renders at the window size) and a value
    /// the user set is kept. Sizes the user set, and full screen, are never changed.
    /// </summary>
    public static GamescopeOptions ForTile(GamescopeOptions o, int w, int h)
    {
        if (w < 64 || h < 64 || o.OutputWidth is > 0 || o.OutputHeight is > 0 || string.Equals(o.Window, "fullscreen", StringComparison.OrdinalIgnoreCase)) return o;
        var c = o.Clone();
        c.OutputWidth = w; c.OutputHeight = h;
        c.Window = "borderless";
        return c;
    }

    /// <summary>gamescope options in its own syntax (3.x): -W -H output size, -w -h game size, -r refresh, -f / -b, -F filter, --sharpness, extras.</summary>
    public static IReadOnlyList<string> GamescopeArgs(GamescopeOptions o)
    {
        var a = new List<string>();
        void Num(string flag, int? v) { if (v is > 0) { a.Add(flag); a.Add(v.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)); } }
        Num("-W", o.OutputWidth); Num("-H", o.OutputHeight);
        Num("-w", o.GameWidth); Num("-h", o.GameHeight);
        Num("-r", o.Refresh);
        switch ((o.Window ?? "").ToLowerInvariant())
        {
            case "fullscreen": a.Add("-f"); break;
            case "borderless": a.Add("-b"); break;
        }
        if (!string.IsNullOrWhiteSpace(o.Filter)) { a.Add("-F"); a.Add(o.Filter.Trim().ToLowerInvariant()); }
        if (o.Sharpness is int s && !string.IsNullOrWhiteSpace(o.Filter)) { a.Add("--sharpness"); a.Add(s.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        a.AddRange(SplitArgs(o.ExtraArgs));
        return a;
    }

    /// <summary>Splits a command line like a POSIX shell would for plain words and '...' / "..." quotes (no variables, no globbing).</summary>
    public static IReadOnlyList<string> SplitArgs(string? line)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(line)) return list;
        var cur = new StringBuilder(); var any = false; char q = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (q != '\0') { if (c == q) q = '\0'; else if (c == '\\' && q == '"' && i + 1 < line.Length && line[i + 1] is '"' or '\\') cur.Append(line[++i]); else cur.Append(c); continue; }
            if (c is '\'' or '"') { q = c; any = true; continue; }
            if (c == '\\' && i + 1 < line.Length) { cur.Append(line[++i]); any = true; continue; }
            if (char.IsWhiteSpace(c)) { if (any || cur.Length > 0) { list.Add(cur.ToString()); cur.Clear(); any = false; } continue; }
            cur.Append(c);
        }
        if (q != '\0') throw new FormatException("A quote in the extra gamescope options isn't closed.");
        if (any || cur.Length > 0) list.Add(cur.ToString());
        return list;
    }

    /// <summary>Null when the variables are fine, else what is wrong (for the page).</summary>
    public static string? CheckEnv(Dictionary<string, string>? env, int max = 64)
    {
        if (env is null) return null;
        if (env.Count > max) return $"Up to {max} environment variables.";
        foreach (var (k, v) in env)
        {
            if (k.Length is 0 or > 64 || !(char.IsAsciiLetter(k[0]) || k[0] == '_') || k.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '_')))
                return "Environment names are letters, digits and _ (not starting with a digit).";
            if (v is null || v.Length > 2048 || v.Contains('\0') || v.Contains('\n') || v.Contains('\r')) return "An environment value is too long or has a line break.";
        }
        return null;
    }

    public static string? CheckDllOverrides(string? list)
    {
        if (string.IsNullOrEmpty(list)) return null;
        if (list.Length > 1024 || list.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-' or ',' or '=' or ';' or ' ' or '*')))
            return "Extra DLL overrides look like d3d11=n,b;dinput8=n,b (letters, digits, . _ - , = ;).";
        return null;
    }

    public static string? CheckGamescope(GamescopeOptions? o)
    {
        if (o is null) return null;
        foreach (var v in new[] { o.OutputWidth, o.OutputHeight, o.GameWidth, o.GameHeight })
            if (v is < 0 or > 16384) return "Gamescope sizes are 0 (auto) to 16384.";
        if (o.Refresh is < 0 or > 1000) return "Gamescope refresh is 0 (auto) to 1000 Hz.";
        if (o.Sharpness is < 0 or > 20) return "Gamescope sharpness is 0 (sharpest) to 20.";
        if (!Windows.Contains((o.Window ?? "windowed").ToLowerInvariant())) return "Gamescope window is windowed, borderless or fullscreen.";
        if (!Filters.Contains((o.Filter ?? "").ToLowerInvariant())) return "Gamescope filter is linear, nearest, fsr, nis or pixel.";
        if (o.ExtraArgs is { } x)
        {
            if (x.Length > 512 || x.Contains('\0') || x.Contains('\n') || x.Contains('\r')) return "The extra gamescope options are too long or have a line break.";
            IReadOnlyList<string> parts;
            try { parts = SplitArgs(x); } catch (FormatException ex) { return ex.Message; }
            if (parts.Contains("--")) return "Leave -- out of the extra gamescope options; the Client adds it before the game.";
        }
        return null;
    }

    /// <summary>The command line as one string for the preview (each part quoted when it needs it).</summary>
    public static string Quote(IEnumerable<string> parts) =>
        string.Join(" ", parts.Select(p => p.Length > 0 && p.All(c => char.IsAsciiLetterOrDigit(c) || "/._-=,:+@%".Contains(c)) ? p : "'" + p.Replace("'", "'\\''") + "'"));
}
