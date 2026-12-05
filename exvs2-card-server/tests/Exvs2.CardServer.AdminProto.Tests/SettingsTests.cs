using System.Text.Json.Nodes;
using Exvs2.CardServer.AdminProto.Model;

namespace Exvs2.CardServer.AdminProto.Tests;

public class SettingsTests
{
    private static JsonNode P(string json) => JsonNode.Parse(json)!;

    [Fact]
    public void Preview_shows_the_diff_and_writes_nothing()
    {
        var (svc, store, _) = Demo.Create();
        var p = svc.PreviewSettings(1, P("""{"profile":{"playerName":"ACE"},"gamepad":{"style":"playStation"}}"""), "t");
        Assert.Equal("nextInsert", p.AppliesAt);
        Assert.Null(p.BlockedReason);
        Assert.Equal(new[] { "gamepad.style", "profile.playerName" }, p.Changes.Select(c => c.Path));
        Assert.Equal("ALPHA", store.Cards[1].Settings.Profile.PlayerName);
        Assert.Equal(1, store.Cards[1].Revision);
    }

    [Fact]
    public void Apply_writes_bumps_the_revision_and_audits()
    {
        var (svc, store, _) = Demo.Create();
        var p = svc.PreviewSettings(1, P("""{"profile":{"playerName":"ACE"}}"""), "launcher/test");
        var r = svc.Apply(p.PreviewId, "launcher/test", 1);
        Assert.True(r.Applied);
        Assert.Equal(2, r.Revisions["1"]);
        Assert.Equal("ACE", store.Cards[1].Settings.Profile.PlayerName);
        var a = Assert.Single(svc.Audit.Query(1, 10));
        Assert.Equal("applied", a.Result);
        Assert.Equal("settings.update", a.Action);
        Assert.Equal("launcher/test", a.Client);
    }

    [Fact]
    public void A_preview_is_single_use_and_can_be_discarded()
    {
        var (svc, _, _) = Demo.Create();
        var p = svc.PreviewSettings(1, P("""{"profile":{"showRecord":false}}"""), "t");
        svc.Apply(p.PreviewId, "t", 1);
        Assert.Equal(404, Demo.Throws(() => svc.Apply(p.PreviewId, "t", 1)).Status);
        var q = svc.PreviewSettings(1, P("""{"profile":{"showLevel":false}}"""), "t");
        svc.Discard(q.PreviewId, 1);
        Assert.Equal("preview_not_found", Demo.Throws(() => svc.Apply(q.PreviewId, "t", 1)).Code);
    }

    [Fact]
    public void Apply_refuses_a_stale_preview()
    {
        var (svc, store, _) = Demo.Create();
        var first = svc.PreviewSettings(1, P("""{"profile":{"playerName":"ONE"}}"""), "t");
        var second = svc.PreviewSettings(1, P("""{"profile":{"playerName":"TWO"}}"""), "t");
        svc.Apply(second.PreviewId, "t", 1);
        var ex = Demo.Throws(() => svc.Apply(first.PreviewId, "t", 1));
        Assert.Equal((409, "stale_preview"), (ex.Status, ex.Code));
        Assert.Equal("TWO", store.Cards[1].Settings.Profile.PlayerName);
        Assert.Contains(svc.Audit.Query(1, 10), e => e.Result == "refused:stale_preview");
    }

    [Fact]
    public void Apply_refuses_an_expired_preview()
    {
        var (svc, _, time) = Demo.Create();
        var p = svc.PreviewSettings(1, P("""{"profile":{"playerName":"ACE"}}"""), "t");
        time.Now += TimeSpan.FromMinutes(6);
        Assert.Equal(410, Demo.Throws(() => svc.Apply(p.PreviewId, "t", 1)).Status);
    }

    [Fact]
    public void A_card_in_a_cab_previews_as_blocked_and_apply_is_refused()
    {
        var (svc, store, _) = Demo.Create();
        svc.SetInUse(1, true);
        var p = svc.PreviewSettings(1, P("""{"profile":{"playerName":"ACE"}}"""), "t");
        Assert.Equal("cardInUse", p.BlockedReason);
        var ex = Demo.Throws(() => svc.Apply(p.PreviewId, "t", 1));
        Assert.Equal((423, "card_in_use"), (ex.Status, ex.Code));
        Assert.Equal("ALPHA", store.Cards[1].Settings.Profile.PlayerName);
        Assert.Contains(svc.Audit.Query(1, 10), e => e.Result == "refused:card_in_use");
    }

    [Theory]
    [InlineData("""{"profile":{"playerName":"THIRTEENCHARS"}}""", "profile.playerName")]
    [InlineData("""{"profile":{"playerName":""}}""", "profile.playerName")]
    [InlineData("""{"profile":{"playerNam":"X"}}""", "profile.playerNam")]
    [InlineData("""{"profile":{"showRecord":"yes"}}""", "profile.showRecord")]
    [InlineData("""{"gamepad":{"buttons":{"start":3}}}""", "gamepad.buttons.start")]
    [InlineData("""{"gamepad":{"style":"dreamcast"}}""", "gamepad.style")]
    [InlineData("""{"training":{"armor":"revive"}}""", "training.armor")]
    [InlineData("""{"training":{"cpuLevel":101}}""", "training.cpuLevel")]
    [InlineData("""{"messages":{"solo":{"pre":{"up":{"text":"FOURTEEN CHARS"}}}}}""", "messages.solo.pre.up.text")]
    [InlineData("""{"suitLooks":{"skins":{"abc":1}}}""", "suitLooks.skins.abc")]
    [InlineData("""{"stickers":{"trackers":[]}}""", "stickers.trackers")]
    [InlineData("""{"favouriteSuits":[{"suitId":5},{"suitId":5}]}""", "favouriteSuits")]
    public void Invalid_patches_are_rejected_with_a_path(string patch, string path)
    {
        var (svc, _, _) = Demo.Create();
        var ex = Demo.Throws(() => svc.PreviewSettings(1, P(patch), "t"));
        Assert.Equal(422, ex.Status);
        Assert.Contains(ex.Details, d => d.Path == path);
    }

    [Fact]
    public void At_most_12_favourite_suits()
    {
        var (svc, _, _) = Demo.Create();
        var twelve = new JsonArray(Enumerable.Range(1, 12).Select(i => (JsonNode)new JsonObject { ["suitId"] = i }).ToArray());
        svc.PreviewSettings(1, new JsonObject { ["favouriteSuits"] = twelve }, "t");
        var thirteen = new JsonArray(Enumerable.Range(1, 13).Select(i => (JsonNode)new JsonObject { ["suitId"] = i }).ToArray());
        Assert.Equal(422, Demo.Throws(() => svc.PreviewSettings(1, new JsonObject { ["favouriteSuits"] = thirteen }, "t")).Status);
    }

    [Fact]
    public void Null_resets_a_field_to_its_default()
    {
        var (svc, store, _) = Demo.Create();
        store.Cards[1].Settings.Navigator.AdviceInBattle = false;
        var p = svc.PreviewSettings(1, P("""{"navigator":{"adviceInBattle":null}}"""), "t");
        svc.Apply(p.PreviewId, "t", 1);
        Assert.True(store.Cards[1].Settings.Navigator.AdviceInBattle);
    }

    [Fact]
    public void No_change_previews_with_a_warning()
    {
        var (svc, _, _) = Demo.Create();
        var p = svc.PreviewSettings(1, P("""{"profile":{"playerName":"ALPHA"}}"""), "t");
        Assert.Empty(p.Changes);
        Assert.Contains("Nothing would change.", p.Warnings);
    }

    [Fact]
    public void Commentary_mode_warns_that_bgm_settings_are_ignored()
    {
        var (svc, _, _) = Demo.Create();
        var p = svc.PreviewSettings(1, P("""{"bgm":{"commentaryMode":true,"playMode":"shuffle"}}"""), "t");
        Assert.Contains(p.Warnings, w => w.Contains("commentary", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Get_settings_returns_a_copy()
    {
        var (svc, store, _) = Demo.Create();
        var s = svc.GetSettings(1);
        s.Settings.Profile.PlayerName = "HACK";
        Assert.Equal("ALPHA", store.Cards[1].Settings.Profile.PlayerName);
    }

    [Fact]
    public void Unknown_card_is_404()
    {
        var (svc, _, _) = Demo.Create();
        Assert.Equal("card_not_found", Demo.Throws(() => svc.GetSettings(99)).Code);
    }

    [Fact]
    public void Card_list_masks_chip_ids_and_searches()
    {
        var (svc, store, _) = Demo.Create();
        var list = svc.ListCards("bra", 1, 50);
        var c = Assert.Single(list.Items);
        Assert.Equal("BRAVO", c.Name);
        Assert.Equal(2, c.ChipHint.Length);
        Assert.NotEqual(store.Cards[2].ChipId, c.ChipHint);
        Assert.Single(svc.ListCards("100000003", 1, 50).Items);
    }

    [Fact]
    public void Only_the_card_that_made_a_preview_can_apply_or_discard_it()
    {
        var (svc, store, _) = Demo.Create();
        var p = svc.PreviewSettings(1, P("""{"profile":{"playerName":"ACE"}}"""), "t");
        Assert.Equal((403, "not_your_card"), (Demo.Throws(() => svc.Apply(p.PreviewId, "t", 2)).Status, Demo.Throws(() => svc.Discard(p.PreviewId, 2)).Code));
        Assert.Equal("ALPHA", store.Cards[1].Settings.Profile.PlayerName);
        svc.Apply(p.PreviewId, "t", 1); // still usable by its owner
        Assert.Equal("ACE", store.Cards[1].Settings.Profile.PlayerName);
    }

    [Fact]
    public void Operator_unlock_is_audited_and_visible_to_the_owner()
    {
        var (svc, store, _) = Demo.Create();
        svc.SetInUse(1, true);
        svc.UnlockCard(1, "cardctl/test");
        Assert.False(store.Cards[1].InUse);
        var e = Assert.Single(svc.Audit.Query(1, 10));
        Assert.Equal(("operator", "operator.unlock", "applied"), (e.Actor, e.Action, e.Result));
        Assert.Empty(svc.Audit.Query(2, 10));
    }

    [Fact]
    public void Owner_key_lookup_finds_only_the_right_card()
    {
        var (svc, store, _) = Demo.Create();
        var c = store.Cards[3];
        var key = Http.OwnerCrypto.CardKey(c.AccessCode, c.ChipId);
        var found = svc.OwnerKeyFor(Http.OwnerCrypto.Lookup(key));
        Assert.Equal(3, found!.Value.CardId);
        Assert.Null(svc.OwnerKeyFor("not-a-lookup"));
        // Same derivation with lower case / spaces (card.ini values are trimmed and upper-cased).
        Assert.Equal(key, Http.OwnerCrypto.CardKey(" " + c.AccessCode.ToLowerInvariant(), c.ChipId.ToLowerInvariant() + " "));
    }

    [Fact]
    public void Defaults_are_valid() => Assert.Empty(Validation.SettingsValidator.Validate(new CardSettings()));
}
