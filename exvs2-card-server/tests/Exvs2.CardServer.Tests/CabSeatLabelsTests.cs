using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-09] One cab order (main folder first, then _P2, _P3 ...), "Seat N · folder" labels, a save preview that names the cab,
/// and a Setup picker that starts on cab 1 instead of whatever row is first. No folder name is special-cased.</summary>
public class CabSeatLabelsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-cabseat-" + Guid.NewGuid().ToString("n")[..10]);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }
    private sealed class NoCab : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    string Cab(string name, int? networkId)
    {
        var d = Path.Combine(_root, "games", name);
        Directory.CreateDirectory(Path.Combine(d, "29"));
        File.WriteAllBytes(Path.Combine(d, "vsac29_Release.exe"), Array.Empty<byte>());
        File.WriteAllText(Path.Combine(d, "config.ini"), "[config]\r\nWindowed=True\r\n[display]\r\nResolution=720p\r\n");
        if (networkId is int n)
        {
            var storage = new JsonObject { [TestModeFile.NetworkIdKey] = new JsonObject { ["type"] = "int", ["value"] = n } };
            var body = Encoding.UTF8.GetBytes(new JsonObject { ["format_version"] = 1, ["storage"] = storage }.ToJsonString());
            File.WriteAllBytes(Path.Combine(d, "29", "testmode_pcb.json"), TestModeFile.Pack(1, body, Array.Empty<byte>()));
        }
        return d;
    }

    [Fact]
    public void Sort_puts_the_main_folder_first_then_numbered_copies_in_number_order()
    {
        var l = CabOrder.Sort(new[] { @"E:\g\Game_P3", @"E:\g\Game_P2", @"E:\g\Game", @"E:\g\Game_P10" }, p => p);
        Assert.Equal(new[] { @"E:\g\Game", @"E:\g\Game_P2", @"E:\g\Game_P3", @"E:\g\Game_P10" }, l);
    }

    [Fact]
    public void Sort_keeps_separate_installs_together_in_the_order_they_first_appeared()
    {
        var l = CabOrder.Sort(new[] { "/a/Zed_P2", "/a/Alpha", "/a/Zed", "/a/Alpha_p2" }, p => p);
        Assert.Equal(new[] { "/a/Zed", "/a/Zed_P2", "/a/Alpha", "/a/Alpha_p2" }, l);
    }

    [Fact]
    public void Sort_is_stable_for_unrelated_names_and_does_not_treat_a_name_like_P2_inside_it_as_a_copy()
    {
        var l = CabOrder.Sort(new[] { "/a/One", "/a/Two", "/a/Pro_P2x", "/a/Three" }, p => p);
        Assert.Equal(new[] { "/a/One", "/a/Two", "/a/Pro_P2x", "/a/Three" }, l);
        Assert.True(CabOrder.IsMain("/a/Pro_P2x"));
        Assert.False(CabOrder.IsMain("/a/Pro_P2"));
        Assert.False(CabOrder.IsMain(@"C:\x\Pro_p12\"));
    }

    [Fact]
    public void Leaf_reads_both_slash_styles_and_trailing_slashes()
    {
        Assert.Equal("Game_P2", CabOrder.Leaf(@"E:\Games\Game_P2"));
        Assert.Equal("Game_P2", CabOrder.Leaf("/home/x/Game_P2/"));
        Assert.Equal("", CabOrder.Leaf(null));
    }

    [Fact]
    public void CabOne_is_the_first_main_folder_else_the_first_folder()
    {
        Assert.Equal("/a/Main", CabOrder.CabOne(new[] { "/a/Main_P2", "/a/Main" }, p => p));
        Assert.Equal("/a/X_P2", CabOrder.CabOne(new[] { "/a/X_P2", "/a/X_P3" }, p => p));
        Assert.Null(CabOrder.CabOne(Array.Empty<string>(), p => p));
    }

    [Fact]
    public void The_folder_list_comes_back_main_first_even_when_a_copy_was_added_first()
    {
        var data = Path.Combine(_root, "data");
        var g = new GameFolderService(data, running: new NoCab());
        g.Add(Cab("Alpha_P2", 0), "Top");          // the top row used to be this copy
        g.Add(Cab("Alpha", 1), "Main");
        g.Add(Cab("Alpha_P3", 2), "Third");
        var names = g.List().Select(e => e.Name).ToArray();
        Assert.Equal(new[] { "Main", "Top", "Third" }, names);
        // a fresh service reading the same file agrees
        Assert.Equal(names, new GameFolderService(data, running: new NoCab()).List().Select(e => e.Name).ToArray());
    }

    [Fact]
    public void ReadSeat_is_the_network_id_plus_one_and_null_when_not_there()
    {
        Assert.Equal(1, GameFolderService.ReadSeat(Cab("S0", 0)));
        Assert.Equal(2, GameFolderService.ReadSeat(Cab("S1", 1)));
        Assert.Null(GameFolderService.ReadSeat(Cab("NoFile", null)));
        Assert.Null(GameFolderService.ReadSeat(Path.Combine(_root, "missing")));
    }

    [Fact]
    public void Cab_state_carries_the_seat_and_the_folder_name()
    {
        var data = Path.Combine(_root, "data2");
        var g = new GameFolderService(data, running: new NoCab());
        g.Add(Cab("Beta_P2", 0), "B2");
        g.Add(Cab("Beta", 1), "B1");
        var launcher = new CabLauncher(data, g, start: _ => 1);
        var json = JsonSerializer.Serialize(launcher.State(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var rows = JsonNode.Parse(json)!.AsArray();
        Assert.Equal("B1", (string?)rows[0]!["name"]);
        Assert.Equal(2, (int?)rows[0]!["seat"]);
        Assert.Equal("Beta", (string?)rows[0]!["folder"]);
        Assert.Equal(1, (int?)rows[1]!["seat"]);
        Assert.Equal("Beta_P2", (string?)rows[1]!["folder"]);
    }

    [Fact]
    public void The_pages_label_cabs_with_seat_and_folder_name_the_cab_in_the_save_preview_and_start_setup_on_cab_one()
    {
        var app = Asset("app.js"); var par = Asset("parity.js"); var binds = Asset("binds.js");
        Assert.Contains("function cabTag(f)", app);
        Assert.Contains("function cabOptionText(f)", app);
        Assert.Contains("function cabOneOf(folders)", app);
        // the name row, the Cabs list, the seat picker, the Controls picker and the Setup picker use the label
        Assert.Contains("class: \"pill cabtag\", text: cabTag(f)", app);
        Assert.Contains("r.tag = el(\"span\"", par); Assert.Contains("setCabTag(r, c)", par);
        Assert.Contains("cabOptionText({ ...c, seat:", par);
        Assert.Contains("cabOptionText(f) + (f.running", binds);
        Assert.Contains("cabOptionText(f) + (f.running ? \" (running)\" : \"\"), selected: ed.fid(f) === start", app);
        // the Setup picker never starts on folders[0] by default
        Assert.Contains("cabOneOf(folders) ? ed.fid(cabOneOf(folders)) : ids[0]", app);
        Assert.DoesNotContain("ed.setOpen(sel.value || ed.fid(folders[0]))", app);
        // the preview title
        Assert.Contains("const previewTitle = p =>", app);
        Assert.Contains("cab.save_title", app); Assert.Contains("cab.save_title_all", app);
        // nothing is hardcoded to one folder name
        Assert.DoesNotContain("EXVS2IB_V29", app.Substring(app.IndexOf("function cabL(", StringComparison.Ordinal), 1800));
    }

    [Theory]
    [InlineData("en")] [InlineData("ja")] [InlineData("zh-Hans")] [InlineData("zh-Hant")] [InlineData("ko")]
    public void Every_locale_has_the_new_cab_label_strings(string loc)
    {
        var d = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset($"i18n.{loc}.json"))!;
        foreach (var k in new[] { "cab.tag_seat_folder", "cab.tag_seat", "cab.tag_folder", "cab.save_title", "cab.save_title_all" })
            Assert.True(d.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v), loc + " " + k);
        Assert.Contains("{0}", d["cab.tag_seat_folder"]); Assert.Contains("{1}", d["cab.tag_seat_folder"]);
        Assert.Contains("{0}", d["cab.save_title"]);
    }

    [Fact]
    public void English_text_is_American()
    {
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Asset("i18n.en.json"))!;
        Assert.Equal("Save changes to {0}", en["cab.save_title"]);
        Assert.Equal("Seat {0} · {1}", en["cab.tag_seat_folder"]);
    }
}
