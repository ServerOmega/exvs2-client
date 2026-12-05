using System.Text;
using System.Text.Json;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-22] Status shows the hub connection; the Log page caps lines, appends incrementally, and pauses when hidden.</summary>
public class HubStatusAndLogPageTests
{
    static string Asset(string name) => Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(name)!);

    [Fact]
    public void Status_page_shows_hub_connection_state()
    {
        var js = Asset("app.js");
        Assert.Contains("function hubStateText", js);
        Assert.Contains("index.hub_not_used", js);
        Assert.Contains("Hub: not used", js);
        Assert.Contains("index.hub_connected", js);
        Assert.Contains("Hub: connected", js);
        Assert.Contains("index.hub_connecting", js);
        Assert.Contains("lm.hub", js);
        Assert.Contains("lm.hubLm", js);
        Assert.Contains("lm.rttMs", js);
        Assert.Contains("hubStateText(lm)", js);
        var en = Asset("i18n.en.json");
        using var doc = JsonDocument.Parse(en);
        Assert.Equal("Hub: connected", doc.RootElement.GetProperty("index.hub_connected").GetString());
        Assert.Equal("Hub: connecting…", doc.RootElement.GetProperty("index.hub_connecting").GetString());
        Assert.Equal("Hub: not used", doc.RootElement.GetProperty("index.hub_not_used").GetString());
    }

    [Fact]
    public void Log_page_caps_lines_appends_incrementally_and_pauses_when_hidden()
    {
        var js = Asset("app.js");
        var start = js.IndexOf("pages.logs = async", StringComparison.Ordinal);
        Assert.True(start >= 0, "pages.logs missing");
        var next = js.IndexOf("\npages.", start + 10, StringComparison.Ordinal);
        var block = next > start ? js[start..next] : js[start..];
        Assert.Contains("const CAP = 2000", block);
        Assert.Contains("document.hidden", block);
        Assert.Contains("visibilitychange", block);
        Assert.Contains("elBox.append(", block);
        Assert.Contains("hits.slice(-CAP)", block);
        Assert.Contains("nearBottom", block);
        // Must not still rebuild the whole log on every poll as the only path.
        Assert.DoesNotContain("const poll = async () => { const got = await api(\"/api/op/logs?after=\" + after); if (got.length) { lines.push(...got); after = got[got.length - 1].seq; if (lines.length > 2000) lines.splice(0, lines.length - 2000); draw(); } };", block);
    }
}
