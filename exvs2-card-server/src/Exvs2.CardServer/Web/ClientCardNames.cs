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

    public enum AdoptResult { Done, AlreadyNamed, NotOnServer, InUse, Unusable }

    /// <summary>
    /// [2026-12-07] An older card named only in the Client: when the card server still has the default "PILOT" for it, sets the in-game
    /// name to the list name. Never touches a card whose in-game name is anything but "PILOT" (checked again inside the one database
    /// change, so a name changed meanwhile is kept), never touches stats or keys, skips a card that is in a cab session, and a second
    /// call changes nothing. Only the Client's own card (the caller got it from the card list) is ever changed.
    /// </summary>
    public static AdoptResult AdoptListName(ServerContext ctx, CardIdentity card, string? listName)
    {
        var keys = CardKeys.Derive(CardIdentity.Norm(card.AccessCode), CardIdentity.Norm(card.ChipId));
        var rec = ctx.Cards.FindByUid(keys.Uid);
        if (rec is null) return AdoptResult.NotOnServer;
        if (!PlayerNames.IsExactDefault(rec.Name) || !PlayerNames.IsExactDefault(rec.User.PlayerName)) return AdoptResult.AlreadyNamed;
        if (!PlayerNames.TryClean(listName, out var name, out _) || PlayerNames.IsExactDefault(name)) return AdoptResult.Unusable;
        if (rec.Key is not { Length: 32 } stored || !CryptographicOperations.FixedTimeEquals(stored, keys.Key)) return AdoptResult.Unusable;
        if (ctx.Cards.ActiveCabinet(rec.CardId) is not null) return AdoptResult.InUse;
        var changed = false;
        ctx.Cards.Update(rec.CardId, c =>
        {
            if (!PlayerNames.IsExactDefault(c.User.PlayerName)) return false;
            c.User.PlayerName = name;
            c.SyncColumns();
            changed = true;
            return true;
        });
        if (changed) ctx.Cards.Audit("client", "card.rename", rec.CardId, "player name set from the Client list");
        return changed ? AdoptResult.Done : AdoptResult.AlreadyNamed;
    }
}
