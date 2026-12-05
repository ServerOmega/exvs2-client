using System.Security.Cryptography;
using System.Text.Json;
using Exvs2.CardServer.Core.Security.Secrets;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-27 plan §9.3] Optional PIN or passphrase per card, on top of the access code and the sign-in backoff, so
/// someone who learns a card's access code still can't sign in as that player. Only the card's owner (signed in)
/// sets or removes it. Stored as PBKDF2-SHA256 hashes in data/card-pins.json (owner-only file), never the PIN itself.
/// "Use the card in …" on this PC (card.ini, which holds the chip id too) skips it, so a forgotten PIN can be removed there.
/// </summary>
public sealed class CardPins(string dataDir)
{
    public const int Iterations = 210_000, MinLength = 4, MaxLength = 64;
    private sealed record Entry(string Salt, string Hash);
    private readonly object _gate = new();
    private string FilePath => Path.Combine(dataDir, "card-pins.json");

    private Dictionary<long, Entry> Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<Dictionary<long, Entry>>(File.ReadAllText(FilePath)) ?? new() : new(); }
        catch (JsonException) { return new(); }
    }

    public bool Has(long cardId) { lock (_gate) return Load().ContainsKey(cardId); }

    public bool Check(long cardId, string? pin)
    {
        Entry? e;
        lock (_gate) Load().TryGetValue(cardId, out e);
        if (e is null) return true;
        if (string.IsNullOrEmpty(pin) || pin.Length > MaxLength) return false;
        var h = Rfc2898DeriveBytes.Pbkdf2(pin, Convert.FromBase64String(e.Salt), Iterations, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(h, Convert.FromBase64String(e.Hash));
    }

    /// <summary>Set (or with an empty <paramref name="next"/>, remove) the PIN. The current one is needed when one is set.</summary>
    public void Change(long cardId, string? current, string? next)
    {
        lock (_gate)
        {
            var all = Load();
            if (all.ContainsKey(cardId) && !Check(cardId, current)) throw new ApiException(403, "pin", "The current PIN is wrong.");
            if (string.IsNullOrEmpty(next)) all.Remove(cardId);
            else
            {
                if (next.Length is < MinLength or > MaxLength || next.Any(char.IsControl)) throw new ApiException(400, "pin", $"Use {MinLength}-{MaxLength} characters for the PIN.");
                var salt = RandomNumberGenerator.GetBytes(16);
                all[cardId] = new Entry(Convert.ToBase64String(salt), Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(next, salt, Iterations, HashAlgorithmName.SHA256, 32)));
            }
            OwnerOnlyFile.WriteAllText(FilePath, JsonSerializer.Serialize(all));
        }
    }
}
