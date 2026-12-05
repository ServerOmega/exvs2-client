using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Core.Migration;
using Exvs2.CardServer.Core.Storage;

namespace Exvs2.CardServer.Core.Stats;

public sealed record OldSection(string Name, string UsedIn, int Rows, IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string>> Sample);
public sealed record RoomDefaults(string Name, string Kind, string Mode);

/// <summary>
/// [2026-11-19] One card's old-server sections that the game has no field for (kept in legacy_cards.extra by the
/// import), for the read-only "Old server data" list on My card, plus the old private room setting as starting values
/// for a new custom room. Row ids, card / room links, times and anything that looks like an address or secret are
/// left out.
/// </summary>
public sealed partial class OldServerData(Database db)
{
    public const int MaxRows = 50;
    public const int MaxColumns = 24;

    [GeneratedRegex(@"^(Id|CardId|PilotId|.*CardId|PrivateMatchRoomSettingId|ParticipatedPrivateRoomId|CreateTime|UpdateTime)$|Token|Secret|Password|AccessCode|Chip|Session|Ip$|IpAddress|Url$", RegexOptions.IgnoreCase)]
    private static partial Regex Hidden();

    private JsonObject? Tables(long cardId)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT extra FROM legacy_cards WHERE card_id = $c";
        cmd.Parameters.AddWithValue("$c", cardId);
        if (cmd.ExecuteScalar() is not string s) return null;
        try { return (JsonNode.Parse(s) as JsonObject)?["tables"] as JsonObject; } catch (System.Text.Json.JsonException) { return null; }
    }

    public IReadOnlyList<OldSection> Sections(long cardId)
    {
        var list = new List<OldSection>();
        if (Tables(cardId) is not { } tables) return list;
        foreach (var (t, node) in tables.OrderBy(kv => LegacyImport.SectionName(kv.Key) ?? kv.Key, StringComparer.Ordinal))
        {
            if (LegacyImport.SectionName(t) is not { } name || node is not JsonArray arr) continue;
            var rows = arr.OfType<JsonObject>().ToList();
            var cols = rows.SelectMany(r => r.Select(kv => kv.Key)).Distinct().Where(k => !Hidden().IsMatch(k)).Take(MaxColumns).ToList();
            var sample = rows.Take(MaxRows).Select(r => (IReadOnlyList<string>)cols.Select(k => Cell(r[k])).ToList()).ToList();
            list.Add(new OldSection(name, LegacyImport.UsedIn(t), rows.Count, cols, sample));
        }
        return list;
    }

    public RoomDefaults? Room(long cardId)
    {
        var row = (Tables(cardId)?["exvs2ob_private_match_room"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault();
        if (row is null) return null;
        var name = Cell(row["TagName"]).Trim();
        if (name.Length > 24) name = name[..24];
        return new RoomDefaults(name, Num(row["TagType"]) == 4 ? "public" : "private", Num(row["MatchingType"]) == 2 ? "team" : "solo");
    }

    private static long Num(JsonNode? n) => n is JsonValue v && (v.TryGetValue<long>(out var l) || (v.TryGetValue<string>(out var s) && long.TryParse(s, out l))) ? l : 0;
    private static string Cell(JsonNode? n)
    {
        var s = n switch { null => "", JsonValue v when v.TryGetValue<string>(out var str) => str, _ => n.ToJsonString() };
        return s.Length > 80 ? s[..80] + "…" : s;
    }
}
