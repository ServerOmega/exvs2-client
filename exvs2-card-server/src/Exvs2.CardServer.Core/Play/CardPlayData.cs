using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Storage;
using Exvs2.CardServer.Protocol.Game;
using Microsoft.Data.Sqlite;

namespace Exvs2.CardServer.Core.Play;

/// <summary>
/// CPU triad partner and triad course scores. The IB LoadCard block has no dedicated fields for these, so they live
/// in card_play_data (JSON). Imported old-server rows seed the store once; later VSC results only raise a course's
/// high score when a mapping is clear (scene id or stage number). Owner edits replace the partner; scores are view-only
/// from the web UI.
/// </summary>
public sealed class CardPlayData(Database db)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed class Partner
    {
        public uint SuitId { get; set; }
        public uint BurstType { get; set; }
        public uint CpuLevel { get; set; }
        public uint Armor { get; set; }
        public uint Skill1 { get; set; }
        public uint Skill2 { get; set; }
        public string Name { get; set; } = "";
    }

    public sealed class Course
    {
        public uint CourseId { get; set; }
        public uint ClearTime { get; set; }
        public uint HighScore { get; set; }
        public uint WantedDefeated { get; set; }
        public uint TargetDefeated { get; set; }
    }

    public sealed class Triad
    {
        public Partner Partner { get; set; } = new();
        public List<Course> Courses { get; set; } = new();
    }

    public Triad Get(long cardId, JsonObject? legacyTables = null)
    {
        using var c = db.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT triad FROM card_play_data WHERE card_id = $c";
        cmd.Parameters.AddWithValue("$c", cardId);
        if (cmd.ExecuteScalar() is string s)
        {
            try { return JsonSerializer.Deserialize<Triad>(s, Json) ?? new Triad(); }
            catch (JsonException) { return new Triad(); }
        }
        var seeded = Seed(legacyTables);
        Put(c, null, cardId, seeded);
        return seeded;
    }

    public Triad SetPartner(long cardId, Partner partner, JsonObject? legacyTables = null)
    {
        partner.Name = (partner.Name ?? "").Trim();
        if (partner.Name.Length > 12) partner.Name = partner.Name[..12];
        if (partner.Name.Any(char.IsControl)) throw new ArgumentException("Partner name cannot contain control characters.");
        if (partner.SuitId > 9999 || partner.BurstType > 15 || partner.CpuLevel > 10 || partner.Armor > 100)
            throw new ArgumentOutOfRangeException(nameof(partner), "Partner values are out of range.");
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var cur = GetTx(c, tx, cardId) ?? Seed(legacyTables);
        cur.Partner = partner;
        Put(c, tx, cardId, cur);
        tx.Commit();
        return cur;
    }

    /// <summary>After a CPU/triad result is applied: remember the partner suit if the result named one, and raise the
    /// course high score when the result has a score for a course id (scene_id, else stage_num).</summary>
    public void ApplyVsc(long cardId, Request.Types.SaveVscResult save)
    {
        var r = save.Result;
        if (r is null) return;
        using var c = db.Open();
        using var tx = c.BeginTransaction();
        var cur = GetTx(c, tx, cardId) ?? new Triad();
        if (r.Partner is { } p && p.MstMobileSuitId != 0 && cur.Partner.SuitId == 0)
            cur.Partner.SuitId = p.MstMobileSuitId;
        uint courseId = r.SceneId != 0 ? r.SceneId : r.StageNum;
        if (courseId != 0 && r.SceneScore != 0)
        {
            var row = cur.Courses.FirstOrDefault(x => x.CourseId == courseId);
            if (row is null) { row = new Course { CourseId = courseId }; cur.Courses.Add(row); }
            if (r.SceneScore > row.HighScore) row.HighScore = r.SceneScore;
        }
        Put(c, tx, cardId, cur);
        tx.Commit();
    }

    public static Triad Seed(JsonObject? tables)
    {
        var t = new Triad();
        if (tables is null) return t;
        var partner = First(tables, "exvs2ob_triad_partner");
        if (partner is not null)
        {
            t.Partner.SuitId = U(partner, "MstMobileSuitId", "MobileSuitId", "MsId");
            t.Partner.BurstType = U(partner, "BurstType");
            t.Partner.CpuLevel = U(partner, "CpuLevel", "ArmorLevel");
            t.Partner.Armor = U(partner, "Armor", "ArmorLevel");
            t.Partner.Skill1 = U(partner, "Skill1", "SkillId1");
            t.Partner.Skill2 = U(partner, "Skill2", "SkillId2");
            t.Partner.Name = S(partner, "TriadTeamName", "TeamName", "Name");
        }
        foreach (var row in Rows(tables, "exvs2ob_triad_high_score"))
            CourseOf(t, U(row, "Course", "CourseId", "SceneId")).HighScore = Math.Max(CourseOf(t, U(row, "Course", "CourseId", "SceneId")).HighScore, U(row, "Score", "HighScore"));
        foreach (var row in Rows(tables, "exvs2ob_triad_clear_time"))
        {
            var id = U(row, "Course", "CourseId", "SceneId");
            var time = U(row, "Time", "ClearTime", "BestTime");
            var c = CourseOf(t, id);
            if (time != 0 && (c.ClearTime == 0 || time < c.ClearTime)) c.ClearTime = time;
        }
        foreach (var row in Rows(tables, "exvs2ob_triad_wanted_defeated_count"))
            CourseOf(t, U(row, "Course", "CourseId", "WantedMsId")).WantedDefeated = Math.Max(CourseOf(t, U(row, "Course", "CourseId", "WantedMsId")).WantedDefeated, U(row, "Count", "WantedDefeatedCount", "DefeatedCount"));
        foreach (var row in Rows(tables, "exvs2ob_triad_target_defeated_count"))
            CourseOf(t, U(row, "Course", "CourseId", "TargetMsId")).TargetDefeated = Math.Max(CourseOf(t, U(row, "Course", "CourseId", "TargetMsId")).TargetDefeated, U(row, "Count", "TargetDefeatedCount", "DefeatedCount"));
        t.Courses = t.Courses.Where(x => x.CourseId != 0).OrderBy(x => x.CourseId).ToList();
        return t;
    }

    private Triad? GetTx(SqliteConnection c, SqliteTransaction tx, long cardId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT triad FROM card_play_data WHERE card_id = $c";
        cmd.Parameters.AddWithValue("$c", cardId);
        if (cmd.ExecuteScalar() is not string s) return null;
        try { return JsonSerializer.Deserialize<Triad>(s, Json); }
        catch (JsonException) { return new Triad(); }
    }

    private static void Put(SqliteConnection c, SqliteTransaction? tx, long cardId, Triad data)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO card_play_data(card_id, triad, updated_at) VALUES($c, $t, $u)
            ON CONFLICT(card_id) DO UPDATE SET triad = excluded.triad, updated_at = excluded.updated_at
            """;
        cmd.Parameters.AddWithValue("$c", cardId);
        cmd.Parameters.AddWithValue("$t", JsonSerializer.Serialize(data, Json));
        cmd.Parameters.AddWithValue("$u", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        cmd.ExecuteNonQuery();
    }

    private static Course CourseOf(Triad t, uint id)
    {
        var row = t.Courses.FirstOrDefault(x => x.CourseId == id);
        if (row is null) { row = new Course { CourseId = id }; t.Courses.Add(row); }
        return row;
    }

    private static IEnumerable<JsonObject> Rows(JsonObject tables, string name) =>
        (tables[name] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>();

    private static JsonObject? First(JsonObject tables, string name) => Rows(tables, name).FirstOrDefault();

    private static uint U(JsonObject o, params string[] keys)
    {
        foreach (var k in keys)
            if (o[k] is JsonValue v && (v.TryGetValue<uint>(out var u) || (v.TryGetValue<long>(out var l) && l is >= 0 and <= uint.MaxValue && (u = (uint)l) == u) || (v.TryGetValue<string>(out var s) && uint.TryParse(s, out u))))
                return u;
        return 0;
    }

    private static string S(JsonObject o, params string[] keys)
    {
        foreach (var k in keys)
            if (o[k] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                return s.Trim();
        return "";
    }
}
