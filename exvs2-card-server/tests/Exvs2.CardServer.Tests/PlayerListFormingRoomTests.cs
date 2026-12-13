using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08 player list] HookLiveStats.IsFormingRoom tells whether a cab here is on the versus screen (game phase 2
/// or 3). The Players page no longer limits its highlight to that: it highlights the players of every live room, in the battle too.</summary>
public sealed class PlayerListFormingRoomTests : IDisposable
{
    private const uint Room = 77;
    private const string Cab = "TESTCAB0777";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-forming-" + Guid.NewGuid().ToString("N"));
    public PlayerListFormingRoomTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private GameFolderEntry CabWith(int phase, DateTimeOffset at, string serial = Cab)
    {
        var d = Path.Combine(_root, "cab-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, HookLiveStats.FileName),
            $"{{\"v\":1,\"ts\":{at.ToUnixTimeMilliseconds()},\"pid\":1,\"phase\":{phase},\"delay\":4,\"stalls\":0,\"maxRtt\":-1,\"serial\":\"{serial}\",\"peers\":[]}}");
        return new GameFolderEntry { Id = "x", Name = "cab", Path = d };
    }

    private static string Key(uint room, string serial) => SeatKeys.Serial(room, serial);

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(0, false)]    // menus or searching
    [InlineData(1, false)]
    [InlineData(4, false)]    // in battle
    [InlineData(5, false)]    // result screen
    [InlineData(7, false)]
    public void Only_the_versus_screen_phases_count_as_forming_the_room(int phase, bool forming)
    {
        var now = DateTimeOffset.UtcNow;
        var cab = CabWith(phase, now);
        Assert.Equal(forming, HookLiveStats.IsFormingRoom(Room, new[] { cab }, new[] { Key(Room, Cab) }, now));
    }

    [Fact]
    public void A_cab_that_is_not_in_this_room_or_a_stale_hook_file_is_not_forming()
    {
        var now = DateTimeOffset.UtcNow;
        var other = CabWith(2, now, "TESTCABOTHER");
        Assert.False(HookLiveStats.IsFormingRoom(Room, new[] { other }, new[] { Key(Room, Cab) }, now));
        var stale = CabWith(2, now.AddSeconds(-30));
        Assert.False(HookLiveStats.IsFormingRoom(Room, new[] { stale }, new[] { Key(Room, Cab) }, now));
        Assert.False(HookLiveStats.IsFormingRoom(Room, new[] { CabWith(2, now) }, Array.Empty<string?>(), now));   // room view without seat keys
        Assert.False(HookLiveStats.IsFormingRoom(0, new[] { CabWith(2, now) }, new[] { Key(Room, Cab) }, now));
    }

    [Fact]
    public void The_players_page_highlights_the_seats_of_every_live_room_in_both_views()
    {
        var js = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        // [2026-12-08 highlight] the seats come from every live room (versus screen and battle), not only a forming room
        Assert.Contains("const live = (r.rooms || []).filter(x => x.state === \"live\");", js);
        Assert.Contains("roomSeats = live.flatMap(others);", js);
        Assert.DoesNotContain("formingSeats", js);
        Assert.DoesNotContain("x.forming === true", js);
        // server view (one server or All servers) and "At this Client" both highlight from those seats
        // [2026-12-13] rows are keyed items ({ key, cls, title, cells }) handed to the keyed table: one per row builder
        Assert.Equal(2, js.Split("cls: rowHighlight(seat), title: rowTitle(seat)").Length - 1);
        Assert.Contains("const playerItem = (p, labels, serverLabel, serverId, showSrv = serverLabel != null) => {", js);
        Assert.Contains("const hereItem = (p, labels, seat = seatOf(p)) => {", js);
        // ping and "your room first" use the same live seats
        Assert.Contains("const ms = p2p(seat);", js);
        Assert.Contains("plRoomFirst(rows, p => !!seatOf(p))", js);
    }
}
