using System.Runtime.InteropServices;
using System.Text.Json;

namespace Exvs2.CardServer.Local.Update;

public enum UpdateChannel { Stable, Beta, Prerelease }

/// <summary>
/// [2026-12-04] While <see cref="UiOffersOnlyPrerelease"/> is true, the Updates dropdown lists only Pre-release and
/// saved Stable, Beta, or missing values become Pre-release. Stable and Beta picking stays in the code so they can
/// be shown again later.
/// </summary>
public static class UpdateChannels
{
    public const bool UiOffersOnlyPrerelease = true;

    public static UpdateChannel Default => UpdateChannel.Prerelease;

    public static UpdateChannel Normalize(UpdateChannel? ch) =>
        UiOffersOnlyPrerelease ? UpdateChannel.Prerelease : ch ?? Default;

    public static bool TryParse(string? s, out UpdateChannel channel)
    {
        channel = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        return Enum.TryParse(s.Trim(), ignoreCase: true, out channel)
               && Enum.IsDefined(channel);
    }

    /// <summary>
    /// Whether this channel may offer a release. Stable: only non-prerelease (or a release tagged stable).
    /// Beta and Pre-release: pre-releases and later stables, whichever is newer. A manifest <c>channel</c>
    /// of "stable", "beta", or "prerelease" limits the release to that channel (stable is also offered to
    /// Beta and Pre-release, so a later 0.1.0 still reaches those users).
    /// </summary>
    public static bool Allows(UpdateChannel want, bool prerelease, string? releaseChannel = null)
    {
        if (TryParse(releaseChannel, out var tagged))
        {
            return want switch
            {
                UpdateChannel.Stable => tagged == UpdateChannel.Stable,
                UpdateChannel.Beta => tagged is UpdateChannel.Beta or UpdateChannel.Stable or UpdateChannel.Prerelease,
                UpdateChannel.Prerelease => tagged is UpdateChannel.Prerelease or UpdateChannel.Stable,
                _ => false
            };
        }
        return want is UpdateChannel.Beta or UpdateChannel.Prerelease || !prerelease;
    }
}

public enum UpdateMode { Auto, Ask, Off }

public sealed record ReleaseAsset(string Name, string Url, long Size);
public sealed record ReleaseInfo(AppVersion Version, string Tag, bool Prerelease, string Notes, DateTimeOffset? Published, IReadOnlyList<ReleaseAsset> Assets, string? Page);

/// <summary>
/// GitHub Releases feed (GET /repos/{owner}/{repo}/releases). Stable = normal releases; Beta = pre-releases and
/// normal ones (a Beta user also gets a newer Stable). Drafts are never used. The feed URL is configurable, so a test
/// or a mirror can serve the same JSON.
/// </summary>
public static class ReleaseFeed
{
    /// <summary>
    /// [2026-12-02 EXV-118] No address is typed into the Client's code. [2026-12-04 0.1.0-pre.1] The built-in feed comes from
    /// build input only (config/release/update-feed.txt or -p:UpdateFeedUrl=https://...), and only an https address counts.
    /// Blank (the default) = no built-in feed. An operator can still set a feed by hand (a mirror, tests).
    /// </summary>
    public static readonly string DefaultFeed = FeedFromBuild(UpdateSignature.BuildMetadata("Exvs2.UpdateFeedUrl"));

    /// <summary>The first non-comment https address in the build's feed setting, else "".</summary>
    public static string FeedFromBuild(string? raw)
    {
        foreach (var part in (raw ?? "").Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith('#')) continue;
            return Uri.TryCreate(part, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps ? part : "";
        }
        return "";
    }

    /// <summary>A GitHub "releases" API address, which earlier builds saved as the built-in feed. With no release channel
    /// yet it is treated like a blank feed (no contact), so an old saved setting doesn't make a new player's Updates page fail.</summary>
    public static bool IsGitHubReleasesApi(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase)
        && u.AbsolutePath.StartsWith("/repos/", StringComparison.Ordinal) && u.AbsolutePath.TrimEnd('/').EndsWith("/releases", StringComparison.Ordinal);
    public const string SumsName = "SHA256SUMS", SigName = "SHA256SUMS.sig";

    public static IReadOnlyList<ReleaseInfo> Parse(string json)
    {
        var list = new List<ReleaseInfo>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            if (r.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) continue;
            var tag = r.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            if (!AppVersion.TryParse(tag, out var v)) continue;
            var pre = r.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True;
            var assets = new List<ReleaseAsset>();
            if (r.TryGetProperty("assets", out var a) && a.ValueKind == JsonValueKind.Array)
                foreach (var x in a.EnumerateArray())
                {
                    var name = x.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var url = x.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    if (name is null || url is null) continue;
                    if (!Updater.FeedAllowed(url)) continue;
                    assets.Add(new ReleaseAsset(name, url, x.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : 0));
                }
            DateTimeOffset? pub = r.TryGetProperty("published_at", out var pa) && pa.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(pa.GetString(), out var dt) ? dt : null;
            list.Add(new ReleaseInfo(v, tag!, pre || v.IsPrerelease, r.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "", pub, assets,
                r.TryGetProperty("html_url", out var h) ? h.GetString() : null));
        }
        return list;
    }

    /// <summary>The newest release this channel may install that is newer than <paramref name="current"/>, or null.</summary>
    public static ReleaseInfo? Pick(IEnumerable<ReleaseInfo> releases, UpdateChannel channel, AppVersion current, string rid) =>
        releases.Where(r => UpdateChannels.Allows(channel, r.Prerelease))
                .Where(r => r.Version > current)
                .Where(r => AssetFor(r, rid) is not null && r.Assets.Any(a => a.Name == SumsName) && r.Assets.Any(a => a.Name == SigName))
                .OrderByDescending(r => r.Version)
                .FirstOrDefault();

    public static string ArchiveName(string rid) => rid.StartsWith("win", StringComparison.Ordinal) ? $"exvs2-client-{rid}.zip" : $"exvs2-client-{rid}.tar.gz";
    public static ReleaseAsset? AssetFor(ReleaseInfo r, string rid) => r.Assets.FirstOrDefault(a => a.Name == ArchiveName(rid));

    /// <summary>win-x64, linux-x64 or linux-arm64 for this process; null when there is no build for it.</summary>
    public static string? CurrentRid()
    {
        var arch = RuntimeInformation.ProcessArchitecture switch { Architecture.X64 => "x64", Architecture.Arm64 => "arm64", _ => null };
        if (arch is null) return null;
        if (OperatingSystem.IsWindows()) return arch == "x64" ? "win-x64" : null;
        if (OperatingSystem.IsLinux()) return "linux-" + arch;
        return null;
    }
}
