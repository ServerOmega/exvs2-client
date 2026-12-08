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
        // [2026-12-06] Also hide the card from the vault-backed sign-in rows (and current cab rows). Your cards stays as it is.
        app.MapPost("/api/card/forget", async (HttpContext h) =>
        {
            Write(h);
            if (!WebSecurity.Loopback(h)) throw new ApiException(403, "local_only", "Saved sign-ins can only be changed on this PC.");
            ForgetBody b;
            try { b = await JsonSerializer.DeserializeAsync<ForgetBody>(h.Request.Body, Json, h.RequestAborted) ?? new(); }
            catch (JsonException) { throw new ApiException(400, "body", "Couldn't read the request."); }
            return Results.Json(new { ok = true, forgotten = ForgetSignIn(rt, ctx, b) }, Json);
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
        var dates = VaultDates(rt, ctx);
        var folders = rt.Games.List();
        var cabs = new List<object>();
        var cabNames = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var f in folders)
        {
            try
            {
                // The card this cab actually uses (the Client card when that's on; otherwise card.ini)
                var ident = CabIdentity(rt, f);
                if (ident is not { Valid: true }) continue;
                if (rt.Games.Vault.Find(ident) is { HiddenFromSignIn: true }) continue;
                dates.TryGetValue(ident.Masked, out var cabDates);
                var label = rt.Games.Vault.Find(ident)?.Label;
                var cabName = PreferredName(NameOf(ctx, ident.AccessCode), label);
                cabNames.TryAdd(ident.Masked, cabName);
                cabs.Add(new
                {
                    source = "cab",
                    folderId = f.Id,
                    folderName = f.Name,
                    name = cabName,
                    masked = ident.Masked,
                    created = cabDates?.Created,
                    lastUsed = cabDates?.LastUsed,
                    server = ServerOf(rt, f.Id),
                    cabLabel = CabLabel(f.Name, ServerOf(rt, f.Id), ServerWords(rt)),
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or GameFolderException) { }
        }

        var saved = new List<object>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // [2026-12-07] a saved card that a cab already uses carries that cab row's name, so the page (which merges rows by
        // card and name) shows it once; the saved row stays for its own actions
        string? SameAsCab(string masked, string? name) => cabNames.TryGetValue(masked, out var n) ? n : name;
        try
        {
            var swap = new CardSwapper(rt.Config.DataDir, () => folders, new CabRunningCheck(), store: rt.Games.CabCards);
            foreach (var s in swap.List())
            {
                string? profile = null;
                try
                {
                    foreach (var raw in swap.Load())
                    {
                        if (raw.Id != s.Id) continue;
                        profile = NameOf(ctx, raw.AccessCode);
                        break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                dates.TryGetValue(s.Masked, out var savedDates);
                seen.Add(s.Masked);
                saved.Add(new { source = "saved", label = s.Label, name = SameAsCab(s.Masked, PreferredName(profile, s.Label)), masked = s.Masked, inCab = s.InCab, fromRemovedCab = CardSwapper.IsFromRemovedCab(s.Label, s.InCab, folders), created = savedDates?.Created, lastUsed = savedDates?.LastUsed });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }

        try
        {
            foreach (var v in rt.Games.Vault.List())
            {
                if (v.HiddenFromSignIn) continue;
                if (!seen.Add(v.Masked)) continue;
                dates.TryGetValue(v.Masked, out var vd);
                string? profile = null;
                try { if (!string.IsNullOrEmpty(v.Uid)) profile = ctx.Cards.FindByUid(v.Uid)?.Name; } catch (Exception) { }
                var label = CardVault.DisplayLabel(v.Label, PreferredName(profile, null), v.Sources);
                saved.Add(new { source = "saved", label, name = SameAsCab(v.Masked, PreferredName(profile, label)), masked = v.Masked, inCab = (string?)null, fromRemovedCab = false, created = vd?.Created, lastUsed = vd?.LastUsed });
            }
        }
        catch (Exception) { }

        return new { cabs, saved, folders = folders.Select(f => new { id = f.Id, name = f.Name }).ToList() };
    }

    /// <summary>The default in-game name "PILOT" is not a name the player chose; the list should use the card's label instead.</summary>
    public static string? PreferredName(string? profile, string? label) =>
        !CardVault.IsPlaceholderName(profile) ? profile!.Trim() : (string.IsNullOrWhiteSpace(label) ? (string.IsNullOrWhiteSpace(profile) ? null : profile.Trim()) : label.Trim());

    sealed record VaultDate(DateTimeOffset? Created, DateTimeOffset? LastUsed);
    static Dictionary<string, VaultDate> VaultDates(ClientRuntime rt, ServerContext ctx)
    {
        var d = new Dictionary<string, VaultDate>(StringComparer.Ordinal);
        try
        {
            foreach (var v in rt.Games.Vault.List(includeArchived: true))
            {
                DateTimeOffset? profileCreated = null;
                try { if (!string.IsNullOrEmpty(v.Uid)) profileCreated = ctx.Cards.FindByUid(v.Uid)?.CreatedAt; }
                catch (Exception) { }
                d[v.Masked] = new(CardVault.CreatedOf(v.Created, v.Sources, profileCreated, v.FirstSeen), v.LastUsed);
            }
        }
        catch (Exception) { }
        return d;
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

    static CardIdentity? CabIdentity(ClientRuntime rt, GameFolderEntry f)
    {
        CardIdentity? ident = null;
        if (rt.Games.CabCards.Get(f.Id) is { UseClientCard: true }) ident = rt.Games.CabCards.Identity(f.Id);
        if (ident is not { Valid: true }) ident = CardIdentity.ReadFolder(f.Path);
        return ident is { Valid: true } ? ident : null;
    }

    static bool SignInLabelMatch(CardVault.Entry e, string? want, ServerContext ctx)
    {
        if (string.IsNullOrWhiteSpace(want)) return true;
        var label = want.Trim();
        if (string.Equals(e.Label, label, StringComparison.Ordinal)) return true;
        string? profile = null;
        try { if (!string.IsNullOrEmpty(e.Uid)) profile = ctx.Cards.FindByUid(e.Uid)?.Name; } catch (Exception) { }
        var shown = CardVault.DisplayLabel(e.Label, PreferredName(profile, null), e.Sources);
        return string.Equals(shown, label, StringComparison.Ordinal)
            || string.Equals(PreferredName(profile, e.Label), label, StringComparison.Ordinal);
    }

    /// <summary>
    /// Drops a remembered sign-in from the saved list and hides it on My card. Never deletes card-server data,
    /// vault history, or cab files. A later successful sign-in shows the card on this list again.
    /// </summary>
    static int ForgetSignIn(ClientRuntime rt, ServerContext ctx, ForgetBody b)
    {
        var folders = rt.Games.List();
        var swap = new CardSwapper(rt.Config.DataDir, () => folders, new CabRunningCheck(), store: rt.Games.CabCards);
        if (b.RemovedCabs)
        {
            var n = swap.RemoveFromRemovedCabs();
            n += rt.Games.Vault.HideFromSignInWhere(e => FromRemovedCab(rt, e, folders));
            return n;
        }
        var dropped = swap.RemoveFromSignInList(b.Masked, b.Label);
        // Keep a vault row so a current cab card stays hidden on this list after Forget (cab files are left as they are).
        if (!string.IsNullOrWhiteSpace(b.Masked))
        {
            foreach (var f in folders)
            {
                try
                {
                    var ident = CabIdentity(rt, f);
                    if (ident is not { Valid: true }) continue;
                    if (!string.Equals(ident.Masked, b.Masked.Trim(), StringComparison.Ordinal)) continue;
                    rt.Games.Vault.Remember(ident, CardVault.Sources.Assigned, cab: f.Name);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or GameFolderException) { }
            }
        }
        return dropped + rt.Games.Vault.HideFromSignIn(b.Masked, e => SignInLabelMatch(e, b.Label, ctx));
    }

    static bool FromRemovedCab(ClientRuntime rt, CardVault.Entry e, IReadOnlyList<GameFolderEntry> folders)
    {
        if (e.Archived) return false;
        try
        {
            if (rt.Games.Vault.Identity(e.Id) is { Valid: true } ident)
            {
                foreach (var f in folders)
                {
                    var cab = CabIdentity(rt, f);
                    if (cab is { Valid: true } && cab.SameCard(ident)) return false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or GameFolderException) { }
        if (CardSwapper.IsFromRemovedCab(e.Label, e.LastCab, folders)) return true;
        if (string.IsNullOrWhiteSpace(e.LastCab)) return false;
        return !folders.Any(f =>
            string.Equals(f.Name, e.LastCab, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f.Id, e.LastCab, StringComparison.OrdinalIgnoreCase));
    }
}
