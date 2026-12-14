using System.Text.RegularExpressions;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-13 picture packs] The pages ask for pictures by the folder layout of the earlier picture packs
/// (mobile_suits/&lt;id&gt;.webp, navis/..., Badge/&lt;id&gt;.png, cost/..., titles/..., mastery/mobile_suit/...,
/// player_level/&lt;variant&gt;/&lt;level&gt;.webp). The 1.13.5 picture pack moved some of them: mobilesuit/&lt;id&gt;_0.webp,
/// navigators/..., badge/&lt;id&gt;.webp, common/cost/..., title/texts/..., mobilesuit/mastery/..., player_level/&lt;level&gt;.webp.
/// This maps a requested path to the same picture in the other layout, both ways, so either pack works and the old
/// paths keep working. Only the folder and file names (which are IDs) are used; no pictures are bundled.
/// </summary>
public static class PicturePackAliases
{
    private const RegexOptions O = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private static readonly (Regex From, Func<Match, string[]> To)[] Rules =
    {
        // suits
        (new Regex(@"^mobile_suits/(\d+)\.webp$", O), m => new[] { $"mobilesuit/{m.Groups[1].Value}_0.webp" }),
        (new Regex(@"^mobilesuit/(\d+)_0\.webp$", O), m => new[] { $"mobile_suits/{m.Groups[1].Value}.webp" }),
        // suit skins
        (new Regex(@"^ms_skins/(\d+_\d+)\.webp$", O), m => new[] { $"mobilesuit/skins/{m.Groups[1].Value}.webp" }),
        (new Regex(@"^mobilesuit/skins/(\d+_\d+)\.webp$", O), m => new[] { $"ms_skins/{m.Groups[1].Value}.webp" }),
        // navigators, with or without a costume
        (new Regex(@"^navis/(\d+)\.webp$", O), m => new[] { $"navigators/{m.Groups[1].Value}_0.webp" }),
        (new Regex(@"^navis/(\d+_\d+)\.webp$", O), m => new[] { $"navigators/{m.Groups[1].Value}.webp" }),
        (new Regex(@"^navigators/(\d+)_0\.webp$", O), m => new[] { $"navis/{m.Groups[1].Value}.webp" }),
        (new Regex(@"^navigators/(\d+_[1-9]\d*)\.webp$", O), m => new[] { $"navis/{m.Groups[1].Value}.webp" }),
        // badges
        (new Regex(@"^Badge/(\d+)\.png$", O), m => new[] { $"badge/{m.Groups[1].Value}.webp", $"badges/{m.Groups[1].Value}.webp" }),
        (new Regex(@"^badges/(\d+)\.webp$", O), m => new[] { $"badge/{m.Groups[1].Value}.webp" }),
        (new Regex(@"^badge/(\d+)\.webp$", O), m => new[] { $"Badge/{m.Groups[1].Value}.png", $"badges/{m.Groups[1].Value}.webp" }),
        // cost icons
        (new Regex(@"^cost/(\d+)\.webp$", O), m => new[] { $"common/cost/{m.Groups[1].Value}.webp" }),
        (new Regex(@"^common/cost/(\d+)\.webp$", O), m => new[] { $"cost/{m.Groups[1].Value}.webp" }),
        // title texts
        (new Regex(@"^titles/(\d+)\.webp$", O), m => new[] { $"title/texts/{m.Groups[1].Value}.webp" }),
        (new Regex(@"^title/texts/(\d+)\.webp$", O), m => new[] { $"titles/{m.Groups[1].Value}.webp" }),
        // suit mastery
        (new Regex(@"^mastery/mobile_suit/(\d+)\.webp$", O), m => new[] { $"mobilesuit/mastery/{m.Groups[1].Value}.webp" }),
        (new Regex(@"^mobilesuit/mastery/(\d+)\.webp$", O), m => new[] { $"mastery/mobile_suit/{m.Groups[1].Value}.webp" }),
        // player level: the variant folder is gone in the newer pack
        (new Regex(@"^player_level/(\d+)/(\d+)\.webp$", O), m => new[] { $"player_level/{m.Groups[2].Value}.webp" }),
        (new Regex(@"^player_level/(\d+)\.webp$", O), m => new[] { $"player_level/0/{m.Groups[1].Value}.webp" }),
    };

    /// <summary>Other paths that hold the same picture, in order. Empty when the path has no other layout.</summary>
    public static IReadOnlyList<string> For(string? rel)
    {
        if (string.IsNullOrWhiteSpace(rel) || rel.Length > 260) return Array.Empty<string>();
        var r = rel.Replace('\\', '/').TrimStart('/');
        foreach (var (from, to) in Rules)
        {
            var m = from.Match(r);
            if (m.Success) return to(m);
        }
        return Array.Empty<string>();
    }
}
