using System.Reflection;

namespace Exvs2.CardServer.Local.Update;

/// <summary>
/// Semantic version (major.minor.patch[-pre]) as used in release tags ("v1.2.3", "v1.3.0-beta.2").
/// A pre-release sorts before its release; pre-release parts compare numerically when both are numbers.
/// </summary>
public sealed record AppVersion(int Major, int Minor, int Patch, string Pre) : IComparable<AppVersion>
{
    public bool IsPrerelease => Pre.Length > 0;

    public static bool TryParse(string? s, out AppVersion v)
    {
        v = new AppVersion(0, 0, 0, "");
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) s = s[1..];
        var plus = s.IndexOf('+'); if (plus >= 0) s = s[..plus];
        var dash = s.IndexOf('-');
        var core = dash >= 0 ? s[..dash] : s;
        var pre = dash >= 0 ? s[(dash + 1)..] : "";
        var parts = core.Split('.');
        if (parts.Length is < 1 or > 3) return false;
        var n = new int[3];
        for (int i = 0; i < parts.Length; i++) if (!int.TryParse(parts[i], System.Globalization.NumberStyles.None, null, out n[i])) return false;
        if (pre.Length > 0 && !pre.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-')) return false;
        v = new AppVersion(n[0], n[1], n[2], pre);
        return true;
    }

    public static AppVersion Parse(string s) => TryParse(s, out var v) ? v : throw new FormatException("Not a version: " + s);

    public int CompareTo(AppVersion? o)
    {
        if (o is null) return 1;
        int c = Major.CompareTo(o.Major); if (c != 0) return c;
        c = Minor.CompareTo(o.Minor); if (c != 0) return c;
        c = Patch.CompareTo(o.Patch); if (c != 0) return c;
        if (Pre.Length == 0 && o.Pre.Length == 0) return 0;
        if (Pre.Length == 0) return 1;   // 1.2.0 > 1.2.0-beta.1
        if (o.Pre.Length == 0) return -1;
        var a = Pre.Split('.'); var b = o.Pre.Split('.');
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            bool an = int.TryParse(a[i], out var ai), bn = int.TryParse(b[i], out var bi);
            c = an && bn ? ai.CompareTo(bi) : an ? -1 : bn ? 1 : string.CompareOrdinal(a[i], b[i]);
            if (c != 0) return c;
        }
        return a.Length.CompareTo(b.Length);
    }

    public static bool operator >(AppVersion a, AppVersion b) => a.CompareTo(b) > 0;
    public static bool operator <(AppVersion a, AppVersion b) => a.CompareTo(b) < 0;
    public static bool operator >=(AppVersion a, AppVersion b) => a.CompareTo(b) >= 0;
    public static bool operator <=(AppVersion a, AppVersion b) => a.CompareTo(b) <= 0;
    public override string ToString() => $"{Major}.{Minor}.{Patch}" + (Pre.Length > 0 ? "-" + Pre : "");

    /// <summary>This program's version (InformationalVersion without the "+commit" part).</summary>
    public static AppVersion Current(Assembly? asm = null)
    {
        asm ??= Assembly.GetEntryAssembly() ?? typeof(AppVersion).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return TryParse(info, out var v) ? v : TryParse(asm.GetName().Version?.ToString(3), out v) ? v : new AppVersion(0, 0, 0, "");
    }
}
