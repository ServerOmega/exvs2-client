using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;

namespace Exvs2.CardServer.Cli;

/// <summary>
/// `exvs2-card-server capture`: M0 capture tool. A cab pointed at this port is forwarded unchanged to the card server
/// it already uses, and each request/response pair is written as redacted JSON lines (card values, serials, tokens,
/// codes, names and addresses replaced by hash tags). The output goes to a folder that git ignores (captures/), and
/// is for writing the behaviour spec in our own words. It does not change what the cab or the old server see.
/// </summary>
public static class CaptureProxy
{
    public static async Task<int> Run(string listen, string upstream, string outDir, CancellationToken ct)
    {
        Directory.CreateDirectory(outDir);
        var file = Path.Combine(outDir, $"capture-{DateTime.UtcNow:yyyyMMdd-HHmmss}.jsonl");
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(c => c.SingleLine = true);
        builder.WebHost.UseUrls(listen);
        var app = builder.Build();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var gate = new object();
        var target = upstream.TrimEnd('/');
        app.Run(async ctx =>
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms);
            var reqBytes = ms.ToArray();
            using var fwd = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), target + ctx.Request.Path + ctx.Request.QueryString)
            { Content = new ByteArrayContent(reqBytes) };
            foreach (var h in new[] { "Content-Type", "X-Nue-Protobuf-Revision" })
                if (ctx.Request.Headers.TryGetValue(h, out var v))
                    if (!fwd.Headers.TryAddWithoutValidation(h, (IEnumerable<string>)v!)) fwd.Content.Headers.TryAddWithoutValidation(h, (IEnumerable<string>)v!);
            using var up = await http.SendAsync(fwd, ctx.RequestAborted);
            var respBytes = await up.Content.ReadAsByteArrayAsync(ctx.RequestAborted);
            ctx.Response.StatusCode = (int)up.StatusCode;
            if (up.Content.Headers.ContentType is { } ctype) ctx.Response.ContentType = ctype.ToString();
            await ctx.Response.Body.WriteAsync(respBytes, ctx.RequestAborted);

            var line = new JsonObject { ["t"] = DateTimeOffset.UtcNow.ToString("O"), ["status"] = (int)up.StatusCode };
            try { line["request"] = ProtoRedactor.ToJson(Request.Parser.ParseFrom(reqBytes)); } catch (InvalidProtocolBufferException) { line["request"] = $"<{reqBytes.Length} bytes, not a game Request>"; }
            try { line["response"] = ProtoRedactor.ToJson(Response.Parser.ParseFrom(respBytes)); } catch (InvalidProtocolBufferException) { line["response"] = $"<{respBytes.Length} bytes>"; }
            lock (gate) File.AppendAllText(file, line.ToJsonString(new JsonSerializerOptions { WriteIndented = false }) + "\n");
        });
        Console.WriteLine($"capture: forwarding {listen} -> upstream; writing redacted pairs to {file}");
        await app.RunAsync(ct);
        return 0;
    }
}
