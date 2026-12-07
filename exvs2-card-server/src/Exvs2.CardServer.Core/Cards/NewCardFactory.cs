using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// The starting data of a card registered on this server. Every required field the schema has is present (the cab
/// rejects a reply without them). Values beyond the schema defaults are placeholders until a capture of a fresh card
/// on a real cab confirms them (docs/spec/GAME-PROTOCOL.md §5).
/// </summary>
public static class NewCardFactory
{
    /// <param name="playerName">The name the player picked (already checked with <see cref="PlayerNames"/>), or null for the
    /// server's default name.</param>
    public static void Initialise(CardRecord card, ServerConfig cfg, string? playerName = null)
    {
        var name = Sanitize(string.IsNullOrWhiteSpace(playerName) ? cfg.Cards.DefaultPlayerName : playerName);
        card.Profile = ProtoRequired.Fill(new Response.Types.PreLoadCard.Types.LoadPlayer
        {
            PilotId = card.PilotId,
            TotalWin = 0, TotalLose = 0,
            PlayerLevelId = 1,
            RateSolo = cfg.GameData.InitialClassRate,
            RateTeam = cfg.GameData.InitialClassRate,
        });
        card.User = ProtoRequired.Fill(new Response.Types.PreLoadCard.Types.MobileUserGroup
        {
            UserId = card.PilotId,
            PlayerName = name,
            OpenRecord = 1,
            OpenPlayerLevel = true,
            OpenSkillpoint = true,
            AuthFlag = true,
            CustomizeGroup = new Response.Types.PreLoadCard.Types.MobileUserGroup.Types.CustomizeGroup
            {
                BattleNavAdviseFlag = true,
                BattleNavNotifyFlag = true,
            },
        });
        card.LoadCard = ProtoRequired.Fill(new Response.Types.LoadCard
        {
            PilotDataGroup = new Response.Types.LoadCard.Types.PilotDataGroup(),
            MobileUserGroup = new Response.Types.LoadCard.Types.MobileUserGroup { MobileUserId = card.PilotId },
        });
        CardDefaults.ApplyNew(card.Profile, card.User, card.LoadCard);
        card.Name = name;
    }

    /// <summary>Makes any text a valid player name without failing (see <see cref="PlayerNames.Fit"/>): 1 to 12 characters.</summary>
    public static string Sanitize(string? name) => PlayerNames.Fit(name);
}
