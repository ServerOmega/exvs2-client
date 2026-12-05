using System.Text.Json.Nodes;
using Exvs2.CardServer.AdminProto.Json;
using Exvs2.CardServer.AdminProto.Validation;

namespace Exvs2.CardServer.AdminProto.Tests;

public class JsonAndTextTests
{
    [Fact]
    public void MergePatch_merges_objects_replaces_arrays_and_null_removes()
    {
        var target = JsonNode.Parse("""{"a":{"b":1,"c":2},"list":[1,2,3],"keep":true}""");
        var patch = JsonNode.Parse("""{"a":{"b":9,"c":null},"list":[4]}""");
        var r = MergePatch.Apply(target, patch)!.ToJsonString();
        Assert.Equal("""{"a":{"b":9},"list":[4],"keep":true}""", r);
        Assert.Equal("""{"a":{"b":1,"c":2},"list":[1,2,3],"keep":true}""", target!.ToJsonString()); // input untouched
    }

    [Fact]
    public void Diff_lists_changed_leaves_with_paths()
    {
        var a = JsonNode.Parse("""{"p":{"n":"A","x":1},"l":[{"s":1}]}""");
        var b = JsonNode.Parse("""{"p":{"n":"B","x":1},"l":[{"s":1},{"s":2}]}""");
        var d = JsonDiff.Diff(a, b);
        Assert.Equal(2, d.Count);
        Assert.Contains(d, c => c.Path == "p.n" && c.Before == "\"A\"" && c.After == "\"B\"");
        Assert.Contains(d, c => c.Path == "l[1].s" && c.Before is null && c.After == "2");
    }

    [Fact]
    public void Diff_of_equal_trees_is_empty() =>
        Assert.Empty(JsonDiff.Diff(JsonNode.Parse("""{"a":[1,2]}"""), JsonNode.Parse("""{"a":[1,2]}""")));

    [Theory]
    [InlineData("ACE", true)]
    [InlineData("あいうえお", true)]
    [InlineData("ｱｲｳ", true)]
    [InlineData("ＡＣＥ★", true)]
    [InlineData("TWELVE CHARS", true)]
    [InlineData("THIRTEENCHARS", false)]
    [InlineData("", false)]
    [InlineData(" ACE", false)]
    [InlineData("ACE ", false)]
    [InlineData("A\tB", false)]
    [InlineData("漢字", false)]
    [InlineData("A\"B", false)]
    [InlineData("😀", false)]
    public void Player_name_rule(string name, bool ok) =>
        Assert.Equal(ok, TextRules.Check(name, 1, TextRules.PlayerNameMax) is null);

    [Fact]
    public void Length_counts_text_elements_not_utf16_units() =>
        Assert.Equal(1, TextRules.Length("😀"));
}
