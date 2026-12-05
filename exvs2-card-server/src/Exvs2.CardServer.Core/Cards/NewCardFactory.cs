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
    public static void Initialise(CardRecord card, ServerConfig cfg)
    {
        var name = Sanitize(cfg.Cards.DefaultPlayerName);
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

    /// <summary>Player names: printable, no control characters, at most 12 characters (the cab's limit is to be confirmed).</summary>
    public static string Sanitize(string? name)
    {
        var s = new string((name ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (s.Length > 12) s = s[..12];
        return s.Length == 0 ? "PILOT" : s;
    }
}
