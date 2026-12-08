using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// A short, stable fingerprint of the netcode settings a cab's hook actually runs with: every <see cref="HookDllSettings.NetcodeProfile"/>
/// key plus the hook's <c>Enabled</c> switch, each read from the folder's xinput-hook.ini or, when missing, the DLL's built-in default.
/// Two cabs only agree on input delay, start delay, frame pacing and time sync when these match, and the hook protocol
/// window alone can't tell (an operator can unlock netcode under Advanced, or an ini can be hand-edited).
/// The fingerprint is <c>n1-</c> + 16 hex digits of a SHA-256 over sorted <c>key=value</c> lines; values are normalized
/// (on/off as 1/0, numbers in plain form) so spelling differences that the DLL reads the same way don't change it.
/// </summary>
public static class NetcodeFingerprint
{
    public const string Prefix = "n1-";
    const int HexDigits = 16;

    static readonly string[] Keys = new[] { "Enabled" }.Concat(HookDllSettings.NetcodeProfile.Keys)
        .Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal).ToArray();

    /// <summary>The fingerprint of the shared netcode profile every locked cab uses.</summary>
    public static string Shared { get; } = Compute(k => k == "Enabled" ? "1" : HookDllSettings.NetcodeProfile[k]);

    /// <summary>The fingerprint of an ini document (null = no ini: every key at the DLL's built-in default).</summary>
    public static string Of(IniText? doc) => Compute(k => doc?.Get(HookDllSettings.Section, k));

    /// <summary>[0.1.0-pre.7] The fingerprint of an ini document as the hook with SHA-256 <paramref name="hookSha"/> runs it. A hook built before
    /// ExactMath (<see cref="ExeFingerprints.HooksWithoutExactMath"/>) always counts as ExactMath off, whatever the ini says; a hook that has it
    /// but keeps it off by default (<see cref="ExeFingerprints.HooksWithExactMathOffByDefault"/>) counts as off when the ini has no ExactMath line.
    /// Any other hook (the shipped one, a test build) reads the ini or the Client's default. So a cab never claims exact math it doesn't run.</summary>
    public static string Of(IniText? doc, string? hookSha) => Compute(k => EffectiveValue(doc, hookSha, k));

    private static string? EffectiveValue(IniText? doc, string? hookSha, string k)
    {
        var v = doc?.Get(HookDllSettings.Section, k);
        if (k != ExactMathKey || string.IsNullOrEmpty(hookSha)) return v;
        if (ExeFingerprints.HooksWithoutExactMath.Contains(hookSha, StringComparer.OrdinalIgnoreCase)) return "0";
        if (v is null && ExeFingerprints.HooksWithExactMathOffByDefault.Contains(hookSha, StringComparer.OrdinalIgnoreCase)) return "0";
        return v;
    }

    /// <summary>Research settings hash v1: the full SHA-256 of the same normalized numeric/boolean netcode allowlist as n1.</summary>
    public static string? ResearchHash(IniText? doc, string? hookSha)
    {
        foreach (var key in Keys)
        {
            var value = (EffectiveValue(doc, hookSha, key) ?? BuiltIn(key)).Trim();
            if (!IsOnOff(key) && value.Length > 0 &&
                (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number)))
                return null;
        }
        return ComputeHash(k => EffectiveValue(doc, hookSha, k));
    }

    /// <summary>The ini key of the exact-math switch (part of the locked netcode profile).</summary>
    public const string ExactMathKey = "ExactMath";

    /// <summary>The fingerprint of one game folder's xinput-hook.ini. Never throws for a missing or unreadable file (built-in defaults).</summary>
    public static string OfFolder(string folder) => OfFolder(folder, null);

    /// <summary>[0.1.0-pre.7] Like <see cref="OfFolder(string)"/>, for the hook with SHA-256 <paramref name="hookSha"/> (see <see cref="Of(IniText?, string?)"/>).</summary>
    public static string OfFolder(string folder, string? hookSha)
    {
        IniText? doc = null;
        try { if (CabFileIo.ReadShared(Path.Combine(folder, HookDllSettings.IniName)) is { } b) doc = IniText.Parse(b); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Of(doc, hookSha);
    }

    /// <summary>True for a value this Client would send (prefix plus 16 lowercase hex digits).</summary>
    public static bool IsValid(string? v) =>
        v is not null && v.Length == Prefix.Length + HexDigits && v.StartsWith(Prefix, StringComparison.Ordinal)
        && v.AsSpan(Prefix.Length).ToString().All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    static string Compute(Func<string, string?> read) => Prefix + ComputeHash(read)[..HexDigits];

    static string ComputeHash(Func<string, string?> read)
    {
        var sb = new StringBuilder();
        foreach (var k in Keys) sb.Append(k).Append('=').Append(Normalize(k, read(k) ?? BuiltIn(k))).Append('\n');
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    static string BuiltIn(string key)
    {
        if (key == "Enabled" || HookDllSettings.Known.Any(k => k.Key == key)) return "1";
        foreach (var e in HookDllSettings.Extra) if (e.Key == key) return e.Default;
        return "";
    }

    static bool IsOnOff(string key) =>
        key == "Enabled" || HookDllSettings.Known.Any(k => k.Key == key) || HookDllSettings.Extra.Any(e => e.Key == key && e.Kind == "onoff");

    static string Normalize(string key, string value)
    {
        value = value.Trim();
        if (value.Length == 0) return "";
        if (IsOnOff(key)) return HookDllSettings.Truthy(value) ? "1" : "0";
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d))
            return d.ToString("R", CultureInfo.InvariantCulture);
        return value.ToLowerInvariant();
    }
}

/// <summary>
/// The netcode fingerprints of the hook-enabled game folders on this Client. <see cref="Conflict"/> = two cabs here use different
/// settings (they would stall or desync against each other). <see cref="Wire"/> is what goes to a matchmaker: the distinct
/// fingerprints, sorted, comma-separated (null when there is no folder to report).
/// </summary>
public sealed record NetcodeProfileReport(IReadOnlyList<string> Fingerprints)
{
    public static readonly NetcodeProfileReport None = new(Array.Empty<string>());
    public bool Conflict => Fingerprints.Count > 1;
    public bool Shared => Fingerprints.Count > 0 && Fingerprints.All(f => f == NetcodeFingerprint.Shared);
    public string? Wire => Fingerprints.Count == 0 ? null : string.Join(",", Fingerprints);
}
