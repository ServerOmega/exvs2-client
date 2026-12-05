using System.Text.Json;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-21] Change card / sign out on My card. Listing never includes access codes, chip ids or saved-card ids.
/// Picking a listed card still uses the normal sign-in (access code, or this PC's "Use the card in …" folder login).
/// </summary>
public static class ClientCardSwitch
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }

        app.MapPost("/api/card/logout", (HttpContext h) =>
        {
            Write(h);
            sec.LogoutOwner(h);
            return Results.Json(new { ok = true }, Json);
        });

        // Cab and saved-card hints for the sign-in list. Only this PC gets them (card.ini and the saved list live here).
        // Remote browsers use only the recent cards they stored themselves (masked + name, never the code).
        app.MapGet("/api/card/choices", (HttpContext h) =>
        {
            if (!WebSecurity.Loopback(h)) return Results.Json(new { cabs = Array.Empty<object>(), saved = Array.Empty<object>() }, Json);
            return Results.Json(List(rt, ctx), Json);
        });

        // [2026-11-24] Forget a remembered sign-in. Only this PC, same-origin. Never deletes card-server data or cab files.
        app.MapPost("/api/card/forget", async (HttpContext h) =>
        {
            Write(h);
            if (!WebSecurity.Loopback(h)) throw new ApiException(403, "local_only", "Saved sign-ins can only be changed on this PC.");
            ForgetBody b;
            try { b = await JsonSerializer.DeserializeAsync<ForgetBody>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
            catch (JsonException) { throw new ApiException(400, "body", "Couldn't read the request."); }
            var swap = new CardSwapper(rt.Config.DataDir, () => rt.Games.List(), new CabRunningCheck(), store: rt.Games.CabCards);
            var n = b.RemovedCabs ? swap.RemoveFromRemovedCabs() : swap.RemoveFromSignInList(b.Masked, b.Label);
            return Results.Json(new { ok = true, forgotten = n }, Json);
        });
    }

    private sealed class ForgetBody
    {
        public string? Masked { get; set; }
        public string? Label { get; set; }
        public bool RemovedCabs { get; set; }
    }

    /// <summary>Masked cab and saved-card rows for tests and the page. Never includes secrets or raw ids.</summary>
    public static object List(ClientRuntime rt, ServerContext ctx)
    {
        var cabs = new List<object>();
        foreach (var f in rt.Games.List())
        {
            try
            {
                var ini = Path.Combine(f.Path, "card.ini");
                if (!File.Exists(ini)) continue;
                var access = IniText.Parse(File.ReadAllBytes(ini)).Get("card", "accessCode");
                if (string.IsNullOrWhiteSpace(access)) continue;
                cabs.Add(new
                {
                    source = "cab",
                    folderId = f.Id,
                    folderName = f.Name,
                    name = NameOf(ctx, access),
                    masked = CardIdentity.Mask(access),
                    // [2026-11-22] the cab's actual matchmaking server (the folder name may say something else)
                    server = ServerOf(rt, f.Id),
                    // The folder name is the user's own text and can name an old server ("Cab 3 (Server A)" on a Server B cab).
                    // Drop a trailing "(server)" so only the real server tag shows next to it.
                    cabLabel = CabLabel(f.Name, ServerOf(rt, f.Id), ServerWords(rt)),
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { }
        }

        var folders = rt.Games.List();
        var saved = new List<object>();
        try
        {
            var swap = new CardSwapper(rt.Config.DataDir, () => folders, new CabRunningCheck(), store: rt.Games.CabCards);
            foreach (var s in swap.List())
            {
                // Look up the player name from the server copy only; List() already has the masked id, not the code.
                string? name = null;
                try
                {
                    foreach (var raw in swap.Load())
                    {
                        if (raw.Id != s.Id) continue;
                        name = NameOf(ctx, raw.AccessCode);
                        break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                saved.Add(new { source = "saved", label = s.Label, name, masked = s.Masked, inCab = s.InCab, fromRemovedCab = CardSwapper.IsFromRemovedCab(s.Label, s.InCab, folders) });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }

        return new { cabs, saved, folders = folders.Select(f => new { id = f.Id, name = f.Name }).ToList() };
    }

    /// <summary>[2026-11-22] "Cab 3 (Server A)" -> "Cab 3" when the parenthetical names one of the user's saved matchmaking servers
    /// (any of them, so a stale one never shows). Other names are kept as typed.</summary>
    public static string CabLabel(string name, string? server, IReadOnlyCollection<string> serverWords)
    {
        var m = System.Text.RegularExpressions.Regex.Match(name ?? "", @"^(.*\S)\s*\(([^()]+)\)\s*$");
        if (!m.Success) return name ?? "";
        var word = m.Groups[2].Value.Trim();
        bool known = serverWords.Concat(CommonServerWords).Any(w => string.Equals(w, word, StringComparison.OrdinalIgnoreCase))
            || (server is not null && string.Equals(server, word, StringComparison.OrdinalIgnoreCase));
        return known ? m.Groups[1].Value : name!;
    }

    // [2026-11-22] no built-in server or place names: only the user's own saved server labels count
    static readonly string[] CommonServerWords = Array.Empty<string>();

    public static IReadOnlyCollection<string> ServerWords(ClientRuntime rt)
    {
        var words = new List<string>();
        try { foreach (var s in rt.Servers.List()) { if (!string.IsNullOrWhiteSpace(s.Label)) words.Add(s.Label); if (!string.IsNullOrWhiteSpace(s.Region)) words.Add(s.Region!); } }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return words;
    }

    public static string? ServerOf(ClientRuntime rt, string folderId)
    {
        try { return rt.Parity.Match.ActualServerName(folderId); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    /// <summary>[2026-11-22] "Cab 3 (Server B)": the folder name without a stale server suffix, plus the saved server the cab
    /// really uses. Same label in the Client window and the web UI.</summary>
    public static string CabDisplayName(ClientRuntime rt, string folderId, string name)
    {
        var server = ServerOf(rt, folderId);
        var bare = CabLabel(name, server, ServerWords(rt));
        return server is null ? bare : $"{bare} ({server})";
    }

    private static string? NameOf(ServerContext ctx, string? access)
    {
        try
        {
            var ids = ctx.Cards.FindByAccessCode(access);
            if (ids.Count != 1) return null;
            return ctx.Cards.FindById(ids[0])?.Name;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { return null; }
    }
}
