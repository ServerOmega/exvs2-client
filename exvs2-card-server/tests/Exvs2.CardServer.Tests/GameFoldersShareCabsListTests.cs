using System.Text;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Settings › Game folders (/games) and Cabs › Game folders share one list component, and folder IPs are the source of truth.</summary>
public class GameFoldersShareCabsListTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Game_folders_and_cabs_use_the_same_cabfolders_list_markup_and_styling()
    {
        var games = Asset("games.html");
        var cabs = Asset("cabs.html");
        var css = Asset("app.css");
        var app = Asset("app.js");
        var parity = Asset("parity.js");

        foreach (var html in new[] { games, cabs })
        {
            Assert.Contains("id=\"cabfolders\"", html);
            Assert.Contains("cabfolders-wrap", html);
            Assert.Contains("<table class=\"tbl cabfolders\">", html);
            Assert.Contains("id=\"cabrows\"", html);
            Assert.Contains("Start with Play all</th>", html);
            Assert.Contains("id=\"startcabs\"", html);
            Assert.Contains("id=\"mc-linked\"", html);
            Assert.Contains("class=\"tbl linked-folders\"", html);
            Assert.DoesNotContain("class=\"tbl folderlist\"", html);
            Assert.DoesNotContain("id=\"folderrows\"", html);
        }
        Assert.DoesNotContain("min-width:1480px", css);
        Assert.Contains(".tbl.cabfolders{table-layout:fixed;width:100%;min-width:0}", css);
        Assert.Contains("#cabfolders .addfolder-row", css);
        Assert.DoesNotContain("body[data-page=cabs] #cabfolders .addfolder-row", css);
        Assert.Contains(".tbl.linked-folders{table-layout:fixed;width:100%;min-width:0}", css);
        Assert.Contains("if (typeof pages.cabs === \"function\") await pages.cabs();", app);
        Assert.Contains("pages.cabs = async", parity);
        Assert.Contains("const tbody = $(\"#cabrows\")", parity);
    }

    [Fact]
    public void Folder_ini_ips_that_disagree_with_the_running_lm_are_named_as_a_mismatch()
    {
        var root = RepoRoot();
        var src = File.ReadAllText(Path.Combine(root, "src", "Exvs2.CardServer", "Web", "ClientCabIpRepair.cs"));
        Assert.Contains("still uses a folder address the game cannot bind", src);
        Assert.Contains("ClientCabIpRepair.Apply(rt)", File.ReadAllText(Path.Combine(root, "src", "Exvs2.CardServer", "Web", "ClientParity.cs")));
        var app = Asset("app.js");
        Assert.Contains("lm.mismatchLine", app);
        Assert.Contains("folder address", src);
    }

    static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Hosting", "ServerHost.cs")))
            d = d.Parent;
        return d!.FullName;
    }
}
