using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol.Game;
using Microsoft.Extensions.Logging;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>[2026-11-19] One tag-team invitation: made by one pilot, joined by the partner. Joined = a team.</summary>
public sealed record TagInvite(string Code, uint CreatorPilotId, string CreatorName, uint PartnerPilotId, string PartnerName, DateTimeOffset? Created, string TeamName)
{
    public bool Joined => PartnerPilotId != 0;
    public uint Other(uint me) => me == CreatorPilotId ? PartnerPilotId : CreatorPilotId;
    public string OtherName(uint me) => me == CreatorPilotId ? PartnerName : CreatorName;
}

public sealed class TagInviteException(string message) : Exception(message);

/// <summary>
/// [2026-11-19] Tag-team invitations, the way the old launcher made teams: one partner makes a code, the other joins
/// it. With a matchmaker the codes live on its `/tag/invites` store (licensed exvs2-matchmaking ONLINE_MATCHMAKING.md
/// "Cross-server online tag"), so partners on different Clients can team up; without one, a local store on this PC.
/// Codes are secrets between the two partners: never logged (masked), never in console output.
/// Null from <see cref="InvitesFor"/> = the store did not answer.
/// </summary>
public interface ITagInvites
{
    Task<string> CreateInvite(uint pilotId, string name, CancellationToken ct);
    Task<TagInvite> JoinInvite(string code, uint pilotId, string name, CancellationToken ct);
    Task<IReadOnlyList<TagInvite>?> InvitesFor(uint pilotId, CancellationToken ct);
    Task RenameTeam(string code, uint pilotId, string teamName, CancellationToken ct);
    Task<bool> DeleteInvite(string code, uint pilotId, CancellationToken ct);
    /// <summary>Report a card's current player name (POST /tag/names). Local stores are a no-op.</summary>
    Task<bool> UpdateName(uint pilotId, string name, CancellationToken ct);
}

public static class TagTeamIds
{
    /// <summary>Team ids made from invitations start here, so they never clash with imported teams (small ids).</summary>
    public const uint Base = 1_000_000_000;
    /// <summary>[2026-11-23] TagTeamGroup.tag_status the game needs to list a team under オンラインタッグ. With 0 the game
    /// drops every team and greys the panel out on TEAM SELECT (seen live on 2026-11-15 with Server-Infinite, fixed there in
    /// b368843, and again on all 4 cabs on 2026-11-23 21:18 PT with this Client); 1 lists the team and the pair search works.</summary>
    public const uint ListedStatus = 1;

    /// <summary>Sets <see cref="ListedStatus"/> on every team still at 0. Returns how many changed.</summary>
    public static int MarkListed(IEnumerable<TagTeamGroup> teams)
    {
        var n = 0;
        foreach (var t in teams)
            if (t.TagStatus == 0) { t.TagStatus = ListedStatus; n++; }
        return n;
    }
    /// <summary>The same id on both partners' cards: derived from the invitation code.</summary>
    public static uint For(string code)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes("exvs2-tag-team:" + code.ToUpperInvariant()));
        return Base + (BitConverter.ToUInt32(h, 0) % 1_000_000_000u);
    }
    public const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    public static string NewCode() => new(Enumerable.Range(0, 8).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]).ToArray());

    internal static TagInvite? Parse(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        string S(string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        uint U(string k) => o[k] is JsonValue v && v.TryGetValue<long>(out var l) && l > 0 && l <= uint.MaxValue ? (uint)l : 0;
        var code = S("code");
        if (code.Length == 0) return null;
        DateTimeOffset? created = DateTimeOffset.TryParse(S("createdUtc"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;
        var team = o["settings"] is JsonObject st && st["teamName"] is JsonValue tv && tv.TryGetValue<string>(out var tn) ? tn : "";
        return new TagInvite(code, U("creatorPilotId"), S("creatorName"), U("partnerPilotId"), S("partnerName"), created, team);
    }
}

public sealed partial class RoomRegistryClient : ITagInvites
{
    public async Task<string> CreateInvite(uint pilotId, string name, CancellationToken ct)
    {
        var node = await PostInvite("/invites", new { pilotId, name }, "create", ct);
        return node?["code"] is JsonValue v && v.TryGetValue<string>(out var c) && c.Length > 0 ? c : throw new TagInviteException("The matchmaker didn't return a code.");
    }

    public async Task<TagInvite> JoinInvite(string code, uint pilotId, string name, CancellationToken ct) =>
        TagTeamIds.Parse(await PostInvite("/invites/join", new { code, pilotId, name }, "join", ct)) ?? throw new TagInviteException("The matchmaker's answer was unreadable.");

    public async Task<IReadOnlyList<TagInvite>?> InvitesFor(uint pilotId, CancellationToken ct)
    {
        var node = await Get($"/invites/for/{pilotId}", ct);
        if (node is null) return null;
        var arr = node as JsonArray ?? node["items"] as JsonArray;
        return arr?.Select(TagTeamIds.Parse).Where(x => x is not null).Select(x => x!).ToList() ?? new List<TagInvite>();
    }

    public async Task RenameTeam(string code, uint pilotId, string teamName, CancellationToken ct)
    {
        // keep the other shared settings (BGM, effect, ...) the old launcher may have set: read, change the name, write
        JsonObject? cur = null;
        try
        {
            using var g = await _http.GetAsync(_base + "/invites/" + Uri.EscapeDataString(code), ct);
            if (g.IsSuccessStatusCode) cur = (JsonNode.Parse(await g.Content.ReadAsStringAsync(ct)) as JsonObject)?["settings"] as JsonObject;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { }
        uint U(string k) => cur?[k] is JsonValue v && v.TryGetValue<uint>(out var u) ? u : 0;
        await PostInvite("/invites/" + Uri.EscapeDataString(code) + "/settings", new
        {
            pilotId, teamName, backgroundPartsId = U("backgroundPartsId"), effectId = U("effectId"), emblemId = U("emblemId"), bgmId = U("bgmId"), nameColorId = U("nameColorId"),
        }, "settings", ct);
    }

    public async Task<bool> DeleteInvite(string code, uint pilotId, CancellationToken ct)
    {
        var node = await PostInvite("/invites/" + Uri.EscapeDataString(code) + "/delete", new { pilotId }, "delete", ct);
        return node?["deleted"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    }

    private async Task<JsonNode?> PostInvite(string path, object body, string what, CancellationToken ct)
    {
        HttpResponseMessage resp;
        try { resp = await _http.PostAsJsonAsync(_base + path, body, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _log.LogWarning("tag invites unreachable: {Error}", Redact.Text(ex.Message));
            throw new TagInviteException("The matchmaker didn't answer. Try again in a moment.");
        }
        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            JsonNode? node = null;
            try { node = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); } catch (JsonException) { }
            if (resp.StatusCode == HttpStatusCode.BadRequest)
                throw new TagInviteException(node?["error"] is JsonValue e && e.TryGetValue<string>(out var m) ? Redact.Text(m) : "The matchmaker refused that.");
            if (HookReject.IsHookRefuse(resp))
                throw new TagInviteException(HookReject.ParseBody(text));
            if (TagAuthWatch.IsRejection(resp.StatusCode))
            {
                _log.LogWarning("tag invites {What}: HTTP {Status} (tag secret rejected)", what, (int)resp.StatusCode);
                throw new TagInviteException(TagAuthWatch.Message);
            }
            if (!resp.IsSuccessStatusCode)
            {
                _log.LogWarning("tag invites {What}: HTTP {Status}", what, (int)resp.StatusCode);
                throw new TagInviteException("The matchmaker didn't accept that (it may be too old for cross-server teams).");
            }
            return node;
        }
    }
}

/// <summary>Invitations kept on this PC (no matchmaker): data/tag-invites.json, same rules as the shared store.</summary>
public sealed class LocalTagInvites(string file) : ITagInvites
{
    private sealed class Row
    {
        public string Code { get; set; } = "";
        public uint Creator { get; set; }
        public string CreatorName { get; set; } = "";
        public uint Partner { get; set; }
        public string PartnerName { get; set; } = "";
        public DateTimeOffset Created { get; set; }
        public string TeamName { get; set; } = "";
    }
    private readonly object _gate = new();
    public const int MaxPerPilot = 20;

    private List<Row> Load()
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<List<Row>>(File.ReadAllText(file)) ?? new() : new(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }
    private void Save(List<Row> rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(rows));
        File.Move(tmp, file, true);
    }
    private static TagInvite View(Row r) => new(r.Code, r.Creator, r.CreatorName, r.Partner, r.PartnerName, r.Created, r.TeamName);

    public Task<string> CreateInvite(uint pilotId, string name, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Load();
            if (rows.Count(r => r.Creator == pilotId || r.Partner == pilotId) >= MaxPerPilot) throw new TagInviteException($"Up to {MaxPerPilot} teams and open invitations per card.");
            var code = TagTeamIds.NewCode();
            rows.Add(new Row { Code = code, Creator = pilotId, CreatorName = name, Created = DateTimeOffset.UtcNow });
            Save(rows);
            return Task.FromResult(code);
        }
    }

    public Task<TagInvite> JoinInvite(string code, uint pilotId, string name, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Load();
            var r = rows.FirstOrDefault(x => string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)) ?? throw new TagInviteException("No invitation with that code.");
            if (r.Creator == pilotId) throw new TagInviteException("That's your own code. Send it to your partner.");
            if (r.Partner != 0 && r.Partner != pilotId) throw new TagInviteException("That code was already used by someone else.");
            if (rows.Any(x => x != r && x.Partner != 0 && ((x.Creator == pilotId && x.Partner == r.Creator) || (x.Partner == pilotId && x.Creator == r.Creator))))
                throw new TagInviteException("You already have a team with that player.");
            r.Partner = pilotId; r.PartnerName = name;
            Save(rows);
            return Task.FromResult(View(r));
        }
    }

    public Task<IReadOnlyList<TagInvite>?> InvitesFor(uint pilotId, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult<IReadOnlyList<TagInvite>?>(Load().Where(r => r.Creator == pilotId || r.Partner == pilotId).Select(View).ToList());
    }

    public Task RenameTeam(string code, uint pilotId, string teamName, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Load();
            var r = rows.FirstOrDefault(x => x.Code == code && (x.Creator == pilotId || x.Partner == pilotId)) ?? throw new TagInviteException("That team isn't yours.");
            r.TeamName = teamName; Save(rows);
            return Task.CompletedTask;
        }
    }

    public Task<bool> DeleteInvite(string code, uint pilotId, CancellationToken ct)
    {
        lock (_gate)
        {
            var rows = Load();
            var r = rows.FirstOrDefault(x => x.Code == code);
            if (r is null) return Task.FromResult(false);
            if (r.Creator != pilotId && r.Partner != pilotId) throw new TagInviteException("That team isn't yours.");
            rows.Remove(r); Save(rows);
            return Task.FromResult(true);
        }
    }

    public Task<bool> UpdateName(uint pilotId, string name, CancellationToken ct) => Task.FromResult(false);
}
