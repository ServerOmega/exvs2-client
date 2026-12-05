using System.Collections.Concurrent;
using System.Text.Json;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Security.Secrets;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-27 plan §7] Settings → Security: which backend keeps the secrets, why the others weren't used, and the
/// optional passphrase on the key file. Values are never returned; only names and states.
/// </summary>
public static class ClientSecrets
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public sealed class PassBody { public string? Current { get; set; } public string? Next { get; set; } public string? Passphrase { get; set; } }
    private static readonly ConcurrentDictionary<string, (int N, DateTimeOffset Since)> Tries = new();

    public sealed class TrustBody { public string? Mode { get; set; } public string? Origin { get; set; } public string? Spki { get; set; } public string? Label { get; set; } public string? ServerId { get; set; } }

    /// <summary>[2026-11-27 plan §6] Matchmaker signatures: mode, one row per matchmaker (HTTPS when we have it), pins and the trust list.</summary>
    public static object TrustStatus(ClientRuntime? rt = null)
    {
        var master = rt is null ? null : new ClientMasterList(rt.Config.DataDir);
        return new
        {
            mode = MmTrust.Name(MmTrust.Mode),
            servers = MmTrust.GroupedServers().Select(x =>
            {
                var name = ServerName(rt, master, x.Origin, x.HttpOrigin);
                return new { name, origin = x.Origin, httpOrigin = x.HttpOrigin, serverId = x.ServerId, pinned = x.Pinned, state = x.State, newServerId = x.NewServerId, at = x.At };
            }),
            trusted = MmTrust.Trusted.Select(t =>
            {
                var origins = MmTrust.Pins.Where(p => p.Value.ServerId == t.ServerId).Select(p => p.Key)
                    .Concat(MmTrust.GroupedServers().Where(s => s.ServerId == t.ServerId).Select(s => s.Origin));
                var name = t.Label is { Length: > 0 } l && l != t.ServerId ? l : ServerName(rt, master, origins.ToArray());
                return new { serverId = t.ServerId, label = name ?? t.Label };
            }),
        };
    }

    static IEnumerable<string> UrlCandidates(params string?[] origins)
    {
        foreach (var o in origins)
        {
            if (string.IsNullOrWhiteSpace(o)) continue;
            yield return o;
            if (ClientRuntime.NormalizeMatchUrl(o) is { } n) yield return n;
            if (o.IndexOf("/match", StringComparison.OrdinalIgnoreCase) < 0) yield return o.TrimEnd('/') + "/match";
        }
    }

    /// <summary>The name the user saved for this matchmaker, or the name it advertises on a master list. Never an address, and never a hardcoded location.</summary>
    static string? ServerName(ClientRuntime? rt, ClientMasterList? master, params string?[] origins)
    {
        if (rt is not null)
        {
            foreach (var u in UrlCandidates(origins))
            {
                var e = rt.Servers.FindByUrl(u);
                if (e is not null && !ServerBook.IsGenericLabel(e.Label, e.MatchUrl)) return e.Label.Trim();
            }
        }
        if (master is not null)
        {
            foreach (var u in UrlCandidates(origins))
            {
                var n = master.AdvertisedName(u);
                if (string.IsNullOrWhiteSpace(n)) continue;
                // Don't use a name that is just the host or the address; the page already shows the URL.
                var sample = origins.FirstOrDefault(o => !string.IsNullOrWhiteSpace(o)) ?? u;
                if (!ServerBook.IsGenericLabel(n, sample) && !ServerBook.IsGenericLabel(n, u)) return n.Trim();
            }
        }
        return null;
    }

    public static object Status(ClientRuntime rt)
    {
        var kf = SecretFiles.KeyFile;
        return new
        {
            backend = SecretFiles.Active.Id,
            label = SecretFiles.Active.Label,
            probes = SecretFiles.Probes.Select(p => new { id = p.Id, ok = p.Ok, why = p.Why }),
            keyFile = SecretFiles.Active is KeyFileCodec,
            passphrase = kf?.Wrapped ?? false,
            locked = kf?.Locked ?? false,
            backup = rt.SecretMigration?.BackupDir is { } b ? Path.GetFileName(b) : null,
            moved = rt.SecretMigration?.Moved ?? Array.Empty<string>(),
        };
    }

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        var sec = rt.Security;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        static async Task<PassBody> Body(HttpContext h)
        {
            try { return await JsonSerializer.DeserializeAsync<PassBody>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
            catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
        }

        app.MapGet("/api/op/secrets", (HttpContext h) => { Op(h); return Results.Json(Status(rt), Json); });
        app.MapGet("/api/op/mmtrust", (HttpContext h) => { Op(h); return Results.Json(TrustStatus(rt), Json); });
        app.MapPost("/api/op/mmtrust/{action}", async (HttpContext h, string action) =>
        {
            Op(h); Write(h);
            TrustBody b;
            try { b = await JsonSerializer.DeserializeAsync<TrustBody>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
            catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
            switch (action)
            {
                case "mode":
                    var m = MmTrust.Parse(b.Mode);
                    if (m == MmSigMode.TrustList && MmTrust.Trusted.Count == 0) throw new ApiException(409, "trust_list_empty", "Add at least one trusted matchmaker before turning on the trust list.");
                    MmTrust.SetMode(m); rt.Log.Info("mm-trust", "Matchmaker signature checks: " + MmTrust.Name(m)); break;
                case "trust":
                    // From a pinned server ("Trust" button) or a pasted key. The key, not the address, is what is trusted: HTTP and HTTPS of the same server both pass.
                    var spki = b.Spki;
                    if (string.IsNullOrWhiteSpace(spki) && b.Origin is { } o)
                    {
                        if (MmTrust.Pins.TryGetValue(o, out var pin)) spki = pin.Spki;
                        else spki = MmTrust.Pins.FirstOrDefault(p => MmTrust.SameServer(p.Key, o) || string.Equals(p.Value.ServerId, b.ServerId, StringComparison.Ordinal)).Value?.Spki;
                    }
                    var label = string.IsNullOrWhiteSpace(b.Label) ? ServerName(rt, new ClientMasterList(rt.Config.DataDir), b.Origin) : b.Label;
                    if (MmTrust.Trust(spki ?? "", label) is not { } id) throw new ApiException(400, "key", "That isn't a matchmaker key (paste the key shown in its /match/identity, or use Trust on a signed server).");
                    rt.Log.Info("mm-trust", $"Trusted matchmaker key added: {id}"); break;
                case "untrust":
                    if (!MmTrust.Untrust(b.ServerId ?? "")) throw new ApiException(404, "key", "That key isn't on the trust list.");
                    if (MmTrust.Mode == MmSigMode.TrustList && MmTrust.Trusted.Count == 0) MmTrust.SetMode(MmSigMode.Pin);
                    break;
                case "accept":
                    if (!MmTrust.AcceptNewKey(b.Origin ?? "")) throw new ApiException(404, "origin", "No key change is waiting for that server."); break;
                case "unpin":
                    if (!MmTrust.Unpin(b.Origin ?? "")) throw new ApiException(404, "origin", "That server isn't pinned."); break;
                default: throw new ApiException(404, "action", "Unknown action.");
            }
            return Results.Json(TrustStatus(rt), Json);
        });

        // Unlock a passphrase-protected key file (5 tries a minute per address).
        app.MapPost("/api/op/secrets/unlock", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var kf = SecretFiles.KeyFile ?? throw new ApiException(409, "no_key_file", "Secrets aren't kept in a key file on this PC.");
            var key = WebSecurity.AddressKey(h.Connection.RemoteIpAddress);
            if (Tries.TryGetValue(key, out var t) && DateTimeOffset.UtcNow - t.Since < TimeSpan.FromMinutes(1) && t.N >= 5)
                throw new ApiException(429, "rate_limit", "Too many attempts. Wait a minute.");
            var b = await Body(h);
            if (string.IsNullOrEmpty(b.Passphrase) || b.Passphrase.Length > 1024 || !kf.Unlock(b.Passphrase))
            {
                Tries.AddOrUpdate(key, (1, DateTimeOffset.UtcNow), (_, o) => DateTimeOffset.UtcNow - o.Since > TimeSpan.FromMinutes(1) ? (1, DateTimeOffset.UtcNow) : (o.N + 1, o.Since));
                throw new ApiException(401, "passphrase", "Wrong passphrase.");
            }
            Tries.TryRemove(key, out _);
            rt.Log.Info("secrets", "Secrets key unlocked.");
            rt.MigrateSecrets();
            return Results.Json(Status(rt), Json);
        });

        // Add, change or remove the passphrase. Only on this PC: a LAN device can't change how secrets are locked.
        app.MapPost("/api/op/secrets/passphrase", async (HttpContext h) =>
        {
            if (!WebSecurity.Loopback(h)) throw new ApiException(403, "this_pc_only", "Change the secrets passphrase on the PC running the Client.");
            Write(h);
            var kf = SecretFiles.KeyFile;
            if (kf is null || SecretFiles.Active is not KeyFileCodec) throw new ApiException(409, "no_key_file", "A passphrase is only used when secrets are kept in a key file.");
            var b = await Body(h);
            if (kf.Wrapped && (string.IsNullOrEmpty(b.Current) || !kf.Unlock(b.Current))) throw new ApiException(403, "passphrase", "The current passphrase is wrong.");
            if (kf.Locked) throw new ApiException(409, "locked", "Unlock the secrets key first.");
            if (!string.IsNullOrEmpty(b.Next) && b.Next.Length is < 8 or > 1024) throw new ApiException(400, "passphrase", "Use 8-1024 characters for the passphrase, or leave it empty to remove it.");
            kf.SetPassphrase(b.Next);
            rt.Log.Info("secrets", string.IsNullOrEmpty(b.Next) ? "Secrets passphrase removed." : "Secrets passphrase set: the Client asks for it after each start.");
            return Results.Json(Status(rt), Json);
        });
    }
}
