using System.Text.Json;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-03] Setup's hook step and Settings › Hook: the player-facing hook options, written to every cab's
/// xinput-hook.ini (backed up first). A running cab is never closed; it reads the new values the next time it starts.
/// </summary>
public static class HookOptionsWeb
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public const string NetcodeSharedNote = "Same for every player, so it can't be changed here. An operator can unlock netcode settings under Advanced for testing.";

    public sealed record FolderState(string Name, bool Running, bool IniPresent);
    public sealed record ValueState(string Key, string Value, bool Mixed);
    public sealed record CatalogOption(string Key, string Group, string Label, string Note, string Kind, string Default,
        IReadOnlyList<string>? Options, IReadOnlyList<string>? OptionLabels, bool Locked, string? LockedNote, string? Parent,
        bool Netcode = false);
    public sealed record CatalogGroup(string Id, string Title, string Note);
    public sealed record View(
        IReadOnlyList<CatalogGroup> Groups,
        IReadOnlyList<CatalogOption> Catalog,
        IReadOnlyList<ValueState> Values,
        IReadOnlyList<FolderState> Folders,
        bool AnyRunning,
        bool NetcodeLocked,
        string Summary)
    {
        public bool ExperimentalSecondSend { get; init; }
    }

    static IReadOnlyList<HookPlayerOptions.Option> Options(ClientRuntime rt) =>
        rt.Settings.ExperimentalSecondSend
            ? HookPlayerOptions.All.Select(o => o.Key == "MicroDupSendMs" ? o with { Kind = "text", Options = null, OptionLabels = null } : o)
                .Append(new("MicroDupOnLossMs", "advanced", "Second-send loss fallback (ms)",
                    "At one-frame delay this can shorten the second-send interval. 0 disables the fallback; 0-8 ms. MicroDupSendMs=0 disables all second sends.",
                    "int", "2", Parent: "MicroDupSendMs")).ToArray()
            : HookPlayerOptions.All;

    public static View Read(ClientRuntime rt)
    {
        var games = rt.Games.List();
        var folders = new List<FolderState>();
        var perKey = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var options = Options(rt);
        foreach (var opt in options)
            perKey[opt.Key] = new List<string>();
        foreach (var e in games)
        {
            var exists = Directory.Exists(e.Path);
            var running = false;
            try { running = exists && rt.Hooks.FolderIsRunning(e.Path); } catch { }
            HookDllOptions? st = null;
            try { if (exists) st = rt.Hooks.Read(e.Path); } catch { }
            folders.Add(new FolderState(e.Name, running, st?.IniPresent == true));
            if (!exists) continue;
            foreach (var opt in options)
            {
                var def = HookPlayerOptions.EffectiveDefault(opt.Key, opt.Default);
                string val = def;
                if (st is not null)
                {
                    var patch = st.Patches.FirstOrDefault(p => p.Key == opt.Key);
                    if (patch is not null) val = patch.On ? "1" : "0";
                    else
                    {
                        var set = st.Settings.FirstOrDefault(s => s.Key == opt.Key);
                        val = set is not null ? (set.Value ?? set.Default ?? def) : def;
                    }
                }
                perKey[opt.Key].Add(val);
            }
        }
        var netcodeLocked = rt.Hooks.LockNetcode;
        var values = options.Select(opt =>
        {
            var def = HookPlayerOptions.EffectiveDefault(opt.Key, opt.Default);
            var have = perKey[opt.Key];
            if (have.Count == 0) return new ValueState(opt.Key, def, false);
            var distinct = have.Distinct(StringComparer.Ordinal).ToList();
            return new ValueState(opt.Key, distinct.Count == 1 ? distinct[0] : def, distinct.Count != 1);
        }).ToList();
        var anyRunning = folders.Any(f => f.Running);
        var summary = games.Count == 0
            ? "Add a game folder first. These are the defaults the hook will use."
            : anyRunning
                ? "A cab is running. Changes are saved now and apply the next time that cab starts."
                : (folders.Count == 1 ? "Changes go into this cab's xinput-hook.ini (backed up first)." : $"Changes go into every cab's xinput-hook.ini ({folders.Count} cabs, each backed up first).");
        return new View(
            HookPlayerOptions.Groups.Select(g => new CatalogGroup(g.Id, g.Title, g.Note)).ToList(),
            options.Select(o =>
            {
                var shared = rt.Hooks.IsSettingLocked(o.Key);
                var locked = o.Locked || (shared && netcodeLocked);
                var note = o.LockedNote ?? (locked ? NetcodeSharedNote : null);
                return new CatalogOption(o.Key, o.Group, o.Label, o.Note, o.Kind,
                    HookPlayerOptions.EffectiveDefault(o.Key, o.Default), o.Options, o.OptionLabels, locked, note, o.Parent,
                    shared);
            }).ToList(),
            values, folders, anyRunning, netcodeLocked, summary) { ExperimentalSecondSend = rt.Settings.ExperimentalSecondSend };
    }

    internal static object SetSecondSendExperiment(ClientRuntime rt, bool enabled)
    {
        var games = rt.Games.List();
        if (games.Any(g => rt.Hooks.FolderIsRunning(g.Path)))
            throw new ApiException(409, "cab_running", "Close every cab before changing this experimental setting.");
        var previous = rt.Settings.ExperimentalSecondSend;
        rt.Settings.ExperimentalSecondSend = enabled;
        try { rt.Settings.Save(rt.Config.DataDir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { rt.Settings.ExperimentalSecondSend = previous; throw; }
        rt.Hooks.ExperimentalSecondSend = enabled;
        var bad = new List<string>();
        if (!enabled)
            foreach (var (key, value) in new[] { ("MicroDupSendMs", "auto"), ("MicroDupOnLossMs", "2") })
                foreach (var result in rt.Hooks.SetEverywhere(games.Select(g => (g.Name, g.Path)), key, value))
                {
                    if (!result.Ok) bad.Add(result.Folder + ": " + result.Message);
                    (result.Ok ? (Action<string, string>)rt.Log.Info : rt.Log.Warn)("hook", result.Folder + ": " + result.Message);
                }
        var message = bad.Count > 0 ? "Standard second-send settings could not be restored in every cab: " + string.Join("; ", bad)
            : enabled ? "Experimental second-send controls enabled. Other netcode settings remain locked."
            : "Experimental second-send controls disabled. Standard second-send settings restored.";
        rt.Log.Info("hook", message);
        return new { ok = bad.Count == 0, message, view = Read(rt) };
    }

    public static object Apply(ClientRuntime rt, string key, string value)
    {
        if (!HookDllSettings.IsKnownKey(key)) throw new ApiException(400, "unknown_key", $"Unknown hook setting '{key}'.");
        var games = rt.Games.List();
        if (games.Count == 0) throw new ApiException(400, "no_folder", "Add a game folder first (Setup step 1, or Settings › Game folders).");
        IReadOnlyList<HookDllSettings.SetAllResult> res;
        try { res = rt.Hooks.SetEverywhere(games.Select(g => (g.Name, g.Path)), key, value); }
        catch (GameFolderException ex) { throw new ApiException(400, "hook_option", ex.Message); }
        foreach (var r in res) (r.Ok ? (Action<string, string>)rt.Log.Info : rt.Log.Warn)("hook", $"{r.Folder}: {r.Message}");
        var bad = res.Where(r => !r.Ok).ToList();
        var running = games.Any(g => { try { return Directory.Exists(g.Path) && rt.Hooks.FolderIsRunning(g.Path); } catch { return false; } });
        var msg = bad.Count == 0
            ? $"{key} saved in every cab's xinput-hook.ini ({res.Count})." + (running ? " A running cab uses it the next time it starts." : " The cab reads it when it starts.")
            : $"{key} saved in {res.Count - bad.Count} of {res.Count} cabs. Not saved: " + string.Join("; ", bad.Select(r => r.Folder + ": " + r.Message));
        return new { ok = bad.Count == 0, message = msg, anyRunning = running, results = res.Select(r => new { folder = r.Folder, ok = r.Ok, message = r.Message }), view = Read(rt) };
    }

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        var sec = rt.Security;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }

        app.MapGet("/hook-options.js", () => ClientWeb.Static(ClientWeb.Asset("hook-options.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/api/op/hook-options", (HttpContext h) => { Op(h); return Results.Json(Read(rt), Json); });
        static async Task<Dictionary<string, string>> Body(HttpContext h)
        {
            try { return await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
            catch (JsonException) { throw new ApiException(400, "bad_json", "That request wasn't valid JSON."); }
        }

        app.MapPost("/api/op/hook-options", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body(h);
            var key = b.GetValueOrDefault("key") ?? "";
            var value = b.ContainsKey("value") ? b.GetValueOrDefault("value") ?? "" : b.GetValueOrDefault("on") is "1" or "true" or "on" ? "1" : "0";
            return Results.Json(Apply(rt, key, value), Json);
        });
        app.MapPost("/api/op/hook-options/second-send", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var body = await Body(h);
            if (!bool.TryParse(body.GetValueOrDefault("enabled"), out var enabled))
                throw new ApiException(400, "bad_setting", "The experimental second-send setting must be true or false.");
            return Results.Json(SetSecondSendExperiment(rt, enabled), Json);
        });
    }
}
