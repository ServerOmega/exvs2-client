using Exvs2.CardServer.AdminProto.Json;
using Exvs2.CardServer.AdminProto.Model;
using Exvs2.CardServer.AdminProto.Validation;

namespace Exvs2.CardServer.AdminProto.Service;

public sealed class AdminException : Exception
{
    public AdminException(int status, string code, string message, IReadOnlyList<ValidationError>? details = null) : base(message)
    { Status = status; Code = code; Details = details ?? Array.Empty<ValidationError>(); }
    public int Status { get; }
    public string Code { get; }
    public IReadOnlyList<ValidationError> Details { get; }
}

public sealed record CardSummaryDto(int CardId, string Name, string ChipHint, long PilotId, bool InUse, DateTimeOffset? LastPlayed);
public sealed record CardListDto(IReadOnlyList<CardSummaryDto> Items, int Total);
public sealed record SettingsDto(long Revision, string AppliesAt, CardSettings Settings);

public sealed record TargetOutcome(long PilotId, FriendOutcome Outcome, bool TagTeamCreated = false, int TagTeamsDeleted = 0);

public sealed record PreviewDto(
    string PreviewId, DateTimeOffset ExpiresAt, string Kind, IReadOnlyList<int> CardIds, string Summary, string AppliesAt,
    string? BlockedReason, IReadOnlyList<FieldChange> Changes, IReadOnlyList<TargetOutcome> Outcomes, IReadOnlyList<string> Warnings);

public sealed record ApplyResultDto(bool Applied, string AuditId, IReadOnlyDictionary<string, long> Revisions, IReadOnlyList<TargetOutcome> Outcomes);

public sealed record TeamPartnerDto(string? Name, long PilotId, int? Level, bool OnOtherServer);
public sealed record TeamDto(int TeamId, string DisplayName, string Name, bool Online, uint BgmId, uint NameColorId, uint BackgroundId,
    uint EffectId, uint EmblemId, TeamPartnerDto Partner, DateTimeOffset CreatedAt);
public sealed record TeamSelfDto(long UserId, long OnlineTagId);
public sealed record TeamsDto(TeamSelfDto Self, int OnlineCount, int OnlineLimit, IReadOnlyList<TeamDto> Teams);
public sealed record InvitationDto(string Code);

public sealed class TeamPatch
{
    public string? Name { get; set; }
    public bool? Online { get; set; }
    public uint? BgmId { get; set; }
    public uint? NameColorId { get; set; }
    public uint? BackgroundId { get; set; }
    public uint? EffectId { get; set; }
    public uint? EmblemId { get; set; }
}

public sealed class TeamChangeRequest
{
    public string Op { get; set; } = "";
    public long? PartnerUserId { get; set; }
    public string? InvitationCode { get; set; }
    public int? TeamId { get; set; }
    public TeamPatch? Patch { get; set; }
}

public sealed class FriendChangeRequest
{
    public FriendOp Op { get; set; }
    public List<long> PilotIds { get; set; } = new();
    public bool DeleteTagTeams { get; set; }
}

public sealed record FriendItemDto(long PilotId, string? Name, DateTimeOffset Since, DateTimeOffset? LastPlayed, string? Direction, IReadOnlyList<int> TeamIds);
public sealed record FriendSelfDto(long PilotId);
public sealed record FriendListDto(FriendSelfDto Self, IReadOnlyList<FriendItemDto> Items, int Total, int Page, int PageSize);

public sealed record FriendQuery(string List = "friends", string Direction = "all", string? Search = null, string Sort = "added",
    string Order = "desc", int Page = 1, int PageSize = 20);
