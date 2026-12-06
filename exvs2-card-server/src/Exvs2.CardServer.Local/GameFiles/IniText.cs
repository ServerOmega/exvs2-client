using System.Text;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// A game INI kept byte for byte except the values we set: BOM or not, CRLF or LF, comments, order and spacing stay.
/// Keys and sections match case-insensitively. A missing key goes after the last key of its section; a missing
/// section is added at the end. Values are written as <c>Key=Value</c> with the line's own spacing kept.
/// </summary>
public sealed class IniText
{
    private readonly List<string> _lines;
    private readonly bool _bom;
    private readonly string _nl;
    private readonly bool _finalNewline;

    private IniText(List<string> lines, bool bom, string nl, bool finalNewline) { _lines = lines; _bom = bom; _nl = nl; _finalNewline = finalNewline; }

    public static IniText Parse(byte[] bytes)
    {
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        var text = Encoding.UTF8.GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
        var nl = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var final = text.EndsWith('\n');
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        if (final) lines.RemoveAt(lines.Count - 1);
        return new IniText(lines, bom, nl, final || lines.Count == 0);
    }

    public static IniText Empty() => new(new List<string>(), false, "\r\n", true);

    public byte[] ToBytes()
    {
        var body = string.Join(_nl, _lines) + (_finalNewline && _lines.Count > 0 ? _nl : "");
        var b = Encoding.UTF8.GetBytes(body);
        return _bom ? new byte[] { 0xEF, 0xBB, 0xBF }.Concat(b).ToArray() : b;
    }

    private static string? SectionOf(string line)
    {
        var t = line.Trim();
        return t.Length > 2 && t[0] == '[' && t[^1] == ']' ? t[1..^1].Trim() : null;
    }

    private static bool IsComment(string line) { var t = line.TrimStart(); return t.StartsWith(';') || t.StartsWith('#'); }

    private (int Index, int EqPos)? Find(string section, string key)
    {
        string? cur = null;
        for (var i = 0; i < _lines.Count; i++)
        {
            var l = _lines[i];
            if (SectionOf(l) is { } s) { cur = s; continue; }
            if (cur is null || !cur.Equals(section, StringComparison.OrdinalIgnoreCase) || IsComment(l)) continue;
            var eq = l.IndexOf('=');
            if (eq <= 0) continue;
            if (l[..eq].Trim().Equals(key, StringComparison.OrdinalIgnoreCase)) return (i, eq);
        }
        return null;
    }

    public bool HasSection(string section) => _lines.Any(l => SectionOf(l) is { } s && s.Equals(section, StringComparison.OrdinalIgnoreCase));

    public string? Get(string section, string key)
    {
        if (Find(section, key) is not { } f) return null;
        return _lines[f.Index][(f.EqPos + 1)..].Trim();
    }

    /// <summary>Key names in a section, in file order (comments skipped).</summary>
    public IReadOnlyList<string> Keys(string section)
    {
        var keys = new List<string>();
        string? cur = null;
        foreach (var l in _lines)
        {
            if (SectionOf(l) is { } s) { cur = s; continue; }
            if (cur is null || !cur.Equals(section, StringComparison.OrdinalIgnoreCase) || IsComment(l)) continue;
            var eq = l.IndexOf('=');
            if (eq > 0) keys.Add(l[..eq].Trim());
        }
        return keys;
    }

    /// <summary>Removes the key's line. True when the file changed.</summary>
    public bool Remove(string section, string key)
    {
        if (Find(section, key) is not { } f) return false;
        _lines.RemoveAt(f.Index);
        return true;
    }

    /// <summary>Removes the key's line and, when the line above is its <c>; Key: ...</c> comment, that line too. True when the file changed.</summary>
    public bool RemoveWithComment(string section, string key)
    {
        if (Find(section, key) is not { } f) return false;
        _lines.RemoveAt(f.Index);
        if (f.Index > 0)
        {
            var above = _lines[f.Index - 1].Trim();
            if (above.StartsWith("; " + key + ":", StringComparison.OrdinalIgnoreCase) || above.StartsWith(";" + key + ":", StringComparison.OrdinalIgnoreCase))
                _lines.RemoveAt(f.Index - 1);
        }
        return true;
    }

    /// <summary>
    /// Turns an active key into a comment <c># Key=Value  (off yyyyMMdd-HHmmss)</c>, the same form used on 11/20
    /// when a controller section is turned off so a leftover Mode line cannot block the keyboard.
    /// Returns the new line when the file changed; otherwise null. A missing key is left alone.
    /// </summary>
    public string? CommentOut(string section, string key, string stamp)
    {
        if (stamp.IndexOfAny(['\r', '\n']) >= 0) throw new ArgumentException("Stamp is one line.");
        if (Find(section, key) is not { } f) return null;
        var next = "# " + _lines[f.Index].Trim() + "  (off " + stamp + ")";
        if (_lines[f.Index] == next) return null;
        _lines[f.Index] = next;
        return next;
    }

    /// <summary>
    /// Turns an active key into a comment by putting a semicolon in front of the existing line, leaving the rest of
    /// the line unchanged. Returns the new line when the file changed; otherwise null.
    /// </summary>
    public string? CommentWithSemicolon(string section, string key)
    {
        if (Find(section, key) is not { } f) return null;
        var line = _lines[f.Index];
        if (IsComment(line)) return null;
        var next = ";" + line;
        _lines[f.Index] = next;
        return next;
    }

    /// <summary>Sets the value. True when the file changed.</summary>
    public bool Set(string section, string key, string value)
    {
        if (value.Contains('\n') || value.Contains('\r')) throw new ArgumentException("INI values are one line.");
        if (Find(section, key) is { } f)
        {
            var line = _lines[f.Index];
            var after = line[(f.EqPos + 1)..];
            var lead = after.Length - after.TrimStart().Length;
            var old = after.Trim();
            if (old == value) return false;
            _lines[f.Index] = line[..(f.EqPos + 1)] + after[..lead] + value;
            return true;
        }
        // add after the last key line of the section, or a new section at the end
        int? sectionStart = null, lastKey = null;
        string? cur = null;
        for (var i = 0; i < _lines.Count; i++)
        {
            if (SectionOf(_lines[i]) is { } s) { cur = s; if (s.Equals(section, StringComparison.OrdinalIgnoreCase) && sectionStart is null) sectionStart = i; continue; }
            if (cur is not null && cur.Equals(section, StringComparison.OrdinalIgnoreCase) && _lines[i].Contains('=') && !IsComment(_lines[i])) lastKey = i;
        }
        if (sectionStart is int ss)
        {
            _lines.Insert((lastKey ?? ss) + 1, $"{key}={value}");
            return true;
        }
        if (_lines.Count > 0 && _lines[^1].Trim().Length > 0) _lines.Add("");
        _lines.Add($"[{section}]");
        _lines.Add($"{key}={value}");
        return true;
    }

    /// <summary>
    /// Adds <paramref name="key"/> only when it is missing, optionally with a <c>; key: comment</c> line above it.
    /// Existing values are left alone. True when the file changed.
    /// </summary>
    public bool AddMissing(string section, string key, string value, string? comment = null)
    {
        if (Get(section, key) is not null) return false;
        Set(section, key, value);
        if (!string.IsNullOrWhiteSpace(comment) && Find(section, key) is { } f)
        {
            var cleaned = comment.Replace('\r', ' ').Replace('\n', ' ').Trim();
            var line = "; " + key + ": " + cleaned;
            _lines.Insert(f.Index, line);
        }
        return true;
    }
}
