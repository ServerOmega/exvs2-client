using System.Diagnostics;
using System.Text;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] Shared picture paths (card-pics.js) for the imported badge, cost, mastery and player-level
/// pictures, and where the card editor uses them. No game art: paths and fallbacks only.</summary>
public class CardPicsTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    static string? FindNode()
    {
        foreach (var n in new[] { "node", "node.exe" })
        {
            try
            {
                var psi = new ProcessStartInfo(n, "--version") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
                using var p = Process.Start(psi)!;
                p.WaitForExit(10000);
                if (p.ExitCode == 0) return n;
            }
            catch { }
        }
        return null;
    }

    const string Harness = """
        const fs = require('fs'), vm = require('vm');
        function mkEl(tag) {
          const e = { tagName: tag.toUpperCase(), className: '', children: [], textContent: '', attrs: {}, handlers: {}, style: {},
            classList: { add(c) { e.className += ' ' + c; } },
            addEventListener(t, f) { (e.handlers[t] = e.handlers[t] || []).push(f); },
            replaceWith(n) { e.replacedBy = n; },
            setAttribute(k, v) { e.attrs[k] = v; } };
          return e;
        }
        const ctx = { window: {}, document: { createElement: mkEl }, Number, Array, String };
        vm.createContext(ctx);
        vm.runInContext(fs.readFileSync(process.argv[2], 'utf8'), ctx);
        const P = ctx.window.exvs2CardPics;
        const out = [];
        const say = (k, v) => out.push(k + '=' + JSON.stringify(v));
        say('kinds', P.KINDS);
        say('level12', P.paths.playerLevel(12));
        say('level0', P.paths.playerLevel(0));
        say('level1001', P.paths.playerLevel(1001));
        say('levelVariant', P.paths.playerLevel(5, 769));
        say('badge3', P.paths.badge(3));
        say('badge0', P.paths.badge(0));
        say('cost2000', P.paths.cost(2000));
        say('cost1234', P.paths.cost(1234));
        say('mastery21', P.paths.mastery(21));
        say('mastery23', P.paths.mastery(23));
        const rows = [
          { Id: 0, MinimumPoint: 0 }, { Id: 1, MinimumPoint: 1 }, { Id: 2, MinimumPoint: 10 }, { Id: 3, MinimumPoint: 50 },
          { Id: 20, MinimumPoint: 5000 }, { Id: 21, MinimumPoint: 6000, Level: 99, Description: "MASTER" }, { Id: 22, MinimumPoint: 10000, Level: 0, Description: "★0" }];
        for (const u of [0, 1, 9, 10, 49, 50, 4999, 5000, 5999, 6000, 20000]) say('uses' + u, P.masteryIdForUses(u, rows));
        say('norows', P.masteryIdForUses(5, []));
        // fallback chain for a badge: first path, then the second, then a text tile
        const img = P.pic('badge', 3, 'Badge #3');
        say('src0', img.src);
        img.handlers.error[0]();
        say('src1', img.replacedBy ? 'replaced' : img.src);
        img.handlers.error[0]();
        say('src2', img.replacedBy ? 'replaced' : img.src);
        img.handlers.error[0]();
        say('after', img.replacedBy ? img.replacedBy.tagName + ':' + img.replacedBy.textContent : 'none');
        say('suit5', P.paths.suit(5));
        say('navi7', P.paths.navigator(7));
        say('navi7c2', P.paths.navigator(7, 2));
        say('title100', P.paths.title(100));
        say('forSuit', P.paths.forPath('mobile_suits/5.webp'));
        say('forNaviCostume', P.paths.forPath('navis/7_2.webp'));
        say('forSkin', P.paths.forPath('ms_skins/5_1.webp'));
        say('forOther', P.paths.forPath('pilots/5_0.webp'));
        const e = P.pic('suit', 5, 'Suit 5');
        say('suitSrc0', e.src);
        e.handlers.error[0]();
        say('suitSrc1', e.replacedBy ? 'replaced' : e.src);
        e.handlers.error[0]();
        say('suitAfter', e.replacedBy ? e.replacedBy.tagName + ':' + e.replacedBy.textContent : 'none');
        const none = P.pic('cost', 1234, 'Cost ?');
        say('nopath', none.tagName + ':' + none.textContent);
        console.log(out.join('\n'));
        """;

    [Fact]
    public void Shared_helper_builds_paths_maps_mastery_and_falls_back_to_text()
    {
        var node = FindNode();
        if (node is null) return;   // no Node on this machine
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-cardpics-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "h.js"), Harness);
            File.WriteAllBytes(Path.Combine(dir, "card-pics.js"), ClientWeb.Asset("card-pics.js")!);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js")); psi.ArgumentList.Add(Path.Combine(dir, "card-pics.js"));
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd().Replace("\r", ""); var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            var got = o.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToDictionary(l => l[..l.IndexOf('=')], l => l[(l.IndexOf('=') + 1)..]);
            Assert.Equal("[\"playerLevel\",\"badge\",\"cost\",\"mastery\",\"suit\",\"navigator\",\"title\"]", got["kinds"]);
            Assert.Equal("[\"/api/img/player_level/0/12.webp\",\"/api/img/player_level/12.webp\"]", got["level12"]);
            Assert.Equal("[]", got["level0"]);
            Assert.Equal("[]", got["level1001"]);
            Assert.Equal("[\"/api/img/player_level/769/5.webp\",\"/api/img/player_level/5.webp\"]", got["levelVariant"]);
            Assert.Equal("[\"/api/img/Badge/3.png\",\"/api/img/badges/3.webp\",\"/api/img/badge/3.webp\"]", got["badge3"]);
            Assert.Equal("[]", got["badge0"]);
            Assert.Equal("[\"/api/img/cost/2000.webp\",\"/api/img/common/cost/2000.webp\"]", got["cost2000"]);
            Assert.Equal("[]", got["cost1234"]);
            Assert.Equal("[\"/api/img/mastery/mobile_suit/21.webp\",\"/api/img/mobilesuit/mastery/21.webp\"]", got["mastery21"]);
            Assert.Equal("[]", got["mastery23"]);
            Assert.Equal("0", got["uses0"]);
            Assert.Equal("1", got["uses1"]);
            Assert.Equal("1", got["uses9"]);
            Assert.Equal("2", got["uses10"]);
            Assert.Equal("2", got["uses49"]);
            Assert.Equal("3", got["uses50"]);
            Assert.Equal("3", got["uses4999"]);
            Assert.Equal("20", got["uses5000"]);
            Assert.Equal("20", got["uses5999"]);
            Assert.Equal("21", got["uses6000"]);
            Assert.Equal("21", got["uses20000"]);   // the filler row past MASTER is not used
            Assert.Equal("null", got["norows"]);
            Assert.Equal("/api/img/Badge/3.png", got["src0"].Trim('"'));
            Assert.Equal("/api/img/badges/3.webp", got["src1"].Trim('"'));
            Assert.Equal("/api/img/badge/3.webp", got["src2"].Trim('"'));
            Assert.Equal("SPAN:Badge #3", got["after"].Trim('"'));
            Assert.Equal("[\"/api/img/mobile_suits/5.webp\",\"/api/img/mobilesuit/5_0.webp\"]", got["suit5"]);
            Assert.Equal("[\"/api/img/navis/7.webp\",\"/api/img/navigators/7_0.webp\"]", got["navi7"]);
            Assert.Equal("[\"/api/img/navis/7_2.webp\",\"/api/img/navigators/7_2.webp\"]", got["navi7c2"]);
            Assert.Equal("[\"/api/img/titles/100.webp\",\"/api/img/title/texts/100.webp\"]", got["title100"]);
            Assert.Equal(got["suit5"], got["forSuit"]);
            Assert.Equal(got["navi7c2"], got["forNaviCostume"]);
            Assert.Equal("[\"/api/img/ms_skins/5_1.webp\",\"/api/img/mobilesuit/skins/5_1.webp\"]", got["forSkin"]);
            Assert.Equal("[\"/api/img/pilots/5_0.webp\"]", got["forOther"]);
            Assert.Equal("/api/img/mobile_suits/5.webp", got["suitSrc0"].Trim('"'));
            Assert.Equal("/api/img/mobilesuit/5_0.webp", got["suitSrc1"].Trim('"'));
            Assert.Equal("SPAN:Suit 5", got["suitAfter"].Trim('"'));
            Assert.Equal("SPAN:Cost ?", got["nopath"].Trim('"'));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Card_editor_loads_the_helper_and_uses_the_new_pictures()
    {
        var html = Asset("card.html");
        var js = Asset("cardedit.js");
        var css = Asset("cardedit.css");
        // pages get ?v=<build> on their script links, so match the order only
        var pics = System.Text.RegularExpressions.Regex.Match(html, "<script src=\"/card-pics\\.js(\\?v=[^\"]*)?\" defer>");
        var edit = System.Text.RegularExpressions.Regex.Match(html, "<script src=\"/cardedit\\.js(\\?v=[^\"]*)?\" defer>");
        Assert.True(pics.Success && edit.Success && pics.Index < edit.Index, "card-pics.js must load before cardedit.js");
        // player level: Name page and the card header
        Assert.Contains("cpPic(\"playerLevel\", lv.level", js);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(js, "cpPic\\(\"playerLevel\"").Count);
        // badge: shown next to the title, display only
        Assert.Contains("const badgeBox = () =>", js);
        Assert.Contains("cpPic(\"badge\", id, label", js);
        Assert.Contains("badgeBox(), subTitle(1)", js);
        // cost icons beside suits: suit picker and favorite suits
        Assert.Contains("costIcon(r.Cost, 44)", js);
        Assert.Contains("costIcon(suitCost(f.suitId), 48, String(suitCost(f.suitId)))", js);
        // mastery: favorite suits and pilot costumes
        Assert.Contains("masteryChip(f.suitId)", js);
        Assert.Contains("masteryChip(idOf(r))", js);
        Assert.Contains(".cardpic-mastery", css);
        Assert.Contains(".cardpic-badge", css);
        // the helper only names paths served at runtime; it carries no image data
        Assert.DoesNotContain("data:image", Asset("card-pics.js"));
    }

    [Fact]
    public void The_helper_is_served()
    {
        var rooms = File.ReadAllText(Path.Combine(RepoRoot(), "exvs2-card-server", "src", "Exvs2.CardServer", "Web", "ClientRooms.cs"));
        Assert.Contains("app.MapGet(\"/card-pics.js\"", rooms);
    }

    static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "exvs2-card-server"))) d = d.Parent;
        return d!.FullName;
    }
}
