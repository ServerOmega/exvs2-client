using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Xunit;
using GuestNav = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup.Types.GuestNavGroup;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-07 navigators] guest_nav_familiarity in a result is what that play earned and adds to the navigator, like the
/// previous card server (SaveNaviCommand). Synthetic cards only.
/// </summary>
public class NavigatorFamiliarityTests
{
    private static CardRecord Card()
    {
        var c = new CardRecord { Uid = "u1", Key = new byte[32], PilotId = 1001, Name = "TEST" };
        c.User.GuestNavs.Add(new GuestNav { GuestNavId = 7, GuestNavFamiliarity = 100, GuestNavRemains = 9999 });
        return c;
    }

    [Fact]
    public void Each_kind_of_result_adds_what_the_play_earned()
    {
        var c = Card();
        var at = DateTimeOffset.UtcNow;
        var on = ProtoRequired.Fill(new Request.Types.SaveVsmOnResult());
        on.Result.GuestNavId = 7; on.Result.GuestNavFamiliarity = 12;
        ResultApplier.ApplyOnline(c, on, at);
        var vsm = ProtoRequired.Fill(new Request.Types.SaveVsmResult());
        vsm.Result.GuestNavId = 7; vsm.Result.GuestNavFamiliarity = 5;
        ResultApplier.ApplyOffline(c, vsm, at);
        var pr = ProtoRequired.Fill(new Request.Types.SavePracticeResult());
        pr.Result.GuestNavId = 7; pr.Result.GuestNavFamiliarity = 3;
        ResultApplier.ApplyPractice(c, pr, at);
        Assert.Equal(120u, c.User.GuestNavs.Single().GuestNavFamiliarity);
    }

    [Fact]
    public void Zero_earned_or_no_navigator_changes_nothing()
    {
        var c = Card();
        ResultApplier.Navi(c, 7, 0);
        ResultApplier.Navi(c, 0, 50);
        Assert.Equal(100u, Assert.Single(c.User.GuestNavs).GuestNavFamiliarity);
    }

    [Fact]
    public void Familiarity_never_wraps()
    {
        var c = Card();
        c.User.GuestNavs[0].GuestNavFamiliarity = uint.MaxValue - 1;
        ResultApplier.Navi(c, 7, 10);
        Assert.Equal(uint.MaxValue, c.User.GuestNavs[0].GuestNavFamiliarity);
    }
}
