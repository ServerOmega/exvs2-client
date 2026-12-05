using System.Text.Json;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-23] Web UI looks ("skins"): Default (id vsm; follows Light / Dark / System), Federation, Zaku
/// (id zeon), Cockpit HUD, Frame Glow and Zeon (id neo). wwwroot/skins.css has each look's colors and decoration, skins.js its logo
/// and header/sidebar markup, theme.js applies the pick before first paint. A browser's own pick (top-bar menu,
/// localStorage) wins over the Client's default saved here (<see cref="ClientSettings.UiSkin"/>, Settings).
/// Everything is drawn with our own CSS/SVG; fonts are SIL OFL and bundled (fonts/OFL-skins.txt).
/// </summary>
public static class ClientSkins
{
    /// <summary>Look keys in picker order. "vsm" is the default and is saved as "".</summary>
    public static readonly string[] Skins = { "vsm", "fed", "zeon", "hud", "frame", "neo" };
    /// <summary>Bundled display fonts the looks use (served from /fonts with M PLUS 1p).</summary>
    public static readonly string[] Fonts =
    {
        "Rajdhani-SemiBold.woff2", "Rajdhani-Bold.woff2", "SairaSemiCondensed-SemiBold.woff2", "SairaSemiCondensed-Bold.woff2",
        "Oxanium-Var.woff2", "JetBrainsMono-Var.woff2", "Exo2-Var.woff2", "Cinzel-Var.woff2", "OFL-skins.txt",
    };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Canonical key for a saved or requested look; null when it isn't one we ship. "" / "default" = Default look (id vsm).</summary>
    public static string? Normalize(string? v)
    {
        if (v is null) return null;
        v = v.Trim();
        if (v.Length == 0 || v.Equals("default", StringComparison.OrdinalIgnoreCase)) return "vsm";
        return Skins.FirstOrDefault(s => s.Equals(v, StringComparison.OrdinalIgnoreCase));
    }

    public sealed class SkinBody { public string? Skin { get; set; } }

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        var sec = rt.Security;
        // Public: every page (player pages too) reads the Client's default look. No secrets.
        app.MapGet("/api/ui-skin", () => Results.Json(new { skin = Normalize(rt.Settings.UiSkin) ?? "vsm", skins = Skins }, Json));
        app.MapPost("/api/op/ui-skin", async (HttpContext h) =>
        {
            if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password.");
            if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI.");
            SkinBody b;
            try { b = await JsonSerializer.DeserializeAsync<SkinBody>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
            catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
            var skin = Normalize(b.Skin) ?? throw new ApiException(400, "skin", "Pick one of the listed looks.");
            rt.Settings.UiSkin = skin == "vsm" ? "" : skin;
            rt.Settings.Save(rt.Config.DataDir);
            return Results.Json(new { ok = true, skin }, Json);
        });
    }
}
