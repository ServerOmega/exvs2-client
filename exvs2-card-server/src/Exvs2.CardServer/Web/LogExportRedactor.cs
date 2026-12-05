using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-29] Redaction for a log-export zip: tag secrets, tokens, invite codes, passwords, card ids and access
/// codes, optional user IPs, and secret fields in server.json / cardserver.json / client.json. Safe to run on a
/// copy; the originals are never written.
/// </summary>
public static class LogExportRedactor
{
    public const string Secret = "[redacted]";
    public const string CardId = "[card]";
    public const string Ip = "[ip]";
    public const string User = "[user]";

    // accessCode= / chipId= and the same keys in JSON, plus 20-hex access codes and 32-hex chip ids on their own.
    static readonly Regex LabeledCard = new(
        @"(?i)\b(access[_-]?code|chip[_-]?id|card[_-]?id|cardid)\b(\s*[=:]\s*)([""']?)[^\s""',;}\]]+",
        RegexOptions.Compiled);
    static readonly Regex AccessCode = new(@"\b[0-9A-Fa-f]{20}\b", RegexOptions.Compiled);
    static readonly Regex ChipId = new(@"\b[0-9A-Fa-f]{32}\b", RegexOptions.Compiled);
    static readonly Regex LongDigits = new(@"\b\d{12,}\b", RegexOptions.Compiled);

    static readonly Regex LabeledSecret = new(
        @"(?i)\b(password|passwd|pwd|passphrase|secret|tag[_-]?secret|token|relay[_-]?token|invite[_-]?code|join[_-]?code|auth(?:orization)?|api[_-]?key|private[_-]?key|priv[_-]?key|lm[_-]?code)\b(\s*[=:]\s*)([""']?)[^\s""',;}\]]+",
        RegexOptions.Compiled);
    static readonly Regex Bearer = new(@"(?i)\b(Bearer|Basic)\s+[A-Za-z0-9\+\-_/=]+", RegexOptions.Compiled);
    static readonly Regex UserInfo = new(@"(\w+://)([^/@\s:]+):([^/@\s]+)@", RegexOptions.Compiled);

    static readonly Regex Ipv4 = new(
        @"(?<![\w.@])(?<!://)(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})(?![\w.])",
        RegexOptions.Compiled);
    static readonly Regex Ipv6 = new(
        @"(?<![\w:@])(?<!://\[)([0-9A-Fa-f]{0,4}(?::[0-9A-Fa-f]{0,4}){2,7})(?![\w:])",
        RegexOptions.Compiled);

    static readonly HashSet<string> JsonSecretKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "passwd", "pwd", "passphrase", "secret", "tagsecret", "tagSecret", "token",
        "relaytoken", "relayToken", "invitecode", "inviteCode", "invite", "joincode", "joinCode",
        "authorization", "auth", "apikey", "apiKey", "privatekey", "privateKey", "privkey", "privKey",
        "lmcode", "lmCode", "accesscode", "accessCode", "chipid", "chipId", "cardid", "cardId",
    };

    /// <summary>Redact a text or log file. When <paramref name="redactIps"/> is true, non-loopback IPs become [ip].</summary>
    public static string Text(string? s, bool redactIps)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        s = UserInfo.Replace(s, m => m.Groups[1].Value + Secret + ":" + Secret + "@");
        s = Bearer.Replace(s, m => m.Groups[1].Value + " " + Secret);
        s = LabeledSecret.Replace(s, m => m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value + Secret);
        s = LabeledCard.Replace(s, m => m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value + CardId);
        s = ChipId.Replace(s, CardId);
        s = AccessCode.Replace(s, CardId);
        s = LongDigits.Replace(s, CardId);
        if (redactIps) s = MaskIps(s);
        return s;
    }

    /// <summary>Parse JSON and replace secret field values, then run <see cref="Text"/> on the result.</summary>
    public static string JsonConfig(string? s, bool redactIps)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        try
        {
            var n = JsonNode.Parse(s, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (n is not null)
            {
                Strip(n);
                s = n.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            }
        }
        catch (JsonException) { /* fall through and redact as text */ }
        return Text(s, redactIps);
    }

    public static bool LooksLikeJsonConfig(string fileName)
    {
        var n = Path.GetFileName(fileName);
        return n.Equals("server.json", StringComparison.OrdinalIgnoreCase)
            || n.Equals("cardserver.json", StringComparison.OrdinalIgnoreCase)
            || n.Equals("client.json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Replace the current user-profile path with ~ and a Users/home name segment with [user], so exports do not
    /// include the account name. Only path-like prefixes and segments are changed.
    /// </summary>
    public static string UserPath(string? s)
    {
        if (string.IsNullOrEmpty(s)) return s ?? "";
        try
        {
            var homes = new List<string>();
            void Add(string? p)
            {
                if (string.IsNullOrWhiteSpace(p)) return;
                try { p = Path.GetFullPath(p); } catch { }
                p = p.TrimEnd('\\', '/');
                if (p.Length >= 2) homes.Add(p);
            }
            try { Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)); } catch { }
            Add(Environment.GetEnvironmentVariable("USERPROFILE"));
            Add(Environment.GetEnvironmentVariable("HOME"));
            foreach (var h in homes.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(x => x.Length))
            {
                s = ReplaceHome(s, h, "~");
            }
        }
        catch { /* still apply generic segment rules */ }
        s = WinUser.Replace(s, m => m.Groups[1].Value + User);
        s = UnixHome.Replace(s, m => m.Groups[1].Value + User);
        return s;
    }

    static readonly Regex WinUser = new(
        @"(?i)((?:^|[^\w.])[A-Za-z]:\\Users\\)(?!\.\.?\\)([^\\/\s]+)(?=\\|$|[\s""'])",
        RegexOptions.Compiled);
    static readonly Regex UnixHome = new(
        @"(?i)((?:^|[^\w.])/(?:home|Users)/)(?!\.\.?(?:/|$))([^/\s]+)(?=/|$|[\s""'])",
        RegexOptions.Compiled);

    static string ReplaceHome(string text, string home, string token)
    {
        if (string.IsNullOrEmpty(home) || home.Length < 2) return text;
        var i = 0;
        while (i <= text.Length - home.Length)
        {
            var at = text.IndexOf(home, i, StringComparison.OrdinalIgnoreCase);
            if (at < 0) break;
            var after = at + home.Length;
            var okEnd = after == text.Length || text[after] is '\\' or '/' or '"' or '\'' or ' ' or '\t' or '\r' or '\n';
            var before = at == 0 || !char.IsLetterOrDigit(text[at - 1]);
            if (okEnd && before)
            {
                text = text[..at] + token + text[after..];
                i = at + token.Length;
            }
            else i = at + 1;
        }
        return text;
    }

    /// <summary>A 20-character hex access code or a 32-character hex chip id, as <see cref="CardIdentity"/> stores them.</summary>
    public static bool IsCardSecret(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        return CardIdentity.ValidAccessCode(s) || CardIdentity.ValidChipId(s);
    }

    static void Strip(JsonNode n)
    {
        if (n is JsonObject o)
        {
            foreach (var kv in o.ToList())
            {
                if (JsonSecretKeys.Contains(kv.Key) && kv.Value is JsonValue)
                    o[kv.Key] = Secret;
                else if (kv.Value is not null)
                    Strip(kv.Value);
            }
        }
        else if (n is JsonArray a)
        {
            foreach (var c in a)
                if (c is not null) Strip(c);
        }
    }

    static string MaskIps(string text)
    {
        text = Ipv4.Replace(text, m =>
        {
            var o = new int[4];
            for (var i = 0; i < 4; i++)
                if (!int.TryParse(m.Groups[i + 1].Value, out o[i]) || o[i] > 255) return m.Value;
            // Loopback stays: it isn't a user address and shows up in "listening on 127.0.0.1".
            if (o[0] == 127) return m.Value;
            return Ip;
        });
        text = Ipv6.Replace(text, m =>
        {
            if (!IPAddress.TryParse(m.Value, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                return m.Value;
            if (IPAddress.IsLoopback(ip)) return m.Value;
            return Ip;
        });
        return text;
    }
}
