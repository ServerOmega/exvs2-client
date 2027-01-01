using System.Net;
using System.Security.Cryptography;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Logging;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Http;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Exvs2.CardServer.Local.GameFiles;
namespace Exvs2.CardServer.Hosting;

public sealed record ServerHandle(WebApplication App, ServerContext Context);

/// <summary>Hooks the all-in-one Client uses to add its web UI on the game listener and its log feed.</summary>
public sealed class HostExtensions
{
    public Action<ILoggingBuilder>? Logging { get; init; }
    /// <summary>Maps web UI routes. GET/HEAD and /api/* on the game listener go to these; cab POSTs still go to the game.</summary>
    public Action<WebApplication, ServerContext, OwnerAuth>? Map { get; init; }
    /// <summary>[2026-11-24 security audit M8] True: an any-address game listener (main and listen.extraGame) answers on
    /// 127.0.0.1 only. Read once when the host is built. See <see cref="ListenScope"/>.</summary>
    public Func<bool>? GameLoopbackOnly { get; init; }
    /// <summary>When set, game-protocol requests from addresses this returns false for are refused. Web UI requests are unchanged.</summary>
    public Func<System.Net.IPAddress?, bool>? GamePeerAllowed { get; init; }
}

/// <summary>
/// One process, three listeners: the game protocol, the operator API (loopback only) and the owner API. Each
/// listener answers only its own routes; anything else is 404.
/// </summary>
public static class ServerHost
{
    public const string ListenerItem = "exvs2.listener";
    /// <summary>[2026-11-20 split cabs] Connection item: the saved matchmaking server of an extra game port.</summary>
    public const string RouteItem = "exvs2.route";

    /// <summary>The cab only POSTs protobuf to the card server; browsers GET pages and call /api/*.</summary>
    public static bool IsWebRequest(HttpRequest r) =>
        HttpMethods.IsGet(r.Method) || HttpMethods.IsHead(r.Method) || r.Path.StartsWithSegments("/api");

    internal static IPEndPoint EndPoint(string url)
    {
        var u = new Uri(url);
        var host = u.Host.Trim('[', ']');
        var ip = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? IPAddress.Loopback
            : IPAddress.TryParse(host, out var parsed) ? parsed
            : throw new ConfigException($"Use an IP address (or localhost) in listen URLs, not a host name: {Redact.Text(url)}");
        return new IPEndPoint(ip, u.Port);
    }

    public static ServerHandle Build(LoadedConfig lc, TimeProvider? time = null, Func<HttpMessageHandler>? matchmakerHandler = null, bool consoleLog = true, HostExtensions? ext = null)
    {
        time ??= TimeProvider.System;
        var cfg = lc.Config;
        Directory.CreateDirectory(lc.DataDir);
        var token = TokenFile.LoadOrCreate(lc.DataDir);

        var db = new Database(Path.Combine(lc.DataDir, Database.FileName));
        db.Migrate();
        var serverId = db.GetMeta("server_id");
        if (serverId is null) { serverId = OwnerCrypto.RandomB64(12); db.SetMeta("server_id", serverId); }

        var logDir = Path.Combine(lc.DataDir, string.IsNullOrWhiteSpace(cfg.Logging.Dir) ? "logs" : cfg.Logging.Dir);
        var level = Enum.TryParse<LogLevel>(cfg.Logging.Level, ignoreCase: true, out var l) ? l : LogLevel.Information;

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = lc.DataDir });
        builder.Logging.ClearProviders();
        if (consoleLog) builder.Logging.AddSimpleConsole(c => { c.SingleLine = true; c.TimestampFormat = "HH:mm:ss "; });
        builder.Logging.AddProvider(new JsonLinesLoggerProvider(logDir, level, cfg.Logging.RetainDays));
        builder.Logging.SetMinimumLevel(level);
        builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
        ext?.Logging?.Invoke(builder.Logging);

        ListenOptions? gameL = null, adminL = null, ownerL = null;
        var gameLoopback = ext?.GameLoopbackOnly?.Invoke() == true;
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Limits.MaxRequestBodySize = GameEndpoint.MaxBody;
            k.AddServerHeader = false;
            k.Listen(ListenScope.Narrow(EndPoint(cfg.Listen.Game), gameLoopback), o => { gameL = o; o.Use(next => c => { c.Items[ListenerItem] = "game"; return next(c); }); });
            // [2026-11-20 split cabs] extra game ports: same card server, the cabs' matchmaker is that port's server
            foreach (var x in cfg.Listen.ExtraGame ?? new())
            {
                if (string.IsNullOrWhiteSpace(x.Url) || string.IsNullOrWhiteSpace(x.Server)) continue;
                var route = x.Server.Trim();
                k.Listen(ListenScope.Narrow(EndPoint(x.Url), gameLoopback), o => o.Use(next => c => { c.Items[ListenerItem] = "game"; c.Items[RouteItem] = route; return next(c); }));
            }
            k.Listen(EndPoint(cfg.Listen.Admin), o => { adminL = o; o.Use(next => c => { c.Items[ListenerItem] = "admin"; return next(c); }); });
            if (cfg.Listen.OwnerEnabled)
                k.Listen(EndPoint(cfg.Listen.Owner), o => { ownerL = o; o.Use(next => c => { c.Items[ListenerItem] = "owner"; return next(c); }); });
        });

        var app = builder.Build();
        var logs = app.Services.GetRequiredService<ILoggerFactory>();
        var secret = ConfigLoader.TagSecret(lc);
        var rooms = new LiveMatchmaking(cfg.Matchmaking, secret, logs.CreateLogger("matchmaker"), matchmakerHandler);
        var cards = new CardStore(db, time);
        // [2026-11-24 security audit H1] the cards here sign their /tag calls (PilotProofSigner)
        Exvs2.CardServer.Core.Matchmaking.PilotProofSigner.Shared.CardKeyFor = p => cards.FindByPilot(p)?.Key;
        var play = new CardPlayData(db);
        var game = new GameService(cards, lc, rooms, logs.CreateLogger("game"), time, play);
        // [2026-12-08 ranks-badges] a top-class card's leaderboard position comes from the matchmaker the cab uses
        game.Positions = new Exvs2.CardServer.Core.Matchmaking.BoardPositions(matchmakerHandler?.Invoke());
        // [2026-12-08] one-time fixes to cards saved by earlier builds (each backs up first, runs once, logs one line)
        var fixLog = logs.CreateLogger("card.fixes");
        DataFixes.RunAll(cards, Path.Combine(lc.DataDir, "backups"), line => fixLog.LogInformation("{Line}", line));
        try { game.ApplyPendingResults(); } catch (Exception ex) { logs.CreateLogger("game").LogWarning(ex, "pending result replay failed"); }
        var ctx = new ServerContext
        {
            Config = lc, Db = db, Cards = cards, Game = game, Rooms = rooms, ServerId = serverId, LogDir = logDir,
        };
        var auth = new OwnerAuth(serverId, lookup => cards.FindByUid(lookup) is { } c ? (c.CardId, c.Key) : null, time);
        var owner = new CardOwnerService(cards, rooms, time);
        var gameLog = logs.CreateLogger("game.http");

        app.Use(async (http, next) =>
        {
            var listener = http.Features.Get<IConnectionItemsFeature>()?.Items.TryGetValue(ListenerItem, out var v) == true ? v as string : null;
            var p = http.Request.Path;
            if (listener == "game" && ext?.Map is not null && IsWebRequest(http.Request))
            {
                if (p.StartsWithSegments("/admin") || p.StartsWithSegments("/owner")) { http.Response.StatusCode = 404; return; }
                await next(http);
                return;
            }
            if (listener == "game" && MuchaActivation.IsPath(p))
            {
                await MuchaActivation.Handle(http, cfg.Listen.MuchaActivation);
                return;
            }
            if (listener == "game")
            {
                if (ext?.GamePeerAllowed is { } allow)
                {
                    var remote = http.Connection.RemoteIpAddress;
                    bool peerOk;
                    try { peerOk = allow(remote); } catch { peerOk = false; }
                    if (!peerOk) { http.Response.StatusCode = 403; return; }
                }
                var route = http.Features.Get<IConnectionItemsFeature>()?.Items.TryGetValue(RouteItem, out var rv) == true ? rv as string : null;
                await GameEndpoint.Handle(http, game, gameLog, route);
                return;
            }
            bool ok = (listener == "game" && ext?.Map is not null) || (listener == "admin" && p.StartsWithSegments("/admin/v1")) || (listener == "owner" && p.StartsWithSegments("/owner/v1"));
            if (!ok) { await ApiJson.Error(http, 404, "not_found", "Not found."); return; }
            await next(http);
        });
        app.UseWhen(h => h.Request.Path.StartsWithSegments("/admin/v1"), b => b.UseMiddleware<AdminAuthMiddleware>(token));
        app.UseWhen(h => h.Request.Path.StartsWithSegments("/owner/v1"), b => b.Use((h, next) => OwnerApi.Sign(h, () => next(h), auth)));
        app.Use(async (h, next) =>
        {
            try { await next(h); }
            catch (ApiException ex) when (!h.Response.HasStarted) { await ApiJson.Error(h, ex.Status, ex.Code, ex.Message); }
            catch (GameFolderException ex) when (!h.Response.HasStarted && h.Request.Path.StartsWithSegments("/api"))
            {
                var log = h.RequestServices.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("api");
                log?.LogWarning(ex, "Game folder error at {Path}", h.Request.Path.Value);
                var msg = string.IsNullOrWhiteSpace(ex.Message) ? "That game folder couldn't be updated. Try again." : ex.Message;
                await ApiJson.Error(h, 409, "game_folder", msg);
            }
            catch (Exception ex) when (!h.Response.HasStarted && h.Request.Path.StartsWithSegments("/api"))
            {
                var log = h.RequestServices.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("api");
                log?.LogError(ex, "Unhandled API exception at {Path}", h.Request.Path.Value);
                // Never show a raw exception type name (for example GameFolderException) to the player.
                await ApiJson.Error(h, 500, "internal", "The Client hit an unexpected error. Try again, or check the Client log.");
            }
        });
        AdminApi.Map(app, ctx);
        ext?.Map?.Invoke(app, ctx, auth);
        if (cfg.Listen.OwnerEnabled) OwnerApi.Map(app, auth, owner);

        app.Lifetime.ApplicationStarted.Register(() => { ctx.GameListen = gameL; ctx.AdminListen = adminL; ctx.OwnerListen = ownerL; });
        ctx.GameListen = gameL; ctx.AdminListen = adminL; ctx.OwnerListen = ownerL;
        return new ServerHandle(app, ctx);
    }
}
