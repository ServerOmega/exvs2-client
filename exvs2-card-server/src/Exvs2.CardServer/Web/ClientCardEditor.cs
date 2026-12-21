using System.Globalization;
using System.Text.Json;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Hosting;
using Exvs2.CardServer.Http;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Protocol.Game;
using Google.Protobuf;
using FavoriteMs = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup.Types.FavoriteMSGroup;
using SkinChange = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup.Types.SkinChangeMobilesuits;
using PreCustomize = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup.Types.CustomizeGroup;
using LcUser = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup;
using LcCustomize = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup.Types.CustomizeGroup;
using LcGamepad = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup.Types.GamepadGroup;

namespace Exvs2.CardServer.Web;

/// <summary>
/// [2026-11-19] Item 23: the card owner's editor on My card. Favourite suits (skin, burst, BGM per suit), default BGM,
/// play method, BGM safe mode, controls stored on the card (LoadCard gamepad keys, radar, message position, PreLoadCard
/// pad style and command display) and the battle navigator. Titles, messages and stickers are shown read-only.
///
/// Only the signed-in card owner can read or change it. An operator session (or this PC without a card sign-in) gets
/// 403: the operator never edits cards. Writes check the card's revision, refuse while the card is in a cab, back up
/// the card's settings first (data/card-edit-backups) and take effect on the next card insert, because the game reads
/// them from PreLoadCard / LoadCard. Names come from the operator's own labels file, with "#id" fallbacks; no game art.
/// </summary>
public static class ClientCardEditor
{
    public const int MaxFavorites = 10, MaxBgm = 8, KeepBackups = 20, MaxText = 24;
    public const uint MaxId = 999_999;
    public const uint MaxNavigatorId = 999;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static IResult Ok(object o) => Results.Json(o, Json);
    private static async Task<T> Body<T>(HttpContext h) where T : new()
    {
        try { return await JsonSerializer.DeserializeAsync<T>(h.Request.Body, Json, h.RequestAborted) ?? new T(); }
        catch (JsonException) { throw new ApiException(400, "bad_json", "The request body is not valid JSON."); }
    }

    // ---- shapes the page sends and gets ----
    public sealed class Favorite
    {
        public uint SuitId { get; set; }
        public uint SkinId { get; set; }
        public uint BurstType { get; set; }
        public List<uint> Bgm { get; set; } = new();
        public uint BgmPlayMethod { get; set; }
        public uint UsedNum { get; set; }
    }
    public sealed class Customize { public List<uint> DefaultBgm { get; set; } = new(); public uint BgmPlayMethod { get; set; } public bool BgmSafeMode { get; set; } }
    public sealed class Gamepad { public uint X { get; set; } public uint Y { get; set; } public uint A { get; set; } public uint B { get; set; } public uint Lb { get; set; } public uint Rb { get; set; } public uint Lt { get; set; } public uint Rt { get; set; } public uint Lsb { get; set; } public uint Rsb { get; set; } }
    public sealed class Controls
    {
        public uint GamePadStyle { get; set; }
        public uint CommandDispConfig { get; set; }
        public bool RadarType { get; set; }
        public uint MessagePosition { get; set; }
        public Gamepad? Gamepad { get; set; }
    }
    // [2026-11-19] the rest of the old editor's sections, where the IB card data (PreLoadCard / LoadCard) has a field
    public sealed class Profile
    {
        public uint? TitleTextId { get; set; }
        /// <summary>Custom title text (empty = none).</summary>
        public string? TitleCustom { get; set; }
        public uint? GaugeDesignId { get; set; }
        public uint? BadgeId { get; set; }
        public int? MarkerColorId { get; set; }
        public uint? OpenRecord { get; set; }
        public bool? OpenPlayerLevel { get; set; }
        public bool? OpenSkillpoint { get; set; }
        public bool? QuickStart { get; set; }
        public bool? Mute { get; set; }
        public bool? PlayingStamp { get; set; }
        public bool? CommandMessageAuto { get; set; }
        /// <summary>The suit (and burst) the cab starts on: LoadCard mst_mobile_suit_id / burst_type.</summary>
        public uint? DefaultSuitId { get; set; }
        public uint? DefaultBurstType { get; set; }
    }
    /// <summary>
    /// Route Battle CPU partner and sortie options. Suit and burst are LoadCard
    /// <c>mst_mobile_suit_id</c> / <c>burst_type</c> (the same fields as <see cref="Profile.DefaultSuitId"/>).
    /// The option ids are <c>battle_option_1</c>..<c>battle_option_3</c>. Points and the on/off switch are not in the
    /// game schema; they are stored beside the card. Leave a list null to keep what the card has.
    /// </summary>
    public sealed class RouteBattleEdit
    {
        public uint? CpuSuitId { get; set; }
        public uint? BurstType { get; set; }
        public bool? OptionsEnabled { get; set; }
        public List<int>? Options { get; set; }
        public int? Points { get; set; }
    }
    public sealed class MessageSlot { public uint Id { get; set; } public string? Text { get; set; } }
    /// <summary>Six slots each, in order Start, Up, Down, Left, Right, End.</summary>
    public sealed class Messages { public List<MessageSlot>? Solo { get; set; } public List<MessageSlot>? Team { get; set; } public List<MessageSlot>? InstantTeam { get; set; } }
    public sealed class Sticker
    {
        public uint SuitId { get; set; }
        public uint Background { get; set; }
        public uint Effect { get; set; }
        public uint? SubBackground { get; set; }
        public bool PilotImage { get; set; }
        public bool? CutinImage { get; set; }
        /// <summary>Custom text per tracker (same order as the card has them; null = keep).</summary>
        public List<string?>? TrackerTexts { get; set; }
        /// <summary>[2026-11-19] Up to 3 trackers (the old editor's Sticker Tracker 1-3): game type and text id.</summary>
        public List<TrackerSel>? Trackers { get; set; }
        /// <summary>[2026-11-19] Pose pool for a suit sticker (the old editor's Selected Poses).</summary>
        public List<uint>? Poses { get; set; }
    }
    public sealed class TrackerSel { public uint Type { get; set; } public uint TextId { get; set; } }
    public sealed class NaviSettings
    {
        /// <summary>Guest navigator for menus (one the card has), 0 = none.</summary>
        public uint? Ui { get; set; }
        /// <summary>Battle navigator (one the card has), 0 = none.</summary>
        public uint? Battle { get; set; }
        public bool? Advise { get; set; }
        public bool? Notify { get; set; }
        /// <summary>Costume per navigator the card has.</summary>
        public Dictionary<uint, uint>? Costumes { get; set; }
    }
    public sealed class Costume { public uint SuitId { get; set; } public uint CostumeId { get; set; } }
    /// <summary>Skin for any suit the card has a record of (the old editor's "MS skin" page), 0 = default skin.</summary>
    public sealed class Skin { public uint SuitId { get; set; } public uint SkinId { get; set; } }
    public sealed class Training
    {
        public uint SuitId { get; set; }
        public uint BurstType { get; set; }
        public uint CpuLevel { get; set; }
        public uint ExBurstGauge { get; set; }
        public bool DamageDisplay { get; set; }
        public bool CpuAutoGuard { get; set; }
        public uint CommandGuideDisplay { get; set; }
        public uint? Armor { get; set; }
        public bool? CpuAutoHeal { get; set; }
        public bool? ExOverLimit { get; set; }
        public bool? FastReload { get; set; }
    }

    public sealed class SaveBody
    {
        public long? Revision { get; set; }
        public Profile? Profile { get; set; }
        public Messages? Messages { get; set; }
        public List<Sticker>? Stickers { get; set; }
        public NaviSettings? Navi { get; set; }
        public List<Costume>? Costumes { get; set; }
        public List<Skin>? Skins { get; set; }
        public Training? Training { get; set; }
        public List<Favorite>? Favorites { get; set; }
        public Customize? Customize { get; set; }
        public Controls? Controls { get; set; }
        public RouteBattleEdit? RouteBattle { get; set; }
        /// <summary>Guest navigator id to use (one the card already has), 0 for none.</summary>
        public uint? Navigator { get; set; }
    }

    public static void Map(WebApplication app, ClientRuntime rt, ServerContext ctx)
    {
        var sec = rt.Security;
        void Write(HttpContext h) { if (!WebSecurity.SameOrigin(h)) throw new ApiException(403, "cross_site", "Blocked: the request didn't come from this web UI."); }
        OwnerSession Owner(HttpContext h) => sec.OwnerSession(h) ?? (sec.Operator(h)
            ? throw new ApiException(403, "owner_only", "Only the card's owner can change card settings. Sign in with the card on My card.")
            : throw new ApiException(401, "signed_out", "Sign in with your card first."));
        var editor = new CardEditor(ctx.Cards, Path.Combine(rt.Config.DataDir, "card-edit-backups"));
        ClientTeams.Map(app, rt, ctx, editor);

        // [2026-11-19] Old-server sections the game has no field for (read-only) and the old private room setting as
        // starting values for a new custom room. The card's owner only, like the editor.
        var old = new Exvs2.CardServer.Core.Stats.OldServerData(ctx.Db);
        app.MapGet("/api/card/oldserver", (HttpContext h) =>
        {
            var who = Owner(h);
            return Ok(new { sections = old.Sections(who.CardId), roomDefaults = old.Room(who.CardId) });
        });
        app.MapGet("/api/card/editor", (HttpContext h) => Ok(editor.Read(Owner(h), FlairLabels.Load(rt.Config.DataDir))));
        app.MapPost("/api/card/editor", async (HttpContext h) =>
        {
            Write(h);
            var who = Owner(h);
            var b = await Body<SaveBody>(h);
            editor.Save(who, b, FlairLabels.Load(rt.Config.DataDir));
            return Ok(editor.Read(who, FlairLabels.Load(rt.Config.DataDir)));
        });
        // Owner Unlock: clear a stuck "in use" lock on this signed-in card (not someone else's).
        app.MapPost("/api/card/unlock", (HttpContext h) =>
        {
            Write(h);
            var who = Owner(h);
            var n = ctx.Cards.EndSessions(who.CardId);
            ctx.Cards.Audit("owner", "card.unlock", who.CardId, "ended " + n + " cab session(s)");
            return Ok(editor.Read(who, FlairLabels.Load(rt.Config.DataDir)));
        });
    }

    /// <summary>Reads and writes one owner's card. No operator entry point.</summary>
    public sealed class CardEditor(CardStore cards, string backupDir)
    {
        private CardRecord Card(OwnerSession s) => cards.FindById(s.CardId) ?? throw new ApiException(404, "card_gone", "This card is no longer on this server.");

        public object Read(OwnerSession s, FlairLabels.Labels labels)
        {
            var c = Card(s);
            var u = c.User; var lc = c.LoadCard.MobileUserGroup ?? new LcUser();
            var skins = u.SkinChangeMobilesuits.GroupBy(x => x.MstMobileSuitId).ToDictionary(g => g.Key, g => g.Last().SkinId);
            var cz = lc.Customize ?? new LcCustomize();
            var pc = u.CustomizeGroup ?? new PreCustomize();
            var gp = lc.Gamepad;
            var title = pc.DefaultTitleCustomize;
            object Msgs(LcUser.Types.CommandMessageData? m) => m is null ? new object[0] : new object[]
            {
                new { slot = "Start", id = m.StartMessageId, text = m.StartMessageText }, new { slot = "Up", id = m.UpMessageId, text = m.UpMessageText },
                new { slot = "Down", id = m.DownMessageId, text = m.DownMessageText }, new { slot = "Left", id = m.LeftMessageId, text = m.LeftMessageText },
                new { slot = "Right", id = m.RightMessageId, text = m.RightMessageText }, new { slot = "End", id = m.EndMessageId, text = m.EndMessageText },
            };
            return new
            {
                revision = c.Revision,
                origin = c.Origin,
                name = c.Name,
                level = new { level = c.Profile.PlayerLevelId, exp = c.Profile.PlayerExp },
                // [2026-12-08 ranks-badges] read only: the badge (VS. Route Battle rank), its points, and the best Route
                // Battle records per difficulty the game saved (SaveStageResult), any difficulty number it sends
                badge = new { id = u.BadgeId, points = u.BadgeExp },
                routeRecords = (c.LoadCard.PilotDataGroup?.HighScoreInfo ?? new Google.Protobuf.Collections.RepeatedField<Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.PilotDataGroup.Types.HighScoreInfo>())
                    .OrderBy(h => h.Difficulty)
                    .Select(h => new
                    {
                        difficulty = h.Difficulty,
                        stages = new[] { new { time = h.ClearTime1, score = h.ClearScore1 }, new { time = h.ClearTime2, score = h.ClearScore2 }, new { time = h.ClearTime3, score = h.ClearScore3 } },
                        totalTime = h.TotalClearTime, totalScore = h.TotalClearScore,
                    }).ToList(),
                inCab = cards.ActiveCabinet(s.CardId) is not null,
                labels = new { suits = labels.Suits, bgm = labels.Bgm, badges = labels.Badges, titles = labels.Titles, gauges = labels.Gauges, stickers = labels.Stickers, navis = labels.Navis },
                favorites = u.FavoriteMobileSuits.Select(f => new Favorite
                {
                    SuitId = f.MstMobileSuitId, SkinId = skins.GetValueOrDefault(f.MstMobileSuitId), BurstType = f.BurstType,
                    Bgm = f.BgmSettings.ToList(), BgmPlayMethod = f.BgmPlayMethod, UsedNum = f.MsUsedNum,
                }).ToList(),
                customize = new Customize { DefaultBgm = cz.DefaultBgmSettings.ToList(), BgmPlayMethod = cz.DefaultBgmPlayMethod, BgmSafeMode = cz.BgmSafeMode },
                controls = new Controls
                {
                    GamePadStyle = u.GamePadStyle, CommandDispConfig = pc.CommandDispConfig, RadarType = lc.RadarType, MessagePosition = (uint)lc.MessagePosition,
                    Gamepad = gp is null ? null : new Gamepad { X = gp.XKey, Y = gp.YKey, A = gp.AKey, B = gp.BKey, Lb = gp.LbKey, Rb = gp.RbKey, Lt = gp.LtKey, Rt = gp.RtKey, Lsb = gp.LsbKey, Rsb = gp.RsbKey },
                },
                navigators = u.GuestNavs.Select(n => new { id = n.GuestNavId, costume = n.GuestNavCostume, selected = n.GuestNavSettingFlag, battle = n.BattleNavSettingFlag }).ToList(),
                profile = new Profile
                {
                    TitleTextId = title?.TitleTextId ?? 0, TitleCustom = title is { HasCustomText: true } ? title.CustomText : "",
                    GaugeDesignId = cz.DefaultGaugeDesignId, BadgeId = u.BadgeId, MarkerColorId = lc.MarkerColorId,
                    OpenRecord = u.OpenRecord, OpenPlayerLevel = u.OpenPlayerLevel, OpenSkillpoint = u.OpenSkillpoint,
                    QuickStart = pc.QuickStartFlag, Mute = lc.MuteFlag, PlayingStamp = lc.PlayingStampFlag, CommandMessageAuto = lc.CommandMessageAutoFlag,
                    DefaultSuitId = lc.MstMobileSuitId, DefaultBurstType = lc.BurstType,
                },
                messages = new { solo = Msgs(lc.SoloCommandMessages), team = Msgs(lc.TeamCommandMessages), instantTeam = Msgs(lc.InstantTeamCommandMessages) },
                stickers = lc.PlayerSticker.Select(p => new
                {
                    suitId = p.MstMobileSuitId, background = p.StickerBackgroundId, effect = p.StickerEffectId,
                    subBackground = p.HasSubBackgroundId ? p.SubBackgroundId : (uint?)null, pilotImage = p.PilotImageDispFlag,
                    cutinImage = p.HasCutinImageUseFlag ? p.CutinImageUseFlag : (bool?)null,
                    trackers = p.Tracker.Select(t => new { type = t.Type, textId = t.TextId, custom = t.HasCustomText ? t.CustomText : "" }),
                    poses = p.PoseId.ToList(),
                }).ToList(),
                navi = new { advise = pc.BattleNavAdviseFlag, notify = pc.BattleNavNotifyFlag },
                costumes = (c.LoadCard.PilotDataGroup?.MsSkills.Select(m => new { suitId = m.MstMobileSuitId, costumeId = m.CostumeId, usedNum = m.MsUsedNum }).ToList()
                    ?? new()).Cast<object>().ToList(),
                skins = u.SkinChangeMobilesuits.GroupBy(x => x.MstMobileSuitId).Select(g => new { suitId = g.Key, skinId = g.Last().SkinId }).ToList(),
                training = c.LoadCard.PilotDataGroup?.Training is { } tr ? new Training
                {
                    SuitId = tr.MstMobileSuitId, BurstType = tr.BurstType, CpuLevel = tr.CpuLevel, ExBurstGauge = tr.ExBurstGauge, DamageDisplay = tr.DamageDisplay,
                    CpuAutoGuard = tr.CpuAutoGuard, CommandGuideDisplay = tr.CommandGuideDisplay, Armor = tr.HasArmor ? tr.Armor : null,
                    CpuAutoHeal = tr.HasCpuAutoHeal ? tr.CpuAutoHeal : null, ExOverLimit = tr.HasExOverLimit ? tr.ExOverLimit : null, FastReload = tr.HasFastReload ? tr.FastReload : null,
                } : null,
                tagTeams = lc.TagTeams.Count,
                ngList = lc.PartnerRecruitAmIdNglist.Count,
                routeBattle = Exvs2.CardServer.Core.Cards.RouteBattle.View(cards.Database, c),
            };
        }

        public void Save(OwnerSession s, SaveBody b, FlairLabels.Labels? labels = null)
        {
            labels ??= FlairLabels.Empty;
            if (b.Favorites is null && b.Customize is null && b.Controls is null && b.Navigator is null && b.Profile is null && b.Messages is null
                && b.Stickers is null && b.Navi is null && b.Costumes is null && b.Skins is null && b.Training is null && b.RouteBattle is null)
                throw new ApiException(400, "nothing", "Nothing to save.");
            Validate(b);
            if (b.RouteBattle is { } rb)
            {
                var now = cards.FindById(s.CardId) ?? throw new ApiException(404, "card_gone", "This card is no longer on this server.");
                try
                {
                    Exvs2.CardServer.Core.Cards.RouteBattle.Validate(rb.Points, rb.OptionsEnabled, rb.Options,
                        Exvs2.CardServer.Core.Cards.RouteBattle.Load(cards.Database, s.CardId),
                        Exvs2.CardServer.Core.Cards.RouteBattle.Equipped(now.LoadCard.MobileUserGroup));
                }
                catch (ArgumentException ex) { throw new ApiException(400, "route_battle", ex.Message); }
            }
            if (cards.ActiveCabinet(s.CardId) is not null)
                throw new ApiException(409, "card_in_use", "The card is in a cab right now. Finish the session (or wait for it to time out) and try again.");
            var levelShownChanged = false;
            cards.Update(s.CardId, c =>
            {
                if (b.Revision is not { } rev) throw new ApiException(400, "revision", "Reload the page and try again.");
                levelShownChanged = b.Profile?.OpenPlayerLevel is { } opl0 && opl0 != c.User.OpenPlayerLevel;
                if (rev != c.Revision) throw new ApiException(409, "stale_revision", "The card changed since you read it. Reload and try again.");
                var before = Snapshot(c);
                CheckIds(c, b, labels);
                Apply(c, b);
                ApplyMore(c, b);
                if (Snapshot(c) == before) return false;
                Backup(c.CardId, before);
                return true;
            });
            if (b.RouteBattle is { } saved)
            {
                var prev = Exvs2.CardServer.Core.Cards.RouteBattle.Load(cards.Database, s.CardId);
                var points = saved.Points ?? prev?.Points ?? 0;
                var enabled = saved.OptionsEnabled ?? prev?.Enabled ?? false;
                Exvs2.CardServer.Core.Cards.RouteBattle.SaveMeta(cards.Database, s.CardId, points, enabled);
            }
            // [2026-11-25 server package] the owner's own "show player level" choice now decides the boards too
            if (levelShownChanged) cards.ClearBoardHidden(s.CardId);
            cards.Audit("owner", "card.settings", s.CardId, "card settings changed by the owner");
        }

        private static void Validate(SaveBody b)
        {
            static void Bgm(List<uint>? l, string what)
            {
                if (l is null) return;
                // [2026-12-21 bgm cap] a card saved earlier with 9-16 tracks can still be saved: keep its first MaxBgm
                // tracks instead of refusing the save (Save All sends every page, so refusing would block other edits too).
                if (l.Count > MaxBgm) l.RemoveRange(MaxBgm, l.Count - MaxBgm);
                if (l.Any(x => x == 0)) throw new ApiException(400, "bgm", $"{what}: BGM numbers start at 1.");
            }
            static void Small(uint v, uint max, string what) { if (v > max) throw new ApiException(400, "range", $"{what} must be 0-{max}."); }
            if (b.Favorites is { } favs)
            {
                if (favs.Count > MaxFavorites) throw new ApiException(400, "favorites", $"Up to {MaxFavorites} favorite suits.");
                if (favs.Any(f => f.SuitId == 0)) throw new ApiException(400, "favorites", "Pick a suit for every slot.");
                if (favs.GroupBy(f => f.SuitId).Any(g => g.Count() > 1)) throw new ApiException(400, "favorites", "Each suit can only be in one slot.");
                foreach (var f in favs) { Bgm(f.Bgm, "Suit #" + f.SuitId); Small(f.BurstType, 15, "Burst type"); Small(f.BgmPlayMethod, 15, "BGM play method"); Small(f.SkinId, 9999, "Skin"); }
            }
            if (b.Customize is { } cz) { Bgm(cz.DefaultBgm, "Default BGM"); Small(cz.BgmPlayMethod, 15, "BGM play method"); }
            if (b.Controls is { } ct)
            {
                Small(ct.GamePadStyle, 255, "Pad style"); Small(ct.CommandDispConfig, 255, "Command display"); Small(ct.MessagePosition, 1, "Message position");
                if (ct.Gamepad is { } g) foreach (var k in new[] { g.X, g.Y, g.A, g.B, g.Lb, g.Rb, g.Lt, g.Rt, g.Lsb, g.Rsb }) Small(k, 255, "Button");
            }
            if (b.Profile is { } pf)
            {
                if (pf.TitleCustom is { } tc && (tc.Length > MaxText || tc.Any(char.IsControl))) throw new ApiException(400, "title", $"Custom title: up to {MaxText} characters, no control characters.");
                if (pf.MarkerColorId is < 0 or > 255) throw new ApiException(400, "range", "Marker color must be 0-255.");
                if (pf.DefaultBurstType is > 15) throw new ApiException(400, "range", "Burst type must be 0-15.");
                if (pf.DefaultSuitId is > MaxId) throw new ApiException(400, "range", $"Suit numbers go up to {MaxId}.");
                if (pf.OpenRecord is > 3) throw new ApiException(400, "range", "Record visibility must be 0-3.");
                foreach (var v in new[] { pf.TitleTextId, pf.GaugeDesignId, pf.BadgeId }) if (v is > MaxId) throw new ApiException(400, "range", $"Numbers go up to {MaxId}.");
            }
            if (b.RouteBattle is { } rb)
            {
                if (rb.BurstType is > 15) throw new ApiException(400, "range", "Burst type must be 0-15.");
                if (rb.CpuSuitId is > MaxId) throw new ApiException(400, "range", $"Suit numbers go up to {MaxId}.");
                if (rb.Points is < 0 or > Exvs2.CardServer.Core.Cards.RouteBattle.MaxPoints) throw new ApiException(400, "route_battle", $"Points must be 0 to {Exvs2.CardServer.Core.Cards.RouteBattle.MaxPoints}.");
            }
            if (b.Messages is { } ms)
                foreach (var (set, name) in new[] { (ms.Solo, "Solo"), (ms.Team, "Team"), (ms.InstantTeam, "Instant team") })
                {
                    if (set is null) continue;
                    if (set.Count != 6) throw new ApiException(400, "messages", $"{name} messages: six slots (Start, Up, Down, Left, Right, End).");
                    foreach (var m in set)
                    {
                        if (m.Id > MaxId) throw new ApiException(400, "messages", $"Message numbers go up to {MaxId}.");
                        if (m.Text is { } t && (t.Length > MaxText || t.Any(char.IsControl))) throw new ApiException(400, "messages", $"Message text: up to {MaxText} characters, no control characters.");
                    }
                }
            if (b.Stickers is { } st)
                foreach (var x in st)
                {
                    foreach (var v in new uint?[] { x.Background, x.Effect, x.SubBackground }) if (v is > MaxId) throw new ApiException(400, "stickers", $"Sticker numbers go up to {MaxId}.");
                    if (x.TrackerTexts is { } tt && tt.Any(t => t is { } q && (q.Length > MaxText || q.Any(char.IsControl)))) throw new ApiException(400, "stickers", $"Tracker text: up to {MaxText} characters.");
                    if (x.SuitId > 9999) throw new ApiException(400, "stickers", "Unknown suit.");
                    if (x.Trackers is { } trk && (trk.Count > 3 || trk.Any(t => t.Type > 255 || t.TextId > MaxId))) throw new ApiException(400, "stickers", "Up to 3 trackers with known types.");
                    if (x.Poses is { } po && (po.Count > 32 || po.Any(v => v > MaxId) || po.Distinct().Count() != po.Count)) throw new ApiException(400, "stickers", "Up to 32 different poses.");
                }
            if (b.Skins is { } sk)
            {
                if (sk.Count > 500) throw new ApiException(400, "skins", "Too many skins at once.");
                if (sk.Select(x => x.SuitId).Distinct().Count() != sk.Count) throw new ApiException(400, "skins", "Each suit once.");
                if (sk.Any(x => x.SkinId > MaxId)) throw new ApiException(400, "range", $"Skin numbers go up to {MaxId}.");
            }
            if (b.Training is { } tr)
            {
                Small(tr.BurstType, 15, "Training burst type"); Small(tr.CpuLevel, 10, "CPU level"); Small(tr.ExBurstGauge, 100, "EX burst gauge");
                Small(tr.CommandGuideDisplay, 15, "Command guide"); if (tr.Armor is { } ar) Small(ar, 15, "Armor");
            }
        }

        private static void Apply(CardRecord c, SaveBody b)
        {
            var u = c.User;
            c.LoadCard.MobileUserGroup ??= new LcUser();
            var lc = c.LoadCard.MobileUserGroup;
            if (b.Favorites is { } favs)
            {
                var used = u.FavoriteMobileSuits.GroupBy(f => f.MstMobileSuitId).ToDictionary(g => g.Key, g => g.First().MsUsedNum);
                u.FavoriteMobileSuits.Clear();
                foreach (var f in favs)
                {
                    var m = new FavoriteMs { MstMobileSuitId = f.SuitId, MsUsedNum = used.GetValueOrDefault(f.SuitId), BgmPlayMethod = f.BgmPlayMethod, BurstType = f.BurstType };
                    m.BgmSettings.AddRange(f.Bgm ?? new());
                    u.FavoriteMobileSuits.Add(m);
                    // skin per suit: one entry per suit; 0 removes it (default look)
                    var old = u.SkinChangeMobilesuits.Where(x => x.MstMobileSuitId == f.SuitId).ToList();
                    foreach (var o in old) u.SkinChangeMobilesuits.Remove(o);
                    if (f.SkinId != 0) u.SkinChangeMobilesuits.Add(new SkinChange { MstMobileSuitId = f.SuitId, SkinId = f.SkinId });
                }
                ResultApplier.SyncFavoriteUseCounts(c, u);   // a newly added favorite shows the suit's real sortie count
            }
            if (b.Customize is { } cz)
            {
                lc.Customize ??= new LcCustomize();
                lc.Customize.DefaultBgmSettings.Clear();
                lc.Customize.DefaultBgmSettings.AddRange(cz.DefaultBgm ?? new());
                lc.Customize.DefaultBgmPlayMethod = cz.BgmPlayMethod;
                lc.Customize.BgmSafeMode = cz.BgmSafeMode;
            }
            if (b.Controls is { } ct)
            {
                u.GamePadStyle = ct.GamePadStyle;
                u.CustomizeGroup ??= new PreCustomize();
                u.CustomizeGroup.CommandDispConfig = ct.CommandDispConfig;
                lc.RadarType = ct.RadarType;
                lc.MessagePosition = (CommandMessagePostion)ct.MessagePosition;
                if (ct.Gamepad is { } g)
                    lc.Gamepad = new LcGamepad { XKey = g.X, YKey = g.Y, AKey = g.A, BKey = g.B, LbKey = g.Lb, RbKey = g.Rb, LtKey = g.Lt, RtKey = g.Rt, LsbKey = g.Lsb, RsbKey = g.Rsb };
            }
            if (b.Navigator is { } nav)
            {
                if (nav != 0 && u.GuestNavs.All(n => n.GuestNavId != nav)) throw new ApiException(400, "navigator", "This card doesn't have that navigator.");
                // the single navigator choice is for menus and battle alike (the Navi tab sets them apart)
                foreach (var n in u.GuestNavs) { n.GuestNavSettingFlag = n.GuestNavId == nav; n.BattleNavSettingFlag = n.GuestNavId == nav; }
            }
        }

        /// <summary>Numbers the game looks up in its own tables (title, gauge, badge, sticker art, navigator, costume) must be
        /// the card's current value, one the card already owns, or (when the operator's labels file lists that kind) a listed
        /// one, so a typo can't hand the game an id it doesn't know.</summary>
        private static void CheckIds(CardRecord c, SaveBody b, FlairLabels.Labels labels)
        {
            static void Allowed(uint? v, uint current, IReadOnlyDictionary<string, string> list, string what)
            {
                if (v is not { } x || x == current || x == 0) return;
                if (list.Count > 0 && !list.ContainsKey(x.ToString(CultureInfo.InvariantCulture)))
                    throw new ApiException(400, "unknown_id", $"{what} #{x} isn't in this Client's labels list. Pick one from the list.");
            }
            var u = c.User; var lc = c.LoadCard.MobileUserGroup ?? new LcUser();
            if (b.Profile is { } pf)
            {
                Allowed(pf.TitleTextId, u.CustomizeGroup?.DefaultTitleCustomize?.TitleTextId ?? 0, labels.Titles, "Title");
                Allowed(pf.GaugeDesignId, lc.Customize?.DefaultGaugeDesignId ?? 0, labels.Gauges, "Gauge");
                if (pf.DefaultSuitId is { } ds && ds != lc.MstMobileSuitId && ds != 0
                    && u.FavoriteMobileSuits.All(f => f.MstMobileSuitId != ds) && (c.LoadCard.PilotDataGroup?.MsSkills.All(m => m.MstMobileSuitId != ds) ?? true))
                    Allowed(ds, 0, labels.Suits.Count > 0 ? labels.Suits : new Dictionary<string, string> { ["-"] = "" }, "Suit");
            }
            if (b.RouteBattle?.CpuSuitId is { } cpu && cpu != lc.MstMobileSuitId && cpu != 0
                && u.FavoriteMobileSuits.All(f => f.MstMobileSuitId != cpu) && (c.LoadCard.PilotDataGroup?.MsSkills.All(m => m.MstMobileSuitId != cpu) ?? true))
                Allowed(cpu, 0, labels.Suits.Count > 0 ? labels.Suits : new Dictionary<string, string> { ["-"] = "" }, "Suit");
            if (b.Stickers is { } st)
                foreach (var x in st)
                {
                    // [2026-11-19] Like the old editor, a suit without a sticker yet gets one (checked below, made in ApplyMore).
                    var have = lc.PlayerSticker.FirstOrDefault(p => p.MstMobileSuitId == x.SuitId) ?? new LcUser.Types.PlayerSticker();
                    if (lc.PlayerSticker.All(p => p.MstMobileSuitId != x.SuitId) && lc.PlayerSticker.Count >= 400) throw new ApiException(400, "stickers", "Too many suit stickers on this card.");
                    Allowed(x.Background, have.StickerBackgroundId, labels.Stickers, "Sticker background");
                    Allowed(x.Effect, have.StickerEffectId, labels.Stickers, "Sticker effect");
                    Allowed(x.SubBackground, have.SubBackgroundId, labels.Stickers, "Sticker background");
                    if (x.TrackerTexts is { } tt && tt.Count > have.Tracker.Count) throw new ApiException(400, "stickers", $"Suit #{x.SuitId}'s sticker has {have.Tracker.Count} tracker(s).");
                }
            if (b.Navi is { } nv)
            {
                // [2026-11-19] Like the old editor, picking a navigator the card doesn't list yet adds it (game ids only).
                foreach (var id in new[] { nv.Ui, nv.Battle }.Concat(nv.Costumes?.Keys.Select(k => (uint?)k) ?? Enumerable.Empty<uint?>()))
                    if (id is { } n && n != 0 && u.GuestNavs.All(g => g.GuestNavId != n))
                    {
                        if (n > MaxNavigatorId) throw new ApiException(400, "navigator", $"Navigator #{n} isn't a game navigator.");
                        Allowed(n, 0, labels.Navis, "Navigator");
                    }
                if (nv.Costumes is { } cs)
                    foreach (var (_, cos) in cs)
                        if (cos > MaxId) throw new ApiException(400, "range", $"Costume numbers go up to {MaxId}.");
                if (u.GuestNavs.Count + (nv.Costumes?.Count ?? 0) + 2 > 400) throw new ApiException(400, "navigator", "Too many navigators.");
            }
            if (b.Skins is { } sk)
                foreach (var x in sk)
                    // [2026-11-19] Like the old editor, any game suit can have its skin set before it's played (the skin list is its own record).
                    if (x.SkinId != 0 && (x.SuitId == 0 || x.SuitId > 9999))
                        throw new ApiException(400, "skins", $"Suit #{x.SuitId} isn't a game suit.");
            if (b.Costumes is { } co)
            {
                var skills = c.LoadCard.PilotDataGroup?.MsSkills;
                foreach (var x in co)
                {
                    if (skills is null || skills.All(m => m.MstMobileSuitId != x.SuitId)) throw new ApiException(400, "costumes", $"This card has no record for suit #{x.SuitId} yet (play it once first).");
                    if (x.CostumeId > MaxId) throw new ApiException(400, "range", $"Costume numbers go up to {MaxId}.");
                }
            }
        }

        private static void ApplyMore(CardRecord c, SaveBody b)
        {
            if (b.Skins is { } sk)
                foreach (var x in sk)
                {
                    foreach (var o in c.User.SkinChangeMobilesuits.Where(o => o.MstMobileSuitId == x.SuitId).ToList()) c.User.SkinChangeMobilesuits.Remove(o);
                    if (x.SkinId != 0) c.User.SkinChangeMobilesuits.Add(new SkinChange { MstMobileSuitId = x.SuitId, SkinId = x.SkinId });
                }
            var u = c.User;
            var lc = c.LoadCard.MobileUserGroup ??= new LcUser();
            if (b.Profile is { } pf)
            {
                u.CustomizeGroup ??= new PreCustomize();
                if (pf.TitleTextId is { } tid || pf.TitleCustom is not null)
                {
                    u.CustomizeGroup.DefaultTitleCustomize ??= new TitleCustomize();
                    if (pf.TitleTextId is { } t2) u.CustomizeGroup.DefaultTitleCustomize.TitleTextId = t2;
                    if (pf.TitleCustom is { } tc)
                    {
                        if (tc.Trim().Length == 0) u.CustomizeGroup.DefaultTitleCustomize.ClearCustomText();
                        else u.CustomizeGroup.DefaultTitleCustomize.CustomText = tc.Trim();
                    }
                }
                if (pf.GaugeDesignId is { } gd) { lc.Customize ??= new LcCustomize(); lc.Customize.DefaultGaugeDesignId = gd; }
                // [2026-12-08 ranks-badges] the badge is a VS. Route Battle rank the game awards (it reports it after each
                // play); like Server-Infinite 1.13.3 it can't be picked here, so a badgeId in the body is ignored
                if (pf.MarkerColorId is { } mc) lc.MarkerColorId = mc;
                if (pf.DefaultSuitId is { } ds) lc.MstMobileSuitId = ds;
                if (pf.DefaultBurstType is { } db) lc.BurstType = db;
                if (pf.OpenRecord is { } orc) u.OpenRecord = orc;
                if (pf.OpenPlayerLevel is { } opl) u.OpenPlayerLevel = opl;
                if (pf.OpenSkillpoint is { } osp) u.OpenSkillpoint = osp;
                if (pf.QuickStart is { } qs) u.CustomizeGroup.QuickStartFlag = qs;
                if (pf.Mute is { } mu) lc.MuteFlag = mu;
                if (pf.PlayingStamp is { } ps) lc.PlayingStampFlag = ps;
                if (pf.CommandMessageAuto is { } ca) lc.CommandMessageAutoFlag = ca;
            }
            if (b.Messages is { } ms)
            {
                static LcUser.Types.CommandMessageData Set(List<MessageSlot> m) => new()
                {
                    StartMessageId = m[0].Id, StartMessageText = m[0].Text ?? "", UpMessageId = m[1].Id, UpMessageText = m[1].Text ?? "",
                    DownMessageId = m[2].Id, DownMessageText = m[2].Text ?? "", LeftMessageId = m[3].Id, LeftMessageText = m[3].Text ?? "",
                    RightMessageId = m[4].Id, RightMessageText = m[4].Text ?? "", EndMessageId = m[5].Id, EndMessageText = m[5].Text ?? "",
                };
                if (ms.Solo is { } so) lc.SoloCommandMessages = Set(so);
                if (ms.Team is { } te) lc.TeamCommandMessages = Set(te);
                if (ms.InstantTeam is { } it) lc.InstantTeamCommandMessages = Set(it);
            }
            if (b.Stickers is { } st)
                foreach (var x in st)
                {
                    var p = lc.PlayerSticker.FirstOrDefault(q => q.MstMobileSuitId == x.SuitId);
                    if (p is null)
                    {
                        p = new LcUser.Types.PlayerSticker { MstMobileSuitId = x.SuitId };
                        for (var i = 0; i < 3; i++) p.Tracker.Add(new LcUser.Types.PlayerSticker.Types.Tracker { Type = 8, TextId = 0 });
                        lc.PlayerSticker.Add(p);
                    }
                    if (x.Trackers is { } trs)
                    {
                        while (p.Tracker.Count > trs.Count) p.Tracker.RemoveAt(p.Tracker.Count - 1);
                        for (var i = 0; i < trs.Count; i++)
                        {
                            if (i >= p.Tracker.Count) p.Tracker.Add(new LcUser.Types.PlayerSticker.Types.Tracker());
                            var t = p.Tracker[i];
                            // [2026-12-07 sticker trackers] the numbers are filled live when a cab loads the card, so a changed
                            // tracker keeps the card's stored values (and its rarity) instead of being wiped
                            t.Type = trs[i].Type; t.TextId = trs[i].TextId;
                        }
                    }
                    if (x.Poses is { } poses) { p.PoseId.Clear(); p.PoseId.AddRange(poses); }
                    p.StickerBackgroundId = x.Background; p.StickerEffectId = x.Effect; p.PilotImageDispFlag = x.PilotImage;
                    if (x.SubBackground is { } sb) p.SubBackgroundId = sb;
                    if (x.CutinImage is { } ci) p.CutinImageUseFlag = ci;
                    StickerStatValues.CutIn(p);   // [2026-12-07] cut-in on needs a costume pool (default costume 0)
                    if (x.TrackerTexts is { } tt)
                        for (var i = 0; i < tt.Count; i++)
                        {
                            if (tt[i] is not { } text || i >= p.Tracker.Count) continue;
                            if (text.Trim().Length == 0) p.Tracker[i].ClearCustomText(); else p.Tracker[i].CustomText = text.Trim();
                        }
                }
            if (b.Navi is { } nv)
            {
                foreach (var id in new[] { nv.Ui, nv.Battle }.Concat(nv.Costumes?.Keys.Select(k => (uint?)k) ?? Enumerable.Empty<uint?>()))
                    if (id is { } n && n != 0 && u.GuestNavs.All(g => g.GuestNavId != n))
                        u.GuestNavs.Add(new Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup.Types.GuestNavGroup { GuestNavId = n, GuestNavSettingFlag = false, BattleNavSettingFlag = false, NewCostumeFlag = false, GuestNavFamiliarity = 0, GuestNavRemains = CardDefaults.NavigatorRemains });
                if (nv.Ui is { } ui) foreach (var n in u.GuestNavs) n.GuestNavSettingFlag = n.GuestNavId == ui;
                if (nv.Battle is { } bt) foreach (var n in u.GuestNavs) n.BattleNavSettingFlag = n.GuestNavId == bt;
                u.CustomizeGroup ??= new PreCustomize();
                if (nv.Advise is { } ad) u.CustomizeGroup.BattleNavAdviseFlag = ad;
                if (nv.Notify is { } no) u.CustomizeGroup.BattleNavNotifyFlag = no;
                if (nv.Costumes is { } cs) foreach (var n in u.GuestNavs) if (cs.TryGetValue(n.GuestNavId, out var cos)) n.GuestNavCostume = cos;
            }
            if (b.Costumes is { } co)
                foreach (var x in co)
                    foreach (var m in c.LoadCard.PilotDataGroup.MsSkills.Where(m => m.MstMobileSuitId == x.SuitId)) m.CostumeId = x.CostumeId;
            if (b.Training is { } tr)
            {
                c.LoadCard.PilotDataGroup ??= new Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.PilotDataGroup();
                var t = c.LoadCard.PilotDataGroup.Training ??= new();
                t.MstMobileSuitId = tr.SuitId; t.BurstType = tr.BurstType; t.CpuLevel = tr.CpuLevel; t.ExBurstGauge = tr.ExBurstGauge;
                t.DamageDisplay = tr.DamageDisplay; t.CpuAutoGuard = tr.CpuAutoGuard; t.CommandGuideDisplay = tr.CommandGuideDisplay;
                if (tr.Armor is { } ar) t.Armor = ar;
                if (tr.CpuAutoHeal is { } ah) t.CpuAutoHeal = ah;
                if (tr.ExOverLimit is { } eo) t.ExOverLimit = eo;
                if (tr.FastReload is { } fr) t.FastReload = fr;
            }
            if (b.RouteBattle is { } rb)
            {
                if (rb.CpuSuitId is { } suit) lc.MstMobileSuitId = suit;
                if (rb.BurstType is { } burst) lc.BurstType = burst;
                if (rb.Options is { } opts) Exvs2.CardServer.Core.Cards.RouteBattle.WriteSlots(lc, opts);
            }
        }

        /// <summary>
        /// [2026-11-19] One owner write outside the settings form (teams, friends' NG list, flair): the same rules as
        /// <see cref="Save"/>: refused while the card is in a cab, revision checked when given, a backup of the old
        /// settings first, audited. <paramref name="apply"/> returns false when nothing changed.
        /// </summary>
        public void Change(OwnerSession s, long? revision, string audit, Func<CardRecord, bool> apply)
        {
            if (cards.ActiveCabinet(s.CardId) is not null)
                throw new ApiException(409, "card_in_use", "The card is in a cab right now. Finish the session (or wait for it to time out) and try again.");
            ChangeCard(s.CardId, revision, apply);
            cards.Audit("owner", audit, s.CardId, "changed by the owner");
        }

        /// <summary>Same, for a card that isn't the signed-in one (a partner's card on this PC, after the partner agreed
        /// through an invitation). Skipped (false) while that card is in a cab; it catches up on its owner's next sync.</summary>
        public bool ChangeOther(long cardId, string audit, Func<CardRecord, bool> apply)
        {
            if (cards.ActiveCabinet(cardId) is not null) return false;
            ChangeCard(cardId, null, apply);
            cards.Audit("owner", audit, cardId, "changed through a team invitation");
            return true;
        }

        private void ChangeCard(long cardId, long? revision, Func<CardRecord, bool> apply)
        {
            cards.Update(cardId, c =>
            {
                if (revision is { } rev && rev != c.Revision) throw new ApiException(409, "stale_revision", "The card changed since you read it. Reload and try again.");
                var before = Snapshot(c);
                if (!apply(c) || Snapshot(c) == before) return false;
                Backup(c.CardId, before);
                return true;
            });
        }

        /// <summary>The card's game settings (no keys, no access code: those aren't in these blocks).</summary>
        private static string Snapshot(CardRecord c) =>
            "{\"user\":" + JsonFormatter.Default.Format(c.User) + ",\"loadCardUser\":" + JsonFormatter.Default.Format(c.LoadCard.MobileUserGroup ?? new LcUser())
            + ",\"pilotData\":" + JsonFormatter.Default.Format(c.LoadCard.PilotDataGroup ?? new()) + "}";

        private void Backup(long cardId, string json)
        {
            var dir = Path.Combine(backupDir, "card-" + cardId.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture) + ".json"), json);
            foreach (var old in new DirectoryInfo(dir).GetFiles("*.json").OrderByDescending(f => f.Name).Skip(KeepBackups)) old.Delete();
        }
    }
}
