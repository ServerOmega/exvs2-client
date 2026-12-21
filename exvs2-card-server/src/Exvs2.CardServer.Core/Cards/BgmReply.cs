using Google.Protobuf.Collections;
using PreUser = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup;
using LoadCardData = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// [2026-12-21 bgm cap] The game copies a card's battle BGM playlist into a fixed 8-track stack buffer without a
/// length check, so a playlist of 9 or more tracks overwrites the stack cookie and the game exits with 0xC0000409
/// when suit / music selection ends. The card editor used to allow up to 16 tracks. The PreLoadCard and LoadCard
/// replies therefore drop BGM number 0 and keep at most the first <see cref="MaxTracks"/> tracks of every
/// favorite-suit bgm_settings and of default_bgm_settings. Only the reply changes; the saved card keeps its list.
/// </summary>
public static class BgmReply
{
    public const int MaxTracks = 8;

    /// <summary>Rewrites one playlist in place: removes 0 and keeps the first <see cref="MaxTracks"/> remaining ids.</summary>
    public static void Sanitize(RepeatedField<uint> list)
    {
        var keep = list.Where(id => id != 0).Take(MaxTracks).ToArray();
        if (keep.Length == list.Count && keep.SequenceEqual(list)) return;
        list.Clear();
        list.AddRange(keep);
    }

    /// <summary>Sanitizes every favorite-suit BGM playlist in a PreLoadCard reply (call on the reply clone).</summary>
    public static void SanitizePreLoad(PreUser? user)
    {
        if (user is null) return;
        foreach (var fav in user.FavoriteMobileSuits) Sanitize(fav.BgmSettings);
    }

    /// <summary>Sanitizes the default BGM playlist in a LoadCard reply (call on the reply clone).</summary>
    public static void SanitizeLoad(LoadCardData? loadCard)
    {
        if (loadCard?.MobileUserGroup?.Customize is { } cz) Sanitize(cz.DefaultBgmSettings);
    }
}
