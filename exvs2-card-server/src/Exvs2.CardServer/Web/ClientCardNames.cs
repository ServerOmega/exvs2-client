using System.Security.Cryptography;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.GameFiles;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-12-07] One name per card. The name a player types for a card in the Client is the card's in-game name (the card
/// server's player name); a rename here changes the in-game name, and a name changed anywhere else (the web card editor)
/// shows here. A new card is registered on this card server the moment it is made, with that name, so the game never shows
/// its create-a-card screens for it.
/// <para>Only the card's owner changes a card: the Client holds the card's secret values, and a rename goes through only when
/// the key those values derive is the key the card server stores for the card. Nothing here prints a card id, access code or
/// pilot id.</para>
/// </summary>
public static class ClientCardNames
{
    /// <summary>The name to use for what the player typed, or a one-line error.</summary>
    public static string Check(string? typed)
    {
        if (!PlayerNames.TryClean(typed, out var clean, out var problem)) throw new ApiException(400, "invalid_name", problem!);
        return clean;
    }

    /// <summary>The card's in-game name on this card server; null when the server has no such card (or can't be read).</summary>
    public static string? ServerNameOf(ServerContext ctx, CardIdentity card)
    {
        try
        {
            if (!card.Valid) return null;
            return ctx.Cards.FindByUid(CardKeys.Derive(CardIdentity.Norm(card.AccessCode), CardIdentity.Norm(card.ChipId)).Uid)?.Name;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or Microsoft.Data.Sqlite.SqliteException) { return null; }
    }

    /// <summary>
    /// Makes the card exist on this card server with <paramref name="name"/> as its player name, with the same record the game's own
    /// registration would make (same pilot id and leaderboard key, since those come from the card's values). A card that is already
    /// there is left exactly as it is. Returns false (nothing created) when this card server is not taking new cards.
    /// </summary>
    public static bool Register(ServerContext ctx, CardIdentity card, string name)
    {
        var cfg = ctx.Config.Config;
        if (!cfg.Cards.AllowRegistration) return false;
        var keys = CardKeys.Derive(CardIdentity.Norm(card.AccessCode), CardIdentity.Norm(card.ChipId));
        var (rec, created) = ctx.Cards.Create(keys, cfg, origin: "client", playerName: name);
        try { ctx.Cards.NoteAccessCode(rec.CardId, CardIdentity.Norm(card.AccessCode)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException) { }
        if (created) ctx.Cards.Audit("client", "card.register", rec.CardId, "registered when the card was made");
        return true;
    }

    /// <summary>
    /// Changes the card's in-game name. The card must be one this Client holds the values of (the caller got it from the card list).
    /// A card the server doesn't have yet only gets its list name (it is registered under it when the game first registers it).
    /// Returns the name that was set.
    /// </summary>
    public static string Rename(ServerContext ctx, CardIdentity card, string? typed)
    {
        var name = Check(typed);
        var keys = CardKeys.Derive(CardIdentity.Norm(card.AccessCode), CardIdentity.Norm(card.ChipId));
        var rec = ctx.Cards.FindByUid(keys.Uid);
        if (rec is null) return name;
        // Owner check: the card server stores the card's key; only someone holding the card's values derives it.
        if (rec.Key is not { Length: 32 } stored || !CryptographicOperations.FixedTimeEquals(stored, keys.Key))
            throw new ApiException(403, "not_your_card", "This card isn't yours to rename.");
        if (ctx.Cards.ActiveCabinet(rec.CardId) is not null)
            throw new ApiException(409, "card_in_use", "The card is in a cab right now. Finish the session (or wait for it to time out) and try again.");
        ctx.Cards.Update(rec.CardId, c =>
        {
            if (c.User.PlayerName == name) return false;
            c.User.PlayerName = name;
            c.SyncColumns();
            return true;
        });
        ctx.Cards.Audit("client", "card.rename", rec.CardId, "player name changed");
        return name;
    }

    public enum AdoptResult { Changed, NoChange, NotOnServer, InUse, NotOwned, BackupFailed }

    public sealed record AdoptOutcome(AdoptResult Result, string? OldName = null, string? NewName = null);

    /// <summary>
    /// [2026-12-08] One older card, once. The wanted name is the in-game name, or the Client's list name when the in-game name is missing
    /// (empty or the default "PILOT"), made to fit the characters the game's font can draw (<see cref="PlayerNames.Fit"/>: characters it can't
    /// draw are dropped, cut to 12, "PILOT" when nothing is left). When the wanted name differs from the in-game name, the in-game name is set
    /// to it, after a backup of the card database was made (<paramref name="backupOnce"/>, called at most once per run). Only the name columns
    /// change: pilot id, uid and leaderboard key stay, and no row is added. A card that is in a cab session is skipped (tried again later), and
    /// so is a card whose stored key isn't the key of the card values this Client holds. Only cards in this Client's own card list are passed in.
    /// </summary>
    public static AdoptOutcome AdoptName(ServerContext ctx, CardIdentity card, string? listName, Func<bool> backupOnce)
    {
        var keys = CardKeys.Derive(CardIdentity.Norm(card.AccessCode), CardIdentity.Norm(card.ChipId));
        var rec = ctx.Cards.FindByUid(keys.Uid);
        if (rec is null) return new(AdoptResult.NotOnServer);
        if (rec.Key is not { Length: 32 } stored || !CryptographicOperations.FixedTimeEquals(stored, keys.Key)) return new(AdoptResult.NotOwned);
        if (ctx.Cards.ActiveCabinet(rec.CardId) is not null) return new(AdoptResult.InUse);

        var inGame = rec.User.PlayerName ?? "";
        var source = PlayerNames.IsDefault(inGame)
            ? (CardVault.IsDefaultLabel(listName) ? null : listName)
            : inGame;
        var wanted = PlayerNames.Fit(source);
        if (wanted == inGame && wanted == rec.Name) return new(AdoptResult.NoChange);
        if (!backupOnce()) return new(AdoptResult.BackupFailed);

        string? old = null;
        var changed = false;
        ctx.Cards.Update(rec.CardId, c =>
        {
            // re-check inside the change: a name set meanwhile is judged again from what is stored now
            var now = c.User.PlayerName ?? "";
            var src = PlayerNames.IsDefault(now) ? (CardVault.IsDefaultLabel(listName) ? null : listName) : now;
            var want = PlayerNames.Fit(src);
            if (want == now) return false;
            old = now;
            c.User.PlayerName = want;
            c.SyncColumns();
            changed = true;
            return true;
        });
        if (!changed) return new(AdoptResult.NoChange);
        ctx.Cards.Audit("client", "card.rename", rec.CardId, "player name set to one the game can show");
        return new(AdoptResult.Changed, old, wanted);
    }
}
