using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-13 Home facelift] Home layout (Customize) saved in client.json, and the Client window's size and place.</summary>
public class HomeFaceliftTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
    static string[] Ids(HomeLayout l) => l.Cards.Select(c => c.Id).ToArray();

    [Fact]
    public void Default_layout_is_clean_for_a_new_player()
    {
        var d = HomeLayout.Default();
        Assert.Equal("auto", d.Columns);
        Assert.Equal(new[] { "cabs", "quick", "log", "startup", "seats", "split", "players", "servers", "help", "versions" }, Ids(d));
        bool On(string id) => d.Cards.Single(c => c.Id == id).On;
        Assert.True(On("cabs") && On("quick") && On("players") && On("servers") && On("log"));
        Assert.False(On("startup")); Assert.False(On("seats")); Assert.False(On("versions"));
        Assert.Equal(Ids(d), Ids(new ClientSettings().HomeLayout));
    }

    [Fact]
    public void Normalize_drops_unknown_and_duplicate_cards_and_puts_missing_ones_back()
    {
        var l = HomeLayout.Normalize(new HomeLayout
        {
            Columns = "TWO",
            Cards = new() { new() { Id = "Players", On = false }, new() { Id = "evil<script>" }, new() { Id = "players", On = true }, new() { Id = "split", On = false }, new() { Id = "cabs" } },
        });
        Assert.Equal("2", l.Columns);
        Assert.Equal(10, l.Cards.Count);
        Assert.Equal(l.Cards.Count, l.Cards.Select(c => c.Id).Distinct().Count());
        Assert.False(l.Cards.Single(c => c.Id == "players").On);       // the first copy wins
        Assert.True(l.Cards.Single(c => c.Id == "split").On);          // the split can't be turned off
        Assert.DoesNotContain(l.Cards, c => c.Id.Contains('<'));
        Assert.Equal("players", l.Cards[0].Id);                        // the saved order is kept
        Assert.Equal("auto", HomeLayout.Normalize(new HomeLayout { Columns = "7" }).Columns);
        Assert.Equal(Ids(HomeLayout.Default()), Ids(HomeLayout.Normalize(null)));
    }

    [Fact]
    public void Edit_from_the_page_is_validated()
    {
        var ex = Assert.Throws<ApiException>(() => HomeLayout.FromEdit(new HomeLayout { Columns = "3" }));
        Assert.Contains("Auto", ex.Message);
        Assert.Throws<ApiException>(() => HomeLayout.FromEdit(new HomeLayout { Cards = Enumerable.Range(0, 65).Select(i => new HomeCard { Id = "cabs" }).ToList() }));
        Assert.Equal("1", HomeLayout.FromEdit(new HomeLayout { Columns = "1", Cards = new() }).Columns);
    }

    [Fact]
    public void Only_a_layout_edit_is_saved_quietly()
    {
        Assert.True(new SettingsEdit { HomeLayout = HomeLayout.Default() }.OnlyHomeLayout());
        Assert.False(new SettingsEdit { HomeLayout = HomeLayout.Default(), OpenWebOnStart = true }.OnlyHomeLayout());
        Assert.False(new SettingsEdit().OnlyHomeLayout());
        var e = JsonSerializer.Deserialize<SettingsEdit>("{\"homeLayout\":{\"columns\":\"1\",\"cards\":[{\"id\":\"servers\",\"on\":false}]}}", ClientSettings.Json)!;
        Assert.True(e.OnlyHomeLayout());
        Assert.Equal("1", e.HomeLayout!.Columns);
    }

    [Fact]
    public void Layout_round_trips_through_client_json()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-home-" + Guid.NewGuid().ToString("N"));
        try
        {
            var s = new ClientSettings();
            var l = HomeLayout.Default();
            l.Columns = "1"; l.Cards.Reverse(); l.Cards.Single(c => c.Id == "versions").On = true;
            s.HomeLayout = l;
            s.Save(dir);
            var back = ClientSettings.Load(dir);
            Assert.Equal("1", back.HomeLayout.Columns);
            Assert.Equal("versions", back.HomeLayout.Cards[0].Id);
            Assert.True(back.HomeLayout.Cards[0].On);
            // an old client.json without homeLayout reads as the default
            File.WriteAllText(Path.Combine(dir, "client.json"), "{\"name\":\"x\"}");
            Assert.Equal(Ids(HomeLayout.Default()), Ids(ClientSettings.Load(dir).HomeLayout));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void Window_defaults_to_1240_by_800_and_fits_small_screens()
    {
        var big = new[] { new WindowPlacement.Area(0, 0, 1920, 1040, 1) };
        var f = WindowPlacement.FitTo(null, big);
        Assert.True(f.Center); Assert.Equal(1240, f.Width); Assert.Equal(800, f.Height); Assert.False(f.Maximized);
        // 1366 x 768 laptop at 100 %: the height is capped to the usable area
        var small = WindowPlacement.FitTo(null, new[] { new WindowPlacement.Area(0, 0, 1366, 728, 1) });
        Assert.Equal(1240, small.Width); Assert.Equal(728, small.Height);
        // 150 % scaling: usable area is 1280 x 693 window units
        var hi = WindowPlacement.FitTo(null, new[] { new WindowPlacement.Area(0, 0, 1920, 1040, 1.5) });
        Assert.Equal(1240, hi.Width); Assert.True(hi.Height <= 1040 / 1.5 + 0.01);
    }

    [Fact]
    public void Saved_window_comes_back_where_it_was_or_is_pulled_back_on_screen()
    {
        var two = new[] { new WindowPlacement.Area(0, 0, 1920, 1040, 1), new WindowPlacement.Area(1920, 0, 2560, 1400, 1) };
        var kept = WindowPlacement.FitTo(new WindowPlacement { X = 2000, Y = 100, Width = 1500, Height = 900, Maximized = true }, two);
        Assert.False(kept.Center); Assert.Equal(2000, kept.X); Assert.Equal(100, kept.Y); Assert.Equal(1500, kept.Width); Assert.True(kept.Maximized);
        // the second monitor is gone: centered on the primary one, size capped
        var gone = WindowPlacement.FitTo(new WindowPlacement { X = 2000, Y = 100, Width = 2400, Height = 1300 }, two.Take(1).ToList());
        Assert.True(gone.Center); Assert.Equal(1920, gone.Width); Assert.Equal(1040, gone.Height);
        // hanging off the right edge: moved back so all of it is visible
        var edge = WindowPlacement.FitTo(new WindowPlacement { X = 1500, Y = 900, Width = 1000, Height = 700 }, two.Take(1).ToList());
        Assert.Equal(920, edge.X); Assert.Equal(340, edge.Y);
    }

    [Fact]
    public void Window_placement_file_round_trips_and_ignores_junk()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-win-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.Null(WindowPlacement.Load(dir));
            new WindowPlacement { X = 10, Y = 20, Width = 1300, Height = 820, Maximized = true }.Save(dir);
            var p = WindowPlacement.Load(dir)!;
            Assert.Equal((10, 20, 1300.0, 820.0, true), (p.X, p.Y, p.Width, p.Height, p.Maximized));
            File.WriteAllText(Path.Combine(dir, WindowPlacement.FileName), "not json");
            Assert.Null(WindowPlacement.Load(dir));
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    [Fact]
    public void Web_window_uses_the_saved_placement()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.Client"))) d = d.Parent;
        var win = File.ReadAllText(Path.Combine(d!.FullName, "src", "Exvs2.Client", "WebWindow.cs"));
        Assert.Contains("MinWidth = WindowPlacement.MinWidth; MinHeight = WindowPlacement.MinHeight;", win);
        Assert.Contains("WindowPlacement.FitTo(saved, areas, primary)", win);
        Assert.Contains("protected override void OnClosing(WindowClosingEventArgs e)", win);
        Assert.DoesNotContain("Width = 1280; Height = 860", win);
    }

    [Fact]
    public void Home_page_has_the_customize_drawer_and_two_columns()
    {
        var html = Asset("home.html"); var js = Asset("home-layout.js"); var home = Asset("home.js"); var css = Asset("home.css");
        var la = html.IndexOf("src=\"/home-layout.js", StringComparison.Ordinal); Assert.True(la > 0 && la < html.IndexOf("src=\"/home.js", StringComparison.Ordinal), "home-layout.js loads before home.js");
        foreach (var id in new[] { "h-customize", "h-cust", "h-cust-cols", "h-cust-list", "h-cust-reset", "h-cust-done", "h-grid" }) Assert.Contains($"id=\"{id}\"", html);
        foreach (var w in new[] { "cabs", "quick", "log", "startup", "seats", "players", "servers", "help", "versions" }) Assert.Contains($"data-w=\"{w}\"", html);
        Assert.Contains("api(\"/api/op/settings\", { homeLayout: cur })", js);
        Assert.Contains("if (d.layout) homeLayout.set(d.layout);", home);
        Assert.Contains("@media (max-width:1059px){.home .h-grid[data-cols=auto]{grid-template-columns:minmax(0,1fr)}}", css);
        Assert.Contains("body[data-page=home] main", Asset("app.css"));
        Assert.DoesNotContain("innerHTML", js);
        // the page's default list matches the Client's
        foreach (var (id, on) in HomeLayout.Defaults) Assert.Contains($"[\"{id}\", {(on ? 1 : 0)}]", js);
        // flat look: no tilt or 3D
        foreach (var bad in new[] { "rotate", "perspective" }) { Assert.DoesNotContain(bad, js, StringComparison.OrdinalIgnoreCase); }
    }
}
