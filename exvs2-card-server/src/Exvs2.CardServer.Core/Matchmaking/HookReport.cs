namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// The Client reports official hook fingerprints on matchmaker HTTP so the matchmaker can reject
/// clients without an approved hook (see docs/HOOK-MATCHMAKER.md). No server deploy is included here.
/// </summary>
public static class HookReport
{
    public const string RequestHeader = "X-Exvs2-Hook-Sha256";
    public const string ReasonHeader = "X-Exvs2-Hook";
    /// <summary>[2026-12-02] The hook build's version text, e.g. "1.4.0". Sent only when known.</summary>
    public const string VersionHeader = "X-Exvs2-Hook-Version";
    /// <summary>[2026-12-02] Netcode protocol window of this Client's hook: "proto;min;max", e.g. "2;1;2". Sent only when known.</summary>
    public const string ProtoHeader = "X-Exvs2-Netcode-Proto";
    /// <summary>Netcode settings fingerprint of this Client's cabs ("n1-…", one value). Sent only when all its cabs agree; older matchmakers ignore it.</summary>
    public const string ProfileHeader = "X-Exvs2-Netcode-Profile";

    /// <summary>Comma-separated SHA-256 of official hooks in this Client's game folders, or null when none.</summary>
    public static Func<string?>? Current { get; set; }

    /// <summary>[2026-12-02] Hook version text and "proto;min;max" for the headers above (null = unknown, header omitted).</summary>
    public static Func<(string? Version, string? Proto)>? CurrentNet { get; set; }

    /// <summary>Value for <see cref="ProfileHeader"/> (null = omitted).</summary>
    public static Func<string?>? CurrentProfile { get; set; }
}

/// <summary>Adds <see cref="HookReport.RequestHeader"/> when <see cref="HookReport.Current"/> returns a value.</summary>
public sealed class HookHeaderHandler : DelegatingHandler
{
    public HookHeaderHandler(HttpMessageHandler inner) : base(inner) { }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            var v = HookReport.Current?.Invoke();
            if (!string.IsNullOrWhiteSpace(v))
            {
                request.Headers.Remove(HookReport.RequestHeader);
                request.Headers.TryAddWithoutValidation(HookReport.RequestHeader, v);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
        try
        {
            if (HookReport.CurrentNet?.Invoke() is { } n)
            {
                if (!string.IsNullOrWhiteSpace(n.Version)) { request.Headers.Remove(HookReport.VersionHeader); request.Headers.TryAddWithoutValidation(HookReport.VersionHeader, n.Version); }
                if (!string.IsNullOrWhiteSpace(n.Proto)) { request.Headers.Remove(HookReport.ProtoHeader); request.Headers.TryAddWithoutValidation(HookReport.ProtoHeader, n.Proto); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or InvalidOperationException) { }
        try
        {
            var p = HookReport.CurrentProfile?.Invoke();
            if (!string.IsNullOrWhiteSpace(p))
            {
                request.Headers.Remove(HookReport.ProfileHeader);
                request.Headers.TryAddWithoutValidation(HookReport.ProfileHeader, p);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException or InvalidOperationException) { }
        return base.SendAsync(request, cancellationToken);
    }
}
