using System.Net;
using System.Text.Json;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Net;

namespace Exvs2.CardServer.Web;

/// <summary>[2026-11-27] Status / Setup / Game folders hints for a copied cab IP, a second LM address, and a Linux firewall.</summary>
public static class ClientLanHint
{
    public const string AutoButton = "Set up the LM address";
    public const string CabRunningForAddress = "Close your cabs first. Adding the LM's address can briefly drop network connections, including the LM's, so it is only done when no cab is running.";

    /// <summary>Test seams: the process runner and address check the Linux address setup uses.</summary>
    public static ProcRunner Run { get; set; } = LmAddressSetup.RunProcess;
    public static Func<string, IPAddress, bool> HasAddress { get; set; } = LmAddressSetup.HostHasAddress;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <param name="cabRegistration">Test seam: what the card server says about a cab registering (null = ask the running card server).</param>
    public static object View(ClientRuntime rt, IReadOnlyList<LmLanCandidate>? adapters = null, LinuxFirewallHint? firewall = null, DateTimeOffset? now = null,
        (bool Known, DateTimeOffset? At)? cabRegistration = null)
    {
        adapters ??= SafeAdapters();
        var folders = new List<LmFolderLan>();
        foreach (var e in rt.Games.List())
        {
            try { var s = rt.Games.State(e.Name); folders.Add(new(s.PcbIp, s.LmIp, e.Name)); }
            catch (GameFolderException) { }
        }
        var lm = rt.Lm.Status();
        DateTimeOffset? since = null;
        try { if (rt.Parity.Cabs.LastStartedUtc() is { } t) since = DateTime.SpecifyKind(t, DateTimeKind.Utc); } catch { }
        var cabRunning = false;
        try { cabRunning = rt.Parity.Cabs.RunningCount() > 0; } catch { }
        // [2026-12-14] Ask the card server first: did this cab ever register with it during this launch?
        var (known, regAt) = cabRegistration ?? rt.CabRegistration();
        var state = LanSetupHint.Hello(lm.State == LmState.Running, lm.Cabs, cabRunning, since, now ?? DateTimeOffset.UtcNow, regAt, known);
        var linux = OperatingSystem.IsLinux();
        var hint = LanSetupHint.Build(adapters, folders, lm.LanIp, linux, firewall,
            noCabHello: state == LanSetupHint.HelloState.LmNotHeard, cabNotSeen: state == LanSetupHint.HelloState.CabNotSeen,
            cardServerSawCab: known ? since is { } t0 && LanSetupHint.SawCab(regAt, t0) : null);
        return Dto(hint, adapters.Where(LmLanPick.Usable).Select(c => c.Address.ToString()).OrderBy(a => a, StringComparer.Ordinal).ToList());
    }

    /// <param name="local">This PC's usable LAN addresses; the page uses them to remember a dismissed banner only for this address set.</param>
    public static object Dto(LanSetupHint h, IReadOnlyList<string>? local = null) => new
    {
        localAddresses = local ?? Array.Empty<string>(),
        any = h.Any,
        cabIpNotOnThisPc = h.CabIpNotOnThisPc,
        suggestedCabIp = h.SuggestedCabIp,
        currentCabIp = h.CurrentCabIp,
        folder = h.Folder,
        useThisPcAddress = h.CabIpNotOnThisPc && h.SuggestedCabIp is not null,
        lmNeedsSecondAddress = h.LmNeedsSecondAddress,
        suggestedLmIp = h.SuggestedLmIp,
        addAddressCommand = h.AddAddressCommand,
        adapter = h.Adapter,
        prefix = h.Prefix,
        firewall = h.Firewall.LikelyBlocked
            ? new { likely = true, tool = h.Firewall.Tool, commands = h.Firewall.Commands, message = h.Firewall.Message }
            : null,
        noCabHello = h.NoCabHello,
        cabNotSeen = h.CabNotSeen,
        title = h.Title,
        cabLmSplit = h.CabLmSplit,
        canAutoSetLmAddress = h.LmNeedsSecondAddress && h.AddAddressCommand is not null && h.SuggestedLmIp is not null,
        autoSetLmAddressButton = AutoButton,
        autoSetLmAddressWarning = LmAddressSetup.Warning,
        messages = h.Messages,
        button = LanSetupHint.UseThisPcAddress,
    };

    public static void Map(WebApplication app, ClientRuntime rt)
    {
        var sec = rt.Security;
        void Op(HttpContext h) { if (!sec.Operator(h)) throw new ApiException(403, "operator_only", "Operator only: use this PC, or sign in with the operator password."); }
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        IResult Ok(object o) => Results.Json(o, Json);
        IResult G(Func<object> f) { try { return Ok(f()); } catch (GameFolderException ex) { throw new ApiException(400, "game_folder", ex.Message); } }

        app.MapGet("/api/op/lan-hint", (HttpContext h) => { Op(h); return Ok(View(rt)); });

        app.MapPost("/api/op/lan/lm-address/apply", async (HttpContext h) =>
        {
            Op(h); Write(h);
            if (!OperatingSystem.IsLinux()) throw new ApiException(400, "linux_only", "This is only needed on Linux. On Windows, add the second address in the adapter settings or with Multi-cab IPs on Cabs.");
            var cabsUp = 0; try { cabsUp = rt.Parity.Cabs.RunningCount(); } catch { }
            if (cabsUp > 0 || rt.Lm.Status().Cabs > 0) throw new ApiException(409, "cab_running", CabRunningForAddress);
            var adapters = SafeAdapters();
            var hint = LanSetupHintFrom(rt, adapters);
            var primary = LanSetupHint.PrimaryOf(adapters.Where(LmLanPick.Usable).ToList());
            if (!hint.LmNeedsSecondAddress || primary is null || string.IsNullOrWhiteSpace(hint.Adapter))
                throw new ApiException(400, "no_fix", "The LM already has its own address, or this PC has no usable LAN address.");
            var prefix = primary.PrefixLength is > 0 and <= 32 ? primary.PrefixLength : 24;
            var used = adapters.Select(c => c.Address).Concat(rt.Games.List().Select(e => { try { return LmLanPick.ParseV4(rt.Games.State(e.Name).PcbIp); } catch (GameFolderException) { return null; } }).OfType<IPAddress>()).ToList();
            var lm = await LmAddressSetup.PickFreeAsync(primary.Address, prefix, used, ip => LmAddressSetup.AddressInUseAsync(ip, hint.Adapter!, Run, h.RequestAborted));
            if (lm is null) throw new ApiException(400, "no_free_address", "Couldn't find a free address on this network for the LM.");
            rt.Log.Info("cabs", $"Setting up the LM's own address {lm} on {hint.Adapter} (no cab is running).");
            var outcome = await LmAddressSetup.ApplyAsync(hint.Adapter!, primary.Address, lm, prefix, Path.Combine(rt.Config.DataDir, "network-backups"), Run, HasAddress, ct: h.RequestAborted);
            // [2026-12-02 auto network] Remember what was added, so it is taken back when this network is gone.
            if (outcome.Ok && await rt.AutoNetwork.TakeAsync(h.RequestAborted) is { } netNow) rt.AutoNetwork.Record(outcome, netNow);
            var files = new List<string>();
            if (outcome.Ok && outcome.Live)
            {
                // Point every cab folder's lmnfig.ini at it (previewed, backed up and undoable like any Game folders change).
                foreach (var e in rt.Games.List())
                {
                    try
                    {
                        var pv = rt.Games.Preview(e.Name, new GameFolderEdit { LmIp = lm.ToString() });
                        if (pv.Running is not null || pv.Rows.Count == 0) continue;
                        var r = rt.Games.Apply(pv.Id);
                        if (r.Ok) files.AddRange(r.Files);
                    }
                    catch (GameFolderException) { }
                }
                _ = Task.Run(() => rt.Lm.FollowLmIniAsync());
            }
            rt.Log.Info("cabs", outcome.Ok ? $"LM address {lm}: {outcome.Method}{(outcome.Persistent ? ", saved" : "")}." : $"LM address {lm}: not added automatically.");
            return Ok(new { ok = outcome.Ok, method = outcome.Method, persistent = outcome.Persistent, live = outcome.Live, message = outcome.Message, detail = outcome.Detail, command = outcome.Command, backup = outcome.BackupFile, address = outcome.Address, files, hint = View(rt) });
        });

        app.MapPost("/api/op/games/use-pc-ip/preview", (HttpContext h) =>
        {
            Op(h); Write(h);
            var hint = LanSetupHintFrom(rt);
            if (hint.SuggestedCabIp is null || !hint.CabIpNotOnThisPc)
                throw new ApiException(400, "no_fix", "Every cab IP is already an address of this PC, or this PC has no usable LAN address.");
            if (!GameOptions.IsIPv4(hint.SuggestedCabIp)) throw new ApiException(400, "cab_ip", "This PC's address isn't a usable IPv4 address.");
            var name = hint.Folder ?? rt.Games.List().FirstOrDefault()?.Name;
            if (name is null) throw new ApiException(400, "no_folder", "Add a game folder first.");
            var edit = new GameFolderEdit { PcbIp = hint.SuggestedCabIp };
            if (hint.LmNeedsSecondAddress && hint.SuggestedLmIp is not null) edit.LmIp = hint.SuggestedLmIp;
            var preview = rt.Games.Preview(name, edit);
            if (preview.Running is not null) throw new ApiException(409, "cab_running", "Close the cab first. Changes to config.ini and lmnfig.ini are blocked while it is running.");
            rt.Log.Info("cabs", $"{rt.CabName(name)}: previewed Use this PC's address (files will be backed up on apply).");
            return Ok(new { hint = Dto(hint), preview, running = preview.Running });
        });

        app.MapPost("/api/op/games/use-pc-ip/apply", async (HttpContext h) =>
        {
            Op(h); Write(h);
            string? id = null;
            try
            {
                using var doc = await JsonDocument.ParseAsync(h.Request.Body, cancellationToken: h.RequestAborted);
                if (doc.RootElement.TryGetProperty("id", out var v)) id = v.GetString();
            }
            catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
            return G(() =>
            {
                var r = rt.Games.Apply(id ?? "");
                if (r.Ok)
                {
                    rt.Log.Info("cabs", "Applied Use this PC's address (config.ini / lmnfig.ini backed up).");
                    _ = Task.Run(() => rt.Lm.FollowLmIniAsync());
                }
                return new { ok = r.Ok, message = r.Message, files = r.Files, hint = View(rt) };
            });
        });
    }

    private static LanSetupHint LanSetupHintFrom(ClientRuntime rt, IReadOnlyList<LmLanCandidate>? known = null)
    {
        var adapters = known ?? SafeAdapters();
        var folders = new List<LmFolderLan>();
        foreach (var e in rt.Games.List())
        {
            try { var s = rt.Games.State(e.Name); folders.Add(new(s.PcbIp, s.LmIp, e.Name)); }
            catch (GameFolderException) { }
        }
        return LanSetupHint.Build(adapters, folders, rt.Lm.Status().LanIp, OperatingSystem.IsLinux());
    }

    private static IReadOnlyList<LmLanCandidate> SafeAdapters()
    {
        try { return LmLanPick.EnumerateCached(); }
        catch { return Array.Empty<LmLanCandidate>(); }
    }
}
