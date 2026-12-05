using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Cli;

/// <summary>
/// `exvs2-card-server admin ...`: the headless operator tool. It talks to the running server's local admin API with
/// the token from the data directory, so the launcher and the CLI can't drift apart. Prints JSON.
/// </summary>
public static class AdminCli
{
    public const string Usage = """
        exvs2-card-server admin <command> [--config FILE]
          status                         server status (no secrets)
          cards [--search TEXT] [--page N]   card list (identifiers masked)
          card ID                        one card's stats (read-only)
          results ID [--limit N]         a card's match history
          unlock ID                      end a stuck cab session for a card (audited)
          cabinets                       cabinets seen (serials are hashed)
          leaderboard [class-solo|class-team|mix]
          audit [--card ID]
          logs [--lines N]
          backup                         consistent copy of the database into data/backups
          backups
          export                         card bundle into data/exports (holds card keys: keep it private)
          import FILE [--apply] [--origin LABEL]   bundle from data/imports; dry run unless --apply
        """;

    public static async Task<int> Run(string[] args, string? configPath, TextWriter output, HttpMessageHandler? handler = null)
    {
        if (args.Length == 0) { output.WriteLine(Usage); return 2; }
        LoadedConfig lc;
        try { lc = ConfigLoader.Load(configPath); }
        catch (ConfigException ex) { output.WriteLine("config: " + ex.Message); return 1; }
        var tokenPath = Path.Combine(lc.DataDir, TokenFile.FileName);
        if (!File.Exists(tokenPath)) { output.WriteLine($"No admin token in {lc.DataDir}. Start the server once first."); return 1; }
        var token = File.ReadAllText(tokenPath).Trim();
        var baseUrl = lc.Config.Listen.Admin.TrimEnd('/').Replace("://0.0.0.0", "://127.0.0.1");
        using var http = new HttpClient(handler ?? new HttpClientHandler()) { BaseAddress = new Uri(baseUrl + "/"), Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        string? Opt(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        bool Flag(string name) => args.Contains(name);
        string Arg(int i) => args.Length > i && !args[i].StartsWith("--") ? args[i] : throw new ArgumentException("missing argument");

        try
        {
            HttpResponseMessage resp = args[0] switch
            {
                "status" => await http.GetAsync("admin/v1/status"),
                "cards" => await http.GetAsync($"admin/v1/cards?search={Uri.EscapeDataString(Opt("--search") ?? "")}&page={Opt("--page") ?? "1"}"),
                "card" => await http.GetAsync($"admin/v1/cards/{long.Parse(Arg(1))}"),
                "results" => await http.GetAsync($"admin/v1/cards/{long.Parse(Arg(1))}/results?limit={Opt("--limit") ?? "30"}"),
                "unlock" => await http.PostAsync($"admin/v1/cards/{long.Parse(Arg(1))}/unlock", null),
                "cabinets" => await http.GetAsync("admin/v1/cabinets"),
                "leaderboard" => await http.GetAsync($"admin/v1/leaderboard?board={(args.Length > 1 && !args[1].StartsWith("--") ? args[1] : "class-solo")}"),
                "audit" => await http.GetAsync("admin/v1/audit" + (Opt("--card") is { } c ? $"?cardId={c}" : "")),
                "logs" => await http.GetAsync($"admin/v1/logs?lines={Opt("--lines") ?? "200"}"),
                "backup" => await http.PostAsync("admin/v1/backups", null),
                "backups" => await http.GetAsync("admin/v1/backups"),
                "export" => await http.PostAsync("admin/v1/export", null),
                "import" => await http.PostAsync("admin/v1/import", new StringContent(JsonSerializer.Serialize(new
                    { file = Arg(1), dryRun = !Flag("--apply"), origin = Opt("--origin") }), Encoding.UTF8, "application/json")),
                _ => throw new ArgumentException("unknown command"),
            };
            var body = await resp.Content.ReadAsStringAsync();
            if (args[0] == "logs" && resp.IsSuccessStatusCode)
            {
                // Log lines are already JSON: print them one per line, as they are in the file.
                try
                {
                    foreach (var line in JsonDocument.Parse(body).RootElement.GetProperty("lines").EnumerateArray()) output.WriteLine(line.GetString());
                    return 0;
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
            }
            try { body = JsonSerializer.Serialize(JsonDocument.Parse(body).RootElement, new JsonSerializerOptions { WriteIndented = true }); } catch (JsonException) { }
            output.WriteLine(body);
            return resp.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            output.WriteLine(ex.Message);
            output.WriteLine(Usage);
            return 2;
        }
        catch (HttpRequestException)
        {
            output.WriteLine($"The server isn't answering on {baseUrl}. Is it running?");
            return 1;
        }
    }
}
