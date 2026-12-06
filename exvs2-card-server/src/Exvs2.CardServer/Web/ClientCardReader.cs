using System.Text.Json;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-06] One-click use of a supported <c>bngrw.dll</c> already on this PC, and restore of the player's own file.
/// The Client never ships or bundles a card reader.
/// </summary>
public static class ClientCardReader
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static IResult Ok(object o) => Results.Json(o, Json);
    private static async Task<T> Body<T>(HttpContext h) where T : new()
    {
        try { return await JsonSerializer.DeserializeAsync<T>(h.Request.Body, Json, h.RequestAborted) ?? new T(); }
        catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
    }
    private static T G<T>(Func<T> f)
    {
        try { return f(); }
        catch (GameFolderException ex) { throw new ApiException(400, "game_folder", ex.Message); }
    }

    public static CardReaderSwap Service(ClientRuntime rt) =>
        new(rt.Parity.Cabs.CardReaders, rt.Backups, new CabRunningCheck());

    public static object View(CardReaderSwap.Offer o) => new { needed = o.Needed, running = o.Running, canRestore = o.CanRestore };

    public static object? ViewOf(ClientRuntime rt, GameFolderEntry g, bool running)
    {
        try
        {
            var o = Service(rt).Inspect(g.Path, running);
            if (!o.Needed && !o.CanRestore) return null;
            return View(o);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { return null; }
    }

    public static Dictionary<string, object> Views(ClientRuntime rt)
    {
        var d = new Dictionary<string, object>();
        var swap = Service(rt);
        foreach (var g in rt.Games.List())
        {
            try
            {
                var running = false;
                try { running = rt.SeatChange.IsRunning(g.Id); } catch (Exception) { }
                var o = swap.Inspect(g.Path, running);
                if (o.Needed || o.CanRestore) d[g.Id] = View(o);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { }
        }
        return d;
    }

    static IEnumerable<(string Name, string Path)> Known(ClientRuntime rt) =>
        rt.Games.List().Select(g => (g.Name, g.Path));

    static object After(ClientRuntime rt, GameFolderEntry e, CardReaderSwap.Result x)
    {
        var running = false;
        try { running = rt.SeatChange.IsRunning(e.Id); } catch (Exception) { }
        return new { ok = x.Ok, message = x.Message, restored = x.Restored, backupId = x.BackupId, cardReader = View(Service(rt).Inspect(e.Path, running)) };
    }

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        var sec = rt.Security;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }

        app.MapGet("/api/op/card-reader", (HttpContext h) =>
        {
            Op(h);
            return Ok(new { folders = Views(rt) });
        });

        app.MapPost("/api/op/card-reader/swap", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            return Ok(G(() =>
            {
                var e = rt.Games.Find(b.GetValueOrDefault("folder") ?? b.GetValueOrDefault("id") ?? b.GetValueOrDefault("name") ?? "");
                var path = (b.GetValueOrDefault("path") ?? "").Trim().Trim('"');
                var r = Service(rt).Swap(e.Path, Known(rt), string.IsNullOrWhiteSpace(path) ? null : path);
                if (r.Ok) rt.Log.Info("cabs", $"{rt.CabName(e.Id)}: used a supported card reader already on this PC. The previous file was backed up.");
                rt.NotifyChanged();
                return After(rt, e, r);
            }));
        });

        app.MapPost("/api/op/card-reader/restore", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<Dictionary<string, string>>(h);
            return Ok(G(() =>
            {
                var e = rt.Games.Find(b.GetValueOrDefault("folder") ?? b.GetValueOrDefault("id") ?? b.GetValueOrDefault("name") ?? "");
                var r = Service(rt).Restore(e.Path);
                if (r.Ok) rt.Log.Info("cabs", $"{rt.CabName(e.Id)}: the original card reader was put back.");
                rt.NotifyChanged();
                return After(rt, e, r);
            }));
        });
    }
}
