using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Security;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-11-30] Shared or default card.ini values (a copied game pack, or a community launcher's unused defaults)
/// make many installs look like one player on the matchmaker. This type classifies a folder's existing card.ini
/// (read only). New identities live in <see cref="CabCardStore"/>; this type never writes, replaces, or deletes
/// card.ini.
/// </summary>
public static class SharedCardIds
{
    public const string BackupTag = ".bak-shared-";

    /// <summary>Well-known community-launcher UI defaults (EXVSLauncher: access code "0000" and chip "Player1" / P2–P4).
    /// These are published placeholders, not player secrets.</summary>
    public static readonly IReadOnlyList<(string Access, string Chip)> KnownDefaults = new[]
    {
        ("0000", "PLAYER1"),
        ("0000", "PLAYER1_P2"),
        ("0000", "PLAYER1_P3"),
        ("0000", "PLAYER1_P4"),
    };

    public enum Kind { Missing, Invalid, KnownDefault, Unique }

    /// <summary>Why a cab should keep, auto-make, or be offered a new card. Never includes the raw codes.</summary>
    public sealed record Status(Kind Kind, string Reason, bool OfferReplace)
    {
        public static Status Of(CardIdentity? card)
        {
            if (card is null) return new(Kind.Missing, "This folder has no card.ini.", false);
            var a = CardIdentity.Norm(card.AccessCode);
            var c = CardIdentity.Norm(card.ChipId);
            if (a.Length == 0 || c.Length == 0)
                return new(Kind.Invalid, "This folder's card.ini has no access code or chip id.", true);
            if (IsKnownDefault(a, c))
                return new(Kind.KnownDefault, "This cab's card uses well-known default values (for example a community launcher's unused defaults).", true);
            if (!card.Valid)
                return new(Kind.Invalid, "This folder's card.ini is missing a valid access code or chip id.", true);
            return new(Kind.Unique, "This cab has a unique-looking card.", false);
        }
    }

    /// <summary>True for the published launcher defaults, a lone "0000" access code, or an all-zero access code.</summary>
    public static bool IsKnownDefault(string access, string chip)
    {
        var a = CardIdentity.Norm(access);
        var c = CardIdentity.Norm(chip);
        if (KnownDefaults.Any(d => d.Access == a && d.Chip == c)) return true;
        if (a == "0000") return true;
        return a.Length > 0 && a.All(ch => ch == '0');
    }

    public static Status InspectFolder(string folder)
    {
        var card = CardIdentity.ReadFolder(folder);
        if (card is not null) return Status.Of(card);
        // A file that is present but empty or unreadable is invalid (opt-in replace), not "missing".
        if (File.Exists(Path.Combine(folder, CardIdentity.FileName)))
            return new(Kind.Invalid, "This folder's card.ini has no access code or chip id.", true);
        return Status.Of(null);
    }

    /// <summary>Does not write card.ini. Kept so older callers stay safe; a missing file stays missing.</summary>
    public static string? EnsureMissing(string folder, ICabRunningCheck running, Func<CardIdentity, bool>? taken = null)
    {
        _ = (folder, running, taken);
        return null;
    }

    public sealed record ReplaceResult(bool Ok, string Message, string? Backup, bool CopiedStats);

    /// <summary>Deprecated: no longer writes card.ini. Use <see cref="CabCardStore"/> to mint a Client card and
    /// optionally copy local stats. Always returns a refusal so leftover callers cannot change the folder file.</summary>
    public static ReplaceResult Replace(string folder, ICabRunningCheck running, Func<CardIdentity, bool>? taken = null,
        CardStore? cards = null, ServerConfig? cfg = null, Func<DateTime>? now = null)
    {
        _ = (folder, running, taken, cards, cfg, now);
        return new(false, "The folder's card.ini is never changed. Use the Client card instead.", null, false);
    }

}
