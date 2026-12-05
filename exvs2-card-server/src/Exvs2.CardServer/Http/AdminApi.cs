using System.Net;
using System.Security.Cryptography;
using System.Text;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Logging;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Hosting;

namespace Exvs2.CardServer.Http;

public static class TokenFile
{
    public const string FileName = "admin.token";

    /// <summary>Reads the operator token, creating it (32 random bytes, mode 0600 on Unix) when missing. An empty file is an error.</summary>
    public static string LoadOrCreate(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, FileName);
        if (File.Exists(path))
        {
            var t = File.ReadAllText(path).Trim();
            if (t.Length < 16) throw new ConfigException($"{FileName} in the data directory is empty or too short. Delete it to create a new one.");
            return t;
        }
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        SecretFile.Write(path, token);
        return token;
    }
}

public static class SecretFile
{
    /// <summary>Writes a file only the current user can read (0600 on Unix; per-user profile ACLs on Windows).</summary>
    public static void Write(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (File.Exists(path)) File.Delete(path);
        var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var fs = new FileStream(path, opts);
        using var w = new StreamWriter(fs, new UTF8Encoding(false));
        w.Write(content);
    }
}

/// <summary>Loopback-only, no browsers, bearer token (docs/ADMIN-API.md §1). /health needs no token.</summary>
public sealed class AdminAuthMiddleware(RequestDelegate next, string token)
{
    private readonly byte[] _tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));

    public async Task InvokeAsync(HttpContext ctx)
    {
        var remote = ctx.Connection.RemoteIpAddress;
        if (remote is null || !IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote))
        { await ApiJson.Error(ctx, 403, "not_loopback", "The admin API only answers this computer."); return; }
        if (!ConfigLoader.IsLoopbackHost(ctx.Request.Host.Host))
        { await ApiJson.Error(ctx, 403, "bad_host", "Unexpected Host header."); return; }
        if (ctx.Request.Headers.ContainsKey("Origin"))
        { await ApiJson.Error(ctx, 403, "browser_refused", "The admin API is not for browsers."); return; }
        if (ctx.Request.Path.StartsWithSegments("/admin/v1/health")) { await next(ctx); return; }
        var auth = ctx.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        var given = auth.StartsWith(prefix, StringComparison.Ordinal) ? auth[prefix.Length..].Trim() : "";
        if (given.Length == 0 || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), _tokenHash))
        { await ApiJson.Error(ctx, 401, "unauthorized", "Missing or wrong admin token."); return; }
        await next(ctx);
    }
}

/// <summary>
/// Operator API (/admin/v1, loopback, operator token). Server operations and read-only views (status, masked card
/// list, match history, leaderboards, logs, backups, export/import). It has no route that changes a player's
/// settings, teams, friends or name: those belong to the card's owner (OwnerApi). The one card action, ending a stuck
/// cab session, doesn't change card data and is audited.
/// </summary>
public static class AdminApi
{
    public sealed class ImportBody { public string? File { get; set; } public bool DryRun { get; set; } = true; public string? Origin { get; set; } }

    public static void Map(WebApplication app, ServerContext s)
    {
        var cards = s.Cards;
        var g = app.MapGroup("/admin/v1");
        g.MapGet("/health", () => ApiJson.Ok(new { status = "ok", version = ServerContext.Version, schema = Database.LatestVersion, api = 1 }));
        g.MapGet("/status", () => ApiJson.Ok(new
        {
            version = ServerContext.Version,
            startedAt = s.StartedAt,
            serverId = s.ServerId,
            cards = cards.CardCount(),
            cabinets = cards.Cabinets().Count,
            matchmaker = new
            {
                label = s.Matchmaking.Label,
                matchUrlSet = s.Matchmaking.MatchUrl.Length > 0,
                stunSet = s.Matchmaking.EffectiveStunHost().Length > 0,
                roomRegistry = s.Rooms.Configured,
                tagSecretSet = s.TagSecretSet,
            },
            listeners = s.Listeners(),
            modules = Array.Empty<string>(),
        }));

        g.MapGet("/cards", (string? search, int? page, int? pageSize) =>
        {
            var (items, total) = cards.List(search, page ?? 1, pageSize ?? 50);
            return ApiJson.Ok(new { items, total });
        });
        g.MapGet("/cards/{cardId:long}", (long cardId) =>
        {
            var c = cards.FindById(cardId) ?? throw new ApiException(404, "not_found", "No such card.");
            return ApiJson.Ok(new { card = cards.Summary(c), stats = CardOwnerService.Stats(c), results = cards.ResultCount(c.CardId) });
        });
        g.MapGet("/cards/{cardId:long}/results", (long cardId, int? limit) =>
        {
            _ = cards.FindById(cardId) ?? throw new ApiException(404, "not_found", "No such card.");
            return ApiJson.Ok(cards.Results(cardId, limit ?? 50));
        });
        g.MapPost("/cards/{cardId:long}/unlock", (long cardId) =>
        {
            _ = cards.FindById(cardId) ?? throw new ApiException(404, "not_found", "No such card.");
            int n = cards.EndSessions(cardId);
            cards.Audit("operator", "card.unlock", cardId, $"ended {n} cab session(s)");
            return ApiJson.Ok(new { ended = n });
        });
        // Anything else under a card is the owner's data: refused for the operator, on purpose and with a reason.
        g.Map("/cards/{cardId:long}/{**rest}", (HttpContext ctx) =>
            ApiJson.Error(ctx, 403, "operator_cannot_edit_cards", "The operator token can't change a player's settings, teams, friends or name. Only the card's owner can."));

        g.MapGet("/cabinets", () => ApiJson.Ok(cards.Cabinets()));
        g.MapGet("/leaderboard", (string? board, int? limit) => ApiJson.Ok(Leaderboard.Build(cards, board ?? "class-solo", limit ?? 50)));
        g.MapGet("/audit", (long? cardId, int? limit) => ApiJson.Ok(cards.AuditLog(cardId, limit ?? 50)));
        g.MapGet("/logs", (int? lines) => ApiJson.Ok(new { lines = JsonLinesLoggerProvider.Tail(s.LogDir, lines ?? 200) }));

        g.MapPost("/backups", () =>
        {
            var name = $"cardserver-{DateTime.UtcNow:yyyyMMdd-HHmmss}.db";
            var path = Path.Combine(s.BackupDir, name);
            s.Db.BackupTo(path);
            cards.Audit("operator", "backup", null, name);
            return ApiJson.Ok(new { file = name, bytes = new FileInfo(path).Length });
        });
        g.MapGet("/backups", () => ApiJson.Ok(Directory.Exists(s.BackupDir)
            ? Directory.GetFiles(s.BackupDir, "*.db").Select(f => new FileInfo(f)).OrderByDescending(f => f.Name).Select(f => new { file = f.Name, bytes = f.Length, at = f.LastWriteTimeUtc })
            : Enumerable.Empty<object>()));

        // Export and import read and write files in the data directory only; card bundles never travel over this API.
        g.MapPost("/export", () =>
        {
            var name = $"cards-{DateTime.UtcNow:yyyyMMdd-HHmmss}.jsonl";
            var path = Path.Combine(s.ExportDir, name);
            Directory.CreateDirectory(s.ExportDir);
            int n;
            using (var w = new StringWriter())
            {
                n = CardExchange.Export(cards, s.ServerId, w);
                SecretFile.Write(path, w.ToString());
            }
            cards.Audit("operator", "export", null, $"{n} card(s) to {name}");
            return ApiJson.Ok(new { file = name, cards = n, note = "The bundle holds card keys: keep it private like a backup." });
        });
        g.MapPost("/import", async Task<IResult> (HttpContext ctx) =>
        {
            var b = await ApiJson.Body<ImportBody>(ctx);
            var file = Path.GetFileName(b.File ?? "");
            var path = Path.Combine(s.ImportDir, file);
            if (file.Length == 0 || !File.Exists(path)) throw new ApiException(404, "not_found", $"Put the bundle in {Path.GetFileName(s.ImportDir)}/ in the data directory and pass its file name.");
            using var r = new StreamReader(path);
            CardExchange.ImportReport rep;
            try { rep = CardExchange.Import(cards, r, b.Origin ?? "", b.DryRun); }
            catch (InvalidDataException ex) { throw new ApiException(400, "bad_bundle", ex.Message); }
            if (!b.DryRun) cards.Audit("operator", "import", null, $"{rep.Imported} imported, {rep.SkippedExisting} already here, {rep.PilotIdConflicts} conflicts");
            return ApiJson.Ok(new { report = rep, problems = rep.Problems });
        });

        g.MapGet("/config", () => ApiJson.Ok(new
        {
            path = s.Config.Path,
            dataDir = s.Config.DataDir,
            config = s.Config.Config,
            tagSecretSet = s.TagSecretSet,
        }));
        g.MapFallback((HttpContext ctx) => ApiJson.Error(ctx, 404, "not_found", "No such admin route."));
    }
}

/// <summary>Local boards computed from this server's cards (read-only). Global boards stay on the matchmaker.</summary>
public static class Leaderboard
{
    public sealed record Row(int Rank, long CardId, string Name, uint Wins, uint Losses, uint ClassId, uint Grade, float Rate);

    public static IReadOnlyList<Row> Build(CardStore cards, string board, int limit)
    {
        limit = Math.Clamp(limit, 1, 500);
        var all = new List<CardRecord>();
        int page = 1;
        while (true)
        {
            var (items, total) = cards.List(null, page, 200);
            foreach (var i in items) if (cards.FindById(i.CardId) is { } c) all.Add(c);
            if (page * 200 >= total || items.Count == 0) break;
            page++;
        }
        IEnumerable<Row> rows = board switch
        {
            "class-solo" => all.Where(c => c.Profile.ClassSoloWin + c.Profile.ClassSoloLose > 0)
                .OrderByDescending(c => c.Profile.ClassIdSolo).ThenByDescending(c => c.Profile.RateSolo)
                .Select(c => new Row(0, c.CardId, c.Name, c.Profile.ClassSoloWin, c.Profile.ClassSoloLose, c.Profile.ClassIdSolo, c.Profile.GradeSolo, c.Profile.RateSolo)),
            "class-team" => all.Where(c => c.Profile.ClassTeamWin + c.Profile.ClassTeamLose > 0)
                .OrderByDescending(c => c.Profile.ClassIdTeam).ThenByDescending(c => c.Profile.RateTeam)
                .Select(c => new Row(0, c.CardId, c.Name, c.Profile.ClassTeamWin, c.Profile.ClassTeamLose, c.Profile.ClassIdTeam, c.Profile.GradeTeam, c.Profile.RateTeam)),
            "mix" => all.Where(c => c.Profile.FreeWin + c.Profile.FreeLose > 0)
                .OrderByDescending(c => Wilson(c.Profile.FreeWin, c.Profile.FreeLose)).ThenByDescending(c => c.Profile.FreeWin)
                .Select(c => new Row(0, c.CardId, c.Name, c.Profile.FreeWin, c.Profile.FreeLose, 0, 0, 0)),
            _ => throw new ApiException(400, "bad_board", "board is class-solo, class-team or mix."),
        };
        return rows.Take(limit).Select((r, i) => r with { Rank = i + 1 }).ToList();
    }

    private static double Wilson(uint w, uint l)
    {
        double n = w + l;
        if (n == 0) return 0;
        const double z = 1.96;
        double p = w / n;
        return (p + z * z / (2 * n) - z * Math.Sqrt((p * (1 - p) + z * z / (4 * n)) / n)) / (1 + z * z / n);
    }
}
