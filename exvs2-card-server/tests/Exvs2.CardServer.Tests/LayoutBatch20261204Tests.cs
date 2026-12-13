using System.Text;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-04] Home layout batch: Game folders first, Status retired onto Home, match preferences on
/// the card editor, bigger friend pictures, preferred-suit header, Exe patches retired into Hook settings.</summary>
public sealed class LayoutBatch20261204Tests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact(Skip = "Replaced by CabsFaceliftTests: the 2026-12-13 Cabs facelift dropped the cab table and the Game folders tab")]
    public void Game_folders_is_the_first_and_default_cabs_tab_and_the_table_does_not_force_a_sideways_scroll()
    {
        var html = Asset("cabs.html");
        var css = Asset("app.css");
        var js = Asset("parity.js");
        Assert.True(html.IndexOf("data-tab=\"folders\"", StringComparison.Ordinal) < html.IndexOf("data-tab=\"seatmap\"", StringComparison.Ordinal));
        Assert.Contains("id=\"cabtab-btn-folders\" data-tab=\"folders\" aria-selected=\"true\"", html);
        Assert.Contains("fromHash() || fromStore() || \"folders\"", js);
        Assert.Contains("if (!ids.includes(id)) id = \"folders\"", js);
        Assert.Contains("cabfolders-wrap", html);
        Assert.DoesNotContain("min-width:1480px", css);
        Assert.Contains(".tbl.cabfolders{table-layout:fixed;width:100%;min-width:0}", css);
        Assert.Contains("@media (max-width:1279px)", css);
    }

    [Fact]
    public void Status_is_removed_and_its_cards_live_on_Home_with_players_above_the_master_list()
    {
        var nav = Asset("app.js");
        Assert.DoesNotContain("[\"/\", \"Status\", false, \"status\"]", nav);
        Assert.Contains("[\"/home\", \"Home\", true, \"home\"]", nav);
        Assert.Contains("\"/index\": \"/home\"", nav);
        var home = Asset("home.html");
        Assert.DoesNotContain("Open Status", home);
        Assert.Contains("id=\"versions\"", home);
        Assert.Contains("Stand-in LM seats", home);
        Assert.Contains("id=\"lmhealth-card\"", home);
        Assert.Contains("id=\"helpsec\"", home);
        Assert.Contains("id=\"h-operator\"", home);
        Assert.Contains("id=\"h-lm-start\"", home);
        Assert.Contains("id=\"h-lm-stop\"", home);
        Assert.DoesNotContain("id=\"lmtoggle\"", home);
        Assert.Contains("id=\"csrestart\"", home);
        Assert.Contains("Run setup again", home);
        Assert.Contains("id=\"playercounts-card\"", home);
        Assert.Contains("id=\"h-master\"", home);
        Assert.True(home.IndexOf("id=\"playercounts-card\"", StringComparison.Ordinal) < home.IndexOf("id=\"h-master\"", StringComparison.Ordinal), "players above master list");
        Assert.True(home.IndexOf("id=\"h-cabs\"", StringComparison.Ordinal) < home.IndexOf("id=\"versions\"", StringComparison.Ordinal), "versions below cabs");
        Assert.True(home.IndexOf("id=\"h-operator\"", StringComparison.Ordinal) < home.IndexOf("id=\"h-log\"", StringComparison.Ordinal), "operator before log");
        Assert.Contains("function drawStatusCards", nav);
        Assert.Contains("function bindStatusOperator", nav);
        Assert.Contains("hook", ClientWeb.SettingsTabs);
        Assert.Equal("hook", ClientWeb.SettingsTabFor("/patches"));
        Assert.DoesNotContain("patches", ClientWeb.SettingsTabs);
    }

    [Fact]
    public void Card_editor_connection_hosts_match_preferences_and_the_header_uses_the_preferred_suit()
    {
        var js = Asset("cardedit.js");
        Assert.Contains("const tConnection = () => tConnectionPanel();", js);
        Assert.DoesNotContain("Open Match preferences on Servers", js);
        Assert.Contains("sections.push({ before: saveConnData, collect: () => ({}) })", js);
        Assert.Contains("window.exvs2GamePic", js);
        Assert.Contains("emblem.classList.add(\"has-suit\")", js);
        var css = Asset("cardedit.css");
        Assert.Contains(".card-emblem.has-suit{width:240px;height:150px", css);
        Assert.Contains("object-fit:cover", css);
        var servers = Asset("players.html");
        Assert.Contains("The same controls are on", servers);
        Assert.Contains("href=\"/card\"", servers);
    }

    [Fact]
    public void Friend_card_suit_pictures_are_large_cover_crops_and_the_pilot_does_not_spill()
    {
        var css = Asset("friends.css");
        Assert.Contains(".ft-card .ft-face{width:96px;height:64px}", css);
        Assert.Contains("object-fit:cover", css);
        Assert.Contains(".ft-face .ms-pic-pilot,.ft-face .ms-pair-name{display:none}", css);
        Assert.DoesNotContain(".ft-card .ft-face .ms-pic-suit{width:40px;height:26px}", css);
        Assert.DoesNotContain(".ft-card .ft-face .ms-pic-suit{width:72px;height:48px}", css);
        Assert.Contains("@media (min-width:1000px){.ft-list{grid-template-columns:1fr 1fr", css);
    }

    [Fact]
    public void Hook_settings_replaces_exe_patches_and_keeps_restore_original_exe()
    {
        var tabs = Asset("settings-tabs.js");
        Assert.Contains("[\"hook\", \"Hook settings\"]", tabs);
        Assert.DoesNotContain("Exe patches", tabs);
        Assert.Contains("patches: \"hook\"", tabs);
        var settings = Asset("settings.html");
        Assert.Contains("Hook settings", settings);
        Assert.Contains("id=\"restore-exe\"", settings);
        Assert.Contains("bak-original", settings);
        Assert.Contains("id=\"netcodeunlock\"", settings);
        var js = Asset("app.js");
        Assert.Contains("function mountRestoreOriginalExe", js);
        Assert.Contains("disabled: !!f.running || !f.hasOriginalBackup, onclick: undo", js);
        Assert.Contains("No original exe backup in this folder.", js);
        Assert.Contains("location.replace(\"/settings/hook\")", js);
        Assert.DoesNotContain("id=\"impform\"", Asset("settings.html"));
    }
}
