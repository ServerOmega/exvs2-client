using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Local.Parity;

/// <summary>
/// [2026-12-10 team-up status] What a matchmaker says, in its presence reply, about a card that is waiting for its tag-team
/// partner (<c>teamUp</c>) and about a cab that can't take part in rooms that need the relay (<c>updateNeeded</c>).
/// Words only: never a pilot id, card id, address or room code. Both fields are optional; a matchmaker that doesn't send
/// them (older servers) simply shows nothing.
///
/// Wire (additive, top level of the POST /tag/presence reply, next to <c>search</c>):
/// <code>
/// "teamUp":       { "state": "partner_not_searching" | "partner_in_team_up" | "partner_other_mode" | "paired" }
/// "updateNeeded": { "reason": "relay_unsupported" }
/// </code>
/// The same words are the matchmaker's TAG-WAIT log reasons: "partner not searching", "partner is in the queue but cannot
/// pair" (other mode / not in this search), and a search of the same player in another world while the partner waits in the
/// team-up search (world 5).
/// </summary>
public static class TeamUpWire
{
    public const string Field = "teamUp";
    /// <summary>The partner isn't searching yet (TAG-WAIT "partner not searching").</summary>
    public const string PartnerNotSearching = "partner_not_searching";
    /// <summary>This card is searching a match on its own while the partner waits in Team Up.</summary>
    public const string PartnerInTeamUp = "partner_in_team_up";
    /// <summary>The partner is searching, but not in a search this card can pair with (TAG-WAIT "cannot pair").</summary>
    public const string PartnerOtherMode = "partner_other_mode";
    /// <summary>The two partners were put together.</summary>
    public const string Paired = "paired";

    public static readonly IReadOnlyList<string> States = new[] { PartnerNotSearching, PartnerInTeamUp, PartnerOtherMode, Paired };

    public const string UpdateField = "updateNeeded";
    /// <summary>ASSUMED name (the matchmaker side isn't final): this cab's hook has no relay support, so it can't be put in a room that needs the relay.</summary>
    public const string ReasonRelayUnsupported = "relay_unsupported";
    /// <summary>[2026-12-13] This Client is below the matchmaker's minimum Client version (<see cref="Exvs2.CardServer.Local.Update.OutdatedClient.ServerReason"/>).</summary>
    public const string ReasonClientOutdated = Exvs2.CardServer.Local.Update.OutdatedClient.ServerReason;

    /// <summary>Reads the team-up state of a presence reply; null when absent or not a known word.</summary>
    public static string? ParseTeamUp(JsonNode? n)
    {
        var s = n switch
        {
            JsonObject o => o["state"] is JsonValue v && v.TryGetValue<string>(out var x) ? x : null,
            JsonValue v when v.TryGetValue<string>(out var x) => x,
            _ => null,
        };
        s = s?.Trim().ToLowerInvariant().Replace('-', '_');
        return s is not null && States.Contains(s) ? s : null;
    }

    /// <summary>Reads the "update the Client" reason of a presence reply: a known word, or "update" for any other reason or
    /// plain <c>true</c> (the matchmaker only sends the field to ask for an update). Null = nothing to say.</summary>
    public static string? ParseUpdateNeeded(JsonNode? n)
    {
        switch (n)
        {
            case JsonObject o:
                var r = o["reason"] is JsonValue v && v.TryGetValue<string>(out var x) ? x?.Trim().ToLowerInvariant() : null;
                return r == ReasonRelayUnsupported ? ReasonRelayUnsupported : r == ReasonClientOutdated ? ReasonClientOutdated : "update";
            case JsonValue b when b.TryGetValue<bool>(out var on):
                return on ? "update" : null;
            default:
                return null;
        }
    }

    /// <summary>The state worth showing a player (a sorted list of what the cards report): the first present in this order.</summary>
    public static int Rank(string state) => state switch { PartnerInTeamUp => 0, PartnerOtherMode => 1, PartnerNotSearching => 2, Paired => 3, _ => 9 };
}
