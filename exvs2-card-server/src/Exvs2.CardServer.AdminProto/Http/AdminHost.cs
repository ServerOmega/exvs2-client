using System.Net;
using Exvs2.CardServer.AdminProto.Audit;
using Exvs2.CardServer.AdminProto.Service;
using Exvs2.CardServer.AdminProto.Store;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Exvs2.CardServer.AdminProto.Http;

/// <param name="AdminUrl">Operator API. Must be loopback.</param>
/// <param name="OwnerUrl">Owner API. Loopback by default; an IP like 0.0.0.0 lets players on other PCs reach their own cards.</param>
public sealed record AdminHostOptions(string DataDir, string AdminUrl, bool Demo, string OwnerUrl = "http://127.0.0.1:28086");

public sealed class AdminHostHandle
{
    public required WebApplication App { get; init; }
    public required AdminService Service { get; init; }
    public required OwnerAuth Auth { get; init; }
    internal ListenOptions AdminListen { get; set; } = null!;
    internal ListenOptions OwnerListen { get; set; } = null!;
    /// <summary>Bound addresses (valid after StartAsync; port 0 becomes the real port).</summary>
    public string AdminAddress => "http://" + Format(AdminListen.IPEndPoint!);
    public string OwnerAddress => "http://" + Format(OwnerListen.IPEndPoint!);
    private static string Format(IPEndPoint e) => e.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{e.Address}]:{e.Port}" : $"{e.Address}:{e.Port}";
}

public static class AdminHost
{
    public const string ListenerItem = "exvs2.listener";

    private static IPEndPoint EndPoint(Uri u)
    {
        var host = u.Host.Trim('[', ']');
        var ip = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ? IPAddress.Loopback
            : IPAddress.TryParse(host, out var parsed) ? parsed
            : throw new InvalidOperationException("Use an IP address (or localhost) in listen URLs, not a host name.");
        return new IPEndPoint(ip, u.Port);
    }

    /// <summary>Builds the server: operator API on a loopback listener, owner API on its own listener. Each API only answers on its own listener.</summary>
    public static AdminHostHandle Build(AdminHostOptions o, AdminStore? store = null, TimeProvider? time = null)
    {
        var adminUrl = LoopbackRules.RequireLoopbackUrl(o.AdminUrl);
        if (!Uri.TryCreate(o.OwnerUrl, UriKind.Absolute, out var ownerUrl) || ownerUrl.Scheme != Uri.UriSchemeHttp)
            throw new InvalidOperationException("The owner URL must be http:// in the prototype (put TLS in front for remote players; see docs/ADMIN-API.md).");
        var token = TokenFile.LoadOrCreate(o.DataDir);
        time ??= TimeProvider.System;

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(c => c.SingleLine = true);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);

        ListenOptions? adminListen = null, ownerListen = null;
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(EndPoint(adminUrl), l => { adminListen = l; l.Use(next => ctx => { ctx.Items[ListenerItem] = "admin"; return next(ctx); }); });
            k.Listen(EndPoint(ownerUrl), l => { ownerListen = l; l.Use(next => ctx => { ctx.Items[ListenerItem] = "owner"; return next(ctx); }); });
        });

        var app = builder.Build();
        var svc = new AdminService(store ?? (o.Demo ? AdminStore.CreateDemo(time.GetUtcNow()) : new AdminStore()),
            new AuditLog(Path.Combine(o.DataDir, "audit.jsonl")), time);
        var auth = new OwnerAuth(svc, time);

        // Each API only on its own listener; anything else is 404.
        app.Use(async (ctx, next) =>
        {
            var listener = ctx.Features.Get<IConnectionItemsFeature>()?.Items.TryGetValue(ListenerItem, out var v) == true ? v as string : null;
            var p = ctx.Request.Path;
            bool ok = (listener == "admin" && p.StartsWithSegments("/admin/v1")) || (listener == "owner" && p.StartsWithSegments("/owner/v1"));
            if (!ok) { await AdminEndpoints.Error(ctx, 404, "not_found", "Not found."); return; }
            await next(ctx);
        });
        app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/admin/v1"), b => b.UseMiddleware<AdminAuthMiddleware>(token));
        app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/owner/v1"), b => b.Use((ctx, next) => OwnerEndpoints.Sign(ctx, () => next(ctx), auth)));
        app.Use((ctx, next) => AdminEndpoints.Errors(ctx, () => next(ctx)));
        AdminEndpoints.Map(app, svc, o.Demo);
        OwnerEndpoints.Map(app, svc, auth);

        var handle = new AdminHostHandle { App = app, Service = svc, Auth = auth };
        app.Lifetime.ApplicationStarted.Register(() => { handle.AdminListen = adminListen!; handle.OwnerListen = ownerListen!; });
        handle.AdminListen = adminListen!; handle.OwnerListen = ownerListen!;
        return handle;
    }
}
