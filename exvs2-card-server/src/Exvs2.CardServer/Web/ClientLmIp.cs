using System.Text.Json;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-19] Item 34: the game folders' lmnfig.ini disagree on the LM IP (one folder on Ethernet, others on an N2N
/// VPN address, one not on this PC at all). Never pick silently: Status / Cabs show a banner listing each folder's LM
/// IP and offer to set them all to one chosen address on this PC, with the usual preview → apply (backups, Undo per
/// folder), refused while any cab runs. Afterwards the stand-in LM is re-applied so it binds the chosen address.
/// </summary>
public static class ClientLmIp
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static IResult Ok(object o) => Results.Json(o, Json);
    private static async Task<T> Body<T>(HttpContext h) where T : new()
    {
        try { return await JsonSerializer.DeserializeAsync<T>(h.Request.Body, Json, h.RequestAborted) ?? new T(); }
        catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
    }
    public sealed class UnifyBody { public string? Ip { get; set; } public List<string>? Previews { get; set; } }

    public sealed record LocalIp(string Ip, string Adapter, bool Virtual, bool CabNetwork, string? UsedBy = null, string? Warn = null);
    public sealed record FolderIp(string Name, string? LmIp, string? PcbIp, bool OnThisPc, string? Running);

    /// <summary>What the banner needs. Pure apart from reading the folders and adapters.</summary>
    public static object Read(ClientRuntime rt, IReadOnlyList<LmLanCandidate>? adapters = null)
    {
        adapters ??= SafeAdapters();
        var usable = adapters.Where(LmLanPick.Usable).ToList();
        // [2026-12-04] Only folders ticked for Play count for the disagree banner and the cab-network labels.
        var folders = new List<FolderIp>();
        foreach (var e in rt.Games.List().Where(e => e.LaunchWithPlay))
        {
            try { var s = rt.Games.State(e.Name); folders.Add(new(e.Name, s.LmIp, s.PcbIp, usable.Any(c => c.Address.ToString() == s.LmIp), s.Running)); }
            catch (GameFolderException) { }
        }
        var hints = rt.FolderLanHints();
        var play = hints.Where(f => f.Play).ToList();
        var cabs = play.Select(f => LmLanPick.ParseV4(f.PcbIp)).OfType<System.Net.IPAddress>().ToHashSet();
        // [2026-12-04] A cab's own address stays in the list, labelled "used by Cab 1", instead of being hidden.
        var locals = usable
            .Select(c => new LocalIp(c.Address.ToString(), c.Interface, LmLanPick.IsVirtual(c), cabs.Any(p => LmLanPick.OnSubnet(c.Address, p, c.PrefixLength is > 0 and <= 32 ? c.PrefixLength : 24)), LmLanPick.UsedByLabel(hints, c.Address.ToString()), LmLanPick.ClashWarning(rt.Settings.Lm.Mode, hints, c.Address.ToString())))
            .OrderByDescending(x => x.CabNetwork).ThenBy(x => x.Virtual).ToList();
        var lmIps = folders.Select(f => f.LmIp).Where(ip => LmLanPick.ParseV4(ip) is not null).Distinct().ToList();
        var pick = LmLanPick.Choose(rt.Settings.Lm.LanIp, adapters, hints);
        // suggestion: an lmnfig.ini address on the cabs' network, else the LM's own pick, else the first local cab-network address
        var suggested = lmIps.FirstOrDefault(ip => locals.Any(l => l.Ip == ip && l.CabNetwork)) ?? pick.Address?.ToString() ?? locals.FirstOrDefault()?.Ip;
        return new
        {
            disagree = lmIps.Count > 1, folders, locals, suggested, lmBound = rt.Lm.Status().LanIp,
            cabsRunning = folders.Where(f => f.Running is not null).Select(f => f.Name).ToList(),
        };
    }

    private static IReadOnlyList<LmLanCandidate> SafeAdapters()
    {
        try { return LmLanPick.EnumerateCached(); } catch { return Array.Empty<LmLanCandidate>(); }
    }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }

        app.MapGet("/api/op/lm/ips", (HttpContext h) => { Op(h); return Ok(Read(rt)); });

        // Preview setting every folder's lmnfig.ini [config] IpAddress (and SnowLauncher's LM_IpAddress) to one local address.
        app.MapPost("/api/op/lm/unify/preview", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<UnifyBody>(h);
            var ip = (GameOptions.IsIPv4(b.Ip) ? LmLanPick.ParseV4(b.Ip) : null) ?? throw new ApiException(400, "lm_ip", "That isn't a valid address, like 192.168.1.69.");
            if (!SafeAdapters().Where(LmLanPick.Usable).Any(c => c.Address.Equals(ip)))
                throw new ApiException(400, "lm_ip_not_here", $"{ip} isn't an address on this PC, so the stand-in LM can't use it.");
            var previews = new List<GameFolderPreview>();
            foreach (var e in rt.Games.List().Where(e => e.LaunchWithPlay))
            {
                try { previews.Add(rt.Games.Preview(e.Name, new GameFolderEdit { LmIp = ip.ToString() })); }
                catch (GameFolderException ex) { throw new ApiException(400, "game_folder", $"{e.Name}: {ex.Message}"); }
            }
            var running = previews.Where(p => p.Running is not null).Select(p => p.Name).ToList();
            return Ok(new { ip = ip.ToString(), previews = previews.Where(p => p.Rows.Count > 0 || p.Notes.Count > 0), running,
                message = running.Count > 0 ? "Close these cabs first: " + string.Join(", ", running) + "." : null });
        });

        app.MapPost("/api/op/lm/unify/apply", async (HttpContext h) =>
        {
            Op(h); Write(h);
            var b = await Body<UnifyBody>(h);
            if (b.Previews is not { Count: > 0 }) throw new ApiException(400, "nothing", "Nothing to save. Preview first.");
            if (rt.Games.List().Select(e => { try { return rt.Games.State(e.Name).Running; } catch (GameFolderException) { return null; } }).FirstOrDefault(r => r is not null) is { } why)
                throw new ApiException(409, "cab_running", "Close every cab first (" + why + "). Nothing was changed.");
            var results = b.Previews.Select(id => rt.Games.Apply(id)).ToList();
            var ok = results.All(r => r.Ok);
            rt.Log.Info("lm", ok ? $"Set every game folder's lmnfig.ini LM IP to {b.Ip} (backups made)." : "Setting the LM IP in every folder didn't fully work: " + string.Join("; ", results.Where(r => !r.Ok).Select(r => r.Message)));
            if (ok) _ = Task.Run(() => rt.Lm.ApplyAsync(rt.Settings.Lm));   // bind the new address
            return Ok(new { ok, results });
        });
    }
}
