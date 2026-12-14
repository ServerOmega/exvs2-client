using System.Text.Json;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Input;

namespace Exvs2.CardServer.Web;

/// <summary>
/// Controls page: keyboard and controller binds for each game folder (docs/INPUT-BINDS.md). Operator only (this PC, or
/// signed in with the operator password). Kept in its own file and assets (binds.html / binds.js / binds.css).
/// </summary>
public static class ClientBinds
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    private static IResult Ok(object o) => Results.Json(o, Json);
    private static async Task<T> Body<T>(HttpContext h) where T : new()
    {
        try { return await JsonSerializer.DeserializeAsync<T>(h.Request.Body, Json, h.RequestAborted) ?? new T(); }
        catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
    }

    public sealed class PreviewBody { public string? Name { get; set; } public BindsEdit? Edit { get; set; } }
    public sealed class SharedKeysBody { public string? Name { get; set; } public bool Allow { get; set; } }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx, InputBindsService? service = null)
    {
        var sec = rt.Security;
        var binds = service ?? new InputBindsService(rt.Config.DataDir, rt.Games, log: rt.Log);
        binds.Catalog ??= rt.Backups;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        T G<T>(Func<T> f) { try { return f(); } catch (GameFolderException ex) { throw new ApiException(400, "game_folder", ex.Message); } }

        // [2026-12-07 identical pads] The page names the pad it picked (PadKey). The device path is looked up here and never leaves
        // this program: identical pads get Path= (and no Name); any other pad clears an old Path line so it can't keep picking the
        // previous pad. A path sent by the page itself is ignored.
        BindsEdit ResolvePads(BindsEdit edit)
        {
            List<PadDevice>? pads = null;
            foreach (var se in (edit.Sections ?? new()).Values)
            {
                se.Path = null;
                if (string.IsNullOrWhiteSpace(se.PadKey) || se.PadKey == "kb") continue;
                pads ??= rt.Pads.List().ToList();
                var p = pads.FirstOrDefault(x => x.Key == se.PadKey || x.StateKeys.Contains(se.PadKey));
                if (p is null) continue;
                se.Path = PadLogic.UsesPath(p) ? p.RawPath : "";
            }
            return edit;
        }

        app.MapGet("/binds", (HttpContext h) =>
        {
            if (!rt.Settings.SetupComplete && WebSecurity.Loopback(h)) return Results.Redirect("/setup");
            return Results.Bytes(ClientWeb.Asset("binds.html")!, "text/html; charset=utf-8");
        });
        app.MapGet("/binds.js", () => ClientWeb.Static(ClientWeb.Asset("binds.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/binds.css", () => ClientWeb.Static(ClientWeb.Asset("binds.css"), "text/css; charset=utf-8"));
        // [2026-11-23] Test input's live controller picture (Arcade / Gamepad), also on Setup's Controller step.
        app.MapGet("/ctlviz.css", () => ClientWeb.Static(ClientWeb.Asset("ctlviz.css"), "text/css; charset=utf-8"));
        app.MapGet("/ctlviz.js", () => ClientWeb.Static(ClientWeb.Asset("ctlviz.js"), "text/javascript; charset=utf-8"));

        app.MapGet("/api/op/binds", (HttpContext h) =>
        {
            Op(h);
            var folders = rt.Games.List().Select(f =>
            {
                try { return (object)binds.State(f.Name); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new { name = f.Name, error = "Can't read this folder: " + ex.GetType().Name }; }
            }).ToList();
            return Ok(new
            {
                folders,
                keyNames = GameOptions.KeyNames,
                modes = InputBindLayout.ControllerModes,
                keyboardActions = InputBindLayout.Actions(BindKind.Keyboard),
                controllerActions = InputBindLayout.Actions(BindKind.Controller),
                thisPc = WebSecurity.Loopback(h),
            });
        });
        // ---- pads plugged into this PC (read by this program, so it works from any browser) ----
        app.MapGet("/api/op/pads", (HttpContext h) =>
        {
            Op(h);
            var pads = rt.Pads.List();
            var folders = rt.Games.List().Select(f =>
            {
                try { return binds.State(f.Name); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { return null; }
            }).Where(f => f is not null).ToList();
            var uses = folders.SelectMany(f => f!.Sections.Where(s => s.Kind == BindKind.Controller)
                .Select(s => new PadLogic.SectionUse(f!.Name, s.Section, s.Label, string.Equals(s.Enabled, "true", StringComparison.OrdinalIgnoreCase), s.Mode, s.DeviceId, s.Path, s.DeviceName))).ToList();
            return Ok(new
            {
                listRev = rt.PadWatch.Check(),
                available = rt.Pads.Available,
                note = rt.Pads.Available ? rt.Pads.Note : null,
                why = rt.Pads.Available ? null : "This program can only list pads on Windows. On this PC use the browser's controller test (open the page on this PC) or type the numbers.",
                pads = pads.Select(p =>
                {
                    var a = PadLogic.Assign(p);
                    var usePath = PadLogic.UsesPath(p);
                    // A pad with both an XInput slot and a DirectInput number (Xbox-style) is one row with a mode choice.
                    var modes = new[] { p.XSlot is not null ? "xinput" : null, p.DiId is not null ? "directinput" : null }.OfType<string>()
                        .Select(api => { var m = PadLogic.Assign(p, api); return new { api, mode = m.Mode, deviceId = m.DeviceId, name = m.Name, usePath }; });
                    // The device path itself never goes to the page: only whether this pad is picked by it (usePath).
                    return new { p.Key, p.Name, label = p.Label, twin = p.HasTwin, usePath, p.Api, p.Index, vidPid = p.VidPid, p.Buttons, p.Axes, p.HasPov, xinputSlot = p.XSlot, directInputId = p.DiId, notice = p.Notice, keys = p.StateKeys, assign = new { mode = a.Mode, deviceId = a.DeviceId, name = a.Name, usePath }, modes };
                }),
                sections = uses.Select(u =>
                {
                    var m = PadLogic.Match(pads, u.Mode, u.DeviceId, u.Path);
                    var st = folders.First(f => f!.Name == u.Folder)!.Sections.First(s => s.Section == u.Section && s.Kind == BindKind.Controller);
                    return new { folder = u.Folder, id = st.Id, u.Label, u.Enabled, mode = PadLogic.ModeLabel(u.Mode), deviceId = u.DeviceId, matched = m?.Key, hasPath = !string.IsNullOrWhiteSpace(u.Path), deviceName = u.Name, advice = PadLogic.Advice(pads, u.Mode, u.DeviceId, st.DeviceName, u.Enabled, u.Path) };
                }),
                conflicts = PadLogic.Conflicts(uses),
            });
        });
        // [2026-12-03 hotplug] listRev changes when a pad is plugged in or unplugged; the page then reloads /api/op/pads.
        app.MapGet("/api/op/pads/state", (HttpContext h) => { Op(h); return Ok(new { at = DateTime.UtcNow, listRev = rt.PadWatch.Check(), pads = rt.Pads.States() }); });
        // Server-side capture: waits (up to 8 s) for a button newly pressed on any of this PC's pads.
        app.MapPost("/api/op/pads/capture", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var before = rt.Pads.States();
            var until = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < until && !h.RequestAborted.IsCancellationRequested)
            {
                await Task.Delay(30, h.RequestAborted).ConfigureAwait(false);
                var now = rt.Pads.States();
                if (PadLogic.FirstNewPress(before, now) is { } hit) return Ok(new { ok = true, key = hit.Key, button = hit.Button });
                before = now;
            }
            return Ok(new { ok = false, message = "Nothing pressed in 8 seconds." });
        });
        app.MapPost("/api/op/binds/preview", async (HttpContext h) => { Op(h); Write(h); var b = await Body<PreviewBody>(h); return G(() => Ok(binds.Preview(b.Name ?? "", ResolvePads(b.Edit ?? new BindsEdit())))); });
        app.MapPost("/api/op/binds/apply", async (HttpContext h) => { Op(h); Write(h); var b = await Body<Dictionary<string, string>>(h); return G(() => Ok(binds.Apply(b.GetValueOrDefault("id") ?? ""))); });
        // [2026-11-20 item 16] Save and restart this cab: closes the cab only when it's idle, saves this edit (previewed again
        // after it closed, so the files it may write on exit are respected), then starts it again.
        app.MapPost("/api/op/binds/apply-restart", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<PreviewBody>(h);
            var name = b.Name ?? "";
            var edit = ResolvePads(b.Edit ?? new BindsEdit());
            G(() => rt.Games.Find(name));
            var r = await rt.SeatChange.SaveAndRestartAsync(name, "save controls", () =>
            {
                var p = binds.Preview(name, edit);
                if (string.IsNullOrEmpty(p.Id)) return new GameFolderResult(false, "Nothing to save: " + string.Join(" ", p.Notes), Array.Empty<string>());
                return binds.Apply(p.Id);
            }, "the Controls page", h.RequestAborted);
            return Ok(new { ok = r.Ok, message = r.Message, steps = r.Steps });
        });
        app.MapPost("/api/op/binds/shared-keys", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<SharedKeysBody>(h);
            return G(() =>
            {
                binds.SetAllowSharedKeyboardKeys(b.Name ?? "", b.Allow);
                return Ok(new { ok = true, allow = binds.AllowSharedKeyboardKeys(b.Name ?? "") });
            });
        });
        app.MapPost("/api/op/binds/undo", async (HttpContext h) => { Op(h); Write(h); var b = await Body<Dictionary<string, string>>(h); return G(() => Ok(binds.Undo(b.GetValueOrDefault("name") ?? ""))); });
    }
}
