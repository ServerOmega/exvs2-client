using System.IO.Compression;
using System.Text;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// [2026-12-08] The one rule for a card's player name (the name the game shows). The card server keeps it in the card's
/// <c>MobileUserGroup.player_name</c>; the Client's card list shows that same name.
/// <para><b>Which characters the cab can draw.</b> The game draws text with its own bitmap fonts (format "NUF"). Three font files are in the
/// game's data packs: one "Bold" (Latin only) and two "Normal" fonts that hold exactly the same 7,084 characters (fast-decomp on the game exe
/// shows the glyph lookup takes one UTF-16 code unit and finds its 32-byte entry by the unit's high and low byte; a code
/// unit with no entry is drawn as an asterisk). The allowed set below is the "Normal" fonts' glyph table, read from the game's data: all
/// printable ASCII, most of Latin-1 (not U+00A0), a few Latin letters with accents, Greek and Cyrillic letters, hiragana, katakana,
/// 6,356 kanji, full-width Latin and digits, and common symbols. Not in it: half-width katakana, emoji and anything above U+FFFF, control and
/// invisible characters.</para>
/// <para>Length: 12 characters (UTF-16 code units, which is what the game draws; the protocol has no limit, so 12 is this project's limit), with
/// no space at either end.</para>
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

    // One bit per UTF-16 code unit, set when the game's "Normal" font has a glyph for it (raw deflate, base64).
    const string GlyphBits =
        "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" +
        "W//Nu/nt8I6R8=";

    static readonly byte[] Glyphs = LoadGlyphs();

    static byte[] LoadGlyphs()
    {
        using var z = new DeflateStream(new MemoryStream(Convert.FromBase64String(GlyphBits)), CompressionMode.Decompress);
        var bits = new byte[8192];
        z.ReadExactly(bits);
        return bits;
    }

    /// <summary>How many characters the game's font can draw (for tests and diagnostics).</summary>
    public static int SupportedCount
    {
        get { var n = 0; foreach (var b in Glyphs) n += System.Numerics.BitOperations.PopCount(b); return n; }
    }

    /// <summary>Characters the game draws for this text: UTF-16 code units (the unit its font table is indexed by).</summary>
    public static int Length(string s) => s.Length;

    /// <summary>True when the game's font has a glyph for this UTF-16 code unit. Surrogates (emoji) never have one.</summary>
    public static bool IsAllowedChar(char c) => (Glyphs[c >> 3] & (1 << (c & 7))) != 0;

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

    /// <summary>
    /// Makes any text fit the game's font without failing: characters the font can't draw (and hidden ones) are dropped, edges trimmed, cut to
    /// 12 UTF-16 code units; <see cref="Default"/> when nothing is left.
    /// </summary>
    public static string Fit(string? name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name ?? "")
            if (!char.IsSurrogate(ch) && IsAllowedChar(ch)) sb.Append(ch);
        var t = sb.ToString().Trim();
        if (t.Length > MaxLength) t = t[..MaxLength].TrimEnd();
        // a cut can leave half of a surrogate pair only if the pair was allowed, which it isn't; still guard
        if (t.Length > 0 && char.IsHighSurrogate(t[^1])) t = t[..^1];
        return t.Length == 0 ? Default : t;
    }

    /// <summary>Exactly the default "PILOT" (any case, edges trimmed): the one in-game name the Client treats as "no name chosen".</summary>
    public static bool IsExactDefault(string? name) => name is not null && name.Trim().Equals(Default, StringComparison.OrdinalIgnoreCase);

    /// <summary>The server's own default name, "PILOT" (not a name a player chose).</summary>
    public static bool IsDefault(string? name) => string.IsNullOrWhiteSpace(name) || name.Trim().Equals(Default, StringComparison.OrdinalIgnoreCase);
}
