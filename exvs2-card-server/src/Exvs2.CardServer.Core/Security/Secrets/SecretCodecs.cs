using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Exvs2.CardServer.Core.Security.Secrets;

/// <summary>
/// [2026-11-27 plan §7] One way of locking a secret value. A codec turns a value into a one-line envelope that is safe to
/// keep in a file (<c>exvs2-secret:v1:{id}:...</c>) and back. Codecs are picked by probing at startup, never by OS version.
/// </summary>
public interface ISecretCodec
{
    /// <summary>Envelope id: "dpapi", "ss" (Secret Service) or "kf" (key file).</summary>
    string Id { get; }
    /// <summary>What Settings shows, e.g. "Windows DPAPI".</summary>
    string Label { get; }
    string Protect(string name, string value);
    /// <summary>Null when the envelope can't be opened here (another PC or user, locked key file, tampered data).</summary>
    string? Unprotect(string name, string payload);
    /// <summary>Remove anything kept outside the file (Secret Service items). No-op for the others.</summary>
    void Forget(string name) { }
}

/// <summary>Result of a backend probe, kept so Settings can say why a backend wasn't used.</summary>
public sealed record SecretProbe(string Id, bool Ok, string Why);

/// <summary>Windows DPAPI (CurrentUser) through crypt32 directly, so a Windows build with DPAPI removed simply fails the probe.</summary>
public sealed class DpapiCodec : ISecretCodec
{
    public string Id => "dpapi";
    public string Label => "Windows DPAPI";

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }
    private const int UiForbidden = 0x1;

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref Blob dataIn, string? desc, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob dataOut);
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref Blob dataIn, IntPtr desc, ref Blob entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob dataOut);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    private static byte[] Entropy(string name) => Encoding.UTF8.GetBytes("exvs2-secret-v1|" + name);

    private static byte[]? Call(bool protect, byte[] data, byte[] entropy)
    {
        var hIn = GCHandle.Alloc(data, GCHandleType.Pinned);
        var hEnt = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        try
        {
            var bin = new Blob { Size = data.Length, Data = hIn.AddrOfPinnedObject() };
            var ent = new Blob { Size = entropy.Length, Data = hEnt.AddrOfPinnedObject() };
            Blob bout;
            var ok = protect ? CryptProtectData(ref bin, null, ref ent, IntPtr.Zero, IntPtr.Zero, UiForbidden, out bout)
                             : CryptUnprotectData(ref bin, IntPtr.Zero, ref ent, IntPtr.Zero, IntPtr.Zero, UiForbidden, out bout);
            if (!ok) return null;
            try { var r = new byte[bout.Size]; Marshal.Copy(bout.Data, r, 0, bout.Size); return r; }
            finally { LocalFree(bout.Data); }
        }
        finally { hIn.Free(); hEnt.Free(); }
    }

    public string Protect(string name, string value) =>
        Convert.ToBase64String(Call(true, Encoding.UTF8.GetBytes(value), Entropy(name)) ?? throw new CryptographicException("DPAPI refused to protect the value."));

    public string? Unprotect(string name, string payload)
    {
        try { return Call(false, Convert.FromBase64String(payload), Entropy(name)) is { } b ? Encoding.UTF8.GetString(b) : null; }
        catch (FormatException) { return null; }
    }

    /// <summary>A live protect/unprotect round trip. Any failure (missing dll, missing export, refused call) means "not available".</summary>
    public static SecretProbe Probe()
    {
        if (!OperatingSystem.IsWindows()) return new("dpapi", false, "not Windows");
        try
        {
            var c = new DpapiCodec();
            var v = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            return c.Unprotect("probe", c.Protect("probe", v)) == v ? new("dpapi", true, "ok") : new("dpapi", false, "DPAPI round trip failed");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or CryptographicException or BadImageFormatException or MarshalDirectiveException)
        { return new("dpapi", false, "DPAPI not available on this Windows"); }
    }
}

/// <summary>
/// Linux Secret Service (GNOME Keyring, KWallet) through libsecret's <c>secret-tool</c>. The file keeps only a reference;
/// the value lives in the keyring under app=exvs2-client, instance=&lt;data dir hash&gt;, name=&lt;secret&gt;.
/// </summary>
public sealed class SecretServiceCodec(string instance, string tool = "secret-tool") : ISecretCodec
{
    public string Id => "ss";
    public string Label => "Secret Service (keyring)";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    private (int Code, string Out) Run(string? stdin, params string[] args)
    {
        var psi = new ProcessStartInfo(tool) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new IOException("secret-tool did not start");
        if (stdin is not null) p.StandardInput.Write(stdin);
        p.StandardInput.Close();
        var outTask = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit((int)Timeout.TotalMilliseconds)) { try { p.Kill(true); } catch { } throw new TimeoutException("secret-tool timed out"); }
        return (p.ExitCode, outTask.Result);
    }

    private string[] Attrs(string name) => new[] { "app", "exvs2-client", "instance", instance, "name", name };

    public string Protect(string name, string value)
    {
        var (code, _) = Run(value, new[] { "store", "--label=EXVS2 Client: " + name }.Concat(Attrs(name)).ToArray());
        if (code != 0) throw new CryptographicException("The keyring refused to store the value.");
        return instance;
    }

    public string? Unprotect(string name, string payload)
    {
        // Look up the instance named in the file (usually this Client's). A data folder copied to a new pack path
        // still has the old instance in the envelope; opening that item (same user keyring) keeps the tag secret
        // working. A later write stores a copy under the current instance and leaves the old item in place.
        if (string.IsNullOrEmpty(payload)) return null;
        try
        {
            var attrs = payload == instance ? Attrs(name) : new[] { "app", "exvs2-client", "instance", payload, "name", name };
            var (code, outp) = Run(null, new[] { "lookup" }.Concat(attrs).ToArray());
            return code == 0 && outp.Length > 0 ? outp : null;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or System.ComponentModel.Win32Exception) { return null; }
    }

    public void Forget(string name)
    {
        try { Run(null, new[] { "clear" }.Concat(Attrs(name)).ToArray()); }
        catch (Exception ex) when (ex is IOException or TimeoutException or System.ComponentModel.Win32Exception) { }
    }

    public static SecretProbe Probe(string instance, string tool = "secret-tool")
    {
        if (!OperatingSystem.IsLinux()) return new("ss", false, "not Linux");
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"))) return new("ss", false, "no desktop session bus");
        try
        {
            var c = new SecretServiceCodec(instance, tool);
            var v = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            var env = c.Protect("probe", v);
            var ok = c.Unprotect("probe", env) == v;
            c.Forget("probe");
            return ok ? new("ss", true, "ok") : new("ss", false, "keyring round trip failed");
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or CryptographicException or System.ComponentModel.Win32Exception or InvalidOperationException)
        { return new("ss", false, ex is System.ComponentModel.Win32Exception ? "secret-tool (libsecret) not installed" : "keyring not answering"); }
    }
}

/// <summary>
/// Fallback on both OSes: a random 256-bit key in <c>secrets.key</c> (owner-only: ACL with only the current user on
/// Windows, 0600 on Linux), AES-256-GCM per value with the secret's name as associated data, so values can't be swapped
/// between names. The key can be wrapped with a passphrase (PBKDF2-SHA256, 600k iterations) and is then held only in memory.
/// Without a passphrase this protects against copied configs, diagnostic zips and other users, not against malware
/// running as the same user.
/// </summary>
public sealed class KeyFileCodec : ISecretCodec
{
    public const string FileName = "secrets.key";
    public const int Iterations = 600_000;
    public string Id => "kf";
    public string Label => Wrapped ? "Key file + passphrase" : "Key file";
    public string KeyPath { get; }
    private byte[]? _key;
    public bool Wrapped { get; private set; }
    public bool Locked => _key is null;

    private sealed class KeyFileJson
    {
        public int V { get; set; } = 1;
        public string Kdf { get; set; } = "none";
        public string? Key { get; set; }
        public int Iter { get; set; }
        public string? Salt { get; set; }
        public string? Nonce { get; set; }
        public string? Ct { get; set; }
    }
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public KeyFileCodec(string dataDir)
    {
        KeyPath = Path.Combine(dataDir, FileName);
        if (File.Exists(KeyPath)) Load();
        else { _key = RandomNumberGenerator.GetBytes(32); Save(new KeyFileJson { Key = Convert.ToBase64String(_key) }); }
    }

    private void Load()
    {
        var j = JsonSerializer.Deserialize<KeyFileJson>(File.ReadAllText(KeyPath), Json) ?? throw new CryptographicException("secrets.key is empty");
        if (j.Kdf == "none") { _key = Convert.FromBase64String(j.Key ?? ""); Wrapped = false; if (_key.Length != 32) throw new CryptographicException("secrets.key is damaged"); }
        else { Wrapped = true; _key = null; }
    }

    private void Save(KeyFileJson j) => OwnerOnlyFile.WriteAllText(KeyPath, JsonSerializer.Serialize(j, Json));

    private static byte[] Derive(string pass, byte[] salt, int iter) => Rfc2898DeriveBytes.Pbkdf2(pass, salt, iter, HashAlgorithmName.SHA256, 32);

    /// <summary>Unlock a passphrase-wrapped key. False on a wrong passphrase (GCM tag check), never throws for that.</summary>
    public bool Unlock(string passphrase)
    {
        if (!Wrapped) return true;
        var j = JsonSerializer.Deserialize<KeyFileJson>(File.ReadAllText(KeyPath), Json)!;
        var k = Derive(passphrase, Convert.FromBase64String(j.Salt!), j.Iter);
        var ct = Convert.FromBase64String(j.Ct!);
        var plain = new byte[ct.Length - 16];
        try { using var g = new AesGcm(k, 16); g.Decrypt(Convert.FromBase64String(j.Nonce!), ct[..^16], ct[^16..], plain, "exvs2-keywrap-v1"u8); }
        catch (CryptographicException) { return false; }
        _key = plain;
        return true;
    }

    /// <summary>Wrap the key with a passphrase (needs the key unlocked). An empty passphrase removes the wrap.</summary>
    public void SetPassphrase(string? passphrase)
    {
        if (_key is null) throw new InvalidOperationException("Unlock the key first.");
        if (string.IsNullOrEmpty(passphrase)) { Save(new KeyFileJson { Key = Convert.ToBase64String(_key) }); Wrapped = false; return; }
        var salt = RandomNumberGenerator.GetBytes(16); var nonce = RandomNumberGenerator.GetBytes(12);
        var k = Derive(passphrase, salt, Iterations);
        var ct = new byte[32]; var tag = new byte[16];
        using (var g = new AesGcm(k, 16)) g.Encrypt(nonce, _key, ct, tag, "exvs2-keywrap-v1"u8);
        Save(new KeyFileJson { Kdf = "pbkdf2-sha256", Iter = Iterations, Salt = Convert.ToBase64String(salt), Nonce = Convert.ToBase64String(nonce), Ct = Convert.ToBase64String(ct.Concat(tag).ToArray()) });
        Wrapped = true;
    }

    private static byte[] Aad(string name) => Encoding.UTF8.GetBytes("exvs2-secret-v1|" + name);

    public string Protect(string name, string value)
    {
        if (_key is null) throw new InvalidOperationException("The secrets key is locked: enter the passphrase first.");
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plain = Encoding.UTF8.GetBytes(value);
        var ct = new byte[plain.Length]; var tag = new byte[16];
        using (var g = new AesGcm(_key, 16)) g.Encrypt(nonce, plain, ct, tag, Aad(name));
        return Convert.ToBase64String(nonce) + ":" + Convert.ToBase64String(ct.Concat(tag).ToArray());
    }

    public string? Unprotect(string name, string payload)
    {
        if (_key is null) return null;
        var parts = payload.Split(':');
        if (parts.Length != 2) return null;
        try
        {
            var nonce = Convert.FromBase64String(parts[0]); var all = Convert.FromBase64String(parts[1]);
            if (nonce.Length != 12 || all.Length < 16) return null;
            var plain = new byte[all.Length - 16];
            using var g = new AesGcm(_key, 16);
            g.Decrypt(nonce, all[..^16], all[^16..], plain, Aad(name));
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return null; }
    }
}

/// <summary>Leaves values as they are (tests, and "plain" chosen on purpose). Never picked by the probe.</summary>
public sealed class PlainCodec : ISecretCodec
{
    public string Id => "plain";
    public string Label => "Not encrypted";
    public string Protect(string name, string value) => value;
    public string? Unprotect(string name, string payload) => payload;
}
