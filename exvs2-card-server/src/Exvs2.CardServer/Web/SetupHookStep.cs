using System.Text.Json;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-03] Setup's last step: install the hook in every game folder. Online play needs it. Status is one plain line
/// per folder; Install uses the same auto-install as adding a folder (a different DLL is backed up first, a listed test
/// hook is kept, a folder whose game is running is skipped and never touched). Nothing here closes or starts a game.
/// </summary>
public static class SetupHookStep
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>One folder on the hook page. State: ready (this Client's hook), test (a listed test hook), old (an older
    /// EXVS2 hook: official, or any other EXVS2 hook build such as an earlier test hook), other (a DLL that isn't the EXVS2 hook), missing, or gone (the folder isn't there).</summary>
    public sealed record FolderHook(string Name, string State, string Text, bool Running);

    public sealed record View(bool Shipped, bool Ready, string Summary, IReadOnlyList<FolderHook> Folders);

    /// <summary>Classifies one folder's hook DLL. Pure, so the wording is tested without a game.</summary>
    public static FolderHook Classify(string name, bool folderExists, string? dllSha, string? shippedSha, bool official, bool testHook, string? running, bool exvs2Hook = false)
    {
        var run = running is not null;
        if (!folderExists) return new(name, "gone", "This folder isn't there any more. Remove it on Cabs, or add it again.", run);
        if (dllSha is null) return new(name, "missing", run ? "No hook yet. Close this cab, then press Install the hook." : "No hook yet. Press Install the hook.", run);
        if (shippedSha is not null && string.Equals(dllSha, shippedSha, StringComparison.OrdinalIgnoreCase)) return new(name, "ready", "Hook installed. Ready for online play.", run);
        if (testHook) return new(name, "test", "A test hook is installed (kept as it is).", run);
        if (official || exvs2Hook) return new(name, "old", run ? "An older EXVS2 hook is installed. Close this cab, then press Install the hook to update it." : "An older EXVS2 hook is installed. Press Install the hook to update it.", run);
        return new(name, "other", run
            ? "A different XINPUT9_1_0.dll is here, so online play is blocked. Close this cab, then press Install the hook (the old file is backed up first)."
            : "A different XINPUT9_1_0.dll is here, so online play is blocked. Press Install the hook (the old file is backed up first).", run);
    }

    /// <summary>The page's one-line summary.</summary>
    public static string Summarize(bool shipped, IReadOnlyList<FolderHook> folders)
    {
        if (!shipped) return "This Client has no hook to install. Online play needs it: reinstall the Client.";
        if (folders.Count == 0) return "Add your game folder first (step 1).";
        var notReady = folders.Count(f => f.State is not ("ready" or "test"));
        return notReady == 0
            ? (folders.Count == 1 ? "The hook is installed. You're ready for online play." : $"The hook is installed in all {folders.Count} cabs. You're ready for online play.")
            : notReady == folders.Count && folders.Count == 1 ? "The hook isn't installed yet. Press Install the hook." : $"{notReady} of {folders.Count} cabs still need the hook. Press Install the hook.";
    }

    public static View Read(ClientRuntime rt)
    {
        var shipped = rt.Hooks.HasShipped;
        var shippedSha = shipped ? HookTrust.HashOf(rt.Hooks.ShippedDll) : null;
        var trust = rt.Parity.Cabs.Hooks;
        var list = new List<FolderHook>();
        foreach (var e in rt.Games.List())
        {
            var (exists, sha, official, test, ours) = Facts(trust, e.Path);
            string? running = null;
            try { running = exists ? new CabRunningCheck().RunningIn(e.Path) : null; } catch { }
            list.Add(Classify(e.Name, exists, sha, shippedSha, official, test, running, ours));
        }
        var ready = shipped && list.Count > 0 && list.All(f => f.State is "ready" or "test");
        return new View(shipped, ready, Summarize(shipped, list), list);
    }

    /// <summary>The same state <see cref="Read"/> shows for one folder (ready, test, old, other, missing, gone). The running-game wording is not part of the state.</summary>
    public static string StateOf(ClientRuntime rt, string folder)
    {
        var shippedSha = rt.Hooks.HasShipped ? HookTrust.HashOf(rt.Hooks.ShippedDll) : null;
        var (exists, sha, official, test, ours) = Facts(rt.Parity.Cabs.Hooks, folder);
        return Classify("", exists, sha, shippedSha, official, test, null, ours).State;
    }

    static (bool Exists, string? Sha, bool Official, bool Test, bool Ours) Facts(HookTrust? trust, string folder)
    {
        var exists = Directory.Exists(folder);
        var dll = Path.Combine(folder, ExeFingerprints.HookDllName);
        string? sha = null;
        try { if (exists && File.Exists(dll)) sha = HookTrust.HashOf(dll); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var official = sha is not null && (trust?.Official(sha) ?? ExeFingerprints.KnownHookDllSha256.Contains(sha, StringComparer.OrdinalIgnoreCase));
        var test = sha is not null && trust?.DevOverride(sha) == true;
        var ours = false;
        if (sha is not null && !official && !test)
            try { ours = ExeFingerprints.LooksLikeExvs2Hook(File.ReadAllBytes(dll)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return (exists, sha, official, test, ours);
    }

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        var sec = rt.Security;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }

        app.MapGet("/api/op/setup/hook", (HttpContext h) => { Op(h); return Results.Json(Read(rt), Json); });
        // Install (or update) the hook in every listed folder whose game is closed, with the saved patch choice.
        app.MapPost("/api/op/setup/hook/install", (HttpContext h) =>
        {
            Op(h); Write(h);
            if (!rt.Hooks.HasShipped) throw new ApiException(409, "no_hook", "This Client has no hook to install. Reinstall the Client.");
            var games = rt.Games.List();
            if (games.Count == 0) throw new ApiException(400, "no_folder", "Add your game folder first (step 1).");
            var choice = rt.Settings.HookPatches ?? new HookPatchChoice();
            IReadOnlyDictionary<string, bool>? switches = !choice.Install
                ? HookDllSettings.Known.ToDictionary(k => k.Key, _ => false)
                : choice.Any ? choice.Switches() : null;
            var results = new List<object>();
            foreach (var e in games)
            {
                if (!Directory.Exists(e.Path)) { results.Add(new { name = e.Name, state = "gone", message = "This folder isn't there any more." }); continue; }
                var r = rt.Hooks.AutoInstall(e.Path, switches, rt.Parity.Cabs.Hooks);
                (r.State is "skipped" or "error" ? (Action<string, string>)rt.Log.Warn : rt.Log.Info)("patches", $"{e.Name}: {r.Message}");
                results.Add(new { name = e.Name, state = r.State, message = r.Message });
            }
            var view = Read(rt);
            return Results.Json(new { ok = view.Ready, message = view.Summary, results, view }, Json);
        });
    }
}
