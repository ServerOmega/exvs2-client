using Exvs2.CardServer.Core.Config;
using Microsoft.Extensions.Logging;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// The matchmaking settings the running card server uses (RegisterPcb SRV_MATCH / SRV_STUN, Ping, result label) and the
/// room-registry client built from them, swappable at runtime without restarting the card server. A swap replaces both
/// in one step: requests already running finish with what they started with, new requests use the new server.
/// The tag secret is only ever given to the registry client of the server it belongs to; it is never logged.
/// </summary>
public sealed class LiveMatchmaking : IRoomRegistry, IRoomManager, IFriendsRegistry
{
    private sealed record State(MatchmakingConfig Mm, IRoomRegistry Rooms, bool SecretSet, long Generation, TagAuthWatch Auth, bool OwnKey = false);

    private readonly Func<HttpMessageHandler>? _handler;
    private readonly ILogger _log;
    private State _s;

    public LiveMatchmaking(MatchmakingConfig mm, string? tagSecret, ILogger log, Func<HttpMessageHandler>? handler = null)
    {
        _handler = handler; _log = log;
        _s = Build(mm, tagSecret, 1);
    }

    /// <summary>A copy of the settings in use right now.</summary>
    public MatchmakingConfig Settings => Volatile.Read(ref _s).Mm;
    public bool TagSecretSet => Volatile.Read(ref _s).SecretSet;
    public long Generation => Volatile.Read(ref _s).Generation;
    /// <summary>[2026-11-22] The last /tag answer from this server was 401/403: it rejected our tag secret (wrong server's
    /// secret, or none). Cleared by the next successful answer and on every server switch.</summary>
    public bool TagSecretRejected => Volatile.Read(ref _s).Auth.Rejected;
    /// <summary>[2026-11-22 tag keys] The secret in use is this Client's own key from the matchmaker (not a pasted shared secret).</summary>
    public bool UsingOwnKey => Volatile.Read(ref _s).OwnKey;
    /// <summary>[2026-11-22 tag keys] What the matchmaker said about our key on its last 401 ("revoked", "unknown", "missing"), or null.</summary>
    public string? RejectedKeyState => Volatile.Read(ref _s).Auth.KeyState;
    /// <summary>[2026-11-22 tag keys] The words the social pages show when /tag refused us, matched to why.</summary>
    public string RejectionMessage => TagAuthWatch.MessageFor(TagSecretSet, UsingOwnKey, RejectedKeyState);
    /// <summary>[2026-11-30] Forwarded to the live <see cref="TagAuthWatch"/> (including after a server switch).</summary>
    public Action<string?>? OnPilotClaimed { get; set; }
    /// <summary>The registry client in use (for tests: whether one is configured and which secret header it carries).</summary>
    public IRoomRegistry Current => Volatile.Read(ref _s).Rooms;

    /// <summary>Switches to another matchmaking server (or none: empty MatchUrl). Returns the new generation.</summary>
    public long Swap(MatchmakingConfig mm, string? tagSecret)
    {
        var old = Volatile.Read(ref _s);
        var next = Build(mm, tagSecret, old.Generation + 1);
        Volatile.Write(ref _s, next);
        if (old.Rooms is IDisposable d) _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(30)); d.Dispose(); });
        _log.LogInformation("matchmaking switched live to {Label} (match url {Set}, tag secret {Secret})", next.Mm.Label,
            next.Mm.MatchUrl.Length > 0 ? "set" : "none", next.SecretSet ? "set" : "not set");
        return next.Generation;
    }

    private State Build(MatchmakingConfig mm, string? secret, long gen)
    {
        var copy = Copy(mm);
        secret = string.IsNullOrWhiteSpace(secret) ? null : secret.Trim();
        // [2026-11-24 security audit H1] card proofs on /tag calls (PilotProofSigner)
        var auth = new TagAuthWatch(PilotProofSigner.Wrap(_handler?.Invoke() ?? MmHttp.Signed(MmHttp.Handler()))) { OnPilotClaimed = h => OnPilotClaimed?.Invoke(h), Log = _log };
        IRoomRegistry rooms = copy.EffectiveTagUrl() is { Length: > 0 } tagUrl
            ? new RoomRegistryClient(WithUserAgent(MmHttp.Client(auth, TimeSpan.FromMilliseconds(Math.Clamp(copy.TimeoutMs, 200, 10_000)))), tagUrl, secret, _log)
            : new NoRoomRegistry();
        return new State(copy, rooms, secret is not null, gen, auth, TagKeyClient.IsOwnKey(secret));
    }

    public static MatchmakingConfig Copy(MatchmakingConfig m) => new()
    {
        Label = m.Label, MatchUrl = m.MatchUrl, TagUrl = m.TagUrl, TagSecretFile = m.TagSecretFile, StunHost = m.StunHost, StunPort = m.StunPort,
        SendMatchingTag = m.SendMatchingTag, TimeoutMs = m.TimeoutMs,
    };

    public bool Configured => Current.Configured;
    public Task<IReadOnlyList<RoomInfo>?> RoomsFor(uint pilotId, CancellationToken ct) => Current.RoomsFor(pilotId, ct);
    public Task<RoomInfo?> SelectedFor(uint pilotId, CancellationToken ct) => Current.SelectedFor(pilotId, ct);
    public Task<bool> Register(uint pilotId, uint roomId, CancellationToken ct) => Current.Register(pilotId, roomId, ct);

    // [2026-11-19] custom rooms from the web page; no registry configured = "registry down"
    private IRoomManager? Manager => Current as IRoomManager;
    public Task<RoomOutcome> Create(uint ownerPilotId, string ownerName, RoomCreate c, CancellationToken ct) => Manager?.Create(ownerPilotId, ownerName, c, ct) ?? Task.FromResult(RoomOutcome.RegistryDown);
    public Task<RoomOutcome> Join(string code, uint pilotId, string name, CancellationToken ct) => Manager?.Join(code, pilotId, name, ct) ?? Task.FromResult(RoomOutcome.RegistryDown);
    public Task<RoomOutcome> Leave(string code, uint pilotId, CancellationToken ct) => Manager?.Leave(code, pilotId, ct) ?? Task.FromResult(RoomOutcome.RegistryDown);
    public Task<RoomOutcome> Close(string code, uint pilotId, CancellationToken ct) => Manager?.Close(code, pilotId, ct) ?? Task.FromResult(RoomOutcome.RegistryDown);
    public Task<RoomOutcome> Lookup(string code, CancellationToken ct) => Manager?.Lookup(code, ct) ?? Task.FromResult(RoomOutcome.RegistryDown);
    public Task<RoomOutcome> JoinPublic(long roomId, uint pilotId, string name, CancellationToken ct) => Manager?.JoinPublic(roomId, pilotId, name, ct) ?? Task.FromResult(RoomOutcome.RegistryDown);

    // [2026-11-19] friends and block lists (matchmaker /tag/friends); none configured = down
    private IFriendsRegistry? FriendsReg => Current as IFriendsRegistry;
    public Task<FriendCapabilities?> Capabilities(CancellationToken ct) =>
        FriendsReg?.Capabilities(ct) ?? Task.FromResult<FriendCapabilities?>(null);
    public async Task<FriendPage?> Friends(uint pilotId, string tab, string? q, int page, int pageSize, CancellationToken ct)
    {
        var state = Volatile.Read(ref _s);
        try
        {
            var result = state.Rooms is IFriendsRegistry friends ? await friends.Friends(pilotId, tab, q, page, pageSize, ct) : null;
            if (ReferenceEquals(state, Volatile.Read(ref _s))) return result;
        }
        catch (FriendRegistryException) when (!ReferenceEquals(state, Volatile.Read(ref _s))) { }
        throw new FriendRegistryException("friends-registry-changed", "The active friends server changed. Refresh the list.", System.Net.HttpStatusCode.Conflict);
    }
    public Task<FriendOutcome> Request(uint fromPilotId, string fromName, uint toPilotId, string source, CancellationToken ct) =>
        FriendsReg?.Request(fromPilotId, fromName, toPilotId, source, ct) ?? Task.FromResult(new FriendOutcome(toPilotId, FriendResult.Down));
    public Task<IReadOnlyList<FriendOutcome>> Act(string op, uint pilotId, string name, IReadOnlyList<uint> others, bool deleteTagTeams, string source, CancellationToken ct) =>
        FriendsReg?.Act(op, pilotId, name, others, deleteTagTeams, source, ct) ?? Task.FromResult<IReadOnlyList<FriendOutcome>>(others.Select(o => new FriendOutcome(o, FriendResult.Down)).ToList());
    /// <summary>[2026-11-19] Tag-team invitations on the matchmaker; null when no matchmaker is configured.</summary>
    public ITagInvites? Invites => Current as ITagInvites;
    public Task<IReadOnlyList<uint>?> BlockedIds(uint pilotId, int max, CancellationToken ct) => FriendsReg?.BlockedIds(pilotId, max, ct) ?? Task.FromResult<IReadOnlyList<uint>?>(null);
    public Task<bool> UpdateName(uint pilotId, string name, CancellationToken ct) =>
        FriendsReg?.UpdateName(pilotId, name, ct) ?? Invites?.UpdateName(pilotId, name, ct) ?? Task.FromResult(false);
    /// <summary>[2026-12-14] Cross-server friends: make the active matchmaker this player's friends server.</summary>
    public Task<FriendHomeResult?> SetHome(uint pilotId, string serverId, CancellationToken ct) =>
        FriendsReg?.SetHome(pilotId, serverId, ct) ?? Task.FromResult<FriendHomeResult?>(null);

    /// <summary>Tells the matchmaker which Client build is calling ("exvs2-client/0.0.1-proto+993b916").</summary>
    private static HttpClient WithUserAgent(HttpClient http)
    {
        http.DefaultRequestHeaders.UserAgent.TryParseAdd(BuildInfo.UserAgent);
        return http;
    }
}

/// <summary>[2026-11-22] Watches /tag answers: 401/403 = this server rejected our tag secret; any 2xx clears it.
/// [2026-11-22 tag keys] Also keeps the matchmaker's X-Tag-Key reason (revoked / unknown / missing). A 403 that only
/// says a player is in use by another card server (pilot-claimed) is not a rejection of the secret.</summary>
public sealed class TagAuthWatch(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    public const string Message = "This matchmaker rejected your key. Pick the server again on the Servers page or re-save its key.";
    public const string NoKeyMessage = "This Client has no key for this matchmaker yet. Open the Servers page: it gets one by itself, or asks for an invite code if the server is invite-only.";
    public const string KeyRejectedMessage = "This matchmaker no longer accepts this Client's key. Open the Servers page and press Re-register.";
    public const string KeyBlockedMessage = "This matchmaker's operator blocked this Client's key. Ask them, or pick another server on the Servers page.";

    public static string MessageFor(bool secretSet, bool ownKey, string? keyState) =>
        !secretSet ? NoKeyMessage : !ownKey ? Message : keyState == "revoked" ? KeyBlockedMessage : KeyRejectedMessage;

    private volatile bool _rejected;
    private volatile string? _keyState;
    public bool Rejected => _rejected;
    public string? KeyState => _keyState;
    public static bool IsRejection(System.Net.HttpStatusCode s) => s is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden;

    /// <summary>[2026-11-30] Called when a /tag answer is 403 pilot-claimed. The argument is the holder kind
    /// (<c>legacy</c>, <c>other-key</c>) when the matchmaker sent X-Tag-Holder, otherwise null. Never a key id.</summary>
    public Action<string?>? OnPilotClaimed { get; set; }

    public static string? HolderKind(HttpResponseMessage r)
    {
        if (r.Headers.TryGetValues("X-Tag-Holder", out var hv) && hv.FirstOrDefault() is { Length: > 0 } h)
        {
            var v = h.Trim().ToLowerInvariant();
            return v is "legacy" or "other-key" ? v : "other-key";
        }
        return null;
    }

    /// <summary>[2026-12-09] Where a refusal is written (the Client's log). Null = not logged.</summary>
    public ILogger? Log { get; set; }
    private readonly object _logMu = new();
    private string? _lastRefusal;
    private long _lastRefusalAt;

    /// <summary>[2026-12-09] One plain log line for a refused matchmaker call: the status code, the matchmaker's X-Tag-Key reason and X-Tag-Holder kind
    /// (legacy or other-key), and the first two path parts. Never a player id, card id, key, secret or address.</summary>
    public static string RefusalLine(int status, string? path, string? keyReason, string? holder, bool hookRefused)
    {
        static string Clean(string? x) => new string((x ?? "").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').Take(40).ToArray());
        var parts = (path ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries).Take(2).Select(Clean).Where(x => x.Length > 0).ToArray();
        var where = parts.Length == 0 ? "a call" : "/" + string.Join("/", parts);
        var bits = new List<string>();
        if (Clean(keyReason) is { Length: > 0 } k) bits.Add("key: " + k);
        if (Clean(holder) is { Length: > 0 } h) bits.Add("holder: " + h);
        if (hookRefused) bits.Add("hook check");
        return $"The matchmaker refused {where}: HTTP {status}" + (bits.Count > 0 ? " (" + string.Join(", ", bits) + ")" : "") + ".";
    }

    void LogRefusal(HttpRequestMessage request, HttpResponseMessage r, string? why, bool hook)
    {
        if (Log is null) return;
        var code = (int)r.StatusCode;
        if (!(IsRejection(r.StatusCode) || code == 429 || code >= 500)) return;
        var line = RefusalLine(code, request.RequestUri?.AbsolutePath, why, HolderKind(r), hook);
        lock (_logMu)
        {
            var now = Environment.TickCount64;
            if (line == _lastRefusal && now - _lastRefusalAt < 30_000) return;   // the same refusal again: once every 30 s
            _lastRefusal = line; _lastRefusalAt = now;
        }
        try { Log.LogWarning("{Line}", line); } catch (Exception) { }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var r = await base.SendAsync(request, cancellationToken);
        var why = r.Headers.TryGetValues("X-Tag-Key", out var v) ? v.FirstOrDefault() : null;
        LogRefusal(request, r, why, HookReject.IsHookRefuse(r));
        // [2026-11-24 security audit H1] a missing or invalid card proof is about one player, not our key
        // [2026-12-03] a hook-required 403 is about the Client/hook, not our key
        if (HookReject.IsHookRefuse(r)) { /* leave key state alone */ }
        else if (IsRejection(r.StatusCode) && why != "pilot-claimed" && !PilotProofSigner.IsProofRefusal(why)) { _rejected = true; _keyState = why; }
        else if (r.IsSuccessStatusCode) { _rejected = false; _keyState = null; }
        if (IsRejection(r.StatusCode) && string.Equals(why, "pilot-claimed", StringComparison.OrdinalIgnoreCase))
            OnPilotClaimed?.Invoke(HolderKind(r));
        return r;
    }
}
