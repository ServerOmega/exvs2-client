using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// What a matchmaker says when this PC or a card on it is banned or timed out
/// (<c>POST /moderation/v1/check</c>, or the <c>X-Exvs2-Moderation-*</c> headers on a game or match reply).
/// A missing endpoint or missing headers is not a ban. Words only: no card code and no address.
/// </summary>
public sealed record ModerationHit(string Error, string Reason, string? Until, string Scope, string Kind, string? ServerMessage)
{
    /// <summary>card ban, then an address ban, then a timeout. A ban on this server ranks ahead of the same kind on the master server list.</summary>
    public int Rank
    {
        get
        {
            var kind = Kind switch { "card-ban" => 0, "ip-ban" => 1, "card-timeout" => 2, _ => 3 };
            return kind * 2 + (Scope == "master" ? 1 : 0);
        }
    }
}

/// <summary>One plain line for the player, plus the fields the page uses to put a timeout's end in local time.</summary>
public sealed record ModerationLine(string Text, string Error, string Reason, string? Until, string Scope, string Kind);

/// <summary>The lines to show, or none. <see cref="At"/> is when this answer was worked out.</summary>
public sealed record ModerationView(IReadOnlyList<ModerationLine> Lines, DateTimeOffset At)
{
    public bool Blocked => Lines.Count > 0;
}

public enum ModerationReadKind
{
    /// <summary>The server answered and this PC is not blocked.</summary>
    Clear,
    /// <summary>The server says this PC or a card is banned or timed out.</summary>
    Blocked,
    /// <summary>This server has no moderation check (HTTP 404). Play continues, and no ban is shown.</summary>
    Unsupported,
    /// <summary>The server could not be read. Not a ban.</summary>
    Failed,
}

public readonly record struct ModerationRead(ModerationReadKind Kind, ModerationHit? Hit);

/// <summary>Turns a moderation reply into the sentence a new player reads. Times use <see cref="TimeZoneInfo"/> so a timeout says when it ends on their clock.</summary>
public static class ModerationText
{
    public const string Offline = "Offline play still works.";
    public const string NoReason = "No reason was given";

    public static readonly string[] KnownErrors =
    {
        "card_banned", "card_timeout", "ip_banned",
        "master_card_banned", "master_card_timeout", "master_ip_banned",
    };

    public static bool KnownError(string? error) => error is not null && KnownErrors.Contains(error);

    /// <summary>The sentence for one hit, in <paramref name="zone"/>. Null when it is not a ban we can say out loud.</summary>
    public static string? Line(ModerationHit hit, TimeZoneInfo zone)
    {
        var why = Reason(hit.Reason);
        if (TryClassify(hit.Error, hit.Scope, hit.Kind, out var scope, out var kind, out _))
        {
            var master = scope == "master";
            var where = master ? " on the master server list" : "";
            return kind switch
            {
                "card-timeout" => WithTime(master, hit.Until, zone, why),
                "ip-ban" => $"You can't play online: this PC's connection is banned{where}. Reason: {why} {Offline}",
                _ => $"You can't play online: this card is banned{where}. Reason: {why} {Offline}",
            };
        }
        var fallback = Clean(hit.ServerMessage, 400);
        if (fallback.Length == 0) return null;
        if (fallback.Contains(Offline, StringComparison.Ordinal)) return fallback;
        if (fallback.StartsWith("You can't play online", StringComparison.Ordinal)) return fallback + " " + Offline;
        return "You can't play online: " + fallback + " " + Offline;
    }

    public static ModerationLine? ToLine(ModerationHit hit, TimeZoneInfo zone)
    {
        var text = Line(hit, zone);
        if (text is null) return null;
        TryClassify(hit.Error, hit.Scope, hit.Kind, out var scope, out var kind, out var error);
        if (error.Length == 0) error = Clean(hit.Error, 64);
        if (scope.Length == 0) scope = hit.Scope == "master" ? "master" : "local";
        if (kind.Length == 0) kind = Clean(hit.Kind, 32);
        var until = UntilOrNull(hit.Until);
        var reason = Clean(hit.Reason, 200);
        return new ModerationLine(text, error, reason, until.Length == 0 ? null : until, scope, kind);
    }

    /// <summary>
    /// Headers win when they name a known ban. Otherwise the JSON body. A 404 is <see cref="ModerationReadKind.Unsupported"/>.
    /// Anything we cannot read is <see cref="ModerationReadKind.Failed"/> and must not be shown as a ban.
    /// </summary>
    public static ModerationRead Read(int status, string? body, IEnumerable<KeyValuePair<string, IEnumerable<string>>>? headers)
    {
        if (status == 404) return new(ModerationReadKind.Unsupported, null);
        if (status != 200) return new(ModerationReadKind.Failed, null);
        var fromHeaders = FromHeaders(headers);
        var fromBody = FromBody(body, out var blocked);
        if (fromHeaders is not null)
            return new(ModerationReadKind.Blocked, Merge(fromHeaders, fromBody));
        if (fromBody is not null && blocked) return new(ModerationReadKind.Blocked, fromBody);
        if (blocked == false && BodyIsObject(body)) return new(ModerationReadKind.Clear, null);
        return new(ModerationReadKind.Failed, null);
    }

    public static ModerationRead Read(HttpResponseMessage response, string? body)
        => Read((int)response.StatusCode, body, response.Headers);

    /// <summary>
    /// What to show after one round of checks. A clear or unsupported answer drops a previous ban.
    /// When every check failed, a ban we already showed stays up for two minutes so a short network blip does not hide it.
    /// No servers to ask means offline: nothing to show.
    /// </summary>
    public static ModerationView? Decide(bool asked, bool anyAnswered, IReadOnlyList<ModerationHit> hits, ModerationView? previous, bool sameTargets, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!asked) return null;
        if (!anyAnswered)
        {
            if (sameTargets && previous is { Blocked: true } && now - previous.At < TimeSpan.FromMinutes(2)) return previous;
            return null;
        }
        var lines = new List<ModerationLine>();
        foreach (var hit in hits.OrderBy(h => h.Rank).ThenBy(h => h.Error, StringComparer.Ordinal))
        {
            var line = ToLine(hit, zone);
            if (line is null) continue;
            if (lines.Any(l => l.Text == line.Text)) continue;
            lines.Add(line);
            if (lines.Count == 4) break;
        }
        return lines.Count == 0 ? null : new ModerationView(lines, now);
    }

    static string WithTime(bool master, string? until, TimeZoneInfo zone, string why)
    {
        var where = master ? " on the master server list" : "";
        var when = LocalTime(until, zone);
        var held = when.Length == 0
            ? $"you are timed out{where}"
            : $"you are timed out{where} until {when}";
        return $"You can't play online: {held}. Reason: {why} {Offline}";
    }

    /// <summary>American English clock time in <paramref name="zone"/>, or empty when <paramref name="until"/> is missing or not a time.</summary>
    public static string LocalTime(string? until, TimeZoneInfo zone)
    {
        if (!TryUntil(until, out var instant)) return "";
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        return local.ToString("MMMM d, yyyy, h:mm tt", CultureInfo.GetCultureInfo("en-US"));
    }

    public static bool TryUntil(string? until, out DateTimeOffset instant)
    {
        instant = default;
        var s = (until ?? "").Trim();
        if (s.Length == 0) return false;
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out instant);
    }

    static string UntilOrNull(string? until) => TryUntil(until, out var instant)
        ? instant.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
        : "";

    public static string Reason(string? raw)
    {
        var s = Clean(raw, 200);
        return s.Length == 0 ? NoReason + "." : s[^1] is '.' or '!' or '?' ? s : s + ".";
    }

    static ModerationHit Merge(ModerationHit headers, ModerationHit? body)
    {
        if (body is null) return headers;
        return headers with
        {
            Reason = headers.Reason.Length > 0 ? headers.Reason : body.Reason,
            Until = string.IsNullOrEmpty(headers.Until) ? body.Until : headers.Until,
            ServerMessage = string.IsNullOrEmpty(headers.ServerMessage) ? body.ServerMessage : headers.ServerMessage,
        };
    }

    static ModerationHit? FromHeaders(IEnumerable<KeyValuePair<string, IEnumerable<string>>>? headers)
    {
        if (headers is null) return null;
        string? code = null, message = null, reason = null, until = null, scope = null, kind = null;
        foreach (var (name, values) in headers)
        {
            var v = values.FirstOrDefault();
            if (name.Equals("X-Exvs2-Moderation", StringComparison.OrdinalIgnoreCase)) code = v;
            else if (name.Equals("X-Exvs2-Moderation-Message", StringComparison.OrdinalIgnoreCase)) message = v;
            else if (name.Equals("X-Exvs2-Moderation-Reason", StringComparison.OrdinalIgnoreCase)) reason = v;
            else if (name.Equals("X-Exvs2-Moderation-Until", StringComparison.OrdinalIgnoreCase)) until = v;
            else if (name.Equals("X-Exvs2-Moderation-Scope", StringComparison.OrdinalIgnoreCase)) scope = v;
            else if (name.Equals("X-Exvs2-Moderation-Kind", StringComparison.OrdinalIgnoreCase)) kind = v;
        }
        if (!TryClassify(code, scope, kind, out var normScope, out var normKind, out var normError)) return null;
        return new ModerationHit(normError, Clean(reason, 200), Clean(until, 40), normScope, normKind, Clean(message, 400));
    }

    /// <param name="blocked">True or false when the body is a JSON object with <c>blocked</c>. Stays false when the body is not that.</param>
    static ModerationHit? FromBody(string? body, out bool blocked)
    {
        blocked = false;
        if (!TryObject(body, out var root)) return null;
        if (!root.TryGetProperty("blocked", out var flag) || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return null;
        blocked = flag.ValueKind == JsonValueKind.True;
        if (!blocked) return null;
        var error = Str(root, "error");
        var scope = Str(root, "scope");
        var kind = Str(root, "kind");
        var message = Str(root, "message");
        var reason = Str(root, "reason");
        var until = Str(root, "until");
        if (!TryClassify(error, scope, kind, out var normScope, out var normKind, out var normError))
        {
            if (Clean(message, 400).Length == 0) return null;
            return new ModerationHit(Clean(error, 64), Clean(reason, 200), Clean(until, 40), scope == "master" ? "master" : "local", Clean(kind, 32), Clean(message, 400));
        }
        return new ModerationHit(normError, Clean(reason, 200), Clean(until, 40), normScope, normKind, Clean(message, 400));
    }

    static bool BodyIsObject(string? body) => TryObject(body, out var root)
        && root.TryGetProperty("blocked", out var flag)
        && flag.ValueKind is JsonValueKind.True or JsonValueKind.False;

    static bool TryObject(string? body, out JsonElement root)
    {
        root = default;
        var text = (body ?? "").Trim();
        if (text.Length == 0 || text.Length > 8192 || text[0] != '{') return false;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            root = doc.RootElement.Clone();
            return true;
        }
        catch (JsonException) { return false; }
    }

    static string Str(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return "";
        return v.GetString() ?? "";
    }

    /// <summary>Known code, or a known kind plus local/master. Empty outs when it is not one of those.</summary>
    public static bool TryClassify(string? error, string? scope, string? kind, out string normScope, out string normKind, out string normError)
    {
        normScope = "";
        normKind = "";
        normError = "";
        var code = Clean(error, 64);
        if (KnownError(code))
        {
            var master = code.StartsWith("master_", StringComparison.Ordinal);
            var rest = master ? code["master_".Length..] : code;
            normKind = rest switch
            {
                "card_timeout" => "card-timeout",
                "ip_banned" => "ip-ban",
                _ => "card-ban",
            };
            normScope = master ? "master" : "local";
            normError = code;
            return true;
        }
        var k = Clean(kind, 32);
        if (k is not ("card-ban" or "card-timeout" or "ip-ban")) return false;
        var s = Clean(scope, 16);
        if (s is not ("local" or "master")) return false;
        normKind = k;
        normScope = s;
        var stem = k switch { "card-timeout" => "card_timeout", "ip-ban" => "ip_banned", _ => "card_banned" };
        normError = (s == "master" ? "master_" : "") + stem;
        return true;
    }

    /// <summary>
    /// One red-banner line for offline cab mode while this PC is banned or timed out.
    /// Example: "Banned: Griefing. Offline play still works." A timeout adds its end time when the server sent one.
    /// </summary>
    public static string OfflineBanner(ModerationView view, TimeZoneInfo zone)
    {
        var line = view.Lines.Count > 0 ? view.Lines[0] : null;
        var why = Reason(line?.Reason).TrimEnd('.');
        var until = line?.Until;
        var when = LocalTime(until, zone);
        var timeout = line is not null && (line.Kind == "card-timeout" || (line.Error ?? "").Contains("timeout", StringComparison.Ordinal));
        if (timeout && when.Length > 0) return $"Timed out: {why} until {when}. {Offline}";
        if (timeout) return $"Timed out: {why}. {Offline}";
        return $"Banned: {why}. {Offline}";
    }

    /// <summary>Printable text only, one line, capped. Empty when nothing usable is left.</summary>
    public static string Clean(string? raw, int max)
    {
        if (string.IsNullOrEmpty(raw) || max <= 0) return "";
        var sb = new StringBuilder(Math.Min(raw.Length, max));
        foreach (var c in raw)
        {
            if (sb.Length >= max) break;
            sb.Append(c is >= (char)32 and <= (char)126 ? c : ' ');
        }
        var s = sb.ToString().Trim();
        while (s.Contains("  ", StringComparison.Ordinal)) s = s.Replace("  ", " ", StringComparison.Ordinal);
        return s;
    }
}
