using System.Text.Json;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Arrange;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-27 arrange cabs] Cabs › Arrange windows: the tiler's plan (read-only), its per-PC settings, and Arrange now.
/// Operator only; writes need the same-origin check. Nothing here names a server, an address or a card.
/// </summary>
public static class ClientArrange
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static IResult Ok(object o) => Results.Json(o, Json);
    private static async Task<T> Body<T>(HttpContext h) where T : new()
    {
        try { return await JsonSerializer.DeserializeAsync<T>(h.Request.Body, Json, h.RequestAborted) ?? new T(); }
        catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
    }

    public sealed class SettingsBody
    {
        public string? Layout { get; set; }
        public string? Monitor { get; set; }
        public int? Gap { get; set; }
        public bool? KeepAspect { get; set; }
        public bool? AutoArrange { get; set; }
        public bool? Borderless { get; set; }
        public int? WaitSeconds { get; set; }
        public List<string>? SpreadMap { get; set; }
        public string? SpreadFallback { get; set; }
        public bool? GamescopeTileSize { get; set; }
    }

    /// <summary>The saved settings with only the fields the page sent changed.</summary>
    public static CabArrangeSettings Merge(CabArrangeSettings now, SettingsBody b)
    {
        var s = now.Copy();
        if (b.Layout is not null) s.Layout = b.Layout;
        if (b.Monitor is not null) s.Monitor = b.Monitor;
        if (b.Gap is int g) s.Gap = g;
        if (b.KeepAspect is bool k) s.KeepAspect = k;
        if (b.AutoArrange is bool a) s.AutoArrange = a;
        if (b.Borderless is bool bl) s.Borderless = bl;
        if (b.WaitSeconds is int w) s.WaitSeconds = w;
        if (b.SpreadMap is { } map) s.SpreadMap = map.ToList();
        if (b.SpreadFallback is not null) s.SpreadFallback = b.SpreadFallback;
        if (b.GamescopeTileSize is bool gt) s.GamescopeTileSize = gt;
        return s;
    }

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        var sec = rt.Security;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        CabArranger A() => rt.Parity.Arrange;

        app.MapGet("/arrange.js", () => ClientWeb.Static(ClientWeb.Asset("arrange.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/api/op/cabs/arrange", (HttpContext h) => { Op(h); return Ok(A().Plan()); });
        app.MapPost("/api/op/cabs/arrange/settings", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<SettingsBody>(h);
            try { return Ok(new { settings = A().Save(Merge(A().Settings, b)) }); }
            catch (CabArrangeException ex) { throw new ApiException(400, "arrange", ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new ApiException(409, "io", "The arrange settings couldn't be saved: " + ex.Message); }
        });
        app.MapPost("/api/op/cabs/arrange/now", (HttpContext h) =>
        {
            Op(h); Write(h);
            var r = A().ArrangeNow("manual");
            return Ok(new { report = r, plan = A().Plan() });
        });
    }
}
