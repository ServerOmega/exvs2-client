namespace Exvs2.CardServer.AdminProto.Model;

/// <summary>A card held by this server. <see cref="ChipId"/>, <see cref="AccessCode"/> and <see cref="InvitationCode"/> are secrets.</summary>
public sealed class CardRecord
{
    public int CardId { get; init; }
    public required string ChipId { get; init; }
    public required string AccessCode { get; init; }
    /// <summary>Public id used by Friends. Safe to share.</summary>
    public long PilotId { get; init; }
    /// <summary>Public id a partner enters to form a tag team.</summary>
    public long TeamUserId { get; init; }
    /// <summary>Private code the partner must also enter to form a tag team.</summary>
    public required string InvitationCode { get; set; }
    public long OnlineTagId { get; init; }
    public int Level { get; set; } = 1;
    public CardSettings Settings { get; set; } = new();
    public long Revision { get; set; } = 1;
    /// <summary>True while a cab has this card inserted (session open). Next-insert data must not be written then.</summary>
    public bool InUse { get; set; }
    public DateTimeOffset? LastPlayed { get; set; }

    /// <summary>The last 2 characters of the chip id, for telling cards apart. Never more.</summary>
    public string ChipHint => ChipId.Length <= 2 ? "" : ChipId[^2..];
}

public sealed class TagTeam
{
    public int TeamId { get; init; }
    /// <summary>The two pilots. A pilot that is not a local card is on another card server.</summary>
    public long PilotA { get; init; }
    public long PilotB { get; init; }
    public string Name { get; set; } = "";
    public bool Online { get; set; }
    public uint BgmId { get; set; }
    public uint NameColorId { get; set; }
    public uint BackgroundId { get; set; }
    public uint EffectId { get; set; }
    public uint EmblemId { get; set; }
    public DateTimeOffset CreatedAt { get; init; }

    public bool Has(long pilot) => PilotA == pilot || PilotB == pilot;
    public long Other(long pilot) => PilotA == pilot ? PilotB : PilotA;
    public string DisplayName => string.IsNullOrEmpty(Name) ? $"Team #{TeamId}" : Name;

    public TagTeam Clone() => (TagTeam)MemberwiseClone();
}

public enum FriendOutcome
{
    Sent, AlreadyPending, BecameFriends, AlreadyFriends, Accepted, Removed, NotFound, Blocked, AlreadyBlocked, Unblocked,
    RefusedBlocked, RefusedYouBlocked, RefusedSelf, RefusedInvalid, RefusedLimit, Disabled,
}

public enum FriendOp { Request, Accept, Decline, Remove, Block, Unblock }
