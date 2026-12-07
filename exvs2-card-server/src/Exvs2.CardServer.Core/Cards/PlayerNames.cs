using System.Globalization;
using System.Text;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// [2026-12-07] The one rule for a card's player name (the name the game shows). The card server keeps it in the card's
/// <c>MobileUserGroup.player_name</c>; the Client's card list shows that same name.
/// <para>What the game itself decides (fast-decomp on the game exe plus the protocol, 2026-12-07): the game has no request that sets
/// a name (no name call in <c>MethodType</c>, and no name-entry text in the exe), so the name only ever comes from the card
/// server in the PreLoadCard reply, as UTF-8 text drawn in Flash text fields (the <c>/PlayerName*_mc/*_dt</c> fields). The game
/// does not check the name on its side, so the rule is ours.</para>
/// <para>The rule is the one this project has used for the arcade's own limits since the web card editor was specified
/// (docs/ADMIN-FEATURES.md "Player name"; the same set as <c>TextRules</c> in the admin prototype): 1 to 12 characters as the
/// player sees them (a full-width letter or kana counts as one), from the set the cab can render: Latin letters and digits
/// (half- or full-width), hiragana, katakana (half- or full-width), a few symbols, and a space between characters. No space at
/// either end. A name is kept exactly as typed: the Client does not convert full-width to half-width or back.</para>
/// </summary>
public static class PlayerNames
{
    public const int MaxLength = 12;
    /// <summary>The name a card gets when nothing else is known (the game's own default is "PILOT").</summary>
    public const string Default = "PILOT";

    public const string EmptyProblem = "Type a name (1 to 12 characters).";
    public const string TooLongProblem = "That name is too long. Use 12 characters or fewer.";
    public const string BadCharProblem = "That name has a character the game can't show. Use letters, numbers, kana or common symbols.";

    private const string Symbols = "!?&@#*+-=/:;<>()[]_・☆★♪∞ー";

    /// <summary>True for a character the cab can render in a name (the project's player-name set).</summary>
    public static bool IsAllowedChar(char c)
    {
        if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9') return true;
        if (c is >= 'ａ' and <= 'ｚ' or >= 'Ａ' and <= 'Ｚ' or >= '０' and <= '９') return true;   // full-width Latin and digits
        if (c is >= '\u3041' and <= '\u3096') return true;   // hiragana
        if (c is >= '\u30A1' and <= '\u30FA') return true;   // katakana
        if (c is >= '\uFF66' and <= '\uFF9F') return true;   // half-width katakana and sound marks
        if (c == ' ') return true;                              // inner spaces only; the ends are trimmed
        return Symbols.Contains(c);
    }

    /// <summary>Characters the player sees (text elements), not UTF-16 units.</summary>
    public static int Length(string s) => new StringInfo(s).LengthInTextElements;

    static bool Hidden(Rune r)
    {
        switch (Rune.GetUnicodeCategory(r))
        {
            case UnicodeCategory.Control:
            case UnicodeCategory.Format:
            case UnicodeCategory.Surrogate:
            case UnicodeCategory.PrivateUse:
            case UnicodeCategory.OtherNotAssigned:
            case UnicodeCategory.LineSeparator:
            case UnicodeCategory.ParagraphSeparator:
                return true;
            default:
                return false;
        }
    }

    /// <summary>Checks what the player typed (edge spaces are trimmed first). <paramref name="problem"/> is one plain line, or null.</summary>
    public static bool TryClean(string? typed, out string clean, out string? problem)
    {
        clean = (typed ?? "").Trim();
        problem = null;
        if (clean.Length == 0) { problem = EmptyProblem; return false; }
        if (clean.Any(ch => !IsAllowedChar(ch))) { problem = BadCharProblem; return false; }
        if (Length(clean) > MaxLength) { problem = TooLongProblem; return false; }
        return true;
    }

    /// <summary>Makes any text fit the rule without failing (imports, defaults): hidden characters dropped, edges trimmed, cut to 12
    /// characters; <see cref="Default"/> when nothing is left.</summary>
    public static string Fit(string? name)
    {
        var sb = new StringBuilder();
        var s = name ?? "";
        for (var i = 0; i < s.Length;)
        {
            if (!Rune.TryGetRuneAt(s, i, out var r)) { i++; continue; }
            if (!Hidden(r)) sb.Append(r.ToString());
            i += r.Utf16SequenceLength;
        }
        var t = sb.ToString().Trim();
        if (Length(t) > MaxLength)
        {
            var e = StringInfo.GetTextElementEnumerator(t);
            var cut = new StringBuilder();
            for (var n = 0; n < MaxLength && e.MoveNext(); n++) cut.Append((string)e.Current);
            t = cut.ToString().TrimEnd();
        }
        return t.Length == 0 ? Default : t;
    }

    /// <summary>The server's own default name, "PILOT" (not a name a player chose).</summary>
    public static bool IsDefault(string? name) => string.IsNullOrWhiteSpace(name) || name.Trim().Equals(Default, StringComparison.OrdinalIgnoreCase);
}
