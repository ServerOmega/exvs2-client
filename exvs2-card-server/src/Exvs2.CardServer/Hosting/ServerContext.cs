using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Game;
using Exvs2.CardServer.Core.Matchmaking;
using Exvs2.CardServer.Core.Storage;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Exvs2.CardServer.Hosting;

/// <summary>Everything one running server holds. Built once by <see cref="ServerHost"/>.</summary>
public sealed class ServerContext
{
    /// <summary>Version + short commit, e.g. "0.0.1-proto+993b916" (see <see cref="Exvs2.CardServer.Core.BuildInfo"/>).</summary>
    public static string Version => Exvs2.CardServer.Core.BuildInfo.Display;

    public required LoadedConfig Config { get; init; }
    public required Database Db { get; init; }
    public required CardStore Cards { get; init; }
    public required GameService Game { get; init; }
    public required IRoomRegistry Rooms { get; init; }
    public required string ServerId { get; init; }
    /// <summary>Whether the matchmaking server in use has a tag secret (follows live switches).</summary>
    public bool TagSecretSet => (Rooms as LiveMatchmaking)?.TagSecretSet ?? false;
    /// <summary>Matchmaking settings in use now (follows live switches).</summary>
    public MatchmakingConfig Matchmaking => (Rooms as LiveMatchmaking)?.Settings ?? Config.Config.Matchmaking;
    public required string LogDir { get; init; }
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public string BackupDir => Path.Combine(Config.DataDir, "backups");
    public string ExportDir => Path.Combine(Config.DataDir, "exports");
    public string ImportDir => Path.Combine(Config.DataDir, "imports");

    internal ListenOptions? GameListen { get; set; }
    internal ListenOptions? AdminListen { get; set; }
    internal ListenOptions? OwnerListen { get; set; }

    public static string Format(ListenOptions? l) => l?.IPEndPoint is { } e
        ? "http://" + (e.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"[{e.Address}]:{e.Port}" : $"{e.Address}:{e.Port}")
        : "";

    public string GameAddress => Format(GameListen);
    public string AdminAddress => Format(AdminListen);
    public string OwnerAddress => Format(OwnerListen);

    public object Listeners() => new { game = GameAddress, admin = AdminAddress, owner = OwnerListen is null ? null : OwnerAddress };
}
