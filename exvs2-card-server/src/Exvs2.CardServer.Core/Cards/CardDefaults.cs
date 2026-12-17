using Exvs2.CardServer.Protocol;
using LoadPlayer = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.LoadPlayer;
using PreUser = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup;
using LoadCardData = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard;
using LcUser = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup;
using Pilot = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.PilotDataGroup;

namespace Exvs2.CardServer.Core.Cards;

/// <summary>
/// Starting values for a card, as the previous card server sent them for a freshly registered card (observed on the
/// wire with a black-box client, 2026-11-18, docs/GAME-TABLES.md; no source copied). A card with class 0, no
/// gamepad layout, an all-zero training setup or no sticker is not something a real card ever has, so
/// <see cref="Normalize"/> fills only those gaps in what is served (stored data and stats are not changed).
/// </summary>
public static class CardDefaults
{
    public const uint StartingGp = 10000;

    /// <summary>
    /// [2026-12-07 navigators] What the previous card server stored and sent as a navigator's guest_nav_remains (its
    /// navigator row default). The field is optional in the game schema, so a navigator entry saved without it goes to the
    /// game with no remains at all, where it reads as 0.
    /// </summary>
    public const uint NavigatorRemains = 9999;

    /// <summary>For a card created on this server.</summary>
    public static void ApplyNew(LoadPlayer p, PreUser u, LoadCardData lc)
    {
        p.ClassIdSolo = 1; p.ClassIdTeam = 1;
        p.ExTutorialPlayableFlag = true;
        u.Gp = StartingGp;
        u.GamePadStyle = 2;
        u.CustomizeGroup ??= new PreUser.Types.CustomizeGroup { BattleNavAdviseFlag = true, BattleNavNotifyFlag = true };
        u.CustomizeGroup.GuestNavBoost = 1;
        u.CustomizeGroup.NaviBoostRemains = 9999;
        u.CustomizeGroup.DefaultTitleCustomize ??= new Exvs2.CardServer.Protocol.Game.TitleCustomize();
        if (!u.CustomizeGroup.DefaultTitleCustomize.HasCustomText) u.CustomizeGroup.DefaultTitleCustomize.CustomText = "";
        lc.MobileUserGroup ??= new LcUser();
        lc.MobileUserGroup.PaidFlag = true;
        lc.MobileUserGroup.PlayingStampFlag = true;
        lc.MobileUserGroup.MuteFlag = true;
        Normalize(p, u, lc);
    }

    /// <summary>Fills only structural gaps. Returns what was filled (for a debug log), empty when nothing.</summary>
    public static IReadOnlyList<string> Normalize(LoadPlayer? p, PreUser? u, LoadCardData? lc)
    {
        var filled = new List<string>();
        if (p is not null)
        {
            if (p.ClassIdSolo == 0) { p.ClassIdSolo = 1; filled.Add("class_solo"); }
            if (p.ClassIdTeam == 0) { p.ClassIdTeam = 1; filled.Add("class_team"); }
        }
        if (u is not null && u.GamePadStyle == 0 && lc?.MobileUserGroup?.Gamepad is null) { u.GamePadStyle = 2; filled.Add("pad_style"); }
        // [2026-12-07 navigators] a navigator saved by the card editor or added from a match result has no remains (or 0);
        // send it the way the previous card server did, 9999. Only the copy in the reply changes; the saved card is not touched.
        if (u is not null)
        {
            var navs = 0;
            var costumes = 0;
            foreach (var n in u.GuestNavs)
            {
                if (!n.HasGuestNavRemains || n.GuestNavRemains == 0) { n.GuestNavRemains = NavigatorRemains; navs++; }
                // [2026-12-17] A battle navigator's costume stays the default. The editor used to send costume 0
                // as a set field. The battle loader treats that as "no costume", so the navigator is invisible
                // and silent and the game uses the default one. Leaving the field out means the default look.
                // The menu navigator is left as it was. Only the reply changes.
                if (n.BattleNavSettingFlag && !n.GuestNavSettingFlag && n.HasGuestNavCostume && n.GuestNavCostume == 0)
                {
                    n.ClearGuestNavCostume();
                    costumes++;
                }
            }
            if (navs > 0) filled.Add("navigator_remains");
            if (costumes > 0) filled.Add("battle_navigator_costume");
        }
        if (lc is not null)
        {
            lc.PilotDataGroup ??= new Pilot();
            var t = lc.PilotDataGroup.Training;
            if (t is null || t.MstMobileSuitId == 0 && t.CpuLevel == 0)
            {
                lc.PilotDataGroup.Training = new Pilot.Types.TrainingSettingGroup
                {
                    MstMobileSuitId = 1, BurstType = 0, CpuLevel = 1, ExBurstGauge = 0, DamageDisplay = true, CpuAutoGuard = true,
                    CommandGuideDisplay = 0, Armor = 0, CpuAutoHeal = false, ExOverLimit = false, FastReload = false,
                };
                filled.Add("training");
            }
            lc.MobileUserGroup ??= new LcUser();
            var mu = lc.MobileUserGroup;
            if (mu.Gamepad is null)
            {
                mu.Gamepad = new LcUser.Types.GamepadGroup { XKey = 1, YKey = 2, AKey = 3, BKey = 4, LbKey = 5, RbKey = 6, LtKey = 7, RtKey = 8, LsbKey = 0, RsbKey = 9 };
                filled.Add("gamepad");
            }
            if (mu.PlayerSticker.Count == 0)
            {
                var s = new LcUser.Types.PlayerSticker
                {
                    MstMobileSuitId = 0, StickerBackgroundId = 0, StickerEffectId = 0, PilotImageDispFlag = false, CutinImageUseFlag = false, SubBackgroundId = 0,
                };
                for (var i = 0; i < 3; i++) s.Tracker.Add(new LcUser.Types.PlayerSticker.Types.Tracker { Type = 8, TextId = 0, CustomText = "" });
                mu.PlayerSticker.Add(s);
                filled.Add("sticker");
            }
            mu.Customize ??= new LcUser.Types.CustomizeGroup();
            // [2026-12-17] Members-only navigators (Kano Clans and others) are ignored unless the card is marked
            // paid. Cards created here already are. Cards imported from an older server were sent unpaid, so the
            // game fell back to the default navigator in battle. Only the reply changes.
            if (!mu.PaidFlag) { mu.PaidFlag = true; filled.Add("paid"); }
            ProtoRequired.Fill(lc);
        }
        if (p is not null) ProtoRequired.Fill(p);
        if (u is not null) ProtoRequired.Fill(u);
        return filled;
    }
}
