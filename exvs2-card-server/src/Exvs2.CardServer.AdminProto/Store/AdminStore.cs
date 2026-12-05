using Exvs2.CardServer.AdminProto.Model;

namespace Exvs2.CardServer.AdminProto.Store;

/// <summary>Friendships, requests and blocks between pilots (by pilot id). Cheap to clone so a preview can run on a copy.</summary>
public sealed class FriendGraph
{
    public Dictionary<(long Low, long High), DateTimeOffset> Friends { get; private set; } = new();
    public Dictionary<(long From, long To), DateTimeOffset> Requests { get; private set; } = new();
    public Dictionary<(long Blocker, long Blocked), DateTimeOffset> Blocks { get; private set; } = new();

    public static (long, long) Pair(long a, long b) => a < b ? (a, b) : (b, a);
    public bool AreFriends(long a, long b) => Friends.ContainsKey(Pair(a, b));

    public FriendGraph Clone() => new()
    {
        Friends = new(Friends), Requests = new(Requests), Blocks = new(Blocks),
    };
}

/// <summary>
/// The prototype's fake store: everything in memory, guarded by the service's lock. A later milestone swaps this for
/// SQLite with the same shape of operations. Never holds real identifiers in tests or demo mode.
/// </summary>
public sealed class AdminStore
{
    public Dictionary<int, CardRecord> Cards { get; } = new();
    public List<TagTeam> Teams { get; set; } = new();
    public FriendGraph Graph { get; set; } = new();
    /// <summary>Names of pilots we know about that are not local cards (seen through the matchmaker).</summary>
    public Dictionary<long, string> RemotePilotNames { get; } = new();
    /// <summary>Last match two pilots played together, from real match results.</summary>
    public Dictionary<(long Low, long High), DateTimeOffset> LastPlayedTogether { get; } = new();
    public bool FriendsEnabled { get; set; } = true;
    public int NextTeamId { get; set; } = 1;

    public int MaxFriends { get; set; } = 100;
    public int MaxPendingRequests { get; set; } = 50;
    public int MaxBlocks { get; set; } = 100;
    public int MaxOnlineTeams { get; set; } = 5;

    public CardRecord? ByPilot(long pilotId) => Cards.Values.FirstOrDefault(c => c.PilotId == pilotId);
    public CardRecord? ByTeamUser(long userId) => Cards.Values.FirstOrDefault(c => c.TeamUserId == userId);

    public string? NameOf(long pilotId) =>
        ByPilot(pilotId)?.Settings.Profile.PlayerName ?? (RemotePilotNames.TryGetValue(pilotId, out var n) ? n : null);

    /// <summary>Pilot ids are 9-digit public numbers in this prototype.</summary>
    public static bool IsValidPilotId(long id) => id is >= 100_000_000 and <= 999_999_999;

    /// <summary>Fake data for demos and tests. Identifiers are obviously fake and never look like real card keys.</summary>
    public static AdminStore CreateDemo(DateTimeOffset now)
    {
        var s = new AdminStore();
        CardRecord Card(int id, string name, long pilot, long user, int level) => new()
        {
            CardId = id, ChipId = $"FAKECHIP{id:0000}X{id}", AccessCode = $"FAKEACCESS{id:00000000000}",
            PilotId = pilot, TeamUserId = user, InvitationCode = $"FAKEINVITE{id}", OnlineTagId = 900 + id, Level = level,
            Settings = new CardSettings { Profile = new ProfileSettings { PlayerName = name } },
            LastPlayed = now.AddDays(-id),
        };
        foreach (var c in new[]
                 {
                     Card(1, "ALPHA", 100000001, 5001, 42),
                     Card(2, "BRAVO", 100000002, 5002, 17),
                     Card(3, "CHARLIE", 100000003, 5003, 8),
                     Card(4, "DELTA", 100000004, 5004, 3),
                 })
            s.Cards[c.CardId] = c;

        s.RemotePilotNames[200000001] = "REMOTE1";
        var g = s.Graph;
        g.Friends[FriendGraph.Pair(100000001, 100000002)] = now.AddDays(-30);
        g.Friends[FriendGraph.Pair(100000001, 200000001)] = now.AddDays(-10);
        g.Requests[(100000003, 100000001)] = now.AddDays(-2);   // incoming for ALPHA
        g.Requests[(100000001, 300000009)] = now.AddDays(-1);   // outgoing to an unknown pilot
        g.Blocks[(100000001, 100000004)] = now.AddDays(-5);
        s.LastPlayedTogether[FriendGraph.Pair(100000001, 100000002)] = now.AddHours(-6);

        s.Teams.Add(new TagTeam { TeamId = s.NextTeamId++, PilotA = 100000001, PilotB = 100000002, Name = "AB TEAM", Online = true, CreatedAt = now.AddDays(-29) });
        s.Teams.Add(new TagTeam { TeamId = s.NextTeamId++, PilotA = 100000001, PilotB = 200000001, Online = true, CreatedAt = now.AddDays(-9) });
        return s;
    }
}
