using System.Security.Cryptography;
using System.Text;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-11-21] A cab's card as card.ini holds it: <c>[card] accessCode=</c> (20 characters, digits or upper-case hex on
/// real setups; new cards are 20 digits like a printed card) and <c>chipId=</c> (32 upper-case hex). Both are secrets:
/// only <see cref="Masked"/> may reach a page, an API response or a log.
/// </summary>
public sealed record CardIdentity(string AccessCode, string ChipId)
{
    public const string FileName = "card.ini";

    public static string Norm(string? s) => (s ?? "").Trim().ToUpperInvariant();

    /// <summary>Same card when either value matches (two cabs with one access code or one chip id clash on the server).</summary>
    public bool SameCard(CardIdentity o) => Norm(AccessCode) == Norm(o.AccessCode) || Norm(ChipId) == Norm(o.ChipId);

    /// <summary>"•••• 1234": the last 4 characters of the access code only.</summary>
    public string Masked => Mask(AccessCode);
    public static string Mask(string? accessCode)
    {
        var a = Norm(accessCode);
        return a.Length < 8 ? "••••" : "•••• " + a[^4..];
    }

    public static bool ValidAccessCode(string? s) { var a = Norm(s); return a.Length == 20 && a.All(Uri.IsHexDigit); }
    public static bool ValidChipId(string? s) { var c = Norm(s); return c.Length == 32 && c.All(Uri.IsHexDigit); }
    public bool Valid => ValidAccessCode(AccessCode) && ValidChipId(ChipId);

    /// <summary>A fresh random card: 20 digits (first digit 1-9) and 32 upper-case hex, cryptographically random. Retries
    /// until <paramref name="taken"/> says no (other cabs, the saved list and the card server), at most 50 times.</summary>
    public static CardIdentity Generate(Func<CardIdentity, bool>? taken = null)
    {
        for (var i = 0; i < 50; i++)
        {
            var sb = new StringBuilder(20);
            sb.Append((char)('1' + RandomNumberGenerator.GetInt32(9)));
            for (var d = 1; d < 20; d++) sb.Append((char)('0' + RandomNumberGenerator.GetInt32(10)));
            var c = new CardIdentity(sb.ToString(), Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
            if (taken is null || !taken(c)) return c;
        }
        throw new GameFolderException("Couldn't make a card that isn't already used. Try again.");
    }

    /// <summary>The card in a folder's card.ini, or null when there is none or it can't be read.</summary>
    public static CardIdentity? ReadFolder(string folder)
    {
        var f = Path.Combine(folder, FileName);
        try
        {
            if (!File.Exists(f)) return null;
            var doc = IniText.Parse(File.ReadAllBytes(f));
            var a = doc.Get("card", "accessCode"); var c = doc.Get("card", "chipId");
            return string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(c) ? null : new CardIdentity(a.Trim(), c.Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>card.ini text in the layout the cabs already use (CRLF, no BOM).</summary>
    public string ToIni() => $"[card]\r\naccessCode={AccessCode}\r\nchipId={ChipId}\r\n";

    /// <summary>Writes card.ini through a temp file (no half-written card if the PC stops mid-write).</summary>
    public void WriteFolder(string folder)
    {
        if (!Valid) throw new GameFolderException("That card isn't in the format the game reads.");
        var f = Path.Combine(folder, FileName); var tmp = f + ".tmp";
        File.WriteAllBytes(tmp, Encoding.ASCII.GetBytes(ToIni()));
        File.Move(tmp, f, overwrite: true);
    }

    public override string ToString() => "card " + Masked;   // never the secrets, even by accident
}
