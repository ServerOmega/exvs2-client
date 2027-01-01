using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-05] "Your cards" (card history, restore, backup file) and the hook card handoff.
/// Pages only ever get a label, dates, the cab name and the masked tail. The access code and chip id leave this process
/// only in a backup file the operator asked for, or to the hook of a cab this Client started (one-time token, loopback only).
/// </summary>
public static class ClientCardVault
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
        catch (CardBackupFile.BackupException ex) { throw new ApiException(ex.NeedsPassword ? 401 : 400, ex.NeedsPassword ? "backup_password" : "backup", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new ApiException(409, "io", "A file step failed: " + ex.Message); }
    }

    public sealed class VaultBody { public string? Id { get; set; } public string? Folder { get; set; } public string? Label { get; set; } public string? Name { get; set; } public bool Archived { get; set; } public bool On { get; set; } }
    public sealed class ExportBody { public string? Password { get; set; } public bool? IncludeStats { get; set; } }
    public sealed class ImportBody { public string? Data { get; set; } public string? Password { get; set; } }

    /// <summary>Card handoff tokens for cabs this Client starts (one per runtime).</summary>
    public static CardHandoff Handoff { get; } = new();
    /// <summary>What each cab's hook was last given (masked or "none"), so the log only notes changes.</summary>
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Handed = new();

    /// <summary>The env value for a cab, or null when it should keep its card.ini (no Client card, folder card chosen, or
    /// the cab's card server setting points somewhere other than this Client).</summary>
    public static string? HandoffFor(ClientRuntime rt, GameFolderEntry g, int port)
    {
        // [2026-12-05] live card changes: a cab whose hook card is on gets a handoff even while it has no Client card picked,
        // so choosing one later reaches it at its next card read (until then the hook gets "none" and card.ini is used)
        if (!rt.Games.HookCard.On(g.Id)) return null;
        string? server;
        try { server = rt.Games.State(g.Id).Server; } catch (Exception) { return null; }
        // [2026-12-05] any game port this Client listens on (the main one or a cab's own extra port), on this PC
        if (!CabGamePorts.IsThisPc(server) || !CabGamePorts.IsOurs(rt, server)) return null;
        return Handoff.Issue(g.Id, port);
    }

    /// <summary>True when the card server has a profile for this card (by derived uid; throws when the database can't be read).</summary>
    public static bool HasProfile(ServerContext ctx, CardIdentity c) =>
        ctx.Cards.FindByUid(Exvs2.CardServer.Core.Security.CardKeys.Derive(c.AccessCode, c.ChipId).Uid) is not null;

    static string? ProfileName(ServerContext ctx, string uid)
    {
        try { return string.IsNullOrEmpty(uid) ? null : ctx.Cards.FindByUid(uid) is { } r ? (string.IsNullOrWhiteSpace(r.Name) ? "(no name)" : r.Name) : ""; }
        catch (Exception) { return null; }
    }

    static DateTimeOffset? ProfileCreated(ServerContext ctx, string uid)
    {
        try { return string.IsNullOrEmpty(uid) ? null : ctx.Cards.FindByUid(uid)?.CreatedAt; }
        catch (Exception) { return null; }
    }

    static int Port(ClientRuntime rt) => Uri.TryCreate(rt.WebUrl, UriKind.Absolute, out var u) ? u.Port : 0;

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        var running = new CabRunningCheck();
        var svc = new CardVaultService(rt.Games.Vault, rt.Games.CabCards, () => rt.Games.List(), running,
            c => { try { var k = Exvs2.CardServer.Core.Security.CardKeys.Derive(c.AccessCode, c.ChipId); return ctx.Cards.FindByUid(k.Uid) is { } r ? ctx.Cards.EndSessions(r.CardId) : 0; } catch (Exception) { return 0; } });

        // card handoff for cabs this Client starts
        try
        {
            rt.Parity.Cabs.CardHandoffFor = g => { var p = Port(rt); return p > 0 ? HandoffFor(rt, g, p) : null; };
            rt.Parity.Cabs.HandoffUnused = v => Handoff.Revoke(v);
        }
        catch (Exception ex) { rt.Log.Warn("cards", "Card handoff is off: " + ex.GetType().Name); }

        try
        {
            var n = rt.Games.KeepCardHistory();
            if (n > 0) rt.Log.Info("cards", $"Kept {n} card(s) in Your cards.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException)
        { rt.Log.Warn("cards", "Couldn't update Your cards: " + ex.GetType().Name); }

        // [2026-12-05] once per cab: a never-played Client card must not hide the folder card that holds the profile
        try
        {
            foreach (var n in FolderCardAdopt.Run(Path.Combine(rt.Config.DataDir, "card-vault"), rt.Games.List(), rt.Games.CabCards, c => HasProfile(ctx, c)))
                rt.Log.Info("cards", n.Message);
        }
        catch (Exception ex) { rt.Log.Warn("cards", "Couldn't check the cab cards against their profiles: " + ex.GetType().Name); }

        app.MapGet("/cardvault.js", () => ClientWeb.Static(ClientWeb.Asset("cardvault.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/cardreveal.js", () => ClientWeb.Static(ClientWeb.Asset("cardreveal.js"), "text/javascript; charset=utf-8"));

        // The hook of a cab this Client started asks for its card here with a one-time token, at start and again at each card
        // read. Each answer carries the next one-time token ("next"), so a card changed in the Client while the cab runs is
        // used at its next card read. "none": the cab has no Client card now (its card.ini is used for that read). Loopback only.
        app.MapGet(CardHandoff.RoutePath, (HttpContext h, string? t) =>
        {
            h.Response.Headers["Cache-Control"] = "no-store";
            if (!WebSecurity.Loopback(h)) return Results.StatusCode(403);
            var folder = Handoff.Redeem(t);
            if (folder is null) { rt.Log.Warn("cards", "A cab asked for its card with a token that is unknown, used or expired."); return Results.StatusCode(404); }
            var e = rt.Games.CabCards.Get(folder);
            var card = e is { UseClientCard: true } && rt.Games.HookCard.On(folder) ? rt.Games.CabCards.Identity(folder) : null;
            var name = rt.Games.List().FirstOrDefault(f => f.Id == folder)?.Name ?? "a cab";
            var next = Handoff.IssueNext(folder);
            var auto = rt.Games.AutoTap.On(folder) ? "true" : "false";
            var said = card is null ? "none" : card.Masked;
            var before = Handed.TryGetValue(folder, out var b0) ? b0 : null;
            Handed[folder] = said;
            if (card is null)
            {
                if (before != said) rt.Log.Info("cards", $"{name} has no Client card now; it uses its card.ini until one is picked.");
                return Results.Text("{\"v\":1,\"none\":true,\"next\":\"" + next + "\",\"auto\":" + auto + "}", "application/json");
            }
            if (before != said) rt.Log.Info("cards", before is null ? $"{name} got its Client card ({card.Masked}) from the hook handoff." : $"{name} gets its new Client card ({card.Masked}) at this card read.");
            return Results.Text("{\"v\":1,\"access\":\"" + CardIdentity.Norm(card.AccessCode) + "\",\"chip\":\"" + CardIdentity.Norm(card.ChipId) + "\",\"next\":\"" + next + "\",\"auto\":" + auto + "}", "application/json");
        });

        object View(bool archived)
        {
            try { rt.SettleCardNames(); } catch (Exception) { }
            try { svc.Vault.FillMissingCreated(e => CardVault.CreatedOf(e, ProfileCreated(ctx, e.Uid))); } catch (Exception) { }
            return new
            {
            cards = svc.Vault.List(archived).Select(v => new
            {
                id = v.Id, label = CardVault.DisplayLabel(v.Label, ProfileName(ctx, v.Uid), v.Sources), storedLabel = v.Label, lastUsed = v.LastUsed, created = CardVault.CreatedOf(v.Created, v.Sources, ProfileCreated(ctx, v.Uid), v.FirstSeen), profile = ProfileName(ctx, v.Uid), firstSeen = v.FirstSeen, lastCab = v.LastCab, inCab = svc.InCab(v.Id),
                archived = v.Archived, clash = v.Clash, masked = v.Masked, from = v.Sources,
            }).ToList(),
            cabs = rt.Games.List().Select(f => new {
                id = f.Id, name = f.Name, running = running.RunningIn(f.Path) is not null,
                hookCard = rt.Games.HookCard.On(f.Id), autoTap = rt.Games.AutoTap.On(f.Id),
                masked = rt.Games.CabCards.Get(f.Id)?.Masked, canUndo = rt.Games.CabCards.CanUndo(f.Id),
                undoMasked = rt.Games.CabCards.Get(f.Id)?.PreviousMasked,
            }).ToList(),
            };
        }

        app.MapGet("/api/op/vault", (HttpContext h, bool? archived) => { Op(h); return Ok(G(() => View(archived == true))); });
        app.MapPost("/api/op/vault/restore", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<VaultBody>(h);
            return Ok(G(() =>
            {
                var f = rt.Games.List().FirstOrDefault(x => x.Id == b.Folder || x.Name == b.Folder) ?? throw new GameFolderException("Pick a cab.");
                if (running.RunningIn(f.Path) is null) CabSessions.EndForFolder(rt, f.Path);   // a running cab keeps its game; the next card read ends it
                var msg = svc.Restore(f.Id, b.Id ?? "");
                try { rt.SettleCardNames(force: true); } catch (Exception) { }
                try { if (svc.Vault.Identity(b.Id ?? "") is { } k && !HasProfile(ctx, k)) msg += " This card has no profile on this card server yet, so the game treats it as a new card."; } catch (Exception) { }
                rt.Log.Info("cards", msg);
                return new { message = msg, view = View(false) };
            }));
        });
        app.MapPost("/api/op/vault/hookcard", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<VaultBody>(h);
            return Ok(G(() =>
            {
                var cab = rt.Games.List().FirstOrDefault(f => f.Id == (b.Folder ?? "")) ?? throw new ApiException(404, "folder", "Pick a cab.");
                var msg = rt.Games.HookCard.Apply(cab, b.On, rt.Hooks);
                rt.Log.Info("cards", msg);
                return new { message = msg, view = View(false) };
            }));
        });
        app.MapPost("/api/op/vault/autotap", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<VaultBody>(h);
            return Ok(G(() =>
            {
                var cab = rt.Games.List().FirstOrDefault(f => f.Id == (b.Folder ?? "")) ?? throw new ApiException(404, "folder", "Pick a cab.");
                var msg = rt.Games.AutoTap.Apply(cab, b.On, rt.Hooks);
                rt.Log.Info("cards", msg);
                return new { message = msg, view = View(false) };
            }));
        });
        // [2026-12-07] One name per card: this changes the card's in-game name (the card server's player name) and the list name together.
        // A card the card server doesn't have yet only gets the list name, and is registered under it when the game first registers it.
        app.MapPost("/api/op/vault/rename", async (HttpContext h) => { Op(h); Write(h); var b = await Body<VaultBody>(h); return Ok(G(() =>
        {
            var id = b.Id ?? "";
            var name = ClientCardNames.Check(b.Name ?? b.Label);
            if (svc.Vault.Identity(id) is { } card)
            {
                ClientCardNames.Rename(ctx, card, name);
                new CardSwapper(rt.Config.DataDir, () => rt.Games.List(), running, store: rt.Games.CabCards).RenameCard(card, name);
            }
            svc.Vault.Rename(id, name);
            rt.Log.Info("cards", $"A card was renamed to '{name}'.");
            return View(false);
        })); });
        app.MapPost("/api/op/vault/archive", async (HttpContext h) => { Op(h); Write(h); var b = await Body<VaultBody>(h); return Ok(G(() => { svc.Vault.SetArchived(b.Id ?? "", b.Archived); return View(b.Archived); })); });

        app.MapPost("/api/op/vault/export", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<ExportBody>(h);
            var bytes = G(() =>
            {
                Func<IReadOnlyCollection<string>, string?>? stats = b.IncludeStats == false ? null : uids =>
                {
                    var set = uids.ToHashSet(StringComparer.Ordinal);
                    using var w = new StringWriter();
                    var n = CardExchange.Export(ctx.Cards, "client-backup", w, includeUid: set.Contains);
                    return n > 0 ? w.ToString() : null;
                };
                var payload = svc.BackupPayload(stats, uid => ProfileCreated(ctx, uid));
                if (payload.Cards.Count == 0) throw new GameFolderException("There are no cards to back up yet.");
                return CardBackupFile.Write(payload, string.IsNullOrEmpty(b.Password) ? null : b.Password);
            });
            rt.Log.Info("cards", "Saved a card backup file" + (string.IsNullOrEmpty(b.Password) ? " (no password)." : " (password locked)."));
            var name = "exvs2-cards-" + DateTime.Now.ToString("yyyyMMdd-HHmm") + CardBackupFile.Extension;
            return Results.File(bytes, "application/octet-stream", name);
        });

        CardBackupFile.Payload ReadUpload(ImportBody b)
        {
            if (string.IsNullOrEmpty(b.Data)) throw new GameFolderException("Pick a backup file.");
            byte[] raw;
            try { raw = Convert.FromBase64String(b.Data); } catch (FormatException) { raw = Encoding.UTF8.GetBytes(b.Data); }
            return CardBackupFile.Read(raw, b.Password);
        }

        app.MapPost("/api/op/vault/import-preview", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<ImportBody>(h);
            return Ok(G(() =>
            {
                var p = ReadUpload(b);
                var plan = svc.Plan(p);
                CardExchange.ImportReport? stats = null;
                if (p.ServerData is { Length: > 0 } sd) stats = CardExchange.Import(ctx.Cards, new StringReader(sd), "backup", dryRun: true, onlyUids: VaultUids(rt, p));
                return new { total = plan.Total, add = plan.New, already = plan.AlreadyHere, clashes = plan.Clashes, clashLabels = plan.ClashLabels, hasStats = plan.HasStats, statsNew = stats?.Imported ?? 0, statsHere = stats?.SkippedExisting ?? 0 };
            }));
        });
        app.MapPost("/api/op/vault/import", async (HttpContext h) =>
        {
            Op(h); Write(h); var b = await Body<ImportBody>(h);
            return Ok(G(() =>
            {
                var p = ReadUpload(b);
                var plan = svc.Plan(p);
                var added = svc.Import(p);
                var statsAdded = 0;
                if (p.ServerData is { Length: > 0 } sd) statsAdded = CardExchange.Import(ctx.Cards, new StringReader(sd), "backup", dryRun: false, onlyUids: VaultUids(rt, p)).Imported;
                NoteImportedAccess(rt, ctx);
                var msg = added == 0 ? "All the cards in that backup are already in Your cards." : $"Added {added} card(s) to Your cards." + (plan.Clashes > 0 ? $" {plan.Clashes} card(s) were left out because they clash with a card you already have." : "");
                rt.Log.Info("cards", msg + (statsAdded > 0 ? $" Restored stats for {statsAdded} card(s)." : ""));
                return new { message = msg, added, statsAdded, view = View(false) };
            }));
        });
    }

    static HashSet<string> VaultUids(ClientRuntime rt, CardBackupFile.Payload p)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var mine = rt.Games.Vault.All();
        foreach (var m in mine) if (!string.IsNullOrEmpty(m.Entry.Uid)) set.Add(m.Entry.Uid);
        foreach (var c in p.Cards)
        {
            var id = c.Identity;
            if (!id.Valid) continue;
            var uid = CardVault.UidOf(id);
            if (mine.Any(m => m.Entry.Uid != uid && m.Card.SameCard(id))) continue;
            set.Add(uid);
        }
        return set;
    }

    static void NoteImportedAccess(ClientRuntime rt, ServerContext ctx)
    {
        try
        {
            foreach (var v in rt.Games.Vault.All())
            {
                var id = rt.Games.Vault.Identity(v.Entry.Id);
                if (id is not { Valid: true }) continue;
                if (ctx.Cards.FindByUid(CardVault.UidOf(id)) is { } rec)
                    ctx.Cards.NoteAccessCode(rec.CardId, id.AccessCode);
            }
            foreach (var f in rt.Games.List())
            {
                if (CardIdentity.ReadFolder(f.Path) is not { Valid: true } folder) continue;
                if (ctx.Cards.FindByUid(CardVault.UidOf(folder)) is { } rec)
                    ctx.Cards.NoteAccessCode(rec.CardId, folder.AccessCode);
            }
        }
        catch (Exception) { }
    }
}
