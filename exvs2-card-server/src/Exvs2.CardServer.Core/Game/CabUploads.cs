using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Exvs2.CardServer.Core.Game;

public sealed record UploadItem(string Kind, string File, long CardId, DateTimeOffset PlayedAt, long Bytes, uint StageId, IReadOnlyList<string> Pilots);

/// <summary>
/// [2026-11-19] Replays and result screenshots the cab uploads (the old server's PreSaveReplay / SaveResultCapture
/// flow): the game asks first, gets a one-time URL on this server's game port, then PUTs the file there. Off unless the
/// operator turns it on; while off the game gets the old "not saved" answer and keeps its replay on disk as before.
///
/// Each URL carries a random single-use token (5 minutes, at most <see cref="MaxPending"/> waiting) and never a card or
/// pilot id; a file lands under data/uploads/{replays,captures}/ named by the server's own card id and the play time,
/// written to a temp file first. Replays get a small sidecar (stage, player names and suit ids; no pilot ids).
/// </summary>
public sealed partial class CabUploads
{
    public const long MaxReplay = 16L * 1024 * 1024, MaxCapture = 8L * 1024 * 1024;
    public const int MaxPending = 64;
    public static readonly TimeSpan TokenLife = TimeSpan.FromMinutes(5);
    public const string Replays = "replays", Captures = "captures";

    private sealed record Slot(string Kind, string File, long Max, DateTimeOffset Expires, string? Meta);
    private readonly ConcurrentDictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly TimeProvider _time;
    private readonly Func<bool> _enabled;
    public string Dir { get; }

    public CabUploads(string dir, Func<bool> enabled, TimeProvider? time = null) { Dir = dir; _enabled = enabled; _time = time ?? TimeProvider.System; }

    public bool Enabled { get { try { return _enabled(); } catch { return false; } } }

    [GeneratedRegex(@"^(?<card>\d{1,12})_(?<at>\d{1,14})(_(?<n>\d{1,2}))?\.(bin|jpg)$")]
    private static partial Regex NameRx();
    [GeneratedRegex(@"^[0-9a-f]{32}$")]
    private static partial Regex TokenRx();

    /// <summary>A one-time upload token, or null when uploads are off or too many wait already.</summary>
    public string? Grant(string kind, long cardId, ulong playedAt, int n = 0, object? meta = null)
    {
        if (!Enabled) return null;
        var now = _time.GetUtcNow();
        foreach (var kv in _slots) if (kv.Value.Expires <= now) _slots.TryRemove(kv.Key, out _);
        if (_slots.Count >= MaxPending) return null;
        var file = kind == Replays
            ? $"{cardId.ToString(CultureInfo.InvariantCulture)}_{playedAt.ToString(CultureInfo.InvariantCulture)}.bin"
            : $"{cardId.ToString(CultureInfo.InvariantCulture)}_{playedAt.ToString(CultureInfo.InvariantCulture)}_{n.ToString(CultureInfo.InvariantCulture)}.jpg";
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _slots[token] = new Slot(kind, file, kind == Replays ? MaxReplay : MaxCapture, now + TokenLife, meta is null ? null : JsonSerializer.Serialize(meta));
        return token;
    }

    /// <summary>True when this replay (card, play time) is already stored: the old server answered "rejected" then.</summary>
    public bool HasReplay(long cardId, ulong playedAt) => File.Exists(Path.Combine(Dir, Replays, $"{cardId}_{playedAt}.bin"));

    /// <summary>Stores one upload. Returns an HTTP status: 200 stored, 404 unknown/used/expired token, 413 too big, 400 empty.</summary>
    public async Task<int> AcceptAsync(string kind, string token, Stream body, long? length, CancellationToken ct)
    {
        if (!TokenRx().IsMatch(token) || !_slots.TryRemove(token, out var slot) || slot.Kind != kind || slot.Expires <= _time.GetUtcNow()) return 404;
        if (length > slot.Max) return 413;
        var dir = Path.Combine(Dir, kind);
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, slot.File + "." + token[..8] + ".tmp");
        long total = 0;
        try
        {
            await using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
            {
                var buf = new byte[81920];
                int n;
                while ((n = await body.ReadAsync(buf, ct)) > 0)
                {
                    total += n;
                    if (total > slot.Max) break;
                    await f.WriteAsync(buf.AsMemory(0, n), ct);
                }
            }
            if (total > slot.Max) return 413;
            if (total == 0) return 400;
            File.Move(tmp, Path.Combine(dir, slot.File), overwrite: true);
            if (slot.Meta is not null) File.WriteAllText(Path.Combine(dir, Path.ChangeExtension(slot.File, ".json")), slot.Meta);
            return 200;
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } }
    }

    /// <summary>Stored uploads, newest first; one card's only when <paramref name="cardId"/> is set.</summary>
    public IReadOnlyList<UploadItem> List(long? cardId = null)
    {
        var list = new List<UploadItem>();
        foreach (var kind in new[] { Replays, Captures })
        {
            var dir = Path.Combine(Dir, kind);
            if (!Directory.Exists(dir)) continue;
            foreach (var path in Directory.EnumerateFiles(dir))
            {
                var name = Path.GetFileName(path);
                var m = NameRx().Match(name);
                if (!m.Success || !long.TryParse(m.Groups["card"].Value, out var card) || (cardId is { } only && card != only)) continue;
                var at = ulong.TryParse(m.Groups["at"].Value, out var t) ? t : 0;
                uint stage = 0; var pilots = new List<string>();
                var side = Path.ChangeExtension(path, ".json");
                if (File.Exists(side))
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(side));
                        if (doc.RootElement.TryGetProperty("stageId", out var st) && st.TryGetUInt32(out var sv)) stage = sv;
                        if (doc.RootElement.TryGetProperty("pilots", out var ps) && ps.ValueKind == JsonValueKind.Array)
                            foreach (var p in ps.EnumerateArray()) if (p.TryGetProperty("name", out var pn)) pilots.Add(pn.GetString() ?? "");
                    }
                    catch (JsonException) { }
                list.Add(new UploadItem(kind, name, card, Time(at), new FileInfo(path).Length, stage, pilots));
            }
        }
        return list.OrderByDescending(x => x.PlayedAt).ThenBy(x => x.File, StringComparer.Ordinal).ToList();
    }

    /// <summary>Full path of a stored upload (null for a bad name, wrong kind or a missing file).</summary>
    public string? PathOf(string kind, string file)
    {
        if (kind is not (Replays or Captures) || !NameRx().IsMatch(file) || Path.GetExtension(file) != (kind == Replays ? ".bin" : ".jpg")) return null;
        var p = Path.Combine(Dir, kind, file);
        return File.Exists(p) ? p : null;
    }

    /// <summary>The card id a stored file belongs to (from its name).</summary>
    public static long? CardOf(string file) => NameRx().Match(file) is { Success: true } m && long.TryParse(m.Groups["card"].Value, out var c) ? c : null;

    /// <summary>The game sends play time as Unix seconds (or milliseconds on some paths).</summary>
    private static DateTimeOffset Time(ulong at) => at switch
    {
        0 => DateTimeOffset.UnixEpoch,
        > 100_000_000_000UL => DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Min(at, 253402300799000UL)),
        _ => DateTimeOffset.FromUnixTimeSeconds((long)at),
    };
}
