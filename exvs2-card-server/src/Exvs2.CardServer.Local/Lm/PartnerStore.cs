using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2LmStandin.Relay;

namespace Exvs2.CardServer.Local.Lm;

/// <summary>[2026-12-16 partner store] The matchmaker's answer to POST /tag/partner-store/{pilotId}.</summary>
public sealed record PartnerAnswer(string State, string? Error = null, int RetryMs = 1000, string? Store = null, string? Lm = null,
    int Seat = 0, uint CabId = 0, uint PartnerPilotId = 0, int PartnerSeat = 0, uint PartnerCabId = 0, string? Grant = null,
    uint RoomId = 0, string? HubHost = null, int HubPort = 0, string? HubKeyPin = null, long Expires = 0)
{
    public bool Paired => State == "paired";
    public bool Waiting => State == "waiting";
}

/// <summary>
/// [2026-12-16 partner store] Route Battle and partner play with a player at another home (exvs2-server
/// docs/PARTNER-STORE.md). Route Battle finds its partner in the store, never through online matching, so both players'
/// relays join a store of their own on the LM hub ("pair-" + store id). The hook gets a signaling-only grant: the
/// direct path (IPv6 or hole punch) carries the game; nothing is relayed.
/// </summary>
public static class PartnerStore
{
    /// <summary>The terminal id the game builds for a cab: last byte of its address &lt;&lt; 24 | 0x026400 | 0x40 + seat.</summary>
    public static uint CabId(IPAddress cab, int seat)
    {
        if (cab.IsIPv4MappedToIPv6) cab = cab.MapToIPv4();
        if (cab.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || seat is < 1 or > 16) return 0;
        return (uint)cab.GetAddressBytes()[3] << 24 | 0x026400u | (uint)(0x40 + seat);
    }

    public static PartnerAnswer Parse(int status, string? text)
    {
        JsonObject? o = null;
        try { o = JsonNode.Parse(string.IsNullOrWhiteSpace(text) || text.Length > 16384 ? "{}" : text) as JsonObject; } catch (JsonException) { }
        string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        long L(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0;
        if (status is 404 or 405 && S(o?["error"]) is null) return new("error", "This server can't connect players across homes yet.");
        if (status != 200 || o is null || o["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var b) && !b)
            return new("error", Plain(S(o?["error"])) ?? (status == 0 ? "The matchmaker didn't answer. Try again in a moment." : $"The matchmaker refused ({status})."));
        var state = S(o["state"]);
        if (state == "waiting") return new("waiting", RetryMs: (int)Math.Clamp(L(o["retryMs"]), 250, 5000));
        if (state != "paired") return new("error", "The matchmaker sent an answer this Client doesn't know.");
        var grant = S(o["grant"]);
        var store = S(o["store"]);
        var lm = S(o["lm"]);
        if (store is null || lm != "pair-" + store || !Exvs2LmStandin.Relay.CardSignin.IsStoreId(store) || !GameFiles.HookRelayGrant.Valid(grant))
            return new("error", "The matchmaker's answer was damaged. Try again.");
        var p = o["partner"] as JsonObject;
        var h = o["hub"] as JsonObject;
        var hubHost = S(h?["host"])?.Trim();
        var hubPort = L(h?["port"]);
        var hubKeyPin = S(h?["keyPin"])?.Trim();
        if (!string.IsNullOrEmpty(hubHost) && !IsSafeHubHost(hubHost))
            return new("error", "The matchmaker sent an invalid LM hub address.");
        if (hubPort != 0 && hubPort is < 1 or > 65535)
            return new("error", "The matchmaker sent an invalid LM hub port.");
        if (!string.IsNullOrEmpty(hubKeyPin) && !IsSafeKeyPin(hubKeyPin))
            return new("error", "The matchmaker sent an invalid LM hub key.");
        return new("paired", Store: store, Lm: lm, Seat: (int)L(o["seat"]), CabId: (uint)L(o["cabId"]), PartnerPilotId: (uint)L(p?["pilotId"]),
            PartnerSeat: (int)L(p?["seat"]), PartnerCabId: (uint)L(p?["cabId"]), Grant: grant, RoomId: (uint)L(o["roomId"]),
            HubHost: string.IsNullOrEmpty(hubHost) ? null : hubHost, HubPort: (int)hubPort, HubKeyPin: string.IsNullOrEmpty(hubKeyPin) ? null : hubKeyPin, Expires: L(o["expires"]));
    }

    /// <summary>Rejects loopback, unspecified, link-local, multicast, or malformed hub hosts from a matchmaker reply.</summary>
    public static bool IsSafeHubHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim();
        if (h.Length > 253 || h.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '/' or '\\' or '?' or '#' or '@')) return false;
        var bare = h.Trim('[', ']');
        if (IPAddress.TryParse(bare, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return false;
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                var b = ip.GetAddressBytes();
                if (b[0] == 0 || b[0] == 127 || (b[0] == 169 && b[1] == 254) || b[0] >= 224) return false;
            }
            else if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal) return false;
            return true;
        }
        var lower = h.TrimEnd('.').ToLowerInvariant();
        if (lower == "localhost" || lower.EndsWith(".localhost", StringComparison.Ordinal)) return false;
        return Uri.CheckHostName(h) == UriHostNameType.Dns;
    }

    public static bool IsSafeKeyPin(string? pin)
    {
        if (string.IsNullOrWhiteSpace(pin)) return false;
        var p = pin.Trim();
        return p.Length is >= 16 and <= 256 && p.All(c => c is >= '!' and <= '~');
    }

    private static string? HostOfUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) && !string.IsNullOrWhiteSpace(u.Host)
            ? u.Host.Trim('[', ']').ToLowerInvariant() : null;

    /// <summary>Verifies that any hub host/key pin in <paramref name="a"/> matches the player's configured hub, pass server,
    /// or active matchmaker and never silently replaces a pinned hub key.</summary>
    public static string? HubProblem(LmSettings current, PartnerAnswer a, string? matchUrl = null)
    {
        var curHost = string.IsNullOrWhiteSpace(current.HubHost) ? null : current.HubHost.Trim().Trim('[', ']').ToLowerInvariant();
        var ansHost = string.IsNullOrWhiteSpace(a.HubHost) ? null : a.HubHost.Trim().Trim('[', ']').ToLowerInvariant();
        if (ansHost is not null)
        {
            if (!IsSafeHubHost(a.HubHost)) return "The matchmaker sent an invalid LM hub address.";
            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (curHost is not null) allowed.Add(curHost);
            if (HostOfUrl(current.HubPassUrl) is { } passHost) allowed.Add(passHost);
            if (HostOfUrl(matchUrl) is { } mmHost) allowed.Add(mmHost);
            if (allowed.Count > 0 && !allowed.Contains(ansHost))
                return "The matchmaker pointed Play together at an unrecognized LM hub.";
        }
        if (!string.IsNullOrWhiteSpace(a.HubKeyPin))
        {
            if (!IsSafeKeyPin(a.HubKeyPin)) return "The matchmaker sent an invalid LM hub key.";
            var sameHub = ansHost is null || (curHost is not null && string.Equals(curHost, ansHost, StringComparison.OrdinalIgnoreCase));
            if (sameHub && !string.IsNullOrWhiteSpace(current.HubKey)
                && !string.Equals(current.HubKey.Trim(), a.HubKeyPin.Trim(), StringComparison.OrdinalIgnoreCase))
                return "The matchmaker sent a different LM hub key than the one saved in Settings → LM.";
        }
        return null;
    }

    private static string? Plain(string? s) => s is null ? null : TunnelConnection.Safe(s, 200);

    /// <summary>Why this PC can't play together across homes right now (one plain line), or null.</summary>
    public static string? Problem(LmSettings s)
    {
        if (s.Mode is LmMode.Official or LmMode.Lite or LmMode.Custom) return "Playing together across homes needs the Client's built-in LM (Settings → LM).";
        if (s.OneLmPerCab) return "Playing together across homes works with one cab on this PC; turn off one LM per cab first.";
        if (LmSettings.NormalizePassUrl(s.HubPassUrl) is null || string.IsNullOrWhiteSpace(s.HubCardUid))
            return "Sign in to the LM hub with your card first (Settings → LM → Card sign-in).";
        return null;
    }

    /// <summary>The LM settings while paired: the relay on the pair's store with card sign-in. Everything else is kept, so
    /// stopping puts the old settings back unchanged.</summary>
    public static LmSettings PairSettings(LmSettings current, PartnerAnswer a)
    {
        var s = current.Clone();
        s.Mode = LmMode.Relay;
        s.HubAuth = "card";
        s.Lm = a.Lm!;
        s.LmCode = null;
        if (!string.IsNullOrWhiteSpace(a.HubHost)) { s.HubHost = a.HubHost.Trim(); if (a.HubPort is > 0 and <= 65535) s.HubPort = a.HubPort; }
        if (!string.IsNullOrWhiteSpace(a.HubKeyPin)) s.HubKey = a.HubKeyPin.Trim();
        // the cabs probe each other's clock lists before team select lists them: the peer sync mesh must be on
        var boot = s.BootSettings is null ? new Exvs2LmStandin.Lm.LmBootSettings()
            : JsonSerializer.Deserialize<Exvs2LmStandin.Lm.LmBootSettings>(JsonSerializer.Serialize(s.BootSettings)) ?? new Exvs2LmStandin.Lm.LmBootSettings();
        boot.PeerSync = true;
        s.BootSettings = boot;
        return s;
    }
}

/// <summary>[2026-12-16 partner store] HTTP for /tag/partner-store (same /tag secret and card proof as /tag/room).</summary>
public sealed class PartnerStoreClient
{
    private readonly HttpClient _http;

    public PartnerStoreClient(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(Core.Matchmaking.PilotProofSigner.Wrap(handler ?? Core.Matchmaking.MmHttp.Signed(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false }, 64 * 1024))) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 64 * 1024 };
        _http.DefaultRequestHeaders.UserAgent.TryParseAdd(Core.BuildInfo.UserAgent);
    }

    public async Task<PartnerAnswer> AskAsync(string matchUrl, string secret, uint pilotId, uint partner, uint cabId, int seat, PassRequest card, CancellationToken ct)
    {
        var b = Parity.PlayerListClient.BaseUrl(matchUrl);
        if (b is null || string.IsNullOrWhiteSpace(secret) || pilotId == 0) return new("error", "This Client has no matchmaker (Servers).");
        using var req = new HttpRequestMessage(HttpMethod.Post, b + "/tag/partner-store/" + pilotId.ToString(CultureInfo.InvariantCulture))
        {
            Content = JsonContent.Create(new { partner, cabId, seat, card }),
        };
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try
        {
            using var resp = await _http.SendAsync(req, ct);
            return PartnerStore.Parse((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException) { return PartnerStore.Parse(0, null); }
    }

    public async Task StopAsync(string matchUrl, string secret, uint pilotId, CancellationToken ct)
    {
        var b = Parity.PlayerListClient.BaseUrl(matchUrl);
        if (b is null || string.IsNullOrWhiteSpace(secret) || pilotId == 0) return;
        using var req = new HttpRequestMessage(HttpMethod.Delete, b + "/tag/partner-store/" + pilotId.ToString(CultureInfo.InvariantCulture));
        req.Headers.Add("X-Tag-Secret", secret.Trim());
        try { using var _ = await _http.SendAsync(req, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException) { }
    }
}
