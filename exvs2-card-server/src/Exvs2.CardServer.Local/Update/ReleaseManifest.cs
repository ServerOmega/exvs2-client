using System.Text;
using System.Text.Json;

namespace Exvs2.CardServer.Local.Update;

/// <summary>One downloadable build of a component for one runtime (win-x64, linux-x64, linux-arm64).</summary>
public sealed record ManifestAsset(string Rid, string Name, string Url, string Sha256, long Size);

/// <summary>One component's newest release on a channel.</summary>
public sealed record ManifestRelease(string Component, AppVersion Version, bool Prerelease, string Notes, DateTimeOffset? Published, IReadOnlyList<ManifestAsset> Assets, AppVersion? MinPeer, HookBuildInfo? Hook = null, string? Channel = null);

/// <summary>[2026-12-02 hook-only update] The extra fields of a "hook" release: the DLL's own SHA-256 (the archive's is in its asset),
/// its netcode protocol window and the oldest Client that may take it.</summary>
public sealed record HookBuildInfo(string DllSha256, HookNet Net, AppVersion? MinClient);

/// <summary>
/// [2026-11-19] The single signed release manifest every program checks: the Client, the relay, the seat hub and the
/// matchmaker read the same file, so their versions move together. Layout (docs/RELEASES.md "Signed manifest"):
/// <code>
/// { "schema": 1, "published": "2026-12-01T00:00:00Z",
///   "components": { "client": [ { "version": "0.2.0", "prerelease": false, "notes": "...", "minPeer": "0.2.0",
///                                 "assets": [ { "rid": "win-x64", "name": "exvs2-client-win-x64.zip", "url": "https://...", "sha256": "...", "size": 123 } ] } ],
///                   "relay": [...], "hub": [...], "matchmaker": [...] } }
/// </code>
/// It is published next to "manifest.json.sig": one line "exvs2-sig-v1 " + base64 ECDSA P-256 signature over the
/// exact manifest bytes (<see cref="UpdateSignature"/>). Only public keys compiled into the program are trusted; the
/// signing key lives offline with the release owner and is never in the repo. Anything unsigned, badly signed or
/// unreadable is refused as a whole.
/// </summary>
public static class ReleaseManifest
{
    public const int Schema = 1;
    public const string SigSuffix = ".sig";
    public static readonly string[] Components = { "client", "relay", "hub", "matchmaker", "hook" };

    /// <summary>The build a hook release's asset is for: the hook DLL is the same file for Windows and for Wine / Proton.</summary>
    public const string HookRid = "any";

    /// <summary>
    /// False until the release channel exists (a manifest is published and the real key replaces the test key). While
    /// false the built-in feed is not contacted and the Updates page says "No releases yet"; a feed the operator sets
    /// by hand (a mirror, tests) still works. [2026-12-04 0.1.0-pre.1] Live once the build carries a release public key and
    /// a built-in feed (both build input, docs/RELEASE-KEY-WALKTHROUGH.md).
    /// </summary>
    public static readonly bool ChannelLive = UpdateSignature.ReleaseKeys.Length > 0 && ReleaseFeed.DefaultFeed.Length > 0;

    public static bool IsManifestUrl(string url) => url.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !url.Contains("api.github.com", StringComparison.OrdinalIgnoreCase);

    /// <summary>Verifies the signature first, then parses. Null when the signature or the content isn't valid.</summary>
    public static IReadOnlyList<ManifestRelease>? Read(byte[] manifest, string sigText, IEnumerable<string>? keys = null)
    {
        if (!UpdateSignature.Verify(manifest, sigText, keys)) return null;
        try { return Parse(Encoding.UTF8.GetString(manifest)); }
        catch (JsonException) { return null; }
    }

    public static IReadOnlyList<ManifestRelease>? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var sc) || !sc.TryGetInt32(out var schema) || schema != Schema) return null;
        var list = new List<ManifestRelease>();
        if (!root.TryGetProperty("components", out var comps) || comps.ValueKind != JsonValueKind.Object) return list;
        foreach (var comp in comps.EnumerateObject())
        {
            if (!Components.Contains(comp.Name) || comp.Value.ValueKind != JsonValueKind.Array) continue;
            foreach (var r in comp.Value.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object) continue;
                if (!AppVersion.TryParse(S(r, "version"), out var v)) continue;
                var assets = new List<ManifestAsset>();
                if (r.TryGetProperty("assets", out var a) && a.ValueKind == JsonValueKind.Array)
                    foreach (var x in a.EnumerateArray())
                    {
                        string? rid = S(x, "rid"), name = S(x, "name"), url = S(x, "url"), sha = S(x, "sha256")?.ToLowerInvariant();
                        if (rid is null || name is null || url is null || sha is null || sha.Length != 64 || !sha.All(Uri.IsHexDigit)) continue;
                        if (name.Contains('/') || name.Contains('\\') || name.Contains("..") || !Updater.FeedAllowed(url)) continue;
                        assets.Add(new ManifestAsset(rid, name, url, sha, x.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : 0));
                    }
                DateTimeOffset? pub = DateTimeOffset.TryParse(S(r, "published") ?? S(root, "published"), out var d) ? d : null;
                AppVersion? min = AppVersion.TryParse(S(r, "minPeer"), out var mv) ? mv : null;
                HookBuildInfo? hook = null;
                if (comp.Name == "hook")
                {
                    var dll = S(r, "dllSha256")?.ToLowerInvariant();
                    if (dll is null || dll.Length != 64 || !dll.All(Uri.IsHexDigit)) continue;   // a hook release must name its DLL
                    int? I(string k) => r.TryGetProperty(k, out var iv) && iv.TryGetInt32(out var i) ? i : null;
                    hook = new HookBuildInfo(dll, HookNet.Make(I("proto") ?? 0, I("minProto"), I("maxProto")), AppVersion.TryParse(S(r, "minClient"), out var mc) ? mc : null);
                }
                var pre = (r.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) || v.IsPrerelease;
                var ch = S(r, "channel");
                list.Add(new ManifestRelease(comp.Name, v, pre, S(r, "notes") ?? "", pub, assets, min, hook, ch));
            }
        }
        return list;
    }

    private static string? S(JsonElement e, string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>The newest release of <paramref name="component"/> this channel may install, newer than current, with a build for this runtime.</summary>
    public static ManifestRelease? Pick(IEnumerable<ManifestRelease> list, string component, UpdateChannel channel, AppVersion current, string rid) =>
        list.Where(r => r.Component == component && UpdateChannels.Allows(channel, r.Prerelease, r.Channel) && r.Version > current && r.Assets.Any(a => a.Rid == rid))
            .OrderByDescending(r => r.Version).FirstOrDefault();

    /// <summary>
    /// The newest hook release this channel may offer: newer than the installed hook (by version, or any version when the installed
    /// one has no readable version) and not the DLL already installed (<paramref name="installedSha"/>), with a build asset, and
    /// whose <c>minClient</c> this Client meets. Null when there is nothing to offer.
    /// </summary>
    public static ManifestRelease? PickHook(IEnumerable<ManifestRelease> list, UpdateChannel channel, AppVersion? installed, string? installedSha, AppVersion client) =>
        list.Where(r => r.Component == "hook" && r.Hook is not null && UpdateChannels.Allows(channel, r.Prerelease, r.Channel))
            .Where(r => r.Assets.Any(a => a.Rid == HookRid))
            .Where(r => installed is null || r.Version > installed)
            .Where(r => installedSha is null || !r.Hook!.DllSha256.Equals(installedSha, StringComparison.OrdinalIgnoreCase))
            .Where(r => r.Hook!.MinClient is not { } mc || client >= mc)
            .OrderByDescending(r => r.Version).FirstOrDefault();

    /// <summary>Peers (e.g. a Client and the matchmaker) agree when each is at least the other's published minPeer.</summary>
    public static bool Compatible(ManifestRelease? peerRelease, AppVersion mine) => peerRelease?.MinPeer is not { } m || mine >= m;
}

/// <summary>
/// [2026-11-19] What the relay, the seat hub and the matchmaker run to ask "is there a newer signed build of me?"
/// (check only; they install with their own service tooling). Shares the Client's verification code.
/// </summary>
public sealed class ManifestChecker(HttpClient http, IReadOnlyList<string>? keys = null)
{
    public sealed record Result(string State, string Message, ManifestRelease? Release);

    public async Task<Result> CheckAsync(string manifestUrl, string component, UpdateChannel channel, AppVersion current, string rid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(manifestUrl) || (!ReleaseManifest.ChannelLive && ReleaseFeed.IsGitHubReleasesApi(manifestUrl)))
            return new("no_releases", "No releases yet.", null);
        if (!Updater.FeedAllowed(manifestUrl)) return new("failed", "The release manifest must be an https address.", null);
        if (!ReleaseManifest.Components.Contains(component)) return new("failed", "Unknown component.", null);
        byte[] body, sig;
        try
        {
            using var r1 = await http.GetAsync(manifestUrl, ct);
            if (r1.StatusCode == System.Net.HttpStatusCode.NotFound) return new("no_releases", "No releases yet.", null);
            r1.EnsureSuccessStatusCode();
            body = await ReadCapped(r1, 1024 * 1024, ct);
            using var r2 = await http.GetAsync(manifestUrl + ReleaseManifest.SigSuffix, ct);
            if (!r2.IsSuccessStatusCode) return new("failed", "The release manifest has no signature.", null);
            sig = await ReadCapped(r2, 64 * 1024, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException) { return new("failed", "Couldn't reach the release manifest.", null); }
        var list = ReleaseManifest.Read(body, Encoding.UTF8.GetString(sig), keys);
        if (list is null) return new("failed", "The release manifest's signature is not valid.", null);
        if (!list.Any(r => r.Component == component)) return new("no_releases", "No releases yet.", null);
        var pick = ReleaseManifest.Pick(list, component, channel, current, rid);
        return pick is null ? new("up_to_date", $"Up to date ({current}).", null) : new("available", $"Version {pick.Version} is available.", pick);
    }

    static async Task<byte[]> ReadCapped(HttpResponseMessage r, int max, CancellationToken ct)
    {
        await using var s = await r.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await s.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > max) throw new IOException("download is larger than allowed");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }
}
