using Exvs2.CardServer.Core.Game;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-05] Read-only check of whether a cab folder can give the game a card to read. A folder whose card file is
/// missing, can't be read, or isn't in the format the game accepts makes the game reject the card on its own, before it
/// asks the card server anything (the player sees "This card can't be used right now" and the card server log shows no
/// card request). This type only looks: it never writes, replaces, backs up or deletes any file in the cab folder.
/// The wording is deliberately generic, so it still fits when cards are stored somewhere else.
/// </summary>
public static class CardReaderCheck
{
    public enum Status
    {
        /// <summary>A card the game can read is there.</summary>
        Ok,
        /// <summary>No card file in the folder.</summary>
        NoCard,
        /// <summary>A card file is there but holds no card (empty, damaged or not a card file).</summary>
        Unreadable,
        /// <summary>A card file is there but its values aren't in the format the game reads (a placeholder).</summary>
        Invalid,
        /// <summary>The card reader file is clearly absent from a folder that holds the game.</summary>
        NoReader,
        /// <summary>Can't tell (folder missing, file busy). Never shown as a problem.</summary>
        Unknown,
    }

    public const string ReaderFile = "bngrw.dll";

    public const string NoCardLine = "This cab has no card the game can read.";
    public const string NoReaderLine = "This cab has no card reader file the game can use.";

    /// <summary>One plain line for a problem status, or null for Ok / Unknown.</summary>
    public static string? Line(Status s) => s switch
    {
        Status.NoCard or Status.Unreadable or Status.Invalid => NoCardLine,
        Status.NoReader => NoReaderLine,
        _ => null,
    };

    /// <summary>Classifies a cab folder. Read only.</summary>
    public static Status Inspect(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return Status.Unknown;
        try
        {
            if (!Directory.Exists(folder)) return Status.Unknown;
            // Only when the folder plainly holds the game and the reader file isn't there at all. A different or renamed
            // third-party reader is not judged.
            if (File.Exists(Path.Combine(folder, Exvs2.CardServer.Local.Parity.ExactExeRunningCheck.CabExe)) && !File.Exists(Path.Combine(folder, ReaderFile)))
                return Status.NoReader;
            var file = Path.Combine(folder, CardIdentity.FileName);
            if (!File.Exists(file)) return Status.NoCard;
            var bytes = CabFileIo.ReadShared(file);
            if (bytes is null) return Status.NoCard;
            CardIdentity? card;
            try
            {
                var doc = IniText.Parse(bytes);
                var a = doc.Get("card", "accessCode"); var c = doc.Get("card", "chipId");
                card = string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(c) ? null : new CardIdentity(a.Trim(), c.Trim());
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException) { card = null; }
            if (card is null) return Status.Unreadable;
            return card.Valid ? Status.Ok : Status.Invalid;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Status.Unknown; }
    }

    /// <summary>
    /// The one line a cab row shows about its card, or null. A refusal from the card server comes first, then a card the game can't
    /// read, then "no card seen yet". All three are plain text with no card ids and no serials.
    /// </summary>
    public static string? RowLine(string? refusal, Status reader, bool noCardSeen)
        => refusal ?? Line(reader) ?? (noCardSeen ? CabCardWatch.NoCardSeenLine : null);
}
