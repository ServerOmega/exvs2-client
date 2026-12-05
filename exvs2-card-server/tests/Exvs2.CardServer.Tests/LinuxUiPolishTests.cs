using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-28] Game folders table and Linux runner dialog: clearer Play-all label, one runner button, a wide dialog.</summary>
public class LinuxUiPolishTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Game_folders_table_renames_with_play_and_keeps_one_runner_button()
    {
        var html = Asset("cabs.html");
        var css = Asset("app.css") + Asset("parity.css");
        var js = Asset("parity.js");
        Assert.Contains("Start with Play all</th>", html);
        Assert.Contains("This cab starts when you press the main Play button at the top. Ticked cabs launch together.", html);
        Assert.DoesNotContain(">With Play</th>", html);
        Assert.Contains("class=\"browse-row\"", html);
        Assert.Contains("id=\"ppath\"", html);
        Assert.Contains("dialog.pf.lxdlg", css);
        Assert.Contains("min(1100px, 95vw)", css);
        Assert.Contains(".browse-row", css);
        Assert.Contains(".lx-env td.v", css);
        Assert.Contains("class: \"ghost runpick\"", js);
        Assert.Contains("c.runnerLabel", js);
        Assert.Contains("title: tip", js);
        Assert.Contains("title: \"Change seat…\"", js);
        Assert.Contains("class: \"v\"", js);
        Assert.Contains("Start ${c.name} with Play all", js);
    }

    [Theory]
    [InlineData(null, RunnerKind.Wine, "Wine")]
    [InlineData("", RunnerKind.Proton, "Proton")]
    [InlineData("/usr/bin/wine", RunnerKind.Wine, "Wine")]
    [InlineData("/opt/wine-staging/bin/wine", RunnerKind.Wine, "Wine")]
    [InlineData("/home/me/.local/share/Steam/compatibilitytools.d/GE-Proton9-27/proton", RunnerKind.Proton, "GE-Proton9-27")]
    [InlineData("/home/me/.steam/steam/compatibilitytools.d/Proton-GE Latest", RunnerKind.Proton, "Proton-GE Latest")]
    [InlineData("/home/me/.local/share/lutris/runners/wine/lutris-GE-8.26/bin/wine", RunnerKind.Wine, "lutris-GE-8.26")]
    [InlineData("/usr/bin/umu-run", RunnerKind.Umu, "umu-run")]
    public void Runner_display_name_uses_the_folder_not_the_kind_slug(string? path, RunnerKind kind, string want)
    {
        var linux = path is null && kind == RunnerKind.Wine ? null : new LinuxRunner { Kind = kind, RunnerPath = path };
        Assert.Equal(want, LinuxRunner.DisplayName(linux));
    }
}
