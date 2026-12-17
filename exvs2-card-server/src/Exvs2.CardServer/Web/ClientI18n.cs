using System.Text.Json;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-22] Web UI languages. The string tables are wwwroot/i18n/{locale}.json (key → text, English is the source
/// and the fallback); wwwroot/i18n.js translates pages by key (data-i18n) and by English source text, so the existing
/// pages and scripts need no per-string edits. The language is picked per browser (localStorage), else the Client's
/// default here (<see cref="ClientSettings.Language"/>, set in Settings and Setup step 1), else the browser's language.
/// Non-English tables are machine translated; the page says so and links to where corrections go.
/// [2026-12-13] Spanish (es) and Portuguese (pt) were added; both are Latin script, so they need no extra fonts.
/// </summary>
public static class ClientI18n
{
    /// <summary>Locale codes the web UI ships, in picker order. "" (not listed) means "follow the browser".</summary>
    public static readonly string[] Locales = { "en", "ja", "zh-Hant", "zh-Hans", "ko", "es", "pt" };
    /// <summary>Bundled CJK font subsets (wwwroot/fonts/cjk). M PLUS 1p (Japanese) is served by /fonts as before.</summary>
    private static readonly string[] CjkFonts = { "NotoSansTC-Sub-Regular.woff2", "NotoSansTC-Sub-Bold.woff2", "NotoSansSC-Sub-Regular.woff2", "NotoSansSC-Sub-Bold.woff2", "NotoSansKR-Sub-Regular.woff2", "NotoSansKR-Sub-Bold.woff2", "OFL-Noto.txt" };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Canonical locale code for a saved or requested value; null when it isn't one we ship. "" stays "" (auto).
    /// A region variant of a shipped language folds into it (pt-BR and pt-PT give pt; es-419, es-ES and es-MX give es), so a
    /// browser or saved value like "pt_BR" still works. Chinese is never folded: zh needs a script (zh-Hant / zh-Hans).</summary>
    private static readonly object MapGate = new();
    private static Dictionary<string, Dictionary<string, string>>? _byEnglish;

    /// <summary>This locale's text for an English source string. English, Auto, and unknown text stay as written.</summary>
    public static string Tr(string? locale, string english)
    {
        if (string.IsNullOrEmpty(english)) return english;
        var loc = Normalize(locale);
        if (string.IsNullOrEmpty(loc) || loc == "en") return english;
        return ByEnglish().TryGetValue(loc, out var map) && map.TryGetValue(Norm(english), out var text) && text.Length > 0 ? text : english;
    }

    /// <summary>Translate an English pattern that contains {0}, {1}, … and fill those slots.</summary>
    public static string Format(string? locale, string pattern, params object?[] args)
    {
        var text = Tr(locale, pattern);
        for (var i = 0; i < args.Length; i++)
            text = text.Replace("{" + i + "}", args[i]?.ToString() ?? "", StringComparison.Ordinal);
        return text;
    }

    private static string Norm(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();

    private static Dictionary<string, Dictionary<string, string>> ByEnglish()
    {
        if (_byEnglish is not null) return _byEnglish;
        lock (MapGate)
        {
            if (_byEnglish is not null) return _byEnglish;
            var en = ReadTable("en");
            var maps = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
            foreach (var loc in Locales)
            {
                if (loc == "en") continue;
                var table = ReadTable(loc);
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (key, value) in en)
                {
                    var n = Norm(value);
                    if (n.Length == 0 || map.ContainsKey(n)) continue;
                    map[n] = table.TryGetValue(key, out var text) && text.Length > 0 ? text : value;
                }
                maps[loc] = map;
            }
            _byEnglish = maps;
            return _byEnglish;
        }
    }

    private static Dictionary<string, string> ReadTable(string loc)
    {
        var bytes = ClientWeb.Asset("i18n." + loc + ".json");
        return bytes is null ? new() : JsonSerializer.Deserialize<Dictionary<string, string>>(bytes, Json) ?? new();
    }

    public static string? Normalize(string? v)
    {
        if (v is null) return null;
        v = v.Trim();
        if (v.Length == 0 || v.Equals("auto", StringComparison.OrdinalIgnoreCase)) return "";
        var exact = Locales.FirstOrDefault(l => l.Equals(v, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        var m = System.Text.RegularExpressions.Regex.Match(v, "^([A-Za-z]{2,3})[-_][A-Za-z0-9]{2,8}([-_][A-Za-z0-9]{2,8})*$");
        if (!m.Success) return null;
        var lang = m.Groups[1].Value;
        return Locales.FirstOrDefault(l => l.Length <= 3 && l.Equals(lang, StringComparison.OrdinalIgnoreCase));
    }

    public sealed class LanguageBody { public string? Language { get; set; } }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        app.MapGet("/i18n.js", () => ClientWeb.Static(ClientWeb.Asset("i18n.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/i18n.css", () => ClientWeb.Static(ClientWeb.Asset("i18n.css"), "text/css; charset=utf-8"));
        app.MapGet("/i18n/{file}", (string file) =>
        {
            var loc = file.EndsWith(".json", StringComparison.Ordinal) ? file[..^5] : "";
            if (!Locales.Contains(loc)) return Results.NotFound();
            var bytes = ClientWeb.Asset("i18n." + loc + ".json");
            return ClientWeb.Static(bytes, "application/json; charset=utf-8");
        });
        app.MapGet("/fonts/cjk/{file}", (string file) =>
        {
            if (!CjkFonts.Contains(file)) return Results.NotFound();
            var bytes = ClientWeb.Asset("fonts.cjk." + file);
            return ClientWeb.Static(bytes, file.EndsWith(".txt") ? "text/plain; charset=utf-8" : "font/woff2");
        });
        // Public: every page (player pages too) reads the Client's default language. No secrets.
        app.MapGet("/api/i18n", () => Results.Json(new { language = rt.Settings.Language, locales = Locales }, Json));
        app.MapPost("/api/op/language", async (HttpContext h) =>
        {
            if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password.");
            if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI.");
            LanguageBody b;
            try { b = await JsonSerializer.DeserializeAsync<LanguageBody>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
            catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
            var loc = Normalize(b.Language) ?? throw new ApiException(400, "language", "Pick one of the listed languages.");
            rt.Settings.Language = loc;
            rt.Settings.Save(rt.Config.DataDir);
            return Results.Json(new { ok = true, language = loc }, Json);
        });
    }
}
