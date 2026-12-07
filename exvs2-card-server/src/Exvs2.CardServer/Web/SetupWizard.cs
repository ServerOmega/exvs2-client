using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>[2026-11-21] Setup as a step-by-step wizard: one page per step. [2026-12-03] Six steps instead of fifteen.
/// [2026-12-04] Hook install is step 2, right after the game folder, so a new player installs it before joining a
/// server: game folder, hook, card, matchmaking server, cab settings, and controls last. Everything else (server name,
/// LM modes, backups, card server port, operator password, player region) keeps its automatic default and lives in Settings only.
/// The order and ids live here so the page, the /setup/{n} address and the saved progress all agree. Progress is only
/// which step the operator is on and which steps were saved or skipped (data/client.json); never a field value or a
/// secret. Each step's own buttons still write the real setting at once.</summary>
public static class SetupWizard
{
    public sealed record Step(string Id, string Title, bool Optional);

    /// <summary>The steps in order. "controller" is last and is where Finish marks setup complete. Every earlier step can be skipped.</summary>
    public static readonly IReadOnlyList<Step> Steps = new Step[]
    {
        new("folder", "Game folder", true),
        new("hook", "Install the hook", true),
        new("card", "Card", true),
        new("match", "Matchmaking server", true),
        new("cabsettings", "Cab settings", true),
        new("controller", "Controls", false),
    };

    /// <summary>0 or missing on saved progress: hook was the last step. 2: hook is step 2, after the game folder.</summary>
    public const int CurrentScheme = 2;

    /// <summary>[2026-11-21] Step 6 (Game patches): the plain name and one-line description Setup shows for each hook DLL
    /// patch. Keys are exactly <see cref="Exvs2.CardServer.Local.GameFiles.HookDllSettings.Known"/>; nothing here patches
    /// anything, it only explains. A key the DLL gains later still shows, with the DLL's own label and note.</summary>
    public static readonly IReadOnlyDictionary<string, (string Name, string Plain)> HookPlain = new Dictionary<string, (string, string)>
    {
        ["PairKeepSearching"] = ("Pair partner: keep searching", "When you queue as a pair and the search ends with no match, the leader keeps searching instead of getting the PARTNER prompt."),
        ["FreePlayNoEnd"] = ("Free play: no game over screen", "Winning or losing never ends a free play session, so you don't get the game over screen."),
        ["DynamicInputDelay"] = ("Improved delay netcode", "Input delay can rise from 4 up to 8 frames when the connection stalls, so a match keeps going smoothly. It is the same for every player, so it is always on."),
    };

    public sealed record PatchInfo(string Key, string Name, string Description, string Kind, bool DefaultOn, string Needs, string Setting);
    public sealed record ExePatchInfo(string Id, string Name, string Description, string Target, string Needs);
    public sealed record RelatedSetting(string Name, string Description, int Min, int Max, string Where);

    /// <summary>Hook DLL patches, in the DLL's order, with Setup's wording. All default on (a missing ini key means on).</summary>
    public static IReadOnlyList<PatchInfo> HookPatches() =>
        Exvs2.CardServer.Local.GameFiles.HookDllSettings.Known.Select(k =>
        {
            var plain = HookPlain.TryGetValue(k.Key, out var p) ? p : (k.Label, k.Note);
            return new PatchInfo(k.Key, plain.Item1, plain.Item2, "hook", true,
                "Copied only into a cab folder whose game is closed; takes effect the next time that cab starts.",
                char.ToLowerInvariant(k.Key[0]) + k.Key[1..]);
        }).ToList();

    public const string ExeNeeds = "Applied per folder on Exe patches, with that cab and the LM closed. The original exe is backed up automatically first, and Undo puts it back.";

    /// <summary>Fixed input latency is a dev menu value, not a patch; Setup points to it so it isn't confused with the Improved delay netcode patch.</summary>
    public static RelatedSetting KeyDelay()
    {
        var d = Exvs2.CardServer.Local.GameFiles.DevMenuSupport.EditableOptions.First(x => x.Key == Exvs2.CardServer.Local.GameFiles.DevMenuSupport.KeyDelayKey);
        return new RelatedSetting(d.Setting, "A fixed input delay the game always uses (not a patch). Set it per cab on Game folders or in Setup > Cab settings (Dev menu).", d.Min, d.Max, "Game folders or Setup > Cab settings > Dev menu");
    }

    public static int IndexOf(string? id) { for (var i = 0; i < Steps.Count; i++) if (string.Equals(Steps[i].Id, id, StringComparison.Ordinal)) return i; return -1; }

    /// <summary>[2026-12-03] Step ids from older Clients (the 15-step wizard and the removed "tag" step), mapped to the
    /// current step that took their place. A step whose settings moved to Settings maps to the step a mid-setup operator
    /// should land on next. Addresses such as /setup/quick or /setup/review keep working.</summary>
    public static readonly IReadOnlyDictionary<string, string> Retired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["quick"] = "folder", ["games"] = "folder",
        ["name"] = "card", ["import"] = "card", ["pictures"] = "card",
        ["tag"] = "cabsettings", ["lm"] = "cabsettings", ["patches"] = "cabsettings", ["backups"] = "cabsettings",
        ["port"] = "controller", ["region"] = "controller", ["password"] = "controller", ["review"] = "controller",
    };

    /// <summary>[2026-12-03] Which old steps count toward a current step being saved or skipped. Old steps whose settings
    /// moved to Settings only (name, LM, patches, backups, port, region, password, review, tag) are dropped, never
    /// applied to another step.</summary>
    public static readonly IReadOnlyDictionary<string, string> RetiredProgress = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["quick"] = "folder", ["games"] = "folder", ["import"] = "card", ["pictures"] = "card",
    };

    /// <summary>Step ids in the order used before "tag" was removed. Only <see cref="Migrate"/> uses this, to read a
    /// 1-based index left in an older client.json; new addresses and progress updates use the current numbering.</summary>
    public static readonly IReadOnlyList<string> LegacyIds = new[]
    {
        "name", "import", "pictures", "match", "tag", "lm", "patches", "games", "cabsettings", "controller", "port", "region", "password", "review",
    };

    /// <summary>"/setup/3", "/setup/match" or "?step=3": the 1-based number (current order) or the id, including a
    /// retired id such as "quick" or "review". Null when it isn't a step.</summary>
    public static string? Resolve(string? step)
    {
        step = (step ?? "").Trim().ToLowerInvariant();
        if (step.Length == 0) return null;
        if (int.TryParse(step, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n))
            return n >= 1 && n <= Steps.Count ? Steps[n - 1].Id : null;
        if (IndexOf(step) >= 0) return step;
        return Retired.TryGetValue(step, out var next) ? next : null;
    }

    /// <summary>A current step id or current 1-based number only. Retired ids are not mapped (a removed step can't be checked).</summary>
    public static string? ResolveCurrent(string? step)
    {
        step = (step ?? "").Trim().ToLowerInvariant();
        if (step.Length == 0) return null;
        if (int.TryParse(step, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n))
            return n >= 1 && n <= Steps.Count ? Steps[n - 1].Id : null;
        return IndexOf(step) >= 0 ? step : null;
    }

    /// <summary>A current id, or the current step an old saved/skipped id counts toward; null to drop it.</summary>
    static string? ProgressId(string raw)
    {
        if (IndexOf(raw) >= 0) return raw;
        return RetiredProgress.TryGetValue(raw, out var id) ? id : null;
    }

    /// <summary>Maps saved progress from an older Client onto the current steps: a retired current-step id (or a legacy
    /// 1-based index) becomes the step that replaced it; old saved/skipped ids count toward the step that took them over
    /// (Quick start or Game folders → Game folder; Import cards or Pictures → Card), the rest are dropped. A step counts as
    /// saved when any old step behind it was saved. When the mapped position is past a step that was neither saved nor
    /// skipped, setup resumes on that earlier step so nothing is passed over. Unknown ids are cleared. Idempotent.</summary>
    public static SetupProgress Migrate(SetupProgress? p)
    {
        if (p is null) return new SetupProgress();
        static string Norm(string? raw) => (raw ?? "").Trim().ToLowerInvariant();
        static string? Legacy(string s) =>
            int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= LegacyIds.Count ? LegacyIds[n - 1] : null;
        var migrated = false;
        string MapPosition(string? raw)
        {
            var s = Norm(raw);
            if (s.Length == 0) return "";
            if (IndexOf(s) >= 0) return s;
            migrated = true;
            if (Retired.TryGetValue(s, out var next)) return next;
            return Legacy(s) is { } id && Retired.TryGetValue(id, out var nx) ? nx : (Legacy(s) is { } id2 && IndexOf(id2) >= 0 ? id2 : "");
        }
        List<string> MapList(IEnumerable<string>? list)
        {
            var outp = new List<string>();
            foreach (var raw in list ?? Array.Empty<string>())
            {
                var s = Norm(raw);
                if (s.Length == 0) continue;
                if (IndexOf(s) < 0) migrated = true;
                var id = ProgressId(s) ?? (Legacy(s) is { } l ? ProgressId(l) : null);
                if (id is not null && !outp.Contains(id)) outp.Add(id);
            }
            return outp.OrderBy(IndexOf).ToList();
        }
        var done = MapList(p.Done);
        var skipped = MapList(p.Skipped).Where(x => !done.Contains(x)).ToList();
        var step = MapPosition(p.Step);
        // Older Clients (scheme < 2, or retired ids): never jump past a step the operator hasn't seen in its new form.
        // This also catches mid-setup progress from when hook was last: if hook was never saved or skipped, resume there.
        if ((migrated || p.Scheme < CurrentScheme) && step.Length > 0)
        {
            var at = IndexOf(step);
            for (var i = 0; i < at; i++)
                if (!done.Contains(Steps[i].Id) && !skipped.Contains(Steps[i].Id)) { step = Steps[i].Id; break; }
        }
        return new SetupProgress { Step = step, Done = done, Skipped = skipped, Updated = p.Updated, Scheme = CurrentScheme };
    }

    /// <summary>Checks and cleans a progress update: known step ids only, no duplicates, a step can't be both saved and
    /// skipped (the later answer wins: saved beats skipped when both are sent). The last step ("controller") can be saved but never
    /// skipped. Ids from an older page count toward the step that replaced them, or are dropped.</summary>
    public static SetupProgress Clean(SetupProgressEdit e, SetupProgress? old = null)
    {
        old = Migrate(old);
        var step = e.Step is null ? old.Step ?? "" : Resolve(e.Step) ?? throw new ApiException(400, "setup_step", $"There's no setup step called \"{e.Step}\".");
        List<string> Ids(List<string>? list, List<string>? keep, string what)
        {
            if (list is null) return keep is null ? new() : new(keep);
            var outp = new List<string>();
            foreach (var raw in list)
            {
                var key = (raw ?? "").Trim().ToLowerInvariant();
                string? id;
                if (Retired.ContainsKey(key)) { id = ProgressId(key); if (id is null) continue; }   // older page: map or drop, never mark the next step
                else id = ResolveCurrent(raw) ?? throw new ApiException(400, "setup_step", $"There's no setup step called \"{raw}\".");
                if (id == Steps[^1].Id && what == "skipped") throw new ApiException(400, "setup_step", $"The last step ({Steps[^1].Title}) can't be skipped. Press Finish setup, or Skip setup for now.");
                if (!outp.Contains(id)) outp.Add(id);
            }
            return outp.OrderBy(IndexOf).ToList();
        }
        var done = Ids(e.Done, old.Done, "saved");
        var skipped = Ids(e.Skipped, old.Skipped, "skipped").Where(x => !done.Contains(x)).ToList();
        return new SetupProgress { Step = step, Done = done, Skipped = skipped, Updated = DateTimeOffset.UtcNow, Scheme = CurrentScheme };
    }

    /// <summary>Server-side check for a step's fields before the page saves it (the wizard's Next). Returns field id →
    /// friendly message; empty means the step can be saved. Secrets are only checked for being present, never echoed.</summary>
    public static Dictionary<string, string> Validate(string step, IReadOnlyDictionary<string, string?> f, bool tagSecretSet, bool relayTokenSet, int folderCount)
    {
        string V(string k) => (f.TryGetValue(k, out var v) ? v : null)?.Trim() ?? "";
        var err = new Dictionary<string, string>(StringComparer.Ordinal);
        switch (ResolveCurrent(step) ?? throw new ApiException(400, "setup_step", $"There's no setup step called \"{step}\"."))
        {
            case "folder":
                // [2026-12-03] Adding a folder sets up the cab and the stand-in LM at once; Next only needs one listed.
                if (folderCount == 0) err["qs-folders"] = "Pick your game folder first, or press Skip.";
                break;
            case "card":
            {
                // Pictures from the old card server are optional: only a typed path is checked.
                var path = V("s-picpath").Length > 0 ? V("s-picpath") : V("picpath");
                if (path.Length > 0)
                {
                    var msg = CardImageImport.Validate(path, out _);
                    if (msg is not null) err[V("s-picpath").Length > 0 ? "s-picpath" : "picpath"] = msg;
                }
                if (V("s-cardname").Length > 0 && !Exvs2.CardServer.Core.Cards.PlayerNames.TryClean(V("s-cardname"), out _, out var nameProblem)) err["s-cardname"] = nameProblem!;
                break;
            }
            case "match":
            {
                var addr = V("s-match");
                var portText = V("s-matchport");
                if (portText.Length > 0 && (!int.TryParse(portText, out var p) || p is < 1 or > 65535)) err["s-matchport"] = "The port is a number from 1 to 65535 (usually 28090).";
                if (addr.Length > 0 && ClientRuntime.NormalizeMatchUrl(addr) is null) err["s-match"] = "That doesn't look like a server address. Type a host name or IP (like 203.0.113.10), or an http(s):// address.";
                if (V("s-label").Length > 40) err["s-label"] = "Keep the server name to 40 characters or fewer.";
                var master = V("s-master");
                foreach (var m in master.Split(new[] { ' ', ',', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                    if (!Uri.TryCreate(m.Contains("://", StringComparison.Ordinal) ? m : "https://" + m, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
                    { err["s-master"] = $"\"{m}\" isn't a master server address. Use something like https://master.example.com."; break; }
                // [2026-11-27 plan §9.8] public plain HTTP in Setup needs an explicit tick; HTTPS is offered when the usual 28443 port applies
                var confirmed = string.Equals(V("s-plainhttp"), "true", StringComparison.OrdinalIgnoreCase);
                if (!confirmed)
                {
                    var matchUrl = err.ContainsKey("s-match") || err.ContainsKey("s-matchport") ? null : ClientRuntime.CombinedMatchUrl(addr, portText);
                    var matchRisk = ClientRuntime.PlainHttpRisk(matchUrl);
                    string? masterRisk = null;
                    if (!err.ContainsKey("s-master"))
                    {
                        foreach (var m in master.Split(new[] { ' ', ',', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var raw = m.Contains("://", StringComparison.Ordinal) ? m : "https://" + m;
                            if (ClientRuntime.PlainHttpRisk(raw) is { } risk) { masterRisk = risk; break; }
                        }
                    }
                    if (matchRisk is not null || masterRisk is not null)
                        err["s-plainhttp"] = "This is a plain HTTP address on the internet. Tick the box to use it anyway, or switch to HTTPS if the server offers it.";
                }
                break;
            }
            case "hook":
                if (V("hookmode").Length > 0 && V("hookmode") is not ("all" or "pick" or "none")) err["hookmode"] = "Pick All patches on, Pick patches or No patches.";
                break;
        }
        return err;
    }
}

/// <summary>Where the operator is in Setup. Step ids from <see cref="SetupWizard.Steps"/>; no field values, no secrets.</summary>
public sealed class SetupProgress
{
    public string Step { get; set; } = "";
    public List<string> Done { get; set; } = new();
    public List<string> Skipped { get; set; } = new();
    public DateTimeOffset? Updated { get; set; }
    /// <summary>0 or missing: hook was last. <see cref="SetupWizard.CurrentScheme"/> (2): hook is step 2.</summary>
    public int Scheme { get; set; }
}

public sealed class SetupProgressEdit
{
    public string? Step { get; set; }
    public List<string>? Done { get; set; }
    public List<string>? Skipped { get; set; }
    /// <summary>True starts over: no step saved or skipped, back on step 1.</summary>
    public bool? Reset { get; set; }
}

public sealed class SetupCheckBody
{
    public string? Step { get; set; }
    public Dictionary<string, string?>? Fields { get; set; }
}
