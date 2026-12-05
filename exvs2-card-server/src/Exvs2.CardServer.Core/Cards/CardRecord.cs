using Exvs2.CardServer.Protocol.Game;
using LoadPlayer = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.LoadPlayer;
using PreLoadUser = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup;
using LoadCardData = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// One card. The card's game data is kept in the game's own shapes (the PreLoadCard player and user blocks and the
/// LoadCard block), so what the cab saved is what the cab gets back. Indexed columns (name, pilot id, last played)
/// are copies for lists and lookups.
/// </summary>
public sealed class CardRecord
{
    public long CardId { get; set; }
    public required string Uid { get; init; }
    public required byte[] Key { get; init; }
    public uint PilotId { get; set; }
    public string Name { get; set; } = "";
    public string Origin { get; set; } = "local";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? LastPlayedAt { get; set; }
    public long Revision { get; set; } = 1;
    public LoadPlayer Profile { get; set; } = new();
    public PreLoadUser User { get; set; } = new();
    public LoadCardData LoadCard { get; set; } = new();
    public uint? SelectedRoomId { get; set; }
    public DateTimeOffset? SelectedRoomAt { get; set; }
    /// <summary>[2026-11-25 class-rank] Class promotion progress (<see cref="ClassProgression.State"/> as JSON), loaded and
    /// saved only by <see cref="CardStore.RecordResult"/> (meta table), and only changed while class progression is on.</summary>
    public string? ClassProgress { get; set; }
    /// <summary>[2026-11-25 class-rank] Set by the last result that changed the class (for the log), never stored.</summary>
    public string? ClassChangeNote { get; set; }

    /// <summary>Keeps the copies in step with the game data before a save.</summary>
    public void SyncColumns()
    {
        Name = User.HasPlayerName ? User.PlayerName : Name;
        Profile.PilotId = PilotId;
        User.UserId = PilotId;
        if (LoadCard.MobileUserGroup is { } m) m.MobileUserId = PilotId;
    }
}

public sealed record CardSummary(long CardId, string Name, string Hint, uint PilotId, bool InUse, DateTimeOffset? LastPlayedAt, string Origin, uint TotalWin, uint TotalLose);

public sealed record SessionInfo(string SessionId, long? CardId, byte[]? PendingKey, string Pcb, DateTimeOffset ExpiresAt);

public enum ResultOutcome { Applied, StoredOnly, Duplicate }
