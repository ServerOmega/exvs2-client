using System.Collections.Concurrent;
using Exvs2.CardServer.Core;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-22 tag keys] This Client's own /tag key per saved matchmaking server (docs/CONFIG.md "Tag keys").
/// When a server has no saved secret, the Client asks it for its own key (POST {tag}/keys/register) and saves it in the
/// same write-only per-server secret file a pasted shared secret uses, so the rest of the Client is unchanged. An
/// invite-only server makes the Servers page ask for an invite code. A pasted shared secret is never replaced.
/// Keys and invite codes are never shown, returned or logged; the API only returns a status word.
/// </summary>
public sealed class ClientTagKeys
{
    public sealed record Status(string Word, string? Message, DateTimeOffset At);

    private readonly ClientRuntime _rt;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, Status> _status = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _nextTry = new();
    private readonly ConcurrentDictionary<string, int> _fails = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    public Func<DateTimeOffset> Now { get; set; } = () => DateTimeOffset.UtcNow;

    public ClientTagKeys(ClientRuntime rt, HttpMessageHandler? handler = null)
    {
        _rt = rt;
        _http = MmHttp.Client(handler ?? MmHttp.Signed(MmHttp.Handler(), 256 * 1024), TimeSpan.FromSeconds(5), maxReply: 256 * 1024);
        _http.DefaultRequestHeaders.UserAgent.TryParseAdd(BuildInfo.UserAgent);
    }

    private static bool EnvSecret => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("EXVS2_TAG_SECRET"));

    /// <summary>Words that mean "a person has to do something" (no automatic retry until they do, or after a long wait).</summary>
    private static readonly HashSet<string> NeedsPerson = new() { "needs-invite", "invite-invalid", "needs-shared-secret", "blocked", "taken", "full" };

    /// <summary>The one line the Servers page and API show when a server is invite-only and this Client has no key yet.</summary>
    public const string InviteNeededMessage = "This server needs an invite. Enter one to join.";
    public const string InviteNeededCode = "needs_invite";

    /// <summary>The /tag base for a saved server: the active server's TagUrl override if set, else its match URL with /match → /tag.</summary>
    public string TagUrlFor(ServerBook.Entry e)
    {
        var main = _rt.Config.Config.Matchmaking;
        if (!string.IsNullOrWhiteSpace(main.TagUrl) && ServerBook.Key(main.MatchUrl) == ServerBook.Key(e.MatchUrl)) return main.TagUrl.TrimEnd('/');
        return new MatchmakingConfig { MatchUrl = e.MatchUrl }.EffectiveTagUrl();
    }

    /// <summary>The label the matchmaker's operator sees for this Client: the user's own Client name.</summary>
    public string Label()
    {
        var n = (_rt.Settings.Name ?? "").Trim();
        return n.Length == 0 ? "exvs2-client" : n.Length > 40 ? n[..40] : n;
    }

    /// <summary>
    /// Status word for the Servers / Settings pages: own-key, shared, env, needs-invite, invite-invalid, needs-shared-secret,
    /// blocked, rejected, unreachable, rate-limited, none … Never the key.
    /// </summary>
    public Status StatusFor(string id)
    {
        if (EnvSecret) return new("env", "The private key comes from EXVS2_TAG_SECRET.", Now());
        var saved = _rt.Servers.ReadSecret(id);
        var last = _status.TryGetValue(id, out var s) ? s : null;
        if (saved is null) return last ?? new("none", null, Now());
        var active = IsActive(id);
        if (TagKeyClient.IsOwnKey(saved))
        {
            if (active && Live is { TagSecretRejected: true } l)
                return l.RejectedKeyState == "revoked" ? new("blocked", TagAuthWatch.KeyBlockedMessage, Now()) : new("rejected", TagAuthWatch.KeyRejectedMessage, Now());
            if (last is { Word: "blocked" or "rejected" }) return last;
            return new("own-key", null, last?.At ?? Now());
        }
        // a pasted secret the server no longer accepts (it became invite-only, or the secret was for another server)
        if (last is { Word: "needs-invite" or "invite-invalid" }) return last;
        if (active && Live is { TagSecretRejected: true }) return new("rejected", TagAuthWatch.Message, Now());
        return new("shared", null, Now());
    }

    private LiveMatchmaking? Live => _rt.Server?.Context.Rooms as LiveMatchmaking;

    private bool IsActive(string id) => _rt.Servers.FindByUrl(_rt.SelectedMatchUrl())?.Id == id;

    /// <summary>
    /// Get (or rotate, with <paramref name="force"/>) this Client's own key for a saved server. A pasted shared secret is
    /// kept as it is. Returns the status word; the key is only written to the server's secret file.
    /// </summary>
    public async Task<Status> EnsureAsync(string id, string? invite = null, bool force = false, CancellationToken ct = default)
    {
        if (EnvSecret) throw new ApiException(409, "env_secret", "EXVS2_TAG_SECRET is set for this program, so per-server keys can't be used. Remove it and start again.");
        if (invite is { Length: > 128 } || (invite?.Any(char.IsControl) ?? false)) throw new ApiException(400, "invite", "The invite code is one short line.");
        var e = _rt.Servers.Get(id);
        await _gate.WaitAsync(ct);
        try
        {
            var saved = _rt.Servers.ReadSecret(id);
            // Entering an invite on a locked server always tries registration, even if a pasted secret is still on disk.
            var unlock = !string.IsNullOrWhiteSpace(invite) && AccessBlocked(id);
            // the user's pasted secret wins; only an explicit "Switch to own key" (force) trades it in. The shared secret is
            // sent once with that request, so the matchmaker hands out a trusted key (this Client's players stay its own)
            if (saved is not null && !force && !unlock) return StatusFor(id);
            // [2026-12-13] a server that said "too many keys from your address" (or "too many tries") is not asked again
            // until its wait is over, however often something calls this (Use this server, page loads); a typed invite code
            // or Re-register (force) always tries
            if (saved is null && !force && string.IsNullOrWhiteSpace(invite) && _status.TryGetValue(id, out var waiting)
                && waiting.Word is "source-full" or "rate-limited" && _nextTry.TryGetValue(id, out var until) && Now() < until)
                return waiting;
            var tag = TagUrlFor(e);
            var r = tag.Length == 0 ? new TagKeyResult(TagKeyStatus.Unsupported)
                : await TagKeyClient.RegisterAsync(_http, tag, Label(), invite, saved, ct);
            var now = Now();
            if (r.Status != TagKeyStatus.Ok && saved is not null && !TagKeyClient.IsOwnKey(saved))
            {
                // couldn't switch: keep the pasted secret, say why
                _rt.Log.Info("settings", $"{e.Label} didn't give an own key ({r.Word}); the pasted shared secret stays in use.");
                return new Status("shared", Explain(r), now);
            }
            if (r.Status == TagKeyStatus.Ok)
            {
                try { _rt.SetServerSecret(id, r.Key!, ownKey: true); }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.Cryptography.CryptographicException or InvalidOperationException)
                {
                    // The matchmaker already issued the key; failing here used to surface as a raw "Request failed (500)"
                    // with no secret saved. Say so plainly, and never log the key.
                    _rt.Log.Error("settings", $"The matchmaker gave this Client a key for {e.Label}, but it could not be saved ({ex.GetType().Name}: {ex.Message}).");
                    throw new ApiException(500, "secret_store",
                        "The invite was accepted, but this PC could not save the key (" + ex.GetType().Name + "). Check that the Client can write to its data folder (and isn't blocked by folder protection). The key was not kept; try again after that is fixed.");
                }
                _fails.TryRemove(id, out _);
                _nextTry.TryRemove(id, out _);
                var ok = new Status("own-key", null, now);
                _status[id] = ok;
                _rt.Log.Info("settings", $"Got this Client's own key from {e.Label}{(saved is null ? "" : " (replaced the old one)")}; saved for that server, never shown.");
                return ok;
            }
            var st = new Status(r.Word, Explain(r), now);
            _status[id] = st;
            var n = _fails.AddOrUpdate(id, 1, (_, x) => x + 1);
            _nextTry[id] = now + (st.Word == "source-full" ? TimeSpan.FromMinutes(15)   // a person can fix it (Manage my keys); a fix retries at once
                : NeedsPerson.Contains(st.Word) ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(Math.Min(60, 2 * Math.Pow(2, Math.Min(5, n - 1)))));
            _rt.Log.Info("settings", $"No own key from {e.Label} yet: {st.Word}.");
            return st;
        }
        finally { _gate.Release(); }
    }

    public static string Explain(TagKeyResult r) => r.Status switch
    {
        TagKeyStatus.NeedsInvite => InviteNeededMessage,
        TagKeyStatus.InviteInvalid => "That invite code wasn't accepted (wrong, used up or expired). Ask the operator for a new one.",
        TagKeyStatus.Closed => "This server doesn't hand out keys. Paste the private key from its operator.",
        TagKeyStatus.Unsupported => "This server is older and doesn't hand out keys. Paste the private key from its operator.",
        TagKeyStatus.Revoked => "The server's operator blocked this Client's key.",
        TagKeyStatus.RateLimited => "Too many tries from this address. The Client tries again later.",
        TagKeyStatus.SourceFull => TagKeyClient.SourceFullMessage,
        TagKeyStatus.Unreachable => "Couldn't reach the server. The Client tries again later.",
        _ => r.Message ?? "The server refused. The Client tries again later.",
    };

    /// <summary>
    /// Every 10 s from the monitor loop: the active server (and servers the extra game ports use) get a key if they
    /// have no secret; a rejected own key is checked and, if the server no longer knows it, replaced. Backs off.
    /// </summary>
    public async Task TickAsync(CancellationToken ct)
    {
        if (EnvSecret) return;
        var ids = new List<string>();
        if (_rt.Servers.FindByUrl(_rt.Config.Config.Matchmaking.MatchUrl) is { } act) ids.Add(act.Id);
        foreach (var x in _rt.Config.Config.Listen.ExtraGame ?? new())
        {
            if (string.IsNullOrWhiteSpace(x.Server)) continue;
            var r = x.Server.Trim();
            var e = _rt.Servers.List().FirstOrDefault(s => string.Equals(s.Label, r, StringComparison.OrdinalIgnoreCase)) ?? _rt.Servers.List().FirstOrDefault(s => s.Id == r);
            if (e is not null && !ids.Contains(e.Id)) ids.Add(e.Id);
        }
        foreach (var id in ids)
        {
            if (_nextTry.TryGetValue(id, out var next) && Now() < next) continue;
            var saved = _rt.Servers.ReadSecret(id);
            if (saved is null) { await EnsureAsync(id, ct: ct); continue; }
            if (IsActive(id) && Live is { TagSecretRejected: true } && !TagKeyClient.IsOwnKey(saved))
            {
                NoteTagRefused(id);
                continue;
            }
            if (!TagKeyClient.IsOwnKey(saved) || !IsActive(id) || Live is not { TagSecretRejected: true } live) continue;
            // our own key was refused: ask the server why before doing anything
            _nextTry[id] = Now() + TimeSpan.FromMinutes(10);
            var e = _rt.Servers.Get(id);
            var state = live.RejectedKeyState ?? (TagUrlFor(e) is { Length: > 0 } t ? await TagKeyClient.CheckAsync(_http, t, saved, ct) : null);
            if (state == "unknown")
            {
                _rt.Log.Warn("settings", $"{e.Label} no longer knows this Client's key; asking for a new one.");
                var st = await EnsureAsync(id, force: true, ct: ct);
                if (st.Word != "own-key") _status[id] = st with { Word = "rejected", Message = TagAuthWatch.KeyRejectedMessage + " " + st.Message };
            }
            else if (state == "revoked")
            {
                _status[id] = new("blocked", TagAuthWatch.KeyBlockedMessage, Now());
                _nextTry[id] = Now() + TimeSpan.FromHours(6);
            }
        }
    }

    private readonly ConcurrentDictionary<string, (string? Mode, DateTimeOffset At)> _modes = new();

    /// <summary>GET {tag}/keys/info mode for a saved server: "open", "invite" or "legacy-only". Null when the
    /// matchmaker is older, unreachable, or has no /keys/info. Cached for 30 seconds.</summary>
    public async Task<string?> KeyModeAsync(string id, CancellationToken ct = default)
    {
        if (_modes.TryGetValue(id, out var cached) && Now() - cached.At < TimeSpan.FromSeconds(30)) return cached.Mode;
        string? mode = null;
        try
        {
            var e = _rt.Servers.List().FirstOrDefault(s => s.Id == id);
            if (e is not null)
            {
                var tag = TagUrlFor(e);
                if (tag.Length > 0) mode = await TagKeyClient.InfoModeAsync(_http, tag, ct);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException) { mode = null; }
        _modes[id] = (mode, Now());
        return mode;
    }

    /// <summary>
    /// True when this Client must not use the server yet: it is invite-only and we have no accepted key.
    /// A saved own key or a working shared/env secret is not locked, even if the server's mode is "invite".
    /// </summary>
    public bool AccessBlocked(string id)
    {
        if (EnvSecret) return false;
        var word = StatusFor(id).Word;
        if (word is "needs-invite" or "invite-invalid") return true;
        if (word is "own-key" or "shared" or "env") return false;
        if (_rt.Servers.HasSecret(id)) return false;
        return _modes.TryGetValue(id, out var cached) && cached.Mode == "invite";
    }

    /// <summary>A /tag call came back 401 or 403: lock the server if this Client has no working own key.</summary>
    public void NoteTagRefused(string? idOrUrl)
    {
        if (string.IsNullOrWhiteSpace(idOrUrl)) return;
        var id = _rt.Servers.List().Any(s => s.Id == idOrUrl) ? idOrUrl
            : _rt.Servers.FindByUrl(idOrUrl)?.Id;
        if (id is null) return;
        if (EnvSecret) return;
        var saved = _rt.Servers.ReadSecret(id);
        if (saved is not null && TagKeyClient.IsOwnKey(saved)) return;
        if (_status.TryGetValue(id, out var last) && last.Word is "needs-invite" or "invite-invalid") return;
        var mode = _modes.TryGetValue(id, out var cached) ? cached.Mode : null;
        var word = mode == "legacy-only" ? "needs-shared-secret" : "needs-invite";
        var msg = word == "needs-invite" ? InviteNeededMessage : Explain(new TagKeyResult(TagKeyStatus.Closed));
        _status[id] = new Status(word, msg, Now());
        if (NeedsPerson.Contains(word)) _nextTry[id] = Now() + TimeSpan.FromHours(6);
        var label = _rt.Servers.List().FirstOrDefault(s => s.Id == id)?.Label ?? "this server";
        _rt.Log.Info("settings", $"{label} refused this Client's tag access; it is locked until an invite is entered.");
    }

    /// <summary>Refuse Use this server / cab assignment with the same one-line message the page shows.</summary>
    public void ThrowIfBlocked(string id)
    {
        if (AccessBlocked(id)) throw new ApiException(409, InviteNeededCode, InviteNeededMessage);
    }

    // ------------------------------------------------------------------ [2026-12-13] Manage my keys

    /// <summary>One line the page shows when the server can't list or remove keys from here.</summary>
    public const string NoManageMessage = "This server can't remove keys from here. Ask its operator.";

    private static ApiException ManageError(TagKeyClient.OwnKeysResult r) => r.Status switch
    {
        TagKeyClient.OwnKeysStatus.Unsupported or TagKeyClient.OwnKeysStatus.Closed => new(409, "manage_keys_unsupported", NoManageMessage),
        TagKeyClient.OwnKeysStatus.RateLimited => new(429, "rate_limited", "Too many tries. Wait a minute and try again."),
        TagKeyClient.OwnKeysStatus.Unreachable => new(502, "unreachable", "Couldn't reach the server. Try again later."),
        _ => new(502, "manage_keys", r.Message ?? "The server didn't answer as expected. Try again later."),
    };

    private string? OwnKeyOf(string id) => _rt.Servers.ReadSecret(id) is { } s && TagKeyClient.IsOwnKey(s) ? s : null;

    /// <summary>The keys the server holds from this address, newest first, with this Client's own marked. Never key secrets.</summary>
    public async Task<(IReadOnlyList<TagKeyClient.OwnKey> Keys, int Max)> ListKeysAsync(string id, CancellationToken ct = default)
    {
        if (EnvSecret) throw new ApiException(409, "env_secret", "EXVS2_TAG_SECRET is set for this program, so per-server keys can't be used. Remove it and start again.");
        var e = _rt.Servers.Get(id);
        var tag = TagUrlFor(e);
        if (tag.Length == 0) throw new ApiException(409, "manage_keys_unsupported", NoManageMessage);
        var r = await TagKeyClient.ListOwnAsync(_http, tag, OwnKeyOf(id), ct);
        if (r.Status != TagKeyClient.OwnKeysStatus.Ok) throw ManageError(r);
        return (r.Keys.OrderByDescending(k => k.Current).ThenByDescending(k => k.LastSeenUtc ?? k.CreatedUtc ?? DateTimeOffset.MinValue).ToList(), r.Max);
    }

    /// <summary>Remove some of this address's keys on the server. Without an own key saved (stuck at "too many keys"),
    /// registration is retried right away. Returns what the server did and the new key status.</summary>
    public async Task<(TagKeyClient.OwnKeysResult Result, Status Key)> RevokeKeysAsync(string id, IReadOnlyCollection<string> ids, bool includeInUse, CancellationToken ct = default)
    {
        if (EnvSecret) throw new ApiException(409, "env_secret", "EXVS2_TAG_SECRET is set for this program, so per-server keys can't be used. Remove it and start again.");
        if (ids.Count is 0 or > 100 || ids.Any(i => string.IsNullOrWhiteSpace(i) || i.Length > 64 || i.Any(char.IsControl)))
            throw new ApiException(400, "ids", "Pick at least one key to remove.");
        var e = _rt.Servers.Get(id);
        var tag = TagUrlFor(e);
        if (tag.Length == 0) throw new ApiException(409, "manage_keys_unsupported", NoManageMessage);
        var r = await TagKeyClient.RevokeOwnAsync(_http, tag, OwnKeyOf(id), ids, includeInUse, ct);
        if (r.Status != TagKeyClient.OwnKeysStatus.Ok) throw ManageError(r);
        _rt.Log.Info("settings", $"Removed {r.Revoked} old key(s) from {e.Label}.");
        if (r.Revoked > 0)
        {
            // room was made: forget the wait and register again now when this Client has no key
            _nextTry.TryRemove(id, out _);
            _fails.TryRemove(id, out _);
            if (_rt.Servers.ReadSecret(id) is null)
            {
                _status.TryRemove(id, out _);
                try { await EnsureAsync(id, ct: ct); }
                catch (ApiException) { throw; }
                catch (Exception ex) when (ex is not OperationCanceledException) { _rt.Log.Warn("settings", "Couldn't get a key: " + ex.GetType().Name); }
            }
        }
        return (r, StatusFor(id));
    }

    /// <summary>Forget what happened for a server (its secret was cleared or replaced by hand).</summary>
    public void Forget(string id)
    {
        _status.TryRemove(id, out _);
        _nextTry.TryRemove(id, out _);
        _fails.TryRemove(id, out _);
        _modes.TryRemove(id, out _);
    }
}
