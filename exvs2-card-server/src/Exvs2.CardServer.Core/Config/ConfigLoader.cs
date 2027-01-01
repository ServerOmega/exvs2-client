using System.Text.Json;
using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Core.Config;

public sealed record LoadedConfig(ServerConfig Config, string? Path, string BaseDir, string? TimeZoneWarning = null)
{
    public string DataDir => System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(Config.DataDir) ? Config.DataDir : System.IO.Path.Combine(BaseDir, Config.DataDir));
    public string InData(string file) => System.IO.Path.IsPathRooted(file) ? file : System.IO.Path.Combine(DataDir, file);
}

public static class ConfigLoader
{
    public const string FileName = "cardserver.json";

    /// <summary>Next to the program when that folder is writable (portable), else the per-user app-data / XDG folder.</summary>
    public static string DefaultPath() => DefaultPath(AppInstall.FromEnvironment());

    /// <summary>Same as <see cref="DefaultPath()"/>, with a caller-supplied install (tests, a known package type).</summary>
    public static string DefaultPath(AppInstall install) => install.DefaultConfigPath();

    /// <summary>
    /// Load the default config, creating it on first run. A packaged Linux install writes to
    /// <c>~/.config/exvs2-client</c> with data in <c>~/.local/share/exvs2-client/data</c>, and will copy
    /// (never delete) an older <c>~/.config/EXVS2 Client</c> folder if one is there.
    /// </summary>
    public static LoadedConfig LoadOrCreateDefault(AppInstall? install = null)
    {
        install ??= AppInstall.FromEnvironment();
        var path = install.DefaultConfigPath();
        if (!File.Exists(path) && install.PreferXdg)
        {
            Directory.CreateDirectory(install.XdgDataDir);
            try { install.MigrateFromPrevious(path, install.XdgDataDir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (!File.Exists(path))
            {
                var dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, AppInstall.RewriteDataDir(StarterJson(), install.XdgDataDir));
            }
            return Load(path);
        }
        return LoadOrCreate(path);
    }


    /// <summary>Loads the config file (or defaults when none exists) and validates it. Throws <see cref="ConfigException"/> with a readable message.</summary>
    public static LoadedConfig Load(string? path)
    {
        string? file = path;
        if (file is null)
        {
            var nextToExe = System.IO.Path.Combine(AppContext.BaseDirectory, FileName);
            var cwd = System.IO.Path.Combine(Environment.CurrentDirectory, FileName);
            file = File.Exists(cwd) ? cwd : File.Exists(nextToExe) ? nextToExe : null;
        }
        ServerConfig cfg;
        string baseDir;
        if (file is null)
        {
            cfg = new ServerConfig();
            baseDir = Environment.CurrentDirectory;
        }
        else
        {
            file = System.IO.Path.GetFullPath(file);
            if (!File.Exists(file)) throw new ConfigException($"Config file not found: {file}");
            try { cfg = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(file), ServerConfig.JsonOptions) ?? new ServerConfig(); }
            catch (JsonException ex) { throw new ConfigException($"{System.IO.Path.GetFileName(file)}: {ex.Message}"); }
            baseDir = System.IO.Path.GetDirectoryName(file)!;
        }
        Validate(cfg);
        MigrateEventDefaults(cfg, file);
        ResolveTimeZone(cfg.TimeZone, out var tzWarn);
        return new LoadedConfig(cfg, file, baseDir, tzWarn);
    }

    /// <summary>
    /// One-time Event default migration (docs/EVENT-MODE.md). Untouched daily 1-on-1 defaults become the weekday
    /// rotation again; customized settings are kept. The version marker is saved into the <c>event</c> section when a
    /// config file path is known, so this never runs again. A write failure is ignored: the in-memory config is still
    /// migrated for this run.
    /// </summary>
    static void MigrateEventDefaults(ServerConfig cfg, string? path)
    {
        if (!EventConfig.ApplyDefaultMigration(cfg.Event) || path is null) return;
        try { SaveEventSection(path, cfg.Event); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    /// <summary>Writes only the <c>event</c> section, keeping the rest of the file's values.</summary>
    public static void SaveEventSection(string path, EventConfig c)
    {
        var root = File.Exists(path)
            ? JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject()
            : new JsonObject();
        root["event"] = JsonSerializer.SerializeToNode(c, ServerConfig.JsonOptions);
        var text = root.ToJsonString(ServerConfig.JsonOptions);
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Load a config file, creating it first if it is missing (first run). The new file is the built-in example
    /// (or in-memory defaults) with <c>timeZone</c> set to this PC's local zone. A missing file is never an error.
    /// </summary>
    public static LoadedConfig LoadOrCreate(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        if (!File.Exists(path))
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, StarterJson());
        }
        return Load(path);
    }

    /// <summary>This PC's local zone as an IANA id when one can be derived, otherwise the system id (Windows or IANA).</summary>
    public static string LocalTimeZoneId()
    {
        var local = TimeZoneInfo.Local.Id;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(local, out var iana) && !string.IsNullOrEmpty(iana) ? iana : local;
    }

    /// <summary>
    /// Built-in starter <c>cardserver.json</c> text: the example file (embedded, or next to the program) with
    /// <c>timeZone</c> set to this PC's local zone, or a serialized <see cref="ServerConfig"/> if the example is missing.
    /// </summary>
    public static string StarterJson()
    {
        var zone = LocalTimeZoneId();
        var text = ReadExample();
        if (text is null)
        {
            var cfg = new ServerConfig { TimeZone = zone };
            return JsonSerializer.Serialize(cfg, ServerConfig.JsonOptions);
        }
        var escaped = zone.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var replaced = System.Text.RegularExpressions.Regex.Replace(text, "\"timeZone\"\\s*:\\s*\"[^\"]*\"", "\"timeZone\": \"" + escaped + "\"", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return replaced;
    }

    /// <summary>
    /// Resolve a configured time zone. Accepts IANA ids (<c>America/Los_Angeles</c>) and Windows ids
    /// (<c>Pacific Standard Time</c>). Empty or unknown values fall back to this PC's local zone and set
    /// <paramref name="warning"/>; they never throw.
    /// </summary>
    public static TimeZoneInfo ResolveTimeZone(string? id, out string? warning)
    {
        warning = null;
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Local;
        if (TryFindTimeZone(id, out var zone)) return zone!;
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win) && !string.IsNullOrEmpty(win) && TryFindTimeZone(win, out zone)) return zone!;
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && !string.IsNullOrEmpty(iana) && TryFindTimeZone(iana, out zone)) return zone!;
        warning = $"timeZone '{id}' is not a known time zone; using this PC's local zone ({TimeZoneInfo.Local.Id}).";
        return TimeZoneInfo.Local;
    }

    private static bool TryFindTimeZone(string id, out TimeZoneInfo? zone)
    {
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(id); return true; }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { zone = null; return false; }
    }

    private static string? ReadExample()
    {
        var nextTo = System.IO.Path.Combine(AppContext.BaseDirectory, "cardserver.example.json");
        if (File.Exists(nextTo)) return File.ReadAllText(nextTo);
        var asm = typeof(ConfigLoader).Assembly;
        using var s = asm.GetManifestResourceStream("cardserver.example.json");
        if (s is null) return null;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }


    public static void Validate(ServerConfig c)
    {
        static Uri Url(string name, string v)
        {
            if (!Uri.TryCreate(v, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https") || u.Port <= 0 && !v.EndsWith(":0", StringComparison.Ordinal))
                throw new ConfigException($"listen.{name} must be an http URL with a port, e.g. http://127.0.0.1:28105");
            return u;
        }
        Url("game", c.Listen.Game);
        var admin = Url("admin", c.Listen.Admin);
        if (!IsLoopbackHost(admin.Host)) throw new ConfigException("listen.admin must be a loopback address (127.0.0.1, ::1 or localhost). Manage a remote server over SSH with the CLI.");
        if (c.Listen.OwnerEnabled)
        {
            var owner = Url("owner", c.Listen.Owner);
            if (!IsLoopbackHost(owner.Host) && owner.Scheme != "https")
                throw new ConfigException("listen.owner must be loopback, or https when it is not loopback.");
        }
        if (c.Matchmaking.MatchUrl.Length > 0 && !Uri.TryCreate(c.Matchmaking.MatchUrl, UriKind.Absolute, out _))
            throw new ConfigException("matchmaking.matchUrl must be an absolute URL (or empty).");
        if (c.Cards.PilotIdMax <= c.Cards.PilotIdMin) throw new ConfigException("cards.pilotIdMax must be above cards.pilotIdMin.");
        // Time zones are resolved separately: a bad or unset value must never fail startup.
    }

    public static bool IsLoopbackHost(string host) =>
        host is "127.0.0.1" or "::1" or "[::1]" or "localhost" || host.StartsWith("127.", StringComparison.Ordinal);

    /// <summary>The tag secret: EXVS2_TAG_SECRET, else the secret file. Null when not configured. Never logged.</summary>
    public static string? TagSecret(LoadedConfig lc)
    {
        var env = Environment.GetEnvironmentVariable("EXVS2_TAG_SECRET");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        var f = lc.InData(lc.Config.Matchmaking.TagSecretFile);
        return Security.Secrets.SecretFiles.ReadText(f);
    }

    /// <summary>
    /// Imports the settings that have a documented meaning in the licensed exvs2-matchmaking docs (ONLINE_MATCHMAKING.md)
    /// from an existing server.json: the matchmaker URL, STUN host and port, the tag URL and the tag secret. Nothing
    /// else is read. The secret goes to its own file, never into cardserver.json. Returns a summary without values.
    /// </summary>
    public static IReadOnlyList<string> ImportLegacy(string serverJsonPath, ServerConfig into, Action<string> writeSecret)
    {
        var notes = new List<string>();
        JsonNode? root;
        try { root = JsonNode.Parse(File.ReadAllText(serverJsonPath), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (JsonException ex) { throw new ConfigException("Could not read that server.json: " + ex.Message); }
        string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

        var om = root?["OnlineMatching"];
        if (Str(om?["MatchUrl"]) is { Length: > 0 } mu) { into.Matchmaking.MatchUrl = mu; notes.Add("matchmaking.matchUrl"); }
        if (Str(om?["StunHost"]) is { Length: > 0 } sh) { into.Matchmaking.StunHost = sh; notes.Add("matchmaking.stunHost"); }
        if (Int(om?["StunPort"]) is { } sp and > 0) { into.Matchmaking.StunPort = sp; notes.Add("matchmaking.stunPort"); }
        var tag = root?["OnlineTag"];
        if (Str(tag?["InviteUrl"]) is { Length: > 0 } iu) { into.Matchmaking.TagUrl = iu; notes.Add("matchmaking.tagUrl"); }
        if (Str(tag?["TagSecret"]) is { Length: > 0 } secret) { writeSecret(secret); notes.Add("tag secret (written to its own file)"); }
        if (notes.Count == 0) notes.Add("nothing to import");
        return notes;
    }
}

public sealed class ConfigException(string message) : Exception(message);
