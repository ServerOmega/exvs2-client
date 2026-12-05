using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Exvs2.CardServer.Local.Parity;

public sealed record ReplayPlayer(int No, int Team, string Name, bool Human, int Suit, int ClassId, int Level);
public sealed record ReplayEntry(string File, DateTimeOffset? SavedAt, bool OnDisk, long? Size, string? Spot, int BattleRule, int BattleType, int MatchingType,
    int TeamType, int WinTeam, bool Draw, int Stage, string? GameVersion, IReadOnlyList<ReplayPlayer> Players, bool Listed);
public sealed record ReplayFolder(string Folder, bool Found, string? Problem, int Listed, int Files, IReadOnlyList<ReplayEntry> Replays);

public sealed class ReplayFormatException(string message) : Exception(message);

/// <summary>
/// Read-only view of a game folder's <c>29/replay_store</c> (replay_list.json + *.bin). Both are svd1 containers
/// (magic, u32 version 1, u64 length, SHA-1 of header + body) whose body is a 16-byte inner header (u64 CRC-64 of the
/// zlib bytes, u32 compressed length, 4 more bytes) and a zlib stream of the usual svd1 JSON (<c>format_version</c>,
/// flat <c>storage</c> of dotted keys). This view never writes either file. [2026-11-24] The inner check is now known
/// (CRC-64/XZ polynomial, no final XOR; stand-in PROTOCOL.md §7) and the built-in LM's replay saving (stand-in
/// <c>ReplayStoreWriter</c>) writes both like the official LM; the copy below still leaves the list alone.
/// Card chip ids and pilot ids are never read out.
/// </summary>
public static class ReplayStore
{
    public const string RelativeDir = "29/replay_store", ListFile = "replay_list.json";
    public const long MaxListBytes = 32 << 20, MaxBinBytes = 16 << 20, MaxJsonBytes = 96 << 20;
    public const int MaxEntries = 2000, MaxOrphans = 300;
    private static readonly byte[] Magic = "svd1"u8.ToArray();

    /// <summary>The JSON inside one svd1 replay container.</summary>
    public static byte[] Unwrap(byte[] data)
    {
        if (data.Length < 52 || !data.AsSpan(0, 4).SequenceEqual(Magic)) throw new ReplayFormatException("not an svd1 file");
        if (BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4)) != 1) throw new ReplayFormatException("unsupported svd1 version");
        var len = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8));
        if (len > (ulong)(data.Length - 36) || len < 16) throw new ReplayFormatException("svd1 length is wrong");
        var body = data.AsSpan(36, (int)len);
        Span<byte> h = stackalloc byte[20];
        using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1)) { sha.AppendData(data.AsSpan(0, 16)); sha.AppendData(body); sha.GetHashAndReset(h); }
        if (!h.SequenceEqual(data.AsSpan(16, 20))) throw new ReplayFormatException("svd1 checksum doesn't match");
        var zlen = BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(8));
        if (zlen != body.Length - 16) throw new ReplayFormatException("inner length is wrong");
        // [2026-11-27 plan §9.1] replays from others are hostile: a broken zlib stream is a format error like any other
        try
        {
            using var z = new ZLibStream(new MemoryStream(body.Slice(16).ToArray()), CompressionMode.Decompress);
            using var o = new MemoryStream();
            var buf = new byte[81920];
            int n;
            while ((n = z.Read(buf, 0, buf.Length)) > 0)
            {
                if (o.Length + n > MaxJsonBytes) throw new ReplayFormatException("replay data is too large");
                o.Write(buf, 0, n);
            }
            return o.ToArray();
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException) { throw new ReplayFormatException("replay data is damaged"); }   // ZLibException is an IOException
    }

    /// <summary>storage key → value, for keys under <paramref name="prefix"/> only.</summary>
    public static Dictionary<string, JsonElement> Storage(byte[] json, string prefix)
    {
        using var doc = ParseJson(json);
        if (!doc.RootElement.TryGetProperty("format_version", out var fv) || fv.ValueKind != JsonValueKind.Number || (!fv.TryGetInt32(out var version) || version != 1)) throw new ReplayFormatException("format_version is not 1");
        if (!doc.RootElement.TryGetProperty("storage", out var st) || st.ValueKind != JsonValueKind.Object) throw new ReplayFormatException("no storage");
        var d = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in st.EnumerateObject())
            if (p.Name.StartsWith(prefix, StringComparison.Ordinal) && p.Value.ValueKind == JsonValueKind.Object && p.Value.TryGetProperty("value", out var v))
                d[p.Name] = v.Clone();
        return d;
    }

    private static JsonDocument ParseJson(byte[] json)
    {
        try { return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 }); }
        catch (JsonException) { throw new ReplayFormatException("replay data isn't valid JSON"); }
    }

    private static int Int(Dictionary<string, JsonElement> d, string k) => d.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? (int)Math.Clamp(l, int.MinValue, int.MaxValue) : 0;
    private static string? Str(Dictionary<string, JsonElement> d, string k) => d.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A u64 stored as [low, high] 32-bit halves.</summary>
    private static ulong? U64(Dictionary<string, JsonElement> d, string k)
    {
        if (!d.TryGetValue(k, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out var u)) return u;
        if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 2 && v[0].ValueKind == JsonValueKind.Number && v[1].ValueKind == JsonValueKind.Number && v[0].TryGetUInt32(out var lo) && v[1].TryGetUInt32(out var hi)) return ((ulong)hi << 32) | lo;
        return null;
    }

    /// <summary>Base64 fixed-size text (zero padded). UTF-8; anything that isn't printable is dropped.</summary>
    public static string Text(string? b64, int max = 32)
    {
        if (string.IsNullOrEmpty(b64)) return "";
        byte[] raw;
        try { raw = Convert.FromBase64String(b64); } catch (FormatException) { return ""; }
        var end = Array.IndexOf(raw, (byte)0); if (end < 0) end = raw.Length;
        var s = new string(Encoding.UTF8.GetString(raw, 0, end).Where(c => !char.IsControl(c) && c != '\uFFFD').ToArray()).Trim();
        return s.Length > max ? s[..max] : s;
    }

    private static DateTimeOffset? Time(ulong? t) => t is > 0 and < 32503680000UL ? DateTimeOffset.FromUnixTimeSeconds((long)t.Value) : null;

    /// <summary>Only names like 20261025_085524_00000000.bin.</summary>
    public static bool IsReplayName(string? f) => f is { Length: > 4 and <= 64 } && f.EndsWith(".bin", StringComparison.OrdinalIgnoreCase) && f[..^4].All(c => char.IsAsciiHexDigit(c) || c == '_'); // the game names them ..._%08x.bin (hex counter)

    public static ReplayEntry Entry(Dictionary<string, JsonElement> d, string p, string file, bool onDisk, long? size, bool listed, string timeKey)
    {
        var b = p + "m_BattleInfo.";
        var players = new List<ReplayPlayer>();
        var teamOf = new Dictionary<int, int>();
        for (var t = 0; t < 2; t++) for (var k = 0; k < 4; k++)
            if (d.ContainsKey($"{b}m_TeamInfo.[{t}].m_PlayerNo.[{k}]")) teamOf.TryAdd(Int(d, $"{b}m_TeamInfo.[{t}].m_PlayerNo.[{k}]"), t);
        for (var i = 0; i < 8; i++)
        {
            var q = $"{b}m_PlayerInfo.[{i}].";
            if (!d.ContainsKey(q + "m_PlayerNo") && !d.ContainsKey(q + "m_CharacterNetowrkId")) continue;
            var no = Int(d, q + "m_PlayerNo");
            players.Add(new ReplayPlayer(no, teamOf.TryGetValue(no, out var tm) ? tm : -1, Text(Str(d, q + "m_Name")), Int(d, q + "m_IsHuman") != 0,
                Int(d, q + "m_CharacterNetowrkId"), Int(d, q + "m_ClassId"), Int(d, q + "m_PlayerLevel")));
        }
        var ver = d.ContainsKey(p + "m_GameVersion.m_Major") ? $"{Int(d, p + "m_GameVersion.m_Major")}.{Int(d, p + "m_GameVersion.m_Minor")}.{Int(d, p + "m_GameVersion.m_Micro")}" : null;
        var spot = Str(d, b + "m_SpotName");
        if (spot is not null) { spot = new string(spot.Where(c => !char.IsControl(c)).ToArray()); if (spot.Length > 40) spot = spot[..40]; }
        return new ReplayEntry(file, Time(U64(d, p + timeKey)), onDisk, size, spot, Int(d, b + "m_BattleRule"), Int(d, b + "m_BattleType"), Int(d, b + "m_MatchingType"),
            Int(d, b + "m_TeamType"), Int(d, b + "m_WinTeamId"), Int(d, b + "m_IsDraw") != 0, Int(d, b + "m_StageNetowrkId"), ver, players, listed);
    }

    private static byte[] ReadShared(string path, long max)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > max) throw new ReplayFormatException("file is too large");
        var b = new byte[fs.Length]; fs.ReadExactly(b); return b;
    }

    /// <summary>Everything in one game folder's replay store, newest first. Never writes anything.</summary>
    public static ReplayFolder Read(string folderName, string gameFolder)
    {
        var dir = Path.Combine(gameFolder, RelativeDir);
        if (!Directory.Exists(dir)) return new(folderName, false, "No replay_store folder yet. The official LM, or the built-in LM with Save replays on, creates it when it saves a replay.", 0, 0, Array.Empty<ReplayEntry>());
        var bins = Directory.EnumerateFiles(dir, "*.bin").Select(Path.GetFileName).Where(IsReplayName).ToDictionary(f => f!, f => new FileInfo(Path.Combine(dir, f!)).Length, StringComparer.OrdinalIgnoreCase);
        var list = new List<ReplayEntry>();
        string? problem = null;
        var listPath = Path.Combine(dir, ListFile);
        if (File.Exists(listPath))
        {
            try
            {
                var d = Storage(Unwrap(ReadShared(listPath, MaxListBytes)), ".list.");
                var count = Math.Clamp(Int(d, ".list.m_FileList.size"), 0, MaxEntries);
                for (var i = 0; i < count; i++)
                {
                    var p = $".list.m_FileList.[{i}].";
                    var name = Path.GetFileName(Text(Str(d, p + "m_FileName"), 260).Replace('\\', '/'));
                    if (!IsReplayName(name)) name = "(unknown file)";
                    list.Add(Entry(d, p, name, bins.ContainsKey(name), bins.TryGetValue(name, out var sz) ? sz : null, true, "m_SaveTimePosixUTC"));
                }
            }
            catch (Exception ex) when (ex is ReplayFormatException or JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            { problem = "The replay list couldn't be read (" + ex.Message + "). It was left unchanged."; }
        }
        else problem = "No replay_list.json in this folder.";
        var listed = new HashSet<string>(list.Select(e => e.File), StringComparer.OrdinalIgnoreCase);
        foreach (var (f, size) in bins.Where(b => !listed.Contains(b.Key)).OrderByDescending(b => b.Key, StringComparer.Ordinal).Take(MaxOrphans))
        {
            try { list.Add(Entry(Storage(Unwrap(ReadShared(Path.Combine(dir, f), MaxBinBytes)), ".data."), ".data.", f, true, size, false, "m_SaveTimeUTC")); }
            catch (Exception ex) when (ex is ReplayFormatException or JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
            { list.Add(new ReplayEntry(f, null, true, size, null, 0, 0, 0, 0, 0, false, 0, null, Array.Empty<ReplayPlayer>(), false)); }
        }
        var ordered = list.OrderByDescending(e => e.SavedAt ?? DateTimeOffset.MinValue).ThenByDescending(e => e.File, StringComparer.Ordinal).ToList();
        return new(folderName, true, problem, listed.Count, bins.Count, ordered);
    }

    // ------------------------------------------------------------------ [2026-11-19] download and copy

    /// <summary>Full path of one replay file in a game folder, or null when the name or location isn't a replay.</summary>
    public static string? FilePath(string gameFolder, string? file)
    {
        if (!IsReplayName(file)) return null;
        var dir = Path.GetFullPath(Path.Combine(gameFolder, RelativeDir));
        var path = Path.GetFullPath(Path.Combine(dir, file!));
        return Path.GetDirectoryName(path) == dir.TrimEnd(Path.DirectorySeparatorChar) && File.Exists(path) ? path : null;
    }

    /// <summary>The replay's bytes, read shared (the game may have it open). Never changes the file.</summary>
    public static byte[] ReadFile(string path) => ReadShared(path, MaxBinBytes);

    public sealed record CopyPlan(string File, long Size, bool TargetHasSame, bool TargetHasOther, bool TargetHasStore, bool Listed, string Note);

    /// <summary>What copying <paramref name="file"/> from one game folder into another would do. Writes nothing.</summary>
    public static CopyPlan Plan(string fromFolder, string toFolder, string file)
    {
        var src = FilePath(fromFolder, file) ?? throw new ReplayFormatException("That replay isn't in the source folder.");
        var bytes = ReadShared(src, MaxBinBytes);
        Unwrap(bytes);   // only real svd1 replays are copied
        var dstDir = Path.Combine(toFolder, RelativeDir);
        var dst = Path.Combine(dstDir, file);
        bool same = File.Exists(dst) && ReadShared(dst, MaxBinBytes).AsSpan().SequenceEqual(bytes);
        bool other = File.Exists(dst) && !same;
        return new CopyPlan(file, bytes.Length, same, other, Directory.Exists(dstDir), false,
            same ? "The other folder already has this exact replay; nothing to do."
            : "Copies the replay file only. The game's replay list (replay_list.json) is never edited, because it carries a check we can't recreate, so the game may not list the copy until it saves a replay list of its own." + (other ? " A different file with the same name is there; it is backed up first." : ""));
    }

    /// <summary>Copies one replay file into another game folder's replay_store after backing up anything it would
    /// replace (and that folder's replay list, untouched) into <paramref name="backupDir"/>. Returns the backup folder.</summary>
    public static string? Copy(string fromFolder, string toFolder, string file, string backupDir)
    {
        var plan = Plan(fromFolder, toFolder, file);
        if (plan.TargetHasSame) return null;
        var src = FilePath(fromFolder, file)!;
        var dstDir = Path.Combine(toFolder, RelativeDir);
        Directory.CreateDirectory(dstDir);
        var stamp = Path.Combine(backupDir, DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(stamp);
        var dst = Path.Combine(dstDir, file);
        if (File.Exists(dst)) File.Copy(dst, Path.Combine(stamp, file));
        var list = Path.Combine(dstDir, ListFile);
        if (File.Exists(list)) File.Copy(list, Path.Combine(stamp, ListFile));
        var tmp = dst + ".copying";
        File.WriteAllBytes(tmp, ReadShared(src, MaxBinBytes));
        File.Move(tmp, dst, overwrite: true);
        return stamp;
    }
}
