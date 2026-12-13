using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Local.Update;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-10 update banner] When the big top banner shows, and what its one button does on each kind of install.</summary>
public class UpdateBannerTests
{
    static AppVersion V(string s) => AppVersion.Parse(s);

    static UpdateStatus St(UpdateState state, string? available, string current = "0.1.0-pre.10", string? page = null) =>
        new(state, "", current, available, null, false, page, DateTimeOffset.Now, null);

    static AppInstall Inst(PackageKind kind) => new()
    {
        FlatpakId = kind == PackageKind.Flatpak ? AppInstall.FlatpakIdDefault : null,
        AppImagePath = kind == PackageKind.AppImage ? "/home/p/EXVS2-Client.AppImage" : null,
        PackageEnv = kind == PackageKind.Pacman ? "aur" : null,
        ProcessPath = kind == PackageKind.Pacman ? "/opt/exvs2-client/exvs2-client" : "/home/p/client/exvs2-client",
        BaseDirectory = kind == PackageKind.Pacman ? "/opt/exvs2-client" : "/home/p/client",
        Home = "/home/p",
        ExeDirWritable = kind != PackageKind.System,
        IsWindows = false,
    };

    [Theory]
    [InlineData(UpdateState.Available)]
    [InlineData(UpdateState.Downloading)]
    [InlineData(UpdateState.Ready)]
    public void Shows_for_a_newer_client_release(UpdateState state)
    {
        var b = UpdateBanner.Compute(St(state, "0.1.0-pre.11"), V("0.1.0-pre.10"), notify: true, updatesOff: false, selfUpdate: true, Inst(PackageKind.Portable));
        Assert.True(b.Show);
        Assert.Equal("0.1.0-pre.11", b.Version);
        Assert.Equal(UpdateBanner.ActUpdate, b.Action);
    }

    [Theory]
    [InlineData(UpdateState.Idle)]
    [InlineData(UpdateState.Checking)]
    [InlineData(UpdateState.UpToDate)]
    [InlineData(UpdateState.Failed)]
    [InlineData(UpdateState.Off)]
    [InlineData(UpdateState.NoReleases)]
    public void Hidden_when_no_newer_release_is_known(UpdateState state)
    {
        Assert.False(UpdateBanner.Compute(St(state, null), V("0.1.0-pre.10"), true, false, true, Inst(PackageKind.Portable)).Show);
    }

    [Theory]
    [InlineData("0.1.0-pre.10")]   // same
    [InlineData("0.1.0-pre.9")]    // older
    [InlineData("0.1.0-pre.2")]    // older, numeric pre-release compare (2 < 10)
    [InlineData("not a version")]
    public void Hidden_when_the_found_version_is_not_newer(string found)
    {
        Assert.False(UpdateBanner.Compute(St(UpdateState.Available, found), V("0.1.0-pre.10"), true, false, true, Inst(PackageKind.Portable)).Show);
    }

    [Fact]
    public void A_stable_release_is_newer_than_its_pre_release()
    {
        Assert.True(UpdateBanner.Compute(St(UpdateState.Ready, "0.1.0"), V("0.1.0-pre.10"), true, false, true, Inst(PackageKind.Portable)).Show);
    }

    [Fact]
    public void Hidden_when_the_banner_setting_or_updates_are_off_or_there_is_no_status()
    {
        Assert.False(UpdateBanner.Compute(St(UpdateState.Ready, "0.1.0-pre.11"), V("0.1.0-pre.10"), notify: false, updatesOff: false, selfUpdate: true, Inst(PackageKind.Portable)).Show);
        Assert.False(UpdateBanner.Compute(St(UpdateState.Ready, "0.1.0-pre.11"), V("0.1.0-pre.10"), notify: true, updatesOff: true, selfUpdate: true, Inst(PackageKind.Portable)).Show);
        Assert.False(UpdateBanner.Compute(null, V("0.1.0-pre.10"), true, false, true, Inst(PackageKind.Portable)).Show);
    }

    [Fact]
    public void While_installing_the_banner_only_says_it_is_updating()
    {
        var b = UpdateBanner.Compute(St(UpdateState.Installing, "0.1.0-pre.11"), V("0.1.0-pre.10"), true, false, true, Inst(PackageKind.Portable));
        Assert.True(b.Show);
        Assert.Equal(UpdateBanner.ActWait, b.Action);
    }

    [Theory]
    [InlineData(PackageKind.AppImage, "appimage", null)]
    [InlineData(PackageKind.Flatpak, "flatpak", "flatpak update org.serveromega.Exvs2Client")]
    [InlineData(PackageKind.Pacman, "pacman", "pacman -Syu exvs2-client")]
    public void Packaged_linux_copies_get_one_line_on_how_to_update(PackageKind kind, string how, string? command)
    {
        var b = UpdateBanner.Compute(St(UpdateState.Available, "0.1.0-pre.11"), V("0.1.0-pre.10"), true, false, selfUpdate: false, Inst(kind));
        Assert.True(b.Show);
        Assert.Equal(UpdateBanner.ActInstructions, b.Action);
        Assert.Equal(how, b.How);
        Assert.Equal(command, b.Command);
    }

    [Fact]
    public void A_developer_build_that_cant_replace_itself_gets_the_release_page_line()
    {
        var b = UpdateBanner.Compute(St(UpdateState.Available, "0.1.0-pre.11"), V("0.1.0-pre.10"), true, false, selfUpdate: false, Inst(PackageKind.Portable));
        Assert.Equal(UpdateBanner.ActInstructions, b.Action);
        Assert.Equal("dev", b.How);
    }

    [Fact]
    public void The_release_page_link_is_only_used_when_it_is_https()
    {
        Assert.Equal("https://example.invalid/r", UpdateBanner.Compute(St(UpdateState.Available, "0.1.0-pre.11", page: "https://example.invalid/r"), V("0.1.0-pre.10"), true, false, false, Inst(PackageKind.AppImage)).Page);
        Assert.Null(UpdateBanner.Compute(St(UpdateState.Available, "0.1.0-pre.11", page: "javascript:alert(1)"), V("0.1.0-pre.10"), true, false, false, Inst(PackageKind.AppImage)).Page);
    }
}

/// <summary>[2026-12-10 update banner] The page side: big banner at the very top, one button, dismiss through the Client, all languages.</summary>
public class UpdateBannerPageTests
{
    static string Find(string f)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null) { var p = Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Web", "wwwroot", f); if (File.Exists(p)) return p; d = d.Parent; }
        throw new FileNotFoundException(f);
    }

    [Fact]
    public void The_page_draws_the_big_banner_at_the_top_with_one_button_and_a_session_dismiss()
    {
        var js = File.ReadAllText(Find("app.js"));
        var block = js[js.IndexOf("let topUpdateShown", StringComparison.Ordinal)..js.IndexOf("// [2026-12-03] Matchmaker refused", StringComparison.Ordinal)];
        Assert.Contains("document.body.insertBefore(box, want)", block);
        Assert.Contains("A new version of the Client is available (v{0})", block);
        Assert.Contains("/api/op/update/install", block);
        Assert.Contains("/api/op/update/banner/dismiss", block);
        Assert.DoesNotContain("localStorage", block.Replace("sessionStorage", ""));   // only the viewer's own tab dismiss uses sessionStorage
        // everyone sees the banner: it is no longer gated on operatorAccess
        Assert.Contains("const b = st ? st.updateBanner : null;", block);
        Assert.DoesNotContain("st.operatorAccess ? st.updateBanner", block);
        // Update only for the operator; a non-operator's Dismiss is local to the tab and never calls the Client
        Assert.Contains("if (b.action === \"update\" && op) {", block);
        Assert.Contains("sessionStorage.setItem(TOP_UPDATE_LOCAL, version)", block);
        Assert.Contains("(!op && !b.offline && topUpdateLocalDismissed(b.version))", block);   // [2026-12-13] the offline banner can't be hidden
        Assert.DoesNotContain("innerHTML", block);
        foreach (var bad in new[] { "roll" + "back", "fixes" })
            Assert.DoesNotContain(bad, block, StringComparison.OrdinalIgnoreCase);
        var css = File.ReadAllText(Find("app.css"));
        var rule = css[css.IndexOf(".top-update-banner{", StringComparison.Ordinal)..];
        rule = rule[..rule.IndexOf("html.embed .top-update-banner", StringComparison.Ordinal)];
        Assert.Contains("var(--brand)", rule);
        Assert.Contains("var(--accent)", rule);
        Assert.Contains("M PLUS 1p", rule);
        Assert.DoesNotContain("gradient", rule);
        Assert.DoesNotContain("transform", rule);
    }

    [Fact]
    public void Banner_texts_exist_in_every_language()
    {
        foreach (var loc in new[] { "en", "ja", "ko", "zh-Hant", "zh-Hans" })
        {
            var t = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Find("i18n/" + loc + ".json")))!.AsObject();
            foreach (var k in new[] { "text", "button", "updating", "downloading", "installing", "confirm", "confirm_download", "not_ready", "release_page", "dev", "dismiss", "dismiss_title", "dismiss_tab_title" })
                Assert.False(string.IsNullOrWhiteSpace(t["extra.update_banner_" + k]?.GetValue<string>()), loc + " " + k);
        }
    }
}

/// <summary>[2026-12-10] The banner is for everyone who opens the web UI; Update and the Client-side Dismiss stay operator-only.</summary>
public class UpdateBannerEveryoneTests
{
    [Fact]
    public async Task Status_carries_the_banner_for_non_operators_and_dismiss_and_install_refuse_them()
    {
        await using var c = await TestClient.Start();
        // Not this PC (foreign Host = not operator) and no CSRF header.
        foreach (var path in new[] { "api/op/update/banner/dismiss", "api/op/update/install" })
        {
            var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent("{\"version\":\"0.1.0-pre.11\"}", System.Text.Encoding.UTF8, "application/json") };
            req.Headers.Host = "evil.example";
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await c.Http.SendAsync(req)).StatusCode);
            using var bare = new HttpClient { BaseAddress = c.Http.BaseAddress };
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await bare.PostAsync(path, new StringContent("{}", System.Text.Encoding.UTF8, "application/json"))).StatusCode);
        }
        var st = new HttpRequestMessage(HttpMethod.Get, "api/status"); st.Headers.Host = "evil.example";
        var stj = System.Text.Json.Nodes.JsonNode.Parse(await (await c.Http.SendAsync(st)).Content.ReadAsStringAsync())!.AsObject();
        Assert.False(stj["operatorAccess"]!.GetValue<bool>());
        Assert.True(stj.ContainsKey("updateBanner"), "non-operators get the banner field too");
    }

    [Fact]
    public void The_operators_dismiss_hides_the_banner_for_the_operator_only()
    {
        // The status endpoint asks for the dismissed banner back for viewers who aren't the operator.
        var web = File.ReadAllText(FindSrc("src", "Exvs2.CardServer", "Web", "ClientWeb.cs"));
        Assert.Contains("updateBanner = !rt.ServerProfile ? rt.UpdateBanner(includeDismissed: !op) : null,", web);
        var rt = File.ReadAllText(FindSrc("src", "Exvs2.CardServer", "Web", "ClientRuntime.cs"));
        Assert.Contains("return !includeDismissed && b.Show && b.Version == _bannerDismissed ? b with { Show = false } : b;", rt);
    }

    static string FindSrc(params string[] parts)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null) { var p = Path.Combine(new[] { d.FullName }.Concat(parts).ToArray()); if (File.Exists(p)) return p; d = d.Parent; }
        throw new FileNotFoundException(string.Join("/", parts));
    }
}
