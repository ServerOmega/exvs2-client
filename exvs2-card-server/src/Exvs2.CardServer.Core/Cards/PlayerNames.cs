using System.Globalization;
using System.Text;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// [2026-12-07] The one rule for a card's player name (the name the game shows). The card server keeps it in the card's
/// <c>MobileUserGroup.player_name</c>; the Client's card list shows that same name.
/// <para>What the game does with a name (fast-decomp on the game exe plus the protocol, 2026-12-07): no request sets a name and the
/// game has no name-entry screen, so the name only comes from the card server in the PreLoadCard reply, as a UTF-8 string with no
/// length limit in the protocol. The exe imports no Windows font calls; its font code is a bitmap-font renderer (<c>CBitmapFont</c>) that looks each
/// UTF-16 code unit up (a 16-bit value) in a glyph table indexed by the unit's two bytes, so only characters up to U+FFFF can have a
/// glyph. A code unit with no glyph is replaced by the glyph for an asterisk, not a box or a blank. Space, the ideographic space (U+3000)
/// and the no-break space (U+00A0) only move the pen. So the game draws kanji, kana, Latin, symbols and so on if the font has them,
/// and cannot draw emoji or any other character above U+FFFF (each half would show as an asterisk).</para>
/// <para>The rule therefore refuses only what the game cannot draw as itself: control, invisible, unassigned and private-use
/// characters, combining marks, spaces other than the three it knows, and everything above U+FFFF (emoji). Length: 12 characters
/// (UTF-16 code units, which is what the game draws; the protocol has no limit, so 12 is this project's limit, kept from the card
/// editor), with no space at either end. Whether a rare character is in the font's table can't be checked here: the font is inside
/// the game's packed data.</para>
/// </summary>
public static class PlayerNames
{
    public const int MaxLength = 12;
    /// <summary>The name a card gets when nothing else is known (the game's own default is "PILOT").</summary>
    public const string Default = "PILOT";

    public const string EmptyProblem = "Type a name (1 to 12 characters).";
    public const string TooLongProblem = "That name is too long. Use 12 characters or fewer.";
    public const string EmojiProblem = "The game can't show emoji. Use letters, kana, kanji or common symbols.";
    public const string BadCharProblem = "That name has a character the game can't show.";

    /// <summary>Characters the game draws for this text: UTF-16 code units (the unit its font table is indexed by).</summary>
    public static int Length(string s) => s.Length;

    /// <summary>True for a character that is the game's three spaces: they move the pen without a glyph.</summary>
    static bool IsKnownSpace(char c) => c is ' ' or '\u3000' or '\u00A0';

    /// <summary>True when the game can draw this UTF-16 code unit as itself (given its font has the glyph).</summary>
    public static bool IsAllowedChar(char c)
    {
        if (IsKnownSpace(c)) return true;
        switch (char.GetUnicodeCategory(c))
        {
            case UnicodeCategory.Control:
            case UnicodeCategory.Format:
            case UnicodeCategory.Surrogate:
            case UnicodeCategory.PrivateUse:
            case UnicodeCategory.OtherNotAssigned:
            case UnicodeCategory.LineSeparator:
            case UnicodeCategory.ParagraphSeparator:
            case UnicodeCategory.SpaceSeparator:      // the other spaces have no glyph
            case UnicodeCategory.NonSpacingMark:      // the font draws marks as letters of their own, not over the one before
            case UnicodeCategory.EnclosingMark:
                return false;
            default:
                return true;
        }
    }

    static bool IsHidden(Rune r)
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
        if (clean.Any(char.IsSurrogate)) { problem = EmojiProblem; return false; }
        if (clean.Any(ch => !IsAllowedChar(ch))) { problem = BadCharProblem; return false; }
        if (Length(clean) > MaxLength) { problem = TooLongProblem; return false; }
        return true;
    }

    /// <summary>Makes any text fit without failing (imports, defaults, names that already exist): hidden characters dropped, edges
    /// trimmed, cut to 12 UTF-16 code units at a character boundary; <see cref="Default"/> when nothing is left. It keeps characters
    /// TryClean would refuse (an old name with an emoji stays as it was).</summary>
    public static string Fit(string? name)
    {
        var sb = new StringBuilder();
        var s = name ?? "";
        for (var i = 0; i < s.Length;)
        {
            if (!Rune.TryGetRuneAt(s, i, out var r)) { i++; continue; }
            if (!IsHidden(r)) sb.Append(r.ToString());
            i += r.Utf16SequenceLength;
        }
        var t = sb.ToString().Trim();
        if (t.Length > MaxLength)
        {
            var cut = new StringBuilder();
            foreach (var r in t.EnumerateRunes())
            {
                if (cut.Length + r.Utf16SequenceLength > MaxLength) break;
                cut.Append(r.ToString());
            }
            t = cut.ToString().TrimEnd();
        }
        return t.Length == 0 ? Default : t;
    }

    /// <summary>Exactly the default "PILOT" (any case, edges trimmed): the one in-game name the Client may replace on an older card.</summary>
    public static bool IsExactDefault(string? name) => name is not null && name.Trim().Equals(Default, StringComparison.OrdinalIgnoreCase);

    /// <summary>The server's own default name, "PILOT" (not a name a player chose).</summary>
    public static bool IsDefault(string? name) => string.IsNullOrWhiteSpace(name) || name.Trim().Equals(Default, StringComparison.OrdinalIgnoreCase);
}

