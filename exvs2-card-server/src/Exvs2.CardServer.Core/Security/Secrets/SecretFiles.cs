using System.Security.Cryptography;
using System.Text;

namespace Exvs2.CardServer.Core.Security.Secrets;

/// <summary>
/// [2026-11-27 plan §7] The Client's secret files (relay token, LM code, tag secret, saved server secrets) hold an
/// envelope instead of the value: <c>exvs2-secret:v1:{codec}:{payload}</c>. The file still exists and is non-empty, so
/// every "is it set?" check keeps working; only reads and writes go through here.
/// <para>Backend order, chosen by probing: Windows DPAPI → Linux Secret Service → key file (both OSes). Until
/// <see cref="Configure"/> runs (tests, tools), values are read and written as plain text, exactly as before.</para>
/// <para>Reading a plain-text file always works (older Clients wrote them); <see cref="Migrate"/> rewrites them once.</para>
/// </summary>
public static class SecretFiles
{
    public const string Prefix = "exvs2-secret:v1:";
    private static readonly object Gate = new();
    private static string? _dataDir;
    private static string? _instance;
    private static ISecretCodec _active = new PlainCodec();
    private static readonly Dictionary<string, ISecretCodec> Codecs = new();
    public static IReadOnlyList<SecretProbe> Probes { get; private set; } = Array.Empty<SecretProbe>();
    /// <summary>Called with names only (never values), for the Client log.</summary>
    public static Action<string>? Log { get; set; }

    public static ISecretCodec Active { get { lock (Gate) return _active; } }
    /// <summary>The instance id in use (install.id hash, or the data dir hash). Null until <see cref="Configure"/>.</summary>
    public static string? ActiveInstance { get { lock (Gate) return _instance; } }
    public static KeyFileCodec? KeyFile { get { lock (Gate) return Codecs.TryGetValue("kf", out var c) ? (KeyFileCodec)c : null; } }
    public static bool Configured { get { lock (Gate) return _dataDir is not null; } }

    public const string InstallIdFile = "install.id";

    /// <summary>
    /// Instance id for keyring items. Prefers a hash of <c>install.id</c> in the data folder, so a copied data folder
    /// (a new test pack) can still open the same tag secret. When that file is missing, falls back to a hash of the
    /// data dir path (the older rule). Two Clients on one account still don't share items unless they share an install.id.
    /// </summary>
    public static string InstanceId(string dataDir)
    {
        try
        {
            var file = Path.Combine(dataDir, InstallIdFile);
            if (File.Exists(file))
            {
                var t = File.ReadAllText(file).Trim();
                if (t.Length == 32 && t.All(c => Uri.IsHexDigit(c)))
                    return Hash("install:" + t);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return PathInstanceId(dataDir);
    }

    /// <summary>The older instance id (a hash of the data dir path), used to open keyring items sealed before install.id.</summary>
    public static string PathInstanceId(string dataDir) =>
        Hash(Path.GetFullPath(dataDir).TrimEnd(Path.DirectorySeparatorChar));

    private static string Hash(string s) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant()[..16];

    /// <summary>
    /// Probe the backends and pick one. <paramref name="force"/> ("dpapi", "ss", "kf", "plain"; or env EXVS2_SECRET_BACKEND)
    /// is for tests and support; "auto" or null probes. The probes are injectable for tests.
    /// </summary>
    public static void Configure(string dataDir, string? force = null, Func<SecretProbe>? dpapiProbe = null, Func<SecretProbe>? ssProbe = null, Func<string, ISecretCodec>? ssFactory = null)
    {
        force ??= Environment.GetEnvironmentVariable("EXVS2_SECRET_BACKEND");
        if (string.Equals(force, "auto", StringComparison.OrdinalIgnoreCase)) force = null;
        var inst = InstanceId(dataDir);
        var probes = new List<SecretProbe>();
        lock (Gate)
        {
            Codecs.Clear();
            _dataDir = Path.GetFullPath(dataDir);
            _instance = inst;
            Directory.CreateDirectory(_dataDir);
            var dp = force is null or "dpapi" ? (dpapiProbe ?? DpapiCodec.Probe)() : new("dpapi", false, "not chosen");
            probes.Add(dp);
            if (dp.Ok) Codecs["dpapi"] = new DpapiCodec();
            var ss = force is null or "ss" ? (ssProbe ?? (() => SecretServiceCodec.Probe(inst)))() : new("ss", false, "not chosen");
            probes.Add(ss);
            if (ss.Ok) Codecs["ss"] = (ssFactory ?? (i => new SecretServiceCodec(i)))(inst);
            // The key file is always available as a reader for older envelopes, but only created when it's needed.
            if (File.Exists(Path.Combine(_dataDir, KeyFileCodec.FileName)) || force is "kf" || (force is null && !dp.Ok && !ss.Ok))
                Codecs["kf"] = new KeyFileCodec(_dataDir);
            probes.Add(new("kf", Codecs.ContainsKey("kf"), Codecs.ContainsKey("kf") ? "ok" : "not needed"));
            _active = force switch
            {
                "plain" => new PlainCodec(),
                "dpapi" when dp.Ok => Codecs["dpapi"],
                "ss" when ss.Ok => Codecs["ss"],
                "kf" => Codecs["kf"],
                _ => dp.Ok ? Codecs["dpapi"] : ss.Ok ? Codecs["ss"] : Codecs.TryGetValue("kf", out var kf) ? kf : (Codecs["kf"] = new KeyFileCodec(_dataDir)),
            };
            Probes = probes;
        }
        Log?.Invoke($"secrets: using {_active.Label} ({string.Join(", ", probes.Select(p => p.Id + "=" + (p.Ok ? "ok" : p.Why)))})");
    }

    /// <summary>Back to plain text and no data dir (tests).</summary>
    public static void Reset() { lock (Gate) { _dataDir = null; _instance = null; _active = new PlainCodec(); Codecs.Clear(); Probes = Array.Empty<SecretProbe>(); } }

    /// <summary>The secret's name: its path relative to the data dir with '/' separators (stable across machines).</summary>
    public static string NameFor(string path)
    {
        var full = Path.GetFullPath(path);
        var root = _dataDir;
        if (root is not null && full.StartsWith(root + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return full[(root.Length + 1)..].Replace('\\', '/');
        return Path.GetFileName(full);
    }

    public static bool IsEnvelope(string text) => text.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Open a stored value. Null when it can't be opened here (logged by name only).</summary>
    public static string? Open(string name, string stored)
    {
        if (!IsEnvelope(stored)) return stored;
        var rest = stored[Prefix.Length..];
        var colon = rest.IndexOf(':');
        if (colon <= 0) return null;
        var id = rest[..colon]; var payload = rest[(colon + 1)..];
        ISecretCodec? c;
        lock (Gate) c = Codecs.TryGetValue(id, out var x) ? x : id == "plain" ? new PlainCodec() : null;
        var v = c?.Unprotect(name, payload);
        if (v is null) Log?.Invoke($"secrets: can't open {name} ({(c is null ? "backend " + id + " not available here" : c is KeyFileCodec { Locked: true } ? "key file locked" : "wrong key or damaged")})");
        return v;
    }

    /// <summary>Seal a value with the active backend.</summary>
    public static string Seal(string name, string value)
    {
        var c = Active;
        return c is PlainCodec ? value : Prefix + c.Id + ":" + c.Protect(name, value);
    }

    /// <summary>Read a secret file (trimmed). Null when missing, empty, or it can't be opened here.</summary>
    public static string? ReadText(string path)
    {
        if (!File.Exists(path)) return null;
        string raw;
        try { raw = File.ReadAllText(path).Trim(); } catch (IOException) { return null; }
        if (raw.Length == 0) return null;
        var name = NameFor(path);
        var v = Open(name, raw)?.Trim();
        if (v is not { Length: > 0 }) return null;
        // [2026-11-28] A data folder copied to a new path: re-store the keyring item under this install's instance
        // (install.id) and rewrite the envelope. The old item is left in place, so the previous pack still opens it.
        try
        {
            string? cur;
            lock (Gate) cur = _instance;
            if (IsEnvelope(raw) && raw.StartsWith(Prefix + "ss:", StringComparison.Ordinal) && cur is { Length: > 0 }
                && !raw.StartsWith(Prefix + "ss:" + cur, StringComparison.Ordinal) && Active.Id == "ss")
                WriteText(path, v);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { }
        return v;
    }

    /// <summary>Write a secret file: sealed with the active backend, owner-only, atomic.</summary>
    public static void WriteText(string path, string value)
    {
        var name = NameFor(path);
        OwnerOnlyFile.WriteAllText(path, Seal(name, value));
    }

    /// <summary>Delete a secret file and anything kept outside it (keyring item).</summary>
    public static void Delete(string path)
    {
        var name = NameFor(path);
        if (File.Exists(path))
        {
            string raw = "";
            try { raw = File.ReadAllText(path).Trim(); } catch (IOException) { }
            if (raw.StartsWith(Prefix + "ss:", StringComparison.Ordinal)) lock (Gate) if (Codecs.TryGetValue("ss", out var ss)) ss.Forget(name);
            File.Delete(path);
        }
    }

    public sealed record MigrationResult(IReadOnlyList<string> Moved, string? BackupDir);

    /// <summary>
    /// One-time move of plain-text secret files into the active backend. Before rewriting, the originals are copied
    /// owner-only to data/secrets-backup-presecrets-&lt;ts&gt;/ (never deleted by the Client; the user is told where it is).
    /// Envelopes from a backend that is no longer the active one are re-sealed when they can be opened. Idempotent.
    /// </summary>
    public static MigrationResult Migrate(IEnumerable<string> paths)
    {
        var moved = new List<string>();
        string? backup = null;
        if (Active is PlainCodec || _dataDir is null) return new(moved, null);
        foreach (var p in paths.Distinct())
        {
            if (!File.Exists(p)) continue;
            string raw;
            try { raw = File.ReadAllText(p).Trim(); } catch (IOException) { continue; }
            if (raw.Length == 0) continue;
            var name = NameFor(p);
            if (IsEnvelope(raw))
            {
                if (raw.StartsWith(Prefix + Active.Id + ":", StringComparison.Ordinal)) continue;
                if (Open(name, raw) is not { } v2) continue;
                WriteText(p, v2); moved.Add(name);
                continue;
            }
            if (backup is null)
            {
                backup = Path.Combine(_dataDir, "secrets-backup-presecrets-" + DateTime.UtcNow.ToString("yyyyMMddTHHmmssZ"));
                Directory.CreateDirectory(backup);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(backup, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            OwnerOnlyFile.Copy(p, Path.Combine(backup, name.Replace('/', '_')));
            WriteText(p, raw);
            moved.Add(name);
        }
        if (moved.Count > 0) Log?.Invoke($"secrets: moved {string.Join(", ", moved)} into {Active.Label}" + (backup is null ? "" : $"; plain-text copies kept in {Path.GetFileName(backup)} (delete it when you're happy)"));
        return new(moved, backup);
    }
}
