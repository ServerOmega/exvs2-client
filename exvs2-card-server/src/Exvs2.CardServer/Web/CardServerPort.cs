using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-19] Item 24: change the card server's port (default 28080; the web UI is on the same port). Checks the port
/// is free, can point each game folder's config.ini "Server" at the new port (same preview, backup and undo as the Game
/// folders page), then restarts only the card server. If the new port can't be opened, the old one is put back.
/// </summary>
public static class CardServerPort
{
    public sealed record FolderPlan(string Id, string Name, string? Server, string? NewServer, bool WillChange, string? Running);
    public sealed record Check(int Current, int Port, bool Free, string? Problem, IReadOnlyList<FolderPlan> Folders);
    public sealed record Result(bool Ok, string Message, int Port, string WebUrl, IReadOnlyList<string> FolderMessages);

    public static int Current(ClientRuntime rt) =>
        rt.Server?.Context.GameListen?.IPEndPoint?.Port ?? PortOf(rt.Config.Config.Listen.Game) ?? ListenConfig.DefaultGamePort;

    internal static int? PortOf(string url) => Uri.TryCreate(url.Replace("0.0.0.0", "127.0.0.1").Replace("+", "127.0.0.1").Replace("*", "127.0.0.1"), UriKind.Absolute, out var u) ? u.Port : null;

    /// <summary>Null = usable. Ports below 1024 need admin rights on most systems, so they're refused.</summary>
    public static string? Problem(int port, int current)
    {
        if (port is < 1024 or > 65535) return "Use a port from 1024 to 65535.";
        if (port == current) return null;
        try { var l = new TcpListener(IPAddress.Any, port); l.Start(); l.Stop(); return null; }
        catch (SocketException) { return $"Port {port} is already in use on this PC. Pick another one."; }
    }

    /// <summary>Folders whose config.ini Server uses the current port (any host): they'd be pointed at the new one.</summary>
    public static Check Plan(ClientRuntime rt, int port)
    {
        var cur = Current(rt);
        var problem = Problem(port, cur);
        var folders = new List<FolderPlan>();
        foreach (var g in rt.Games.List())
        {
            GameFolderState st;
            try { st = rt.Games.State(g.Id); } catch (GameFolderException) { continue; }
            var next = Retarget(st.Server, cur, port);
            folders.Add(new FolderPlan(g.Id, g.Name, st.Server, next, next is not null && next != st.Server, st.Running));
        }
        return new Check(cur, port, problem is null, problem, folders);
    }

    /// <summary>host:old → host:new; a server on another port (another PC's card server) is left alone (null).</summary>
    internal static string? Retarget(string? server, int oldPort, int newPort)
    {
        if (string.IsNullOrWhiteSpace(server)) return null;
        var s = server.Trim();
        var i = s.LastIndexOf(':');
        var host = i > 0 ? s[..i] : s;
        var port = i > 0 && int.TryParse(s[(i + 1)..], out var p) ? p : ListenConfig.DefaultGamePort;
        return port == oldPort ? $"{host}:{newPort}" : null;
    }

    /// <summary>Updates the chosen folders (each previewed, backed up, refused while that cab runs), saves the port and
    /// restarts only the card server. The caller answers the browser first; see <see cref="RestartAsync"/>.</summary>
    public static (Result Result, Func<Task> Restart) Change(ClientRuntime rt, int port, IReadOnlyCollection<string> updateFolders)
    {
        var cur = Current(rt);
        if (Problem(port, cur) is { } why) throw new GameFolderException(why);
        var msgs = new List<string>();
        foreach (var id in updateFolders)
        {
            try
            {
                var g = rt.Games.Find(id);
                var next = Retarget(rt.Games.State(g.Id).Server, cur, port);
                if (next is null) { msgs.Add($"{g.Name}: its card server address isn't on port {cur}; left as is."); continue; }
                var pv = rt.Games.Preview(g.Id, new GameFolderEdit { Server = next, BattleModeOnline = false });
                if (pv.Running is { } run) { msgs.Add($"{g.Name}: not changed ({run}). Close it and update it on Game folders."); continue; }
                if (pv.Rows.Count == 0 || string.IsNullOrEmpty(pv.Id)) { msgs.Add($"{g.Name}: nothing to change."); continue; }
                var r = rt.Games.Apply(pv.Id);
                msgs.Add($"{g.Name}: " + (r.Ok ? $"card server address is now {next} (backed up; Undo last save on Game folders puts it back)." : r.Message));
            }
            catch (GameFolderException ex) { msgs.Add($"{id}: {ex.Message}"); }
        }
        if (port == cur) return (new Result(true, $"The card server already uses port {port}.", port, rt.WebUrl, msgs), () => Task.CompletedTask);
        WritePort(rt, port);
        rt.Log.Info("settings", $"Card server port changed from {cur} to {port}; restarting only the card server.");
        var url = $"http://127.0.0.1:{port}";
        return (new Result(true, $"Saved. The card server restarts on port {port}; the web UI moves to {url}.", port, url, msgs), () => RestartAsync(rt, cur, port));
    }

    /// <summary>Restart only the card server on the new port; if it can't listen there, go back to the old port.</summary>
    public static async Task RestartAsync(ClientRuntime rt, int oldPort, int newPort)
    {
        await rt.RestartCardServerAsync($"on port {newPort}");
        if (rt.Server is not null && Current(rt) == newPort) return;
        rt.Log.Error("settings", $"The card server couldn't use port {newPort}; going back to {oldPort}.");
        WritePort(rt, oldPort);
        await rt.RestartCardServerAsync($"on port {oldPort} again");
    }

    private static void WritePort(ClientRuntime rt, int port)
    {
        var path = rt.Config.Path ?? Path.Combine(rt.Config.BaseDir, ConfigLoader.FileName);
        var root = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject()
            : JsonSerializer.SerializeToNode(rt.Config.Config, ServerConfig.JsonOptions)!.AsObject();
        root["listen"] ??= new JsonObject();
        var game = root["listen"]!["game"]?.GetValue<string>() ?? rt.Config.Config.Listen.Game;
        root["listen"]!["game"] = WithPort(game, port);
        AtomicSettings.Write(path, root.ToJsonString(ServerConfig.JsonOptions));
    }

    /// <summary>"http://0.0.0.0:28080" → "http://0.0.0.0:{port}" (scheme and host kept).</summary>
    internal static string WithPort(string url, int port)
    {
        var i = url.LastIndexOf(':');
        var slash = url.IndexOf("//", StringComparison.Ordinal);
        if (i > slash + 1 && int.TryParse(url[(i + 1)..].TrimEnd('/'), out _)) return url[..i] + ":" + port;
        return url.TrimEnd('/') + ":" + port;
    }
}
