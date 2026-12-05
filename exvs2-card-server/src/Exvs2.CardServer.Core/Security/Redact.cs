using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Exvs2.CardServer.Core.Security;

/// <summary>
/// Redaction for anything that might reach a log line. Card secrets, serials, tokens and addresses are replaced by
/// short stable hashes or masks, so a log can still be followed without exposing a value.
/// </summary>
public static partial class Redact
{
    /// <summary>Stable 8-hex tag of a secret value (salted per process run is not needed: the input space is large).</summary>
    public static string Tag(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "-";
        var h = SHA256.HashData(Encoding.UTF8.GetBytes("exvs2-log-tag-v1|" + value));
        return "#" + Convert.ToHexString(h.AsSpan(0, 4)).ToLowerInvariant();
    }

    /// <summary>A cabinet serial for logs: never the serial itself.</summary>
    public static string Serial(string? serial) => "pcb" + Tag(serial);

    /// <summary>Masks a room code to its first two characters.</summary>
    public static string RoomCode(string? code) => string.IsNullOrEmpty(code) ? "-" : (code.Length <= 2 ? "**" : code[..2] + new string('*', code.Length - 2));

    [GeneratedRegex(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b")]
    private static partial Regex Ipv4();

    [GeneratedRegex(@"\b[0-9A-Fa-f]{24,}\b")]
    private static partial Regex LongHex();

    [GeneratedRegex(@"\b\d{12,}\b")]
    private static partial Regex LongDigits();

    /// <summary>Last line of defence for free text (exception messages, URLs): masks IPs, long hex (chip ids, tokens) and long digit runs (access codes, serials).</summary>
    public static string Text(string? s)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        s = Ipv4().Replace(s, "<ip>");
        s = LongHex().Replace(s, "<hex>");
        s = LongDigits().Replace(s, "<num>");
        return s;
    }
}
