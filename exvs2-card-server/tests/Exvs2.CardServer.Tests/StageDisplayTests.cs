using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-24] Battle stage name + picture on Replays and Match history.</summary>
public class StageDisplayTests
{
    static string Text(string name) => Encoding.UTF8.GetString(ClientWeb.Asset(name)!);
    static Dictionary<string, string> Table(string locale) => JsonSerializer.Deserialize<Dictionary<string, string>>(Text($"i18n.{locale}.json"))!;

    static CombatStats.HistoryRow Row(string kind, uint stage) =>
        new(1, kind, "x", DateTimeOffset.UnixEpoch, true, stage, 0, 0, 0, 1, 0, 0, null, null, Array.Empty<CombatStats.Fighter>(), "");

    [Theory]
    [InlineData("vsm-on", 68u, 68u)]
    [InlineData("vsm", 72u, 72u)]
    [InlineData("vsm-to", 5u, 5u)]
    [InlineData("legacy-battle", 27u, 27u)]
    [InlineData("vsc", 3u, 0u)]        // CPU: route stage number, not a map
    [InlineData("practice", 2u, 0u)]
    [InlineData("stage", 4u, 0u)]
    [InlineData("vst", 0u, 0u)]
    public void Map_stage_only_for_versus_rows(string kind, uint stage, uint expected) =>
        Assert.Equal(expected, Row(kind, stage).MapStageId);

    [Fact]
    public void Every_named_stage_has_a_key_in_all_five_languages()
    {
        var js = Text("app.js");
        var block = Regex.Match(js, @"const STAGE_NAMES = \{(.*?)\};", RegexOptions.Singleline).Groups[1].Value;
        var names = Regex.Matches(block, @"(\d+): ""([^""]+)""").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        Assert.True(names.Count >= 17);
        var en = Table("en");
        foreach (var (id, name) in names) Assert.Equal(name, en["stage.name." + id]);
        Assert.Equal("Axis", names["68"]);
        Assert.Equal("Guiana Highlands", names["72"]);
        Assert.Equal("アクシズ", Table("ja")["stage.name.68"]);
        foreach (var loc in ClientI18n.Locales)
        {
            var t = Table(loc);
            foreach (var id in names.Keys) Assert.False(string.IsNullOrWhiteSpace(t["stage.name." + id]), $"{loc} {id}");
            Assert.Contains("stage.all", t.Keys);
        }
        // the machine-translation notice mentions where stage names come from
        Assert.Contains("Stage names", en["i18n.mt.about_body"]);
    }

    [Fact]
    public void Pictures_come_from_the_image_folder_at_runtime_and_none_ship()
    {
        var js = Text("app.js");
        Assert.Contains("\"/api/img/stages/mini/\" + s.id + \".webp\"", js);
        Assert.Contains("/api/catalog/Stages.json", js);
        Assert.Null(ClientWeb.Asset("images.stages.68.webp"));
        var www = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "Exvs2.CardServer", "Web", "wwwroot");
        if (Directory.Exists(www))
            Assert.DoesNotContain(Directory.EnumerateFiles(www, "*", SearchOption.AllDirectories),
                f => f.Contains("stages", StringComparison.OrdinalIgnoreCase) && Regex.IsMatch(f, @"\.(webp|png|jpe?g|gif)$", RegexOptions.IgnoreCase));
    }

    [Fact]
    public void Replays_and_match_history_show_the_stage_chip()
    {
        var replays = Text("replays.js");
        Assert.Contains("exvs2StageChip", replays);
        Assert.Contains("el(\"span\", { class: \"rrow-stage\" }, stageChip(x.stage, \"sm\"))", replays);   // list row: top line, centered
        Assert.Contains("exvs2StageChip(x.stage, { size: \"lg\", mid: true })", replays);   // opened replay
        Assert.DoesNotContain("rrow-mid", replays);
        Assert.Contains("inStage(i.x)", replays);                 // Stage filter
        var cp = Text("cardplay.js");
        Assert.Contains("r.mapStageId", cp);
        Assert.Contains("exvs2StageChip(r.mapStageId, { banner: true })", cp);   // under the VS, loading-screen frame
        Assert.True(cp.IndexOf("histStage(r),", StringComparison.Ordinal) > cp.IndexOf("hm-team theirs", StringComparison.Ordinal));
        Assert.Contains(".stage-chip.banner", Text("app.css"));
        Assert.DoesNotContain("`Stage #${r.stageId}`", cp);
        Assert.Contains(".stage-chip", Text("app.css"));
    }
}
