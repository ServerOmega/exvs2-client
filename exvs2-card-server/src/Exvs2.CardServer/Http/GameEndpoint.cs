using System.Diagnostics;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;

namespace Exvs2.CardServer.Http;

/// <summary>
/// The cab's card-server endpoint: HTTP POST with a protobuf <c>Request</c> body (Content-Type
/// application/x-protobuf, header X-Nue-Protobuf-Revision 141), answered with a protobuf <c>Response</c>.
/// The cab posts to "/" (docs/spec/GAME-PROTOCOL.md §1); any path is accepted on the game listener.
/// </summary>
public static class GameEndpoint
{
    public const int MaxBody = 4 * 1024 * 1024;
    public const string ProtobufRevision = "141";

    /// <summary>
    /// Log level for one answered game request. [2026-11-24] Stub answers (SaveBattleLogOn, SaveCharge,
    /// SaveUserPlayResearchData, SaveBattleLog, SaveMedal, ...) are logged at Information like the rest, so the
    /// card-server log shows whether the game sends them (EXV-4: they were Debug and never reached the log file).
    /// Only the frequent attract-mode polls (Ping, LoadRanking, CheckResourceData) stay at Debug when they succeed.
    /// </summary>
    public static LogLevel LevelFor(MethodType type, Error error, Coverage coverage)
    {
        if (error != Error.Success) return LogLevel.Warning;
        if (type is MethodType.MthdPing or MethodType.MthdLoadRanking or MethodType.MthdCheckResourceData) return LogLevel.Debug;
        return LogLevel.Information;
    }

    public static async Task Handle(HttpContext ctx, GameService game, ILogger log, string? route = null)
    {
        // [2026-11-19] Cab uploads (replay / result screenshot) to the one-time URL from PreSaveReplay / SaveResultCapture.
        if (HttpMethods.IsPut(ctx.Request.Method) && ctx.Request.Path.StartsWithSegments("/upload", out var rest))
        {
            var parts = rest.Value?.Trim('/').Split('/') ?? Array.Empty<string>();
            if (game.Uploads is not { Enabled: true } up || parts.Length != 2 || parts[0] is not (CabUploads.Replays or CabUploads.Captures)) { ctx.Response.StatusCode = 404; return; }
            if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } lim)
                lim.MaxRequestBodySize = parts[0] == CabUploads.Replays ? CabUploads.MaxReplay : CabUploads.MaxCapture;
            var status = await up.AcceptAsync(parts[0], parts[1], ctx.Request.Body, ctx.Request.ContentLength, ctx.RequestAborted);
            ctx.Response.StatusCode = status;
            if (status == 200) { ctx.Response.ContentType = "text/plain"; await ctx.Response.WriteAsync("Done", ctx.RequestAborted); }
            log.Log(status == 200 ? LogLevel.Information : LogLevel.Warning, "cab upload kind={Kind} status={Status}", parts[0], status);
            return;
        }
        if (!HttpMethods.IsPost(ctx.Request.Method)) { ctx.Response.StatusCode = 404; return; }
        if (ctx.Request.ContentLength is > MaxBody) { ctx.Response.StatusCode = 413; return; }
        var sw = Stopwatch.StartNew();
        using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
        if (ms.Length > MaxBody) { ctx.Response.StatusCode = 413; return; }

        Request req;
        try { req = Request.Parser.ParseFrom(ms.GetBuffer().AsSpan(0, (int)ms.Length)); }
        catch (InvalidProtocolBufferException)
        {
            log.LogWarning("game request not parseable ({Bytes} bytes)", ms.Length);
            ctx.Response.StatusCode = 400;
            return;
        }

        Response resp;
        try { resp = await game.HandleAsync(req, ctx.Connection.RemoteIpAddress, ctx.Request.Host.Value, route, ctx.RequestAborted); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "game request failed type={Type} pcb={Pcb}", req.Type.ToString(), Redact.Serial(req.PcbSerial));
            resp = Protocol.ProtoRequired.Fill(new Response { Type = req.Type, RequestId = req.RequestId, Error = Error.ErrServer, ErrorMsg = "server error" });
        }
        var bytes = resp.ToByteArray();
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "application/x-protobuf";
        ctx.Response.Headers["X-Nue-Protobuf-Revision"] = ProtobufRevision;
        ctx.Response.ContentLength = bytes.Length;
        await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
        var cov = GameService.Table.TryGetValue(req.Type, out var c) ? c : Coverage.Unsupported;
        if (resp.Error == Error.Success)
            log.Log(LevelFor(req.Type, resp.Error, cov), "game {Type} pcb={Pcb} error={Error} coverage={Coverage} ms={Ms}",
                req.Type.ToString(), Redact.Serial(req.PcbSerial), resp.Error.ToString(), cov.ToString(), sw.ElapsedMilliseconds);
        else
            log.Log(LevelFor(req.Type, resp.Error, cov), "game {Type} pcb={Pcb} error={Error} message={Message} coverage={Coverage} ms={Ms}",
                req.Type.ToString(), Redact.Serial(req.PcbSerial), resp.Error.ToString(), FailureMessage(resp), cov.ToString(), sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// [2026-12-05] The server's own error text for a failed game request, safe to log: our fixed one-line messages only (never card
    /// ids or secrets), control characters removed and cut short. "none" when the reply had no text.
    /// </summary>
    public static string FailureMessage(Response resp)
    {
        var m = resp.HasErrorMsg ? resp.ErrorMsg : "";
        if (string.IsNullOrWhiteSpace(m)) return "none";
        var clean = new string(m.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return clean.Length == 0 ? "none" : clean.Length > 80 ? clean[..80] : clean;
    }
}
