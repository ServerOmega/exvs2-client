using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-05] A card backup file (.exvs2cards) to move cards between PCs. It holds the cards themselves (so the game can
/// use them) and, by default, their card-server data (profile, pilot id and results, in the card bundle format), so a card
/// restored on another PC keeps its identity and stats. The password is optional: with one, the content is AES-256-GCM
/// encrypted with a PBKDF2-SHA256 key; without one, the file is plain JSON and carries a warning that it holds your cards.
/// </summary>
public static class CardBackupFile
{
    public const string Format = "exvs2-card-backup";
    public const int Version = 1;
    public const string Extension = ".exvs2cards";
    public const int DefaultIterations = 600_000;
    public const string PlainWarning = "This file holds your cards. Anyone who has it can play as you. Keep it private.";

    public sealed class Card
    {
        public string Label { get; set; } = "";
        public string AccessCode { get; set; } = "";
        public string ChipId { get; set; } = "";
        public DateTimeOffset FirstSeen { get; set; }
        public DateTimeOffset? LastUsed { get; set; }
        /// <summary>[2026-12-05] When this card was made, if known. Left out when it is not.</summary>
        public DateTimeOffset? Created { get; set; }
        public List<string> Sources { get; set; } = new();
        public bool Archived { get; set; }
        [JsonIgnore] public CardIdentity Identity => new(AccessCode, ChipId);
    }

    public sealed class Payload
    {
        public List<Card> Cards { get; set; } = new();
        /// <summary>Card bundle lines (CardExchange format) for these cards, or null when stats were left out.</summary>
        public string? ServerData { get; set; }
    }

    sealed class Envelope
    {
        public string Format { get; set; } = "";
        public int Version { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public bool Encrypted { get; set; }
        public string? Note { get; set; }
        public int Cards { get; set; }
        public bool HasStats { get; set; }
        public string? Kdf { get; set; }
        public int? Iterations { get; set; }
        public string? Salt { get; set; }
        public string? Nonce { get; set; }
        public string? Tag { get; set; }
        public string? Data { get; set; }
        public Payload? Payload { get; set; }
    }

    public sealed class BackupException(string message, bool needsPassword = false) : Exception(message)
    {
        public bool NeedsPassword { get; } = needsPassword;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Write(Payload payload, string? password, DateTimeOffset? now = null, int iterations = DefaultIterations)
    {
        foreach (var c in payload.Cards)
        {
            c.AccessCode = CardIdentity.Norm(c.AccessCode); c.ChipId = CardIdentity.Norm(c.ChipId);
            if (!c.Identity.Valid) throw new BackupException("A card in the list isn't in the format the game reads.");
        }
        var env = new Envelope
        {
            Format = Format, Version = Version, CreatedAt = now ?? DateTimeOffset.Now, Cards = payload.Cards.Count,
            HasStats = payload.ServerData is { Length: > 0 },
        };
        if (string.IsNullOrEmpty(password))
        {
            env.Encrypted = false;
            env.Note = PlainWarning;
            env.Payload = payload;
        }
        else
        {
            var plain = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
            var salt = RandomNumberGenerator.GetBytes(16);
            var nonce = RandomNumberGenerator.GetBytes(12);
            var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);
            var cipher = new byte[plain.Length];
            var tag = new byte[16];
            using (var gcm = new AesGcm(key, 16)) gcm.Encrypt(nonce, plain, cipher, tag, Aad());
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
            env.Encrypted = true;
            env.Note = "This file holds your cards and is locked with the password you chose.";
            env.Kdf = "PBKDF2-SHA256"; env.Iterations = iterations;
            env.Salt = Convert.ToBase64String(salt); env.Nonce = Convert.ToBase64String(nonce); env.Tag = Convert.ToBase64String(tag);
            env.Data = Convert.ToBase64String(cipher);
        }
        return JsonSerializer.SerializeToUtf8Bytes(env, Json);
    }

    static byte[] Aad() => Encoding.ASCII.GetBytes(Format + "/" + Version);

    /// <summary>True when the file is locked with a password (so the page can ask for it before reading).</summary>
    public static bool IsEncrypted(byte[] file) => Parse(file).Encrypted;

    static Envelope Parse(byte[] file)
    {
        if (file.Length == 0 || file.Length > 64 * 1024 * 1024) throw new BackupException("That isn't a card backup file.");
        Envelope? env;
        try { env = JsonSerializer.Deserialize<Envelope>(file, Json); }
        catch (JsonException) { throw new BackupException("That isn't a card backup file."); }
        if (env is null || env.Format != Format) throw new BackupException("That isn't a card backup file.");
        if (env.Version > Version) throw new BackupException("This backup was made by a newer Client. Update the Client and try again.");
        return env;
    }

    public static Payload Read(byte[] file, string? password)
    {
        var env = Parse(file);
        Payload? p;
        if (!env.Encrypted) p = env.Payload;
        else
        {
            if (string.IsNullOrEmpty(password)) throw new BackupException("This backup is locked. Type its password.", needsPassword: true);
            if (env.Kdf != "PBKDF2-SHA256" || env.Iterations is not int it || it < 1000 || it > 10_000_000 || env.Salt is null || env.Nonce is null || env.Tag is null || env.Data is null)
                throw new BackupException("This backup file is damaged.");
            byte[] salt, nonce, tag, cipher;
            try { salt = Convert.FromBase64String(env.Salt); nonce = Convert.FromBase64String(env.Nonce); tag = Convert.FromBase64String(env.Tag); cipher = Convert.FromBase64String(env.Data); }
            catch (FormatException) { throw new BackupException("This backup file is damaged."); }
            if (nonce.Length != 12 || tag.Length != 16) throw new BackupException("This backup file is damaged.");
            var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, it, HashAlgorithmName.SHA256, 32);
            var plain = new byte[cipher.Length];
            try { using var gcm = new AesGcm(key, 16); gcm.Decrypt(nonce, cipher, tag, plain, Aad()); }
            catch (CryptographicException) { throw new BackupException("Wrong password, or the file is damaged.", needsPassword: true); }
            finally { CryptographicOperations.ZeroMemory(key); }
            try { p = JsonSerializer.Deserialize<Payload>(plain, Json); }
            catch (JsonException) { throw new BackupException("This backup file is damaged."); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        if (p is null) throw new BackupException("This backup file is damaged.");
        foreach (var c in p.Cards) { c.AccessCode = CardIdentity.Norm(c.AccessCode); c.ChipId = CardIdentity.Norm(c.ChipId); }
        return p;
    }
}
