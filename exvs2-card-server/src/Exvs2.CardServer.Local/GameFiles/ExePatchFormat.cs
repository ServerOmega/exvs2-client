using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>One byte-range change in a private patch file. Offsets and bytes come only from the operator's file, never from this program.</summary>
public sealed record ExePatchEdit(long Offset, byte[] Original, byte[] Patched);

/// <summary>A loaded private patch (format exvs2-exe-patch-1). The repository never ships one of these.</summary>
public sealed class ExePatchFile
{
    public string Format { get; init; } = ExePatchFormat.FormatId;
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string Target { get; init; } = "";
    public string OriginalSha256 { get; init; } = "";
    public IReadOnlyList<ExePatchEdit> Edits { get; init; } = Array.Empty<ExePatchEdit>();
    /// <summary>Optional <c>sha256:</c> hex of the canonical body; when present it must match or the file is refused.</summary>
    public string? Integrity { get; init; }
    /// <summary>The file name it was loaded from (never a full path in the web UI).</summary>
    public string SourceName { get; init; } = "";
    public string Id => SourceName;
}

/// <summary>
/// Parse and validate operator-supplied patch files (JSON or YAML). This code knows only the generic schema.
/// Official hashes, offsets and patched bytes must never be added to the repository.
/// </summary>
public static class ExePatchFormat
{
    public const string FormatId = "exvs2-exe-patch-1";
    public const int MaxFileBytes = 1_048_576;
    public const int MaxEdits = 10_000;
    public const int MaxEditLength = 1_048_576;

    public static ExePatchFile Parse(string text, string sourceName = "patch.json")
    {
        if (text is null) throw new ExePatchException("The patch file is empty.");
        if (Encoding.UTF8.GetByteCount(text) > MaxFileBytes) throw new ExePatchException("The patch file is larger than 1 MB.");
        var trimmed = text.TrimStart('\uFEFF').Trim();
        if (trimmed.Length == 0) throw new ExePatchException("The patch file is empty.");
        JsonNode node;
        try
        {
            if (trimmed[0] is '{' or '[')
                node = JsonNode.Parse(trimmed, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                    ?? throw new ExePatchException("The patch file is empty.");
            else
                node = YamlLite.Parse(trimmed);
        }
        catch (ExePatchException) { throw; }
        catch (JsonException ex) { throw new ExePatchException("The patch file is not valid JSON or YAML: " + ex.Message); }
        catch (FormatException ex) { throw new ExePatchException("The patch file is not valid YAML: " + ex.Message); }
        return FromNode(node, sourceName);
    }

    public static ExePatchFile FromNode(JsonNode node, string sourceName)
    {
        if (node is not JsonObject o) throw new ExePatchException("The patch file must be an object.");
        var format = Str(o, "format") ?? FormatId;
        if (!string.Equals(format, FormatId, StringComparison.Ordinal))
            throw new ExePatchException($"Unsupported patch format '{format}'. This program reads {FormatId}.");
        var name = Str(o, "name")?.Trim() ?? "";
        if (name.Length is < 1 or > 80) throw new ExePatchException("Patch name must be 1-80 characters.");
        var description = Str(o, "description")?.Trim() ?? "";
        if (description.Length > 2000) throw new ExePatchException("Patch description is too long.");
        var target = Str(o, "target")?.Trim() ?? "";
        if (TargetProblem(target) is { } why) throw new ExePatchException(why);
        var sha = NormalizeSha(Str(o, "originalSha256") ?? Str(o, "original_sha256") ?? Str(o, "expectedSha256"));
        if (sha is null) throw new ExePatchException("originalSha256 must be a 64-character hex SHA-256 of the unpatched target file.");
        var editsNode = o["edits"] as JsonArray ?? throw new ExePatchException("The patch file needs an 'edits' list.");
        if (editsNode.Count == 0) throw new ExePatchException("The patch file has no edits.");
        if (editsNode.Count > MaxEdits) throw new ExePatchException("The patch file has too many edits.");
        var edits = new List<ExePatchEdit>(editsNode.Count);
        foreach (var item in editsNode)
        {
            if (item is not JsonObject e) throw new ExePatchException("Each edit must be an object with offset, original and patched.");
            var offset = ParseOffset(e["offset"]);
            var original = ParseBytes(e["original"], "original");
            var patched = ParseBytes(e["patched"], "patched");
            if (original.Length == 0 || patched.Length == 0) throw new ExePatchException($"Edit at {OffsetText(offset)}: original and patched bytes must not be empty.");
            if (original.Length != patched.Length) throw new ExePatchException($"Edit at {OffsetText(offset)}: original and patched must be the same length.");
            if (original.Length > MaxEditLength) throw new ExePatchException($"Edit at {OffsetText(offset)} is too large.");
            if (original.AsSpan().SequenceEqual(patched)) throw new ExePatchException($"Edit at {OffsetText(offset)} doesn't change any bytes.");
            if (offset > long.MaxValue - original.Length) throw new ExePatchException($"Edit at {OffsetText(offset)} is out of range.");
            edits.Add(new ExePatchEdit(offset, original, patched));
        }
        edits.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        for (int i = 1; i < edits.Count; i++)
        {
            var prev = edits[i - 1];
            if (prev.Offset + prev.Original.Length > edits[i].Offset)
                throw new ExePatchException($"Edits at {OffsetText(prev.Offset)} and {OffsetText(edits[i].Offset)} overlap.");
        }
        var integrity = Str(o, "integrity")?.Trim();
        var file = new ExePatchFile
        {
            Format = FormatId,
            Name = name,
            Description = description,
            Target = target.Replace('\\', '/'),
            OriginalSha256 = sha,
            Edits = edits,
            Integrity = integrity,
            SourceName = Path.GetFileName(sourceName),
        };
        if (!string.IsNullOrEmpty(integrity))
        {
            var expect = NormalizeIntegrity(integrity) ?? throw new ExePatchException("integrity must look like sha256: followed by 64 hex characters.");
            var got = IntegrityOf(file);
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expect), Convert.FromHexString(got)))
                throw new ExePatchException("The patch file's integrity stamp doesn't match its contents. It may have been changed after it was locked.");
        }
        return file;
    }

    /// <summary>Why <paramref name="target"/> can't be used as a path relative to a cab folder, or null if it is fine.</summary>
    public static string? TargetProblem(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return "The patch needs a target file (a path relative to the cab folder).";
        var t = target.Trim().Replace('\\', '/');
        if (t.StartsWith('/') || t.StartsWith('\\') || (t.Length > 1 && t[1] == ':')) return "The target must be a path relative to the cab folder, not a full path.";
        if (t.StartsWith("//") || t.Contains(':')) return "The target isn't a valid relative path.";
        var parts = t.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p is "." or "..")) return "The target path can't contain '..'.";
        if (parts.Any(p => p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)) return "The target path has an invalid character.";
        if (!parts[^1].EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "The target must be an .exe file.";
        return null;
    }

    public static string ResolveTarget(string folder, string target)
    {
        if (TargetProblem(target) is { } why) throw new ExePatchException(why);
        var combined = Path.GetFullPath(Path.Combine(folder, target.Replace('/', Path.DirectorySeparatorChar)));
        if (!CabRunningCheck.IsUnder(folder, combined))
            throw new ExePatchException("The target path would leave the cab folder.");
        return combined;
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    public static string Canonical(ExePatchFile p)
    {
        var edits = new JsonArray();
        foreach (var e in p.Edits.OrderBy(x => x.Offset))
        {
            edits.Add(new JsonObject
            {
                ["offset"] = e.Offset,
                ["original"] = Convert.ToHexString(e.Original).ToLowerInvariant(),
                ["patched"] = Convert.ToHexString(e.Patched).ToLowerInvariant(),
            });
        }
        var o = new JsonObject
        {
            ["description"] = p.Description,
            ["edits"] = edits,
            ["format"] = FormatId,
            ["name"] = p.Name,
            ["originalSha256"] = p.OriginalSha256.ToLowerInvariant(),
            ["target"] = p.Target.Replace('\\', '/'),
        };
        return o.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    public static string IntegrityOf(ExePatchFile p) => Sha256Hex(Encoding.UTF8.GetBytes(Canonical(p)));
    public static string IntegrityStamp(ExePatchFile p) => "sha256:" + IntegrityOf(p);

    public static string? NormalizeSha(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var hex = new string(s.Trim().Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (hex.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) hex = hex[7..];
        if (hex.Length != 64 || !hex.All(Uri.IsHexDigit)) return null;
        return hex.ToLowerInvariant();
    }

    public static string OffsetText(long offset) => "0x" + offset.ToString("x", CultureInfo.InvariantCulture);

    public static long ParseOffset(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) return CheckOffset(l);
            if (v.TryGetValue<int>(out var i)) return CheckOffset(i);
            if (v.TryGetValue<string>(out var s)) return ParseOffsetText(s);
        }
        throw new ExePatchException("Each edit needs a numeric offset (decimal or 0x… hex).");
    }

    public static long ParseOffsetText(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) throw new ExePatchException("Each edit needs an offset.");
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h)) throw new ExePatchException("Invalid hex offset: " + s);
            return CheckOffset(h);
        }
        if (!long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d)) throw new ExePatchException("Invalid offset: " + s);
        return CheckOffset(d);
    }

    private static long CheckOffset(long n) => n < 0 ? throw new ExePatchException("Offsets must be zero or greater.") : n;

    public static byte[] ParseBytes(JsonNode? n, string field)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return ParseHex(s, field);
        }
        if (n is JsonArray arr)
        {
            if (arr.Count > MaxEditLength) throw new ExePatchException($"{field} is too long.");
            var b = new byte[arr.Count];
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonValue iv || !iv.TryGetValue<int>(out var x) || x is < 0 or > 255)
                    throw new ExePatchException($"{field}: byte lists must be numbers 0-255.");
                b[i] = (byte)x;
            }
            return b;
        }
        throw new ExePatchException($"{field} must be a hex string (spaces allowed) or a list of bytes.");
    }

    public static byte[] ParseHex(string? s, string field)
    {
        if (string.IsNullOrWhiteSpace(s)) throw new ExePatchException($"{field} is empty.");
        var hex = new string(s.Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
        if (hex.Length == 0 || (hex.Length % 2) != 0 || !hex.All(Uri.IsHexDigit))
            throw new ExePatchException($"{field} must be even-length hexadecimal.");
        if (hex.Length / 2 > MaxEditLength) throw new ExePatchException($"{field} is too long.");
        return Convert.FromHexString(hex);
    }

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : o[key]?.ToString();

    private static string? NormalizeIntegrity(string s)
    {
        s = s.Trim();
        if (s.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        return NormalizeSha(s) is { } h ? h : null;
    }
}

/// <summary>A small YAML 1.2 subset (maps, lists, scalars, comments) used only for private patch files.</summary>
internal static class YamlLite
{
    public static JsonNode Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var i = 0;
        var node = ReadBlock(lines, ref i, 0);
        SkipEmpty(lines, ref i, 0);
        if (i < lines.Count()) { /* trailing empties already skipped */ }
        return node;
    }

    private static int Count(this string[] lines) => lines.Length;

    private static JsonNode ReadBlock(string[] lines, ref int i, int minIndent)
    {
        SkipEmpty(lines, ref i, minIndent);
        if (i >= lines.Length) return new JsonObject();
        var (indent, content) = Split(lines[i]);
        if (indent < minIndent) return new JsonObject();
        if (content.StartsWith("- ") || content == "-") return ReadList(lines, ref i, indent);
        return ReadMap(lines, ref i, indent);
    }

    private static JsonObject ReadMap(string[] lines, ref int i, int indent)
    {
        var o = new JsonObject();
        while (i < lines.Length)
        {
            SkipEmpty(lines, ref i, indent);
            if (i >= lines.Length) break;
            var (ind, content) = Split(lines[i]);
            if (ind < indent) break;
            if (ind > indent) throw new FormatException($"Unexpected indent at line {i + 1}.");
            if (content.StartsWith("- ")) throw new FormatException($"Unexpected list item at line {i + 1}.");
            var colon = IndexOfKeyColon(content);
            if (colon < 0) throw new FormatException($"Expected 'key: value' at line {i + 1}.");
            var key = Unquote(content[..colon].Trim());
            var rest = content[(colon + 1)..].Trim();
            i++;
            JsonNode value;
            if (rest is "|" or ">" or "|-" or "|+" or ">-" or ">+")
                value = JsonValue.Create(ReadFolded(lines, ref i, indent + 1, rest[0] == '>'))!;
            else if (rest.Length > 0) value = ParseScalar(rest);
            else
            {
                SkipEmpty(lines, ref i, indent + 1);
                if (i < lines.Length && Split(lines[i]).indent >= indent + 1) value = ReadBlock(lines, ref i, indent + 1);
                else value = JsonValue.Create("")!;
            }
            o[key] = value;
        }
        return o;
    }

    private static JsonArray ReadList(string[] lines, ref int i, int indent)
    {
        var a = new JsonArray();
        while (i < lines.Length)
        {
            SkipEmpty(lines, ref i, indent);
            if (i >= lines.Length) break;
            var (ind, content) = Split(lines[i]);
            if (ind < indent) break;
            if (ind > indent) throw new FormatException($"Unexpected indent at line {i + 1}.");
            if (!(content.StartsWith("- ") || content == "-")) break;
            var rest = content == "-" ? "" : content[2..].Trim();
            i++;
            if (rest.Length == 0)
            {
                SkipEmpty(lines, ref i, indent + 1);
                a.Add(i < lines.Length && Split(lines[i]).indent >= indent + 1 ? ReadBlock(lines, ref i, indent + 1) : new JsonObject());
            }
            else if (rest.Contains(':') && IndexOfKeyColon(rest) >= 0)
            {
                // Inline map start on the dash line: "- offset: 1"
                var fake = new string(' ', indent + 2) + rest;
                var injected = new List<string> { fake };
                var j = i;
                while (j < lines.Length)
                {
                    SkipEmpty(lines, ref j, indent + 2);
                    if (j >= lines.Length) break;
                    var (ni, nc) = Split(lines[j]);
                    if (ni <= indent || nc.StartsWith("- ")) break;
                    injected.Add(lines[j]);
                    j++;
                }
                var k = 0;
                var arr = injected.ToArray();
                a.Add(ReadMap(arr, ref k, indent + 2));
                i = j;
            }
            else a.Add(ParseScalar(rest));
        }
        return a;
    }

    private static string ReadFolded(string[] lines, ref int i, int minIndent, bool fold)
    {
        var sb = new StringBuilder();
        while (i < lines.Length)
        {
            if (IsBlank(lines[i])) { sb.Append('\n'); i++; continue; }
            var (ind, content) = Split(lines[i]);
            if (ind < minIndent) break;
            if (sb.Length > 0) sb.Append(fold ? ' ' : '\n');
            sb.Append(content);
            i++;
        }
        return sb.ToString().TrimEnd();
    }

    private static JsonNode ParseScalar(string s)
    {
        if (s is "null" or "~" or "Null" or "NULL") return JsonValue.Create((string?)null)!;
        if (s is "true" or "True" or "TRUE") return JsonValue.Create(true);
        if (s is "false" or "False" or "FALSE") return JsonValue.Create(false);
        if ((s.StartsWith('"') && s.EndsWith('"')) || (s.StartsWith('\'') && s.EndsWith('\''))) return JsonValue.Create(Unquote(s));
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return JsonValue.Create(n);
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && long.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h))
            return JsonValue.Create(h);
        return JsonValue.Create(s);
    }

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
            return JsonNode.Parse(s)?.GetValue<string>() ?? s[1..^1];
        if (s.Length >= 2 && s[0] == '\'' && s[^1] == '\'')
            return s[1..^1].Replace("''", "'");
        return s;
    }

    private static int IndexOfKeyColon(string s)
    {
        bool q = false, sq = false;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '"' && !sq) q = !q;
            else if (s[i] == '\'' && !q) sq = !sq;
            else if (s[i] == ':' && !q && !sq && (i + 1 == s.Length || s[i + 1] is ' ' or '\t')) return i;
        }
        return -1;
    }

    private static void SkipEmpty(string[] lines, ref int i, int minIndent)
    {
        while (i < lines.Length)
        {
            if (IsBlank(lines[i])) { i++; continue; }
            break;
        }
    }

    private static bool IsBlank(string line)
    {
        var t = line.Trim();
        return t.Length == 0 || t.StartsWith('#');
    }

    private static (int indent, string content) Split(string line)
    {
        int i = 0;
        while (i < line.Length && line[i] == ' ') i++;
        if (i < line.Length && line[i] == '\t') throw new FormatException("YAML patch files can't use tabs for indent.");
        var rest = line[i..];
        var hash = IndexOfComment(rest);
        if (hash >= 0) rest = rest[..hash].TrimEnd();
        return (i, rest);
    }

    private static int IndexOfComment(string s)
    {
        bool q = false, sq = false;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '"' && !sq) q = !q;
            else if (s[i] == '\'' && !q) sq = !sq;
            else if (s[i] == '#' && !q && !sq && (i == 0 || s[i - 1] is ' ' or '\t')) return i;
        }
        return -1;
    }
}

public sealed class ExePatchException(string message) : Exception(message);
