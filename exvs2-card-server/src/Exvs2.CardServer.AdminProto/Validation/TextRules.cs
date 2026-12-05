using System.Globalization;

namespace Exvs2.CardServer.AdminProto.Validation;

/// <summary>
/// Our own rule for text the cab has to render (names, titles, messages). It is deliberately conservative; the exact
/// set the cab's font supports is an open question (docs/ADMIN-API.md §7).
/// </summary>
public static class TextRules
{
    public const int PlayerNameMax = 12;
    public const int TeamNameMax = 12;
    public const int MessageMax = 13;

    private const string Symbols = "!?&@#*+-=/:;<>()[]_・☆★♪∞ー";

    /// <summary>Length in user-perceived characters (text elements), not UTF-16 units.</summary>
    public static int Length(string s) => new StringInfo(s).LengthInTextElements;

    public static bool IsAllowedChar(char c)
    {
        if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9') return true;
        if (c is >= 'ａ' and <= 'ｚ' or >= 'Ａ' and <= 'Ｚ' or >= '０' and <= '９') return true; // full-width Latin / digits
        if (c is >= '\u3041' and <= '\u3096') return true; // hiragana
        if (c is >= '\u30A1' and <= '\u30FA') return true; // katakana
        if (c is >= '\uFF66' and <= '\uFF9F') return true; // half-width katakana and sound marks
        if (c == ' ' ) return true; // inner spaces only; edges are checked separately
        return Symbols.Contains(c);
    }

    /// <summary>Null when valid, otherwise a short reason.</summary>
    public static string? Check(string? value, int min, int max)
    {
        value ??= "";
        int len = Length(value);
        if (len < min) return min == 1 ? "cannot be empty" : $"must be at least {min} characters";
        if (len > max) return $"cannot be longer than {max} characters";
        if (value.Length > 0 && (value[0] == ' ' || value[^1] == ' ')) return "cannot start or end with a space";
        foreach (var c in value)
            if (char.IsControl(c) || !IsAllowedChar(c)) return $"contains a character the cab cannot show: '{(char.IsControl(c) ? '?' : c)}'";
        return null;
    }
}
