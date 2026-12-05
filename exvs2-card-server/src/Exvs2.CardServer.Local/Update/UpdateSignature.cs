using System.Security.Cryptography;
using System.Text;

namespace Exvs2.CardServer.Local.Update;

/// <summary>
/// Release signatures: ECDSA P-256 / SHA-256 over the exact bytes of SHA256SUMS (built into .NET on Windows and
/// Linux, no extra package). SHA256SUMS.sig is one line: "exvs2-sig-v1 " + base64(IEEE P1363 r||s). The app trusts
/// only the public keys compiled into it (<see cref="TrustedKeys"/>); a feed can't bring its own key.
/// See docs/RELEASES.md for creating and storing the real signing key.
/// </summary>
public static class UpdateSignature
{
    public const string Prefix = "exvs2-sig-v1 ";

    /// <summary>
    /// [2026-11-24 security audit M4] The real release public keys (SubjectPublicKeyInfo, base64, ECDSA P-256).
    /// [2026-12-04 0.1.0-pre.1] Read from build input, never typed into code: config/release/release-public-keys.txt or
    /// -p:ReleasePublicKeys=KEY1,KEY2 (docs/RELEASE-KEY-WALKTHROUGH.md). The key pair is made on the maintainer's own PC, never
    /// on a build box. More than one allows key rotation. Anything that isn't a valid P-256 public key, and the TEST key, is
    /// dropped. While this is empty, release builds don't install updates at all.
    /// </summary>
    public static readonly string[] ReleaseKeys = ParseKeys(BuildMetadata("Exvs2.ReleasePublicKeys"));

    /// <summary>An <c>AssemblyMetadata</c> value written by the build (Exvs2.CardServer.Local.csproj). Empty when missing.</summary>
    internal static string BuildMetadata(string key) =>
        typeof(UpdateSignature).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .OfType<System.Reflection.AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value ?? "";

    /// <summary>Lines (or ; , separated parts) of public keys: comments (#) and blanks skipped, only valid P-256 public keys
    /// kept, the TEST key never, no duplicates.</summary>
    public static string[] ParseKeys(string? raw)
    {
        var list = new List<string>();
        foreach (var part in (raw ?? "").Split(new[] { ';', ',', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith('#') || part == TestKey || list.Contains(part, StringComparer.Ordinal)) continue;
            if (IsP256PublicKey(part)) list.Add(part);
        }
        return list.ToArray();
    }

    /// <summary>True for a base64 SubjectPublicKeyInfo of an ECDSA P-256 key. A private key is never accepted.</summary>
    public static bool IsP256PublicKey(string spki)
    {
        try
        {
            var der = Convert.FromBase64String(spki);
            using var k = ECDsa.Create();
            k.ImportSubjectPublicKeyInfo(der, out var read);
            return read == der.Length && k.KeySize == 256;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return false; }
    }

    /// <summary>TEST KEY generated on the build box 2026-11-18 for local end-to-end tests only (private half never
    /// committed). Trusted only by builds made with the EXVS2_UPDATE_TEST_KEY symbol (Debug builds, or
    /// <c>-p:UpdateTestKey=true</c>); a release build never accepts it.</summary>
    internal const string TestKey =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEp+WRDmlBgTRWTk6sXIUIBFk9Xw3LaL27XsASRmkkrrwd1AcscKOSP1i6IXnC6XyMQoH7tSgQCpBO74Zea5jAIg==";

#if EXVS2_UPDATE_TEST_KEY
    public const bool TestKeyTrusted = true;
#else
    public const bool TestKeyTrusted = false;
#endif

    /// <summary>The keys this build accepts: <see cref="ReleaseKeys"/>, plus <see cref="TestKey"/> in dev builds only.</summary>
    public static readonly string[] TrustedKeys = TestKeyTrusted ? ReleaseKeys.Append(TestKey).ToArray() : ReleaseKeys.ToArray();

    public const string NoKeyMessage = "This build has no release signing key, so it can't check updates. Get new builds from the release page.";

    public static string Sign(byte[] sums, string privatePem)
    {
        using var k = ECDsa.Create();
        k.ImportFromPem(privatePem);
        if (k.KeySize != 256) throw new CryptographicException("The release key must be ECDSA P-256.");
        return Prefix + Convert.ToBase64String(k.SignData(sums, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) + "\n";
    }

    public static bool Verify(byte[] sums, string sigText, IEnumerable<string>? keys = null)
    {
        var line = sigText.Trim();
        if (!line.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        byte[] sig;
        try { sig = Convert.FromBase64String(line[Prefix.Length..].Trim()); } catch (FormatException) { return false; }
        if (sig.Length != 64) return false;
        foreach (var spki in keys ?? TrustedKeys)
        {
            if (spki.StartsWith("__", StringComparison.Ordinal)) continue;
            try
            {
                using var k = ECDsa.Create();
                k.ImportSubjectPublicKeyInfo(Convert.FromBase64String(spki), out _);
                if (k.VerifyData(sums, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) return true;
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException) { }
        }
        return false;
    }

    /// <summary>New P-256 key pair: (private PKCS#8 PEM, public SubjectPublicKeyInfo base64).</summary>
    public static (string PrivatePem, string PublicSpki) NewKeyPair()
    {
        using var k = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (k.ExportPkcs8PrivateKeyPem(), Convert.ToBase64String(k.ExportSubjectPublicKeyInfo()));
    }

    /// <summary>"sha256  name" lines (sha256sum format, optional '*' binary marker). Names must be plain file names.</summary>
    public static Dictionary<string, string> ParseSums(byte[] sums)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in Encoding.UTF8.GetString(sums).Split('\n'))
        {
            var l = raw.TrimEnd('\r').Trim();
            if (l.Length == 0) continue;
            var sp = l.IndexOf(' ');
            if (sp != 64) continue;
            var hash = l[..64].ToLowerInvariant();
            var name = l[sp..].Trim().TrimStart('*');
            if (!hash.All(Uri.IsHexDigit) || name.Contains('/') || name.Contains('\\') || name.Contains("..")) continue;
            d[name] = hash;
        }
        return d;
    }
}
