using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// <c>29/testmode_pcb.json</c>: an svd1 container (magic "svd1", u32 version, u64 body length, SHA-1 of the 16-byte
/// header + body, the JSON body, trailing bytes). The body has <c>format_version</c> 1 and a flat <c>storage</c> object
/// of dotted keys, each <c>{ "type": ..., "value": ... }</c>. We only ever replace the digits of integer values we
/// were asked to change, recompute the SHA-1 and keep the trailing bytes. Only version 1 with a correct checksum.
/// </summary>
public static class TestModeFile
{
    public const string RelativePath = "29/testmode_pcb.json";
    public const string NetworkIdKey = ".TestModeParam.game.networkId";
    /// <summary>[2026-11-20 item 10] Test menu → Game settings → Gamepad. 0 = pads are ignored by the game.</summary>
    public const string UseGamePadKey = ".TestModeParam.game.useGamePad";
    private const int HeaderLength = 16, HashLength = 20, PrefixLength = 36;
    private static readonly byte[] Magic = "svd1"u8.ToArray();

    public sealed record Parsed(int Version, byte[] Body, byte[] Trailing, IReadOnlyDictionary<string, (int Start, int Length, long Value)> Ints);

    public static bool IsBattleModeKey(string key) => key.EndsWith(".battleMode", StringComparison.Ordinal) || key == "battleMode";

    public static bool TryParse(byte[] data, out Parsed? parsed, out string? why)
    {
        parsed = null; why = null;
        if (data.Length < PrefixLength || !data.AsSpan(0, 4).SequenceEqual(Magic)) { why = "not an svd1 file; left unchanged"; return false; }
        var version = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4));
        if (version != 1) { why = $"svd1 version {version} is not supported; left unchanged"; return false; }
        var len = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8));
        if (len > (ulong)(data.Length - PrefixLength)) { why = "svd1 length is larger than the file; left unchanged"; return false; }
        var body = data.AsSpan(PrefixLength, (int)len).ToArray();
        var trailing = data.AsSpan(PrefixLength + (int)len).ToArray();
        if (!Digest(data.AsSpan(0, HeaderLength), body).AsSpan().SequenceEqual(data.AsSpan(HeaderLength, HashLength)))
        { why = "svd1 checksum does not match; left unchanged"; return false; }
        var ints = new Dictionary<string, (int, int, long)>(StringComparer.Ordinal);
        try
        {
            var r = new Utf8JsonReader(body, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow });
            if (!r.Read() || r.TokenType != JsonTokenType.StartObject) { why = "body is not a JSON object"; return false; }
            bool fmt = false, storage = false;
            while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
            {
                var top = r.GetString();
                r.Read();
                if (top == "format_version") { fmt = r.TokenType == JsonTokenType.Number && r.TryGetInt64(out var fv) && fv == 1; continue; }
                if (top != "storage") { r.Skip(); continue; }
                if (r.TokenType != JsonTokenType.StartObject) { why = "storage is not an object"; return false; }
                storage = true;
                while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
                {
                    var key = r.GetString()!;
                    r.Read();
                    if (r.TokenType != JsonTokenType.StartObject) { r.Skip(); continue; }
                    while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
                    {
                        var p = r.GetString();
                        r.Read();
                        if (p == "value" && r.TokenType == JsonTokenType.Number)
                        {
                            var start = checked((int)r.TokenStartIndex);
                            var raw = body.AsSpan(start, r.ValueSpan.Length);
                            var plain = raw.Length is > 0 and <= 9 && raw.IndexOfAnyExceptInRange((byte)'0', (byte)'9') < 0;
                            if (plain && r.TryGetInt64(out var v)) ints[key] = (start, raw.Length, v);
                        }
                        else r.Skip();
                    }
                }
            }
            if (!fmt) { why = "format_version is not 1; left unchanged"; return false; }
            if (!storage) { why = "no storage object; left unchanged"; return false; }
        }
        catch (JsonException ex) { why = "body is not valid JSON (" + ex.Message.Split('.')[0] + "); left unchanged"; return false; }
        parsed = new Parsed(version, body, trailing, ints);
        return true;
    }

    /// <summary>The file with the given integer storage values set (each must exist as a plain integer).</summary>
    public static bool TryPatch(byte[] data, IReadOnlyDictionary<string, long> set, out byte[]? patched, out string? why)
    {
        patched = null;
        if (!TryParse(data, out var p, out why)) return false;
        foreach (var (k, v) in set)
        {
            if (!p!.Ints.ContainsKey(k)) { why = $"{Short(k)} is not in the file; left unchanged"; return false; }
            if (v is < 0 or > 999_999_999) { why = "value out of range"; return false; }
        }
        var body = p!.Body;
        var edits = set.Where(kv => p.Ints[kv.Key].Value != kv.Value).Select(kv => (p.Ints[kv.Key].Start, p.Ints[kv.Key].Length, Text: kv.Value.ToString(CultureInfo.InvariantCulture)))
            .OrderByDescending(e => e.Start).ToList();
        foreach (var e in edits)
            body = body[..e.Start].Concat(Encoding.ASCII.GetBytes(e.Text)).Concat(body[(e.Start + e.Length)..]).ToArray();
        patched = Pack(p.Version, body, p.Trailing);
        // read back: only the asked-for values changed
        if (!TryParse(patched, out var q, out why)) return false;
        foreach (var (k, (_, _, v)) in p.Ints)
        {
            var expected = set.TryGetValue(k, out var nv) ? nv : v;
            if (!q!.Ints.TryGetValue(k, out var got) || got.Value != expected) { why = "read-back check failed; left unchanged"; patched = null; return false; }
        }
        return true;
    }

    public static byte[] Pack(int version, byte[] body, byte[] trailing)
    {
        var header = new byte[HeaderLength];
        Magic.CopyTo(header, 0);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), version);
        BinaryPrimitives.WriteUInt64LittleEndian(header.AsSpan(8), (ulong)body.Length);
        return header.Concat(Digest(header, body)).Concat(body).Concat(trailing).ToArray();
    }

    private static byte[] Digest(ReadOnlySpan<byte> header, byte[] body)
    {
        var buf = new byte[header.Length + body.Length];
        header.CopyTo(buf);
        body.CopyTo(buf.AsSpan(header.Length));
        return SHA1.HashData(buf);
    }

    /// <summary>".TestModeParam.gameServerPcb.settingFile.[4].group.[0].battleMode" → "settingFile[4].group[0].battleMode".</summary>
    public static string Short(string key) =>
        key.Replace(".TestModeParam.gameServerPcb.", "", StringComparison.Ordinal).Replace(".TestModeParam.", "", StringComparison.Ordinal).Replace(".[", "[", StringComparison.Ordinal).TrimStart('.');
}
