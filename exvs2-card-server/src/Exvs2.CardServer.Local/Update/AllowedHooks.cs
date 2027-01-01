using System.Text;
using System.Text.Json;

namespace Exvs2.CardServer.Local.Update;

/// <summary>One approved hook build: version text, SHA-256 of XINPUT9_1_0.dll, netcode protocol window, and whether it was withdrawn.</summary>
public sealed record AllowedHook(string Version, string Sha256, HookNet Net, bool Revoked, string Notes);

/// <summary>A signed allowed-hooks list. <see cref="Serial"/> only ever goes up; an older list than the one already held is refused.</summary>
public sealed record AllowedHooksDoc(long Serial, DateTimeOffset? Published, IReadOnlyList<AllowedHook> Hooks);

/// <summary>
/// [2026-12-02 allowed-hooks list] The list of hook builds that may go online, so a hook-only update doesn't need a
/// new Client build. It is signed like the release manifest (ECDSA P-256 over the exact bytes, only keys compiled into
/// the program are trusted: <see cref="UpdateSignature"/>) and reaches the Client two ways: inside the update feed's
/// signed manifest (<c>"allowedHooks"</c>), or as a standalone file a matchmaker serves at <c>/match/hooks/allowed</c> with
/// its <c>.sig</c> (the matchmaker only hands the bytes on; it cannot sign). Layout:
/// <code>
/// { "schema": 1, "serial": 7, "published": "2026-12-01T00:00:00Z",
///   "hooks": [ { "version": "1.4.0", "sha256": "…64 hex…", "proto": 2, "minProto": 1, "maxProto": 2, "revoked": false, "notes": "…" } ] }
/// </code>
/// <c>data/dev-hook-override.json</c> stays a separate, local test override and is never touched by this list.
/// </summary>
public static class AllowedHooks
{
    public const int Schema = 1;
    public const string FileName = "allowed-hooks.json", SigName = "allowed-hooks.json.sig";
    public const int MaxBytes = 256 * 1024, MaxHooks = 500;

    /// <summary>Verifies the signature first, then parses. Null when the signature or the content isn't valid.</summary>
    public static AllowedHooksDoc? Read(byte[] json, string sigText, IEnumerable<string>? keys = null)
    {
        if (json.Length > MaxBytes || !UpdateSignature.Verify(json, sigText, keys)) return null;
        try { using var d = JsonDocument.Parse(json); return Parse(Section(d.RootElement) ?? d.RootElement); }
        catch (JsonException) { return null; }
    }

    /// <summary>The "allowedHooks" part when <paramref name="root"/> is a release manifest (its signature covers it); null for a standalone list.</summary>
    public static JsonElement? Section(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("allowedHooks", out var a) && a.ValueKind == JsonValueKind.Object ? a : null;

    /// <summary>True for a release manifest that carries no list at all (nothing for the store to take).</summary>
    public static bool IsManifestWithoutList(byte[] json)
    {
        try { using var d = JsonDocument.Parse(json); return d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("components", out _) && Section(d.RootElement) is null; }
        catch (JsonException) { return false; }
    }

    /// <summary>Parses the document object (standalone file, or the "allowedHooks" part of a manifest).</summary>
    public static AllowedHooksDoc? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("schema", out var sc) && (!sc.TryGetInt32(out var schema) || schema != Schema)) return null;
        long serial = root.TryGetProperty("serial", out var se) && se.TryGetInt64(out var sv) && sv >= 0 ? sv : -1;
        if (serial < 0) return null;   // a list without a serial can't be told from an older one
        DateTimeOffset? pub = root.TryGetProperty("published", out var pe) && pe.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(pe.GetString(), out var dt) ? dt : null;
        var list = new List<AllowedHook>();
        if (root.TryGetProperty("hooks", out var hs) && hs.ValueKind == JsonValueKind.Array)
            foreach (var h in hs.EnumerateArray())
            {
                if (h.ValueKind != JsonValueKind.Object || list.Count >= MaxHooks) continue;
                var sha = Str(h, "sha256")?.Trim().ToLowerInvariant();
                if (sha is null || sha.Length != 64 || !sha.All(Uri.IsHexDigit)) continue;
                var ver = Clean(Str(h, "version"));
                if (ver.Length == 0) continue;
                var net = HookNet.Make(Int(h, "proto") ?? 0, Int(h, "minProto"), Int(h, "maxProto"));
                var revoked = h.TryGetProperty("revoked", out var rv) && rv.ValueKind == JsonValueKind.True;
                list.Add(new AllowedHook(ver, sha, net, revoked, Str(h, "notes") is { } n ? (n.Length > 400 ? n[..400] : n) : ""));
            }
        return new AllowedHooksDoc(serial, pub, list);
    }

    static string? Str(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static int? Int(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.TryGetInt32(out var i) ? i : null;

    /// <summary>A version label: letters, digits and . - _ + only, at most 48 characters.</summary>
    public static string Clean(string? v)
    {
        v = (v ?? "").Trim();
        if (v.Length == 0 || v.Length > 48) return "";
        return v.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+') ? v : "";
    }

    public static byte[] Serialize(AllowedHooksDoc d) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        schema = Schema, serial = d.Serial, published = d.Published?.ToString("o"),
        hooks = d.Hooks.Select(h => new { version = h.Version, sha256 = h.Sha256, proto = h.Net.Proto, minProto = h.Net.Min, maxProto = h.Net.Max, revoked = h.Revoked, notes = h.Notes }),
    });
}

/// <summary>
/// The Client's held copy of the allowed-hooks list (data/allowed-hooks.json + .sig). The signature is checked again every
/// time the file is loaded, and a list with a lower serial than the held one is refused (no reverting to an older list).
/// </summary>
public sealed class AllowedHooksStore
{
    private readonly string _dir;
    private IReadOnlyList<string>? _keys;
    private readonly object _gate = new();
    private AllowedHooksDoc? _doc;
    private Dictionary<string, AllowedHook> _byHash = new(StringComparer.OrdinalIgnoreCase);
    public event Action? Changed;

    public AllowedHooksStore(string dataDir, IReadOnlyList<string>? trustedKeys = null)
    {
        _dir = dataDir; _keys = trustedKeys;
        LoadHeld();
    }

    /// <summary>Test seam: trust these keys instead of the compiled-in ones (the Updater and this store must agree), and load what is held again.</summary>
    public void UseKeys(IReadOnlyList<string>? keys) { _keys = keys; LoadHeld(); }

    public long Serial { get { lock (_gate) return _doc?.Serial ?? -1; } }
    public IReadOnlyList<AllowedHook> Hooks { get { lock (_gate) return _doc?.Hooks ?? Array.Empty<AllowedHook>(); } }
    public bool HasList { get { lock (_gate) return _doc is not null; } }

    /// <summary>The list entry for a DLL hash (a revoked one too), or null.</summary>
    public AllowedHook? Find(string sha) { lock (_gate) return !string.IsNullOrEmpty(sha) && _byHash.TryGetValue(sha, out var h) ? h : null; }
    public bool IsAllowed(string sha) => Find(sha) is { Revoked: false };
    public bool IsRevoked(string sha) => Find(sha) is { Revoked: true };

    private void LoadHeld()
    {
        try
        {
            var f = Path.Combine(_dir, AllowedHooks.FileName); var s = Path.Combine(_dir, AllowedHooks.SigName);
            if (!File.Exists(f) || !File.Exists(s)) return;
            var doc = AllowedHooks.Read(File.ReadAllBytes(f), File.ReadAllText(s), _keys);
            if (doc is not null) Set(doc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Set(AllowedHooksDoc doc)
    {
        lock (_gate)
        {
            _doc = doc;
            _byHash = doc.Hooks.GroupBy(h => h.Sha256).ToDictionary(g => g.Key, g => g.Any(x => x.Revoked) ? g.First(x => x.Revoked) : g.First(), StringComparer.OrdinalIgnoreCase);
        }
    }

    public enum Outcome { Updated, Same, Older, Invalid }

    /// <summary>Takes a signed list: a standalone file (matchmaker) or a signed release manifest that carries "allowedHooks" (update feed).
    /// The exact signed bytes are kept on disk, and only when they verify and aren't older than the held list.</summary>
    public Outcome Apply(byte[] json, string sigText)
    {
        if (AllowedHooks.IsManifestWithoutList(json) && UpdateSignature.Verify(json, sigText, _keys)) return Outcome.Same;
        var doc = AllowedHooks.Read(json, sigText, _keys);
        if (doc is null) return Outcome.Invalid;
        return Accept(doc, json, sigText);
    }

    private Outcome Accept(AllowedHooksDoc doc, byte[] json, string sigText)
    {
        lock (_gate)
        {
            if (_doc is not null && doc.Serial < _doc.Serial) return Outcome.Older;
            if (_doc is not null && doc.Serial == _doc.Serial && SameContent(_doc, doc)) return Outcome.Same;
            if (_doc is not null && doc.Serial == _doc.Serial) return Outcome.Invalid;
        }
        try
        {
            Directory.CreateDirectory(_dir);
            AtomicWrite(Path.Combine(_dir, AllowedHooks.FileName), json);
            AtomicWrite(Path.Combine(_dir, AllowedHooks.SigName), Encoding.UTF8.GetBytes(sigText));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* held in memory only */ }
        Set(doc); try { Changed?.Invoke(); } catch { }
        return Outcome.Updated;
    }

    static bool SameContent(AllowedHooksDoc a, AllowedHooksDoc b) =>
        a.Hooks.Count == b.Hooks.Count && a.Hooks.Zip(b.Hooks).All(p => p.First == p.Second);

    internal static void AtomicWrite(string path, byte[] bytes)
    {
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, true);
    }
}
