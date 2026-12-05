using System.Text.Json;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-24] Web UI animations: Auto (the default; follows the device's prefers-reduced-motion), On (full motion
/// even when the device asks to reduce it) or Off. Older saves of Full or Reduced are read as Auto.
/// wwwroot/motion.css has the effects (transform / opacity only, themed by each look's --accent), motion.js the few
/// that need script (menu cursor, searching radar, card tilt, count-up numbers, seat ripple, history stagger
/// and burst, toast restart, pause while hidden), theme.js applies the pick as &lt;html data-motion&gt; before first paint
/// (effective level is full, reduced or off). A browser's own pick in Settings (localStorage) wins over the Client's
/// default saved here (<see cref="ClientSettings.UiMotion"/>).
/// </summary>
public static class ClientMotion
{
    /// <summary>Animation picks in picker order. "auto" is the default and is saved as "".</summary>
    public static readonly string[] Modes = { "auto", "on", "off" };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Canonical key for a saved or requested pick; null when it isn't one.
    /// "" / "default" / "full" / "reduced" = Auto (Full and Reduced were the previous labels; Full was already capped
    /// by prefers-reduced-motion, which is what Auto does).</summary>
    public static string? Normalize(string? v)
    {
        if (v is null) return null;
        v = v.Trim();
        if (v.Length == 0 ||
            v.Equals("default", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("full", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("reduced", StringComparison.OrdinalIgnoreCase) ||
            v.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return "auto";
        return Modes.FirstOrDefault(s => s.Equals(v, StringComparison.OrdinalIgnoreCase));
    }

    public sealed class MotionBody { public string? Motion { get; set; } }

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        var sec = rt.Security;
        // Public: every page reads the Client's default. No secrets.
        app.MapGet("/api/ui-motion", () => Results.Json(new { motion = Normalize(rt.Settings.UiMotion) ?? "auto", modes = Modes }, Json));
        app.MapPost("/api/op/ui-motion", async (HttpContext h) =>
        {
            if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password.");
            if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI.");
            MotionBody b;
            try { b = await JsonSerializer.DeserializeAsync<MotionBody>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
            catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
            var m = Normalize(b.Motion) ?? throw new ApiException(400, "motion", "Pick Auto, On or Off.");
            rt.Settings.UiMotion = m == "auto" ? "" : m;
            rt.Settings.Save(rt.Config.DataDir);
            return Results.Json(new { ok = true, motion = m }, Json);
        });
    }
}
