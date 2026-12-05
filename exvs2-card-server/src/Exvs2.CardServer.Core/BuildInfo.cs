using System.Reflection;

namespace Exvs2.CardServer.Core;

/// <summary>
/// This program's version for the window, the web UI and what it tells matchmaking servers: the semver from the build
/// (Directory.Build.props, or -p:Version for releases) plus the short git commit the .NET SDK puts after "+" in the
/// InformationalVersion, e.g. "0.0.1-proto+993b916". Display only; the updater keeps using <c>AppVersion.Current</c>.
/// </summary>
public static class BuildInfo
{
    public const int MaxVersionLength = 48;

    private static readonly Lazy<(string Version, string Commit)> Parsed = new(() =>
        Parse(typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            typeof(BuildInfo).Assembly.GetName().Version?.ToString(3)));

    /// <summary>"0.0.1-proto" (no commit).</summary>
    public static string Version => Parsed.Value.Version;

    /// <summary>Short (7) git commit, or "" if the build had none.</summary>
    public static string Commit => Parsed.Value.Commit;

    /// <summary>"0.0.1-proto+993b916" (or just the version).</summary>
    public static string Display => Commit.Length > 0 ? Version + "+" + Commit : Version;

    /// <summary>"exvs2-client" when running as the Client, "exvs2-card-server" when run on its own.</summary>
    public static string Product
    {
        get
        {
            var n = Assembly.GetEntryAssembly()?.GetName().Name;
            return n is "exvs2-card-server" ? n : "exvs2-client";
        }
    }

    /// <summary>What presence reports send as clientVersion: "exvs2-client/0.0.1-proto+993b916".</summary>
    public static string ClientVersion => Product + "/" + Display;

    /// <summary>User-Agent for requests to matchmaking servers (no machine or user details).</summary>
    public static string UserAgent => ClientVersion;

    /// <summary>("0.0.1-proto", "993b916") from "0.0.1-proto+993b916c370e…"; falls back to the assembly version.</summary>
    public static (string Version, string Commit) Parse(string? informational, string? fallback = null)
    {
        var info = (informational ?? "").Trim();
        var plus = info.IndexOf('+');
        var ver = plus >= 0 ? info[..plus] : info;
        var commit = plus >= 0 ? ShortCommit(info[(plus + 1)..]) : "";
        ver = CleanVersion(ver) ?? CleanVersion(fallback) ?? "0.0.0";
        return (ver, commit);
    }

    /// <summary>First 7 hex digits of a commit id, lower case; "" if it isn't one.</summary>
    public static string ShortCommit(string? s)
    {
        s = (s ?? "").Trim().ToLowerInvariant();
        if (s.Length < 7 || s.Length > 64 || !s.All(Uri.IsHexDigit)) return "";
        return s[..7];
    }

    /// <summary>
    /// A version string from somewhere else (a matchmaker's /status, another player's row), made safe to show:
    /// letters, digits and . + - _ / only, at most <see cref="MaxVersionLength"/> characters. Null if nothing is left.
    /// Same rule as the matchmaker's BuildInfo.CleanVersion.
    /// </summary>
    public static string? CleanVersion(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        var t = new string(v.Trim().Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '+' or '-' or '_' or '/').ToArray());
        if (t.Length == 0) return null;
        return t.Length > MaxVersionLength ? t[..MaxVersionLength] : t;
    }
}
