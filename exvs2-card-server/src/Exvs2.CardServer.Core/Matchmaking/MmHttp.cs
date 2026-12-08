namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// [2026-11-27 security] HTTP settings for every call to a matchmaker (or anything a matchmaker points us at): no
/// redirects (a hostile server can't bounce our secret headers or requests to the LAN), no cookies, a header size cap,
/// and a reply size cap so one huge answer can't eat the Client's memory.
/// </summary>
public static class MmHttp
{
    /// <summary>Largest matchmaker reply the Client reads (room lists, boards, profiles are far smaller).</summary>
    public const long MaxReplyBytes = 4 * 1024 * 1024;

    public static SocketsHttpHandler Handler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(10),
        MaxResponseHeadersLength = 64,   // KB
        MaxResponseDrainSize = 64 * 1024,
    };

    /// <summary>[2026-11-27 plan §6] Wrap a handler so replies are signature-checked per <see cref="MmTrust"/> (no-op while the mode is Off).</summary>
    public static HttpMessageHandler Signed(HttpMessageHandler inner, long maxReply = MaxReplyBytes) => new HookRejectHandler(new HookHeaderHandler(new MmSignatureHandler(inner, maxReply)));

    /// <summary>[2026-12-08, from #15 by ahhlun] Like <see cref="Signed"/>, but replies are only verified: no identity is enrolled,
    /// rotated or recorded, and no hook report headers are added. Requests marked <see cref="PublicReadHttp.Mark"/> get the same
    /// read-only check even through <see cref="Signed"/>.</summary>
    public static HttpMessageHandler PublicRead(HttpMessageHandler inner, long maxReply = MaxReplyBytes) => new MmSignatureHandler(inner, maxReply, rememberIdentity: false);

    /// <summary>An HttpClient over <paramref name="handler"/> with the reply size cap.</summary>
    public static HttpClient Client(HttpMessageHandler handler, TimeSpan timeout, bool disposeHandler = true, long maxReply = MaxReplyBytes)
        => new(handler, disposeHandler) { Timeout = timeout, MaxResponseContentBufferSize = maxReply };
}
