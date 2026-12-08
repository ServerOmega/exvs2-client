using System.Text;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] Open rooms: a room on a server that isn't linked to the one in use shows "Not linked" and a one-line note
/// instead of a Join that fails. Unknown link info (older master, no master) leaves the Join button alone.</summary>
public sealed class CrossMatchRoomsNoticeTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Open_rooms_asks_how_the_servers_relate_and_only_marks_rooms_that_are_not_linked()
    {
        var js = Asset("rooms.js");
        Assert.Contains("api(\"/api/op/crossmatch\")", js);
        Assert.Contains("if (rel[x.server] !== \"not-linked\") return;", js);        // active, linked and unknown rooms keep their Join button
        Assert.Contains("if (!act || !act.querySelector(\"button\")) return;", js);   // Full / Opens later rows are left as they are
        Assert.Contains("catch { return {}; }", js);                                  // a failed lookup shows nothing
        Assert.Contains("Not linked to your server. Switch to ${x.serverLabel} to join.", js);
        Assert.Contains("xmMark(body, rooms, xmRel);", js);
    }
}
