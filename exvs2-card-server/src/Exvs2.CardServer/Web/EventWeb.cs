using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>
/// Operator page for the cab's EVENT mode (docs/EVENT-MODE.md): on/off, weekly or fixed rule, timer. Saved to the
/// <c>event</c> section of cardserver.json and applied to the running card server at once (cabs read it at boot).
/// </summary>
public static class EventWeb
{
    public sealed class EventEdit
    {
        public bool? Enabled { get; set; }
        public string? Mode { get; set; }
        public string? FixedRule { get; set; }
        public uint? TimerSeconds { get; set; }
        public Dictionary<string, string>? Week { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Validates and builds the new settings. Throws <see cref="ApiException"/> with a plain message.</summary>
    public static EventConfig Apply(EventConfig current, EventEdit e)
    {
        var c = JsonSerializer.Deserialize<EventConfig>(JsonSerializer.Serialize(current, Json), Json)!;
        string Rule(string? v, string what) => EventSchedule.Find(v)?.Name ?? throw new ApiException(400, "event_rule", $"Unknown event rule for {what}.");
        if (e.Enabled is bool on) c.Enabled = on;
        if (e.Mode is { } m)
        {
            if (m is not ("weekly" or "fixed")) throw new ApiException(400, "event_mode", "Pick weekly or fixed.");
            c.Mode = m;
        }
        if (e.FixedRule is { } f) c.FixedRule = Rule(f, "every day");
        if (e.TimerSeconds is uint t)
        {
            if (t is < 60 or > 999) throw new ApiException(400, "event_timer", "The battle timer is 60–999 seconds.");
            c.TimerSeconds = t;
        }
        if (e.Week is { } w)
            foreach (var (day, rule) in w)
            {
                if (!Enum.TryParse<DayOfWeek>(day, true, out var d)) throw new ApiException(400, "event_day", "Unknown weekday.");
                var r = Rule(rule, d.ToString());
                switch (d)
                {
                    case DayOfWeek.Monday: c.Monday = r; break; case DayOfWeek.Tuesday: c.Tuesday = r; break;
                    case DayOfWeek.Wednesday: c.Wednesday = r; break; case DayOfWeek.Thursday: c.Thursday = r; break;
                    case DayOfWeek.Friday: c.Friday = r; break; case DayOfWeek.Saturday: c.Saturday = r; break;
                    default: c.Sunday = r; break;
                }
            }
        return c;
    }

    /// <summary>Writes only the <c>event</c> section, keeping the rest of cardserver.json (and its comments' values) as is.</summary>
    public static void Save(string path, EventConfig c)
    {
        var root = File.Exists(path)
            ? JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject()
            : new JsonObject();
        root["event"] = JsonSerializer.SerializeToNode(c, ServerConfig.JsonOptions);
        AtomicSettings.Write(path, root.ToJsonString(ServerConfig.JsonOptions));
    }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        object Status() { var cfg = rt.Config.Config; return EventSchedule.Status(cfg.Event, DateTimeOffset.UtcNow, EventSchedule.Zone(cfg.TimeZone)); }

        app.MapGet("/event", (HttpContext h) =>
        {
            if (!rt.Settings.SetupComplete && WebSecurity.Loopback(h)) return Results.Redirect("/setup");
            return Results.Redirect("/settings/event");   // [2026-11-22] inline in Settings now
        });
        app.MapGet("/event.js", () => ClientWeb.Static(ClientWeb.Asset("event.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/api/op/event", (HttpContext h) => { Op(h); return Results.Json(Status(), Json); });
        app.MapPost("/api/op/event", async (HttpContext h) =>
        {
            Op(h); Write(h);
            EventEdit e;
            try { e = await JsonSerializer.DeserializeAsync<EventEdit>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
            catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
            var next = Apply(rt.Config.Config.Event, e);
            Save(rt.Config.Path ?? Path.Combine(rt.Config.BaseDir, ConfigLoader.FileName), next);
            // Live: the game service reads this object on every LoadGameData.
            rt.Config.Config.Event = next;
            if (!ReferenceEquals(ctx.Config.Config, rt.Config.Config)) ctx.Config.Config.Event = next;
            var today = EventSchedule.Today(next, DateTimeOffset.UtcNow, EventSchedule.Zone(rt.Config.Config.TimeZone));
            rt.Log.Info("event", next.Enabled ? $"Event mode saved: on, {(next.Mode == "fixed" ? "same rule every day" : "rule changes by weekday")}, today {today.Title}." : "Event mode saved: off.");
            return Results.Json(Status(), Json);
        });
    }
}
