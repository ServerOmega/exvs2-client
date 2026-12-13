using Exvs2.CardServer.Http;

namespace Exvs2.CardServer.Web;

/// <summary>[2026-12-13 Home facelift] Which cards the Home page shows, in what order, and in how many columns. Saved in
/// client.json (Settings) so the Client's own window and a browser on this PC share one layout. The list is the order of
/// the cards; the "split" entry marks where the right column starts in the two-column layout (ignored in one column).</summary>
public sealed class HomeLayout
{
    public const string Auto = "auto", Two = "2", One = "1", Split = "split";
    public static readonly string[] ColumnChoices = { Auto, Two, One };

    /// <summary>Every card Home knows, in the default order, with its default on/off. Players and Servers start the right column.</summary>
    public static readonly (string Id, bool On)[] Defaults =
    {
        ("cabs", true), ("quick", true), ("log", true), ("startup", false), ("seats", false),
        (Split, true),
        ("players", true), ("servers", true), ("help", true), ("versions", false),
    };

    public string Columns { get; set; } = Auto;
    public List<HomeCard> Cards { get; set; } = Defaults.Select(d => new HomeCard { Id = d.Id, On = d.On }).ToList();

    public static HomeLayout Default() => new() { Columns = Auto, Cards = Defaults.Select(d => new HomeCard { Id = d.Id, On = d.On }).ToList() };

    /// <summary>Known cards only, each once (first wins); cards a newer build added are put back in their default place
    /// with their default on/off. The split is always on. Columns outside auto / 2 / 1 read as auto.</summary>
    public static HomeLayout Normalize(HomeLayout? x)
    {
        if (x is null) return Default();
        var known = Defaults.ToDictionary(d => d.Id, d => d.On, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<HomeCard>();
        foreach (var c in x.Cards ?? new())
        {
            var id = (c?.Id ?? "").Trim().ToLowerInvariant();
            if (!known.ContainsKey(id) || !seen.Add(id)) continue;
            list.Add(new HomeCard { Id = id, On = id == Split || c!.On });
        }
        for (var i = 0; i < Defaults.Length; i++)
        {
            var (id, on) = Defaults[i];
            if (seen.Contains(id)) continue;
            // after the nearest earlier default card that is in the list, else at the start
            var at = 0;
            for (var j = i - 1; j >= 0; j--) { var k = list.FindIndex(c => c.Id == Defaults[j].Id); if (k >= 0) { at = k + 1; break; } }
            list.Insert(at, new HomeCard { Id = id, On = on });
            seen.Add(id);
        }
        return new HomeLayout { Columns = NormalizeColumns(x.Columns) ?? Auto, Cards = list };
    }

    /// <summary>auto / 2 / 1 (a few spellings), or null for anything else.</summary>
    public static string? NormalizeColumns(string? v)
    {
        var s = (v ?? "").Trim().ToLowerInvariant();
        return s switch { "" or "auto" => Auto, "2" or "two" => Two, "1" or "one" => One, _ => null };
    }

    /// <summary>A layout sent by the web page: refused (400) when the column choice is unknown or the list is oversized.</summary>
    public static HomeLayout FromEdit(HomeLayout edit)
    {
        if (NormalizeColumns(edit.Columns) is null) throw new ApiException(400, "home_layout", "Pick Auto, 2 columns or 1 column.");
        if ((edit.Cards?.Count ?? 0) > 64) throw new ApiException(400, "home_layout", "Too many Home cards.");
        return Normalize(edit);
    }
}

public sealed class HomeCard
{
    public string Id { get; set; } = "";
    public bool On { get; set; } = true;
}
