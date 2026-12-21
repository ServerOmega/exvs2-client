using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-20 players list P2P ping] Each Players list row can show the P2P ping between this Client and that player:
/// measured when the matchmaker has a measured sample, else estimated (marked with ~).</summary>
public sealed class PlayerListP2pTests
{
    private const string KeyA = "0123456789abcdef0123456789abcdef", KeyB = "fedcba9876543210fedcba9876543210";

    private static PlayerRow Row(string name, string? key = null, int? rtt = null)
    {
        var o = new JsonObject { ["name"] = name, ["state"] = "idle", ["connection"] = "wired", ["quality"] = "stable" };
        if (key is not null) o["profileKey"] = key;
        // parsed JSON, as a real reply arrives (numbers built in code aren't read as integers)
        var text = o.ToJsonString();
        var parsed = JsonNode.Parse(rtt is int r ? text[..^1] + ",\"bars\":4,\"rttMs\":" + r + "}" : text)!.AsObject();
        return PlayerListClient.Clean(parsed);
    }

    private static P2pListAnswer Ans(string json) => P2pListAnswer.FromReply(JsonNode.Parse(json));

    [Fact]
    public void The_p2p_list_is_read_and_cleaned_and_a_reply_without_it_is_unsupported()
    {
        Assert.False(P2pListAnswer.FromReply(null).Supported);
        Assert.False(Ans("{\"ok\":true,\"enabled\":false}").Supported);          // older matchmaker
        Assert.False(Ans("{\"p2p\":5}").Supported);
        var a = Ans("{\"enabled\":false,\"p2p\":[{\"name\":\"CHAR\",\"profileKey\":\"" + KeyA + "\",\"ms\":42,\"measured\":true,\"ageSeconds\":130},"
            + "{\"name\":\"SAYLA\",\"ms\":70.4,\"measured\":false,\"ageSeconds\":9},{\"name\":\"BAD\",\"ms\":9000},{\"profileKey\":\"nope\",\"ms\":5},7]}");
        Assert.True(a.Supported);
        Assert.Equal(2, a.Entries.Count);
        Assert.Equal(new P2pListAnswer.Entry("CHAR", KeyA, 42, true, 130), a.Entries[0]);
        Assert.Equal(new P2pListAnswer.Entry("SAYLA", null, 70, false, null), a.Entries[1]);   // an estimate has no age
        // the filter note still reads the same reply
        Assert.Null(FilterAnswer.FromReply(JsonNode.Parse("{\"enabled\":false,\"p2p\":[]}")));
    }

    [Fact]
    public void Rows_get_the_measured_ping_first_then_the_estimate_and_own_cards_get_none()
    {
        var rows = new[] { Row("ME", KeyB, 20), Row("CHAR", KeyA, 30), Row("SAYLA", rtt: 50), Row("TWIN"), Row("TWIN"), Row("NONE") };
        var a = Ans("{\"p2p\":[{\"name\":\"CHAR\",\"profileKey\":\"" + KeyA + "\",\"ms\":42,\"measured\":true,\"ageSeconds\":12},"
            + "{\"name\":\"SAYLA\",\"ms\":71,\"measured\":false},{\"name\":\"TWIN\",\"ms\":10,\"measured\":true}]}");
        var got = PlayerListP2p.Apply(rows, new P2pListAnswer?[] { a }, new HashSet<string> { KeyB }, new HashSet<string>());
        var me = got.Single(r => r.Name == "ME");
        Assert.Null(me.P2pMs);
        var ch = got.Single(r => r.Name == "CHAR");
        Assert.Equal((42, true, (int?)12), (ch.P2pMs, ch.P2pMeasured, ch.P2pAgeSeconds));
        var sa = got.Single(r => r.Name == "SAYLA");
        Assert.Equal((71, false), (sa.P2pMs, sa.P2pMeasured));
        Assert.All(got.Where(r => r.Name is "TWIN" or "NONE"), r => Assert.Null(r.P2pMs));   // TWIN: two rows, can't tell which
    }

    [Fact]
    public void Several_cards_prefer_a_measured_ping_then_the_lowest()
    {
        var rows = new[] { Row("CHAR", KeyA) };
        var est = Ans("{\"p2p\":[{\"name\":\"CHAR\",\"profileKey\":\"" + KeyA + "\",\"ms\":30,\"measured\":false}]}");
        var meas = Ans("{\"p2p\":[{\"name\":\"CHAR\",\"profileKey\":\"" + KeyA + "\",\"ms\":55,\"measured\":true}]}");
        var r = Assert.Single(PlayerListP2p.Apply(rows, new P2pListAnswer?[] { est, meas }, new HashSet<string>(), new HashSet<string>()));
        Assert.Equal((55, true), (r.P2pMs, r.P2pMeasured));
    }

    [Fact]
    public void An_older_matchmaker_gets_an_estimate_made_here_from_both_pings_to_the_server()
    {
        var rows = new[] { Row("ME", KeyB, 20), Row("CHAR", KeyA, 30), Row("NORTT", rtt: null) };
        var old = Ans("{\"ok\":true,\"enabled\":true,\"blocked\":[]}");
        var got = PlayerListP2p.Apply(rows, new P2pListAnswer?[] { old }, new HashSet<string> { KeyB }, new HashSet<string>(), ownServerRtt: 25);
        Assert.Null(got.Single(r => r.Name == "ME").P2pMs);
        var ch = got.Single(r => r.Name == "CHAR");
        Assert.Equal((55, false), (ch.P2pMs, ch.P2pMeasured));
        Assert.Null(got.Single(r => r.Name == "NORTT").P2pMs);
        // no ping of our own: nothing
        Assert.All(PlayerListP2p.Apply(rows, new P2pListAnswer?[] { old }, new HashSet<string>(), new HashSet<string>()), r => Assert.Null(r.P2pMs));
        // a newer matchmaker that left a row out means it doesn't know: no estimate made here
        Assert.All(PlayerListP2p.Apply(rows, new P2pListAnswer?[] { Ans("{\"p2p\":[]}") }, new HashSet<string>(), new HashSet<string>(), 25), r => Assert.Null(r.P2pMs));
    }

    [Fact]
    public void The_page_gets_the_fields_and_the_labels_are_in_every_language_table()
    {
        var json = JsonSerializer.Serialize(Row("CHAR") with { P2pMs = 42, P2pMeasured = true, P2pAgeSeconds = 3 }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("\"p2pMs\":42", json);
        Assert.Contains("\"p2pMeasured\":true", json);
        Assert.DoesNotContain("p2p", JsonSerializer.Serialize(Row("CHAR"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        Assert.Contains("p.p2pMs", js);
        Assert.Contains("`~${v} ms P2P`", js);
        foreach (var loc in new[] { "en", "es", "ja", "ko", "pt", "zh-Hans", "zh-Hant" })
        {
            var t = JsonNode.Parse(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!.AsObject();
            foreach (var k in new[] { "extra.pl_p2p_ms", "extra.pl_p2p_est_ms", "extra.pl_p2p_meas_tip", "extra.pl_p2p_meas_ago_tip", "extra.pl_p2p_est_tip" })
                Assert.False(string.IsNullOrWhiteSpace(t[k]?.GetValue<string>()), loc + " " + k);
        }
    }
}
