using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Core.Cards;
using Exvs2.CardServer.Core.Config;
using Exvs2.CardServer.Core.Security;
using Exvs2.CardServer.Protocol;
using Exvs2.CardServer.Protocol.Game;
using Microsoft.Data.Sqlite;
using LoadPlayer = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.LoadPlayer;
using PreUser = Exvs2.CardServer.Protocol.Game.Response.Types.PreLoadCard.Types.MobileUserGroup;
using LoadCardData = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard;
using LcUser = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.MobileUserGroup;
using Pilot = Exvs2.CardServer.Protocol.Game.Response.Types.LoadCard.Types.PilotDataGroup;

namespace Exvs2.CardServer.Core.Migration;

public sealed class LegacyImportOptions
{
    /// <summary>Path to a COPY of the previous server's database.</summary>
    public required string SourcePath { get; init; }
    /// <summary>The previous server's OnlineTag.ServerId (wire pilot id = ServerId * 1,000,000 + local card id). Null: read from OldConfigPath.</summary>
    public int? ServerId { get; init; }
    /// <summary>The previous server's server.json (only OnlineTag.ServerId / ServerIdFile are read).</summary>
    public string? OldConfigPath { get; init; }
    public bool Apply { get; init; }
    /// <summary>Stored as the card's origin ("legacy:LABEL") and as the matchmaker label on imported history rows.</summary>
    public string Label { get; init; } = "legacy";
    /// <summary>What to do with a card that is already here (same card identity). Default: leave it alone.</summary>
    public ImportConflict Conflict { get; init; } = ImportConflict.Skip;
    /// <summary>
    /// Overwrite may replace ANY card that is already here. Only the first-run setup sets this (the new server has no
    /// owner activity yet). Otherwise Overwrite only refreshes a card that an earlier import created and that no cab
    /// has saved since, so the import can never become an operator path for editing a player's card.
    /// </summary>
    public bool OverwriteAnyCard { get; init; }
    /// <summary>[2026-11-19] Messages for the web UI ("More options" field) instead of the command line's --server-id wording.</summary>
    public bool WebUi { get; init; }
    /// <summary>
    /// [2026-12-02 item 3] Each imported card gets a NEW random card identity (access code, chip id, uid, key, pilot id and
    /// so leaderboard key) and the old card's game data is copied onto it, like <see cref="Cards.CardStore.CopyGameDataToNewIdentity"/>.
    /// The old identity never becomes a card on this Client, so a public matchmaker row is never taken over or duplicated.
    /// Re-importing the same old card is skipped (legacy_cards remembers source server id + source card id). Cards whose
    /// old identity is already on this Client are left alone (no second copy). The Client's web import always sets this.
    /// </summary>
    public bool FreshIdentity { get; init; }
    public uint PilotIdMin { get; init; } = new CardConfig().PilotIdMin;
    public uint PilotIdMax { get; init; } = new CardConfig().PilotIdMax;
    /// <summary>Extra "already used" check for a minted identity (cabs, the saved card list). Args: access code, chip id.</summary>
    public Func<string, string, bool>? IdentityTaken { get; init; }
    /// <summary>Called once per fresh card AFTER the import committed (label, access code, chip id), so the Client can keep
    /// the new card's secrets in its sealed saved-card list. Never called for a preview or a reverted import.</summary>
    public Action<string, string, string>? SaveFreshCard { get; init; }
    /// <summary>
    /// Called once per card AFTER the commit when an old access code was linked to a card here (old access code, the card's
    /// uid). The old code is in memory only: the Client uses it to find a closed cab whose card file holds it. Never called
    /// for a preview.
    /// </summary>
    public Action<string, string>? OnLinked { get; init; }
    /// <summary>
    /// Repair for cards that an earlier import already put on a new identity: re-reads the same old data (a private copy,
    /// read only) and only links each old access code to the card it became, and only when the two are verifiably the same
    /// card. Nothing else is written: no new cards, no stats, no keys.
    /// </summary>
    public bool LinkOnly { get; init; }
    /// <summary>[2026-11-25 server package] The previous server's leaderboard salt (its leaderboard_salt.txt, base64).
    /// Set: every imported card keeps the board key that server gave it (<see cref="LegacyImport.OldBoardKey"/>), so the
    /// matchmakers' boards keep one row per card. Null: imported cards get this server's own keys (a new row).</summary>
    public byte[]? LeaderboardSalt { get; init; }
    /// <summary>[2026-11-25 server package] Old local card ids whose owner hid their name on the boards
    /// (leaderboard_hidden.json "Hidden"). Those cards are imported with the name hidden here too.</summary>
    public IReadOnlySet<int>? HiddenOnBoards { get; init; }
}

public enum ImportConflict { Skip, Overwrite }

/// <summary>A card in the old database that is already here. Names and a short uid hint only, never ids or secrets.</summary>
public sealed record ImportConflictInfo(string OldName, string ExistingName, string Hint, bool CanOverwrite, string? Why);

/// <summary>
/// One-time import from the previous card server's database (docs/LEGACY-IMPORT.md has the field-level mapping).
/// Clean-room: the mapping comes from the game's own schema plus read-only inspection of the operator's database copy.
/// <list type="bullet">
/// <item>Identity: the card key K is derived from the card's access code and chip id exactly as for a card that
/// registers here, so the card is the same card (same uid, owner key and leaderboard key). The raw values are read
/// from the snapshot only to derive K; they are never stored, logged or reported.</item>
/// <item>Pilot id: the wire id the old server sent (ServerId * 1,000,000 + local id), so the matchmaker's friends,
/// tag teams and boards keep pointing at the same player.</item>
/// <item>Idempotent: a card whose uid (or old server id + local id) is already here is skipped, history rows carry
/// idempotency keys, and the whole run is one transaction.</item>
/// <item>Dry run unless Apply: the same code path runs and the transaction is undone.</item>
/// </list>
/// </summary>
public static class LegacyImport
{
    public const int WireIdStride = 1_000_000;

    /// <summary>Columns that are secrets or session state. Never copied anywhere, never printed.</summary>
    internal static readonly HashSet<string> SecretColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "AccessCode", "ChipId", "SessionId", "UploadToken", "UploadTokenExpiry", "DistinctTeamFormationToken", "LastLoginCabinet",
        "Token", "Ip", "SaveDataUrl",
    };

    /// <summary>Bookkeeping columns: kept in the preserved data, not counted as "unmapped stats".</summary>
    private static readonly HashSet<string> Bookkeeping = new(StringComparer.OrdinalIgnoreCase)
    {
        "Id", "CardId", "CreateTime", "UpdateTime", "MessageSettingId", "UserTitleSettingId", "FavouriteMobileSuitId",
        "PrivateMatchRoomSettingId", "BattleHistoryId", "StickerId", "PairId", "ReplayId", "ImageId",
    };

    /// <summary>Columns that land in a game-data field. Everything else of a card is preserved (legacy_cards.extra).</summary>
    internal static readonly Dictionary<string, string[]> Mapped = new(StringComparer.OrdinalIgnoreCase)
    {
        ["exvs2ob_card_profile"] = new[] { "UserName", "Gp", "LastPlayedAt" },
        ["exvs2ob_battle_win_loss_record"] = new[] { "TotalWin", "TotalLose", "ShuffleWin", "ShuffleLose", "TeamWin", "TeamLose", "ClassSoloWin", "ClassSoloLose", "ClassTeamWin", "ClassTeamLose", "FesWin", "FesLose", "FreeWin", "FreeLose" },
        ["exvs2ob_battle_player_level"] = new[] { "PlayerLevelId", "PlayerExp", "BadgeId", "BadgeExp" },
        ["exvs2ob_battle_solo_class_record"] = new[] { "ClassId", "Rate", "Grade", "TopPointRankEntryCount" },
        ["exvs2ob_battle_team_class_record"] = new[] { "ClassId", "Rate", "Grade", "TopPointRankEntryCount" },
        ["exvs2ob_player_profile"] = new[] { "OpenRecord", "OpenEchelon", "OpenSkillpoint" },
        ["exvs2ob_gamepad_setting"] = new[] { "GamePadStyle", "CommandDispConfig", "XKey", "YKey", "AKey", "BKey", "LbKey", "RbKey", "LtKey", "RtKey", "LsbKey", "RsbKey" },
        ["exvs2ob_user_default_title"] = new[] { "TitleTextId", "CustomText" },
        ["exvs2ob_boost_setting"] = new[] { "GuestNavBoost" },
        ["exvs2ob_navi_setting"] = new[] { "BattleNavAdviseFlag", "BattleNavNotifyFlag" },
        ["exvs2ob_quick_start_setting"] = new[] { "QuickStartFlag", "GameMode", "RuleType", "TeamType", "MstMobileSuitId0", "BurstType0", "MstMobileSuitId1", "BurstType1", "StageId" },
        ["exvs2ob_navi"] = new[] { "GuestNavId", "GuestNavSettingFlag", "GuestNavRemains", "BattleNavSettingFlag", "GuestNavCostume", "GuestNavFamiliarity", "NewCostumeFlag" },
        ["exvs2ob_favourite_ms"] = new[] { "MstMobileSuitId", "BgmSettings", "BgmPlayMethod", "BurstType" },
        ["exvs2ob_ms_usage"] = new[] { "MstMobileSuitId", "MsUsedNum", "CostumeId", "TriadBuddyPoint", "SkinId" },
        ["exvs2ob_training_profile"] = new[] { "MstMobileSuitId", "BurstType", "CpuLevel", "ExBurstGauge", "DamageDisplay", "CpuAutoGuard", "CommandGuideDisplay", "Armor", "CpuAutoHeal", "ExOverLimit", "FastReload" },
        ["exvs2ob_route_battle_high_score"] = new[] { "Difficulty", "ClearTime1", "ClearScore1", "ClearTime2", "ClearScore2", "ClearTime3", "ClearScore3", "TotalClearTime", "TotalClearScore" },
        ["exvs2ob_customize_profile"] = new[] { "DefaultGaugeDesignId", "DefaultBgmSettings", "DefaultBgmPlayMethod", "BgmSafeMode" },
        ["exvs2ob_general_setting"] = new[] { "FixPositionRadar", "MarkerColorId" },
        ["exvs2ob_message_setting"] = new[] { "MessagePosition", "CommandMessageAutoFlag" },
        ["exvs2ob_command_message_data"] = new[] { "Mode", "StartMessageId", "StartMessageText", "UpMessageId", "UpMessageText", "DownMessageId", "DownMessageText", "LeftMessageId", "LeftMessageText", "RightMessageId", "RightMessageText", "EndMessageId", "EndMessageText" },
        ["exvs2ob_ms_sticker"] = new[] { "MstMobileSuitId", "PoseIds", "PoseId", "StickerBackgroundId", "StickerEffectId", "PilotImageDispFlag", "CostumeIds", "CutinImageUseFlag", "SubBackgroundId" },
        ["exvs2ob_stage_save_data"] = new[] { "PatternId", "Difficulty", "StageNum", "BossId1", "BossId2", "MaxGauge", "CurrentGauge", "MstMobileSuitId", "CustomChipIds" },
        ["exvs2ob_tag_team_data"] = new[] { "TeamName", "TeammateCardId", "RemotePartnerPilotId", "RemotePartnerName", "OnlineRankPoint" },
        ["exvs2ob_battle_history"] = new[] { "*" },
        ["exvs2ob_battle_self"] = new[] { "*" },
        ["exvs2ob_battle_ally"] = new[] { "*" },
        ["exvs2ob_battle_target"] = new[] { "*" },
        ["exvs2ob_battle_action_log"] = new[] { "*" },
    };

    private const string HistoryTable = "exvs2ob_battle_history";

    /// <summary>
    /// [2026-11-19] Old tables the game's LoadCard / PreLoadCard (game_server_nue.proto) have no field for. Their rows are
    /// kept with the card and the preview lists them as "not carried over". Section names only.
    /// </summary>
    internal static readonly Dictionary<string, string> NoGameField = new(StringComparer.OrdinalIgnoreCase)
    {
        ["exvs2ob_ms_default_title"] = "Titles (per suit)", ["exvs2ob_ms_class_match_title"] = "Titles (class match, per suit)",
        ["exvs2ob_ms_triad_title"] = "Titles (triad, per suit)", ["exvs2ob_user_sub_title_1"] = "Titles (sub title 1)",
        ["exvs2ob_user_sub_title_2"] = "Titles (sub title 2)", ["exvs2ob_user_title_setting"] = "Titles (setting)",
        ["exvs2ob_user_class_match_title"] = "Titles (class match)", ["exvs2ob_user_triad_title"] = "Titles (triad)",
        ["exvs2ob_default_sticker_profile"] = "Stickers (default profile)",
        ["exvs2ob_opening_message"] = "Messages (opening)", ["exvs2ob_playing_message"] = "Messages (playing)", ["exvs2ob_result_message"] = "Messages (result)",
        ["exvs2ob_online_shuffle_opening_message"] = "Messages (shuffle opening)", ["exvs2ob_online_shuffle_playing_message"] = "Messages (shuffle playing)",
        ["exvs2ob_online_shuffle_result_message"] = "Messages (shuffle result)",
        ["exvs2ob_team_setting"] = "Team settings", ["exvs2ob_user_private_match_room_setting"] = "Private match room settings",
        ["exvs2ob_ms_pvp_stat"] = "Per-suit PvP stats", ["exvs2ob_license_score_record"] = "License scores", ["exvs2ob_challenge_mission_profile"] = "Missions",
        ["exvs2ob_triad_clear_time"] = "Triad", ["exvs2ob_triad_course_data"] = "Triad", ["exvs2ob_triad_high_score"] = "Triad", ["exvs2ob_triad_misc_info"] = "Triad",
        ["exvs2ob_triad_partner"] = "Triad", ["exvs2ob_triad_target_defeated_count"] = "Triad", ["exvs2ob_triad_wanted_defeated_count"] = "Triad",
        ["exvs2ob_player_battle_statistic"] = "Battle statistics", ["exvs2ob_player_burst_statistic"] = "Burst statistics", ["exvs2ob_online_pair"] = "Online pair",
    };

    /// <summary>
    /// [2026-11-19] Where a kept (no game field) section shows up in this Client. Tables not listed here are shown
    /// read-only under "Old server data" on My card; they still don't reach the cab.
    /// </summary>
    internal static readonly Dictionary<string, string> UsedHere = new(StringComparer.OrdinalIgnoreCase)
    {
        ["exvs2ob_ms_pvp_stat"] = "counted on the Stats page (suit usage)",
        ["exvs2ob_player_burst_statistic"] = "counted on the Stats page (burst usage)",
        ["exvs2ob_private_match_room"] = "used as the starting values for a new custom room",
        ["exvs2ob_user_private_match_room_setting"] = "used as the starting values for a new custom room",
    };

    /// <summary>Friendly section name for an old table (null when it has none).</summary>
    public static string? SectionName(string table) => NoGameField.GetValueOrDefault(table)
        ?? (table.Equals("exvs2ob_private_match_room", StringComparison.OrdinalIgnoreCase) ? "Private match room settings" : null);
    /// <summary>Where a kept section is used in this Client: a feature, else the read-only "Old server data" list.</summary>
    public static string UsedIn(string table) => UsedHere.GetValueOrDefault(table) ?? "shown read-only under \"Old server data\" on My card";

    /// <summary>A column by name from the card row, else from the first one-row table that has it (for old layouts that
    /// keep a setting in a different table). Null when no table has it.</summary>
    private static Dictionary<string, object?>? WithCol(CardData d, string col)
    {
        if (d.Card.ContainsKey(col)) return d.Card;
        return d.AllTables().Select(t => d.T(t)).Where(rows => rows.Count == 1 && rows[0].ContainsKey(col)).Select(rows => rows[0]).FirstOrDefault();
    }

    public sealed class Report
    {
        public bool DryRun { get; set; }
        public int SourceServerId { get; set; }
        public string ServerIdFrom { get; set; } = "";
        public long CardsInSource { get; set; }
        public int Importable { get; set; }
        public int Imported { get; set; }
        public int AlreadyPresent { get; set; }
        /// <summary>Cards already here that were (or, in a dry run, would be) replaced with the old data.</summary>
        public int Overwritten { get; set; }
        /// <summary>Cards already here where Overwrite was asked for but not allowed (see LegacyImportOptions.OverwriteAnyCard).</summary>
        public int OverwriteRefused { get; set; }
        public List<ImportConflictInfo> Conflicts { get; } = new();
        /// <summary>Old cards with a player name (the game asks for one on the first play).</summary>
        public int NamedPlayers { get; set; }
        public int TagTeams { get; set; }
        public int PilotIdConflicts { get; set; }
        public int InvalidIdentity { get; set; }
        public int DuplicateIdentityInSource { get; set; }
        public int Battles { get; set; }
        public int BattleParticipants { get; set; }
        public int BattleActions { get; set; }
        public int HistoryRowsWritten { get; set; }
        public int HistoryRowsAlreadyPresent { get; set; }
        public long SourceTotalWin { get; set; }
        public long SourceTotalLose { get; set; }
        public long ImportedTotalWin { get; set; }
        public long ImportedTotalLose { get; set; }
        /// <summary>[2026-11-25 server package] Imported cards that keep the previous server's board key.</summary>
        public int BoardKeysKept { get; set; }
        public bool ParityOk { get; set; }
        public bool SourceUnchanged { get; set; }
        /// <summary>Per table: rows read for the cards being imported.</summary>
        public SortedDictionary<string, int> RowsPerTable { get; } = new(StringComparer.Ordinal);
        /// <summary>Per table: columns kept only in the preserved data (no field in this server yet). Column names, never values.</summary>
        public SortedDictionary<string, SortedSet<string>> PreservedOnly { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> TablesNotPerCard { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> MissingTables { get; } = new(StringComparer.Ordinal);
        /// <summary>Per table: mapped columns this copy does not have (their fields keep the new-card default). Names only.</summary>
        public SortedDictionary<string, SortedSet<string>> MissingColumns { get; } = new(StringComparer.Ordinal);
        public List<string> Problems { get; } = new();
        public List<string> Notes { get; } = new();
        /// <summary>[2026-12-02] Cards written under a new identity (FreshIdentity). A count only, never ids.</summary>
        public int FreshCards { get; set; }
        /// <summary>Old access codes now linked to a card here (new in this run). A count only.</summary>
        public int LinkedOldCodes { get; set; }
        /// <summary>Link-only: old cards that were never imported here (nothing to link to).</summary>
        public int LinkNotImported { get; set; }
        /// <summary>Link-only: an old card and its imported card could not be proven to be the same, so nothing was linked.</summary>
        public int LinkUnmatched { get; set; }
    }

    /// <summary>[2026-12-02 item 3] A random card in the format a printed card uses: 20 digits (first 1-9) and 32
    /// upper-case hex, cryptographically random (same shape as the Client's CardIdentity.Generate).</summary>
    public static (string AccessCode, string ChipId) NewRandomIdentity()
    {
        var sb = new StringBuilder(20);
        sb.Append((char)('1' + RandomNumberGenerator.GetInt32(9)));
        for (var d = 1; d < 20; d++) sb.Append((char)('0' + RandomNumberGenerator.GetInt32(10)));
        return (sb.ToString(), Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
    }

    /// <summary>[2026-11-25 server package] The board key the previous card server used for a card: HMAC-SHA256 with its
    /// leaderboard salt over "exvs2-leaderboard-card:" + the local card id, first 16 bytes as lowercase hex (the formula
    /// in exvs2-lobbies docs/FEDERATION.md, "Opaque leaderboard card key").</summary>
    public static string OldBoardKey(byte[] salt, long localCardId)
    {
        using var h = new HMACSHA256(salt);
        var mac = h.ComputeHash(Encoding.UTF8.GetBytes("exvs2-leaderboard-card:" + localCardId.ToString(CultureInfo.InvariantCulture)));
        return Convert.ToHexString(mac, 0, 16).ToLowerInvariant();
    }

    /// <summary>[2026-11-25 server package] The previous server's board files next to its database (or its data folder):
    /// leaderboard_salt.txt and leaderboard_hidden.json. Nulls when absent.</summary>
    public static (byte[]? Salt, IReadOnlySet<int>? Hidden) BoardFilesNear(string dbPath)
    {
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(dbPath)) ?? ".";
        foreach (var d in new[] { dir, System.IO.Path.GetDirectoryName(dir) ?? dir })
        {
            var salt = ReadSalt(System.IO.Path.Combine(d, "leaderboard_salt.txt"));
            if (salt is not null) return (salt, ReadHidden(System.IO.Path.Combine(d, "leaderboard_hidden.json")));
        }
        return (null, null);
    }

    /// <summary>leaderboard_hidden.json → the "Hidden" local card ids. Null when missing or unreadable.</summary>
    public static IReadOnlySet<int>? ReadHidden(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var n = JsonNode.Parse(File.ReadAllText(path));
            var arr = n?["Hidden"] as JsonArray ?? n?["hidden"] as JsonArray;
            return arr is null ? new HashSet<int>() : arr.Select(x => x?.GetValue<int>() ?? 0).Where(x => x > 0).ToHashSet();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException or FormatException) { return null; }
    }

    /// <summary>Reads a leaderboard_salt.txt (base64, at least 16 bytes). Null when missing or unreadable.</summary>
    public static byte[]? ReadSalt(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var b = Convert.FromBase64String(File.ReadAllText(path).Trim());
            return b.Length >= 16 ? b : null;
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException) { return null; }
    }

    public static Report Run(CardStore store, LegacyImportOptions o, TimeProvider? time = null)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow();
        var rep = new Report { DryRun = !o.Apply };
        (rep.SourceServerId, rep.ServerIdFrom) = ResolveServerId(o);
        using var src = LegacySource.Open(o.SourcePath, store.Database.Path);

        // Which tables belong to a card: reachable from the card table through foreign keys.
        var children = src.ForeignKeys.GroupBy(f => f.Parent, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var perCard = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { LegacySource.CardTable };
        var queue = new Queue<string>(new[] { LegacySource.CardTable });
        while (queue.Count > 0)
            foreach (var fk in children.GetValueOrDefault(queue.Dequeue()) ?? new())
                if (perCard.Add(fk.Child)) queue.Enqueue(fk.Child);
        foreach (var t in src.Columns.Keys)
            if (!perCard.Contains(t) && !t.StartsWith("sqlite_", StringComparison.Ordinal) && !t.StartsWith("__EF", StringComparison.Ordinal)) rep.TablesNotPerCard.Add(t);
        foreach (var (t, cols) in Mapped)
        {
            if (!src.HasTable(t)) { rep.MissingTables.Add(t); continue; }
            foreach (var col in cols)
                if (col != "*" && !src.Columns[t].Contains(col, StringComparer.OrdinalIgnoreCase))
                {
                    if (!rep.MissingColumns.TryGetValue(t, out var set)) rep.MissingColumns[t] = set = new(StringComparer.Ordinal);
                    set.Add(col);
                }
        }
        foreach (var t in perCard)
            foreach (var col in src.Columns[t])
                if (!SecretColumns.Contains(col) && !Bookkeeping.Contains(col) && !IsMapped(t, col))
                {
                    if (!rep.PreservedOnly.TryGetValue(t, out var set)) rep.PreservedOnly[t] = set = new(StringComparer.Ordinal);
                    set.Add(col);
                }

        var cards = src.Rows(LegacySource.CardTable);
        rep.CardsInSource = cards.Count;
        var seenUids = new HashSet<string>(StringComparer.Ordinal);
        using var c = store.Database.Open();
        using var tx = c.BeginTransaction();
        var importedIds = new List<long>();
        var fresh = new List<(string Label, string Access, string Chip)>();
        var linked = new List<(string OldAccess, string Uid)>();

        foreach (var card in cards)
        {
            long localId = L(card, "Id");
            CardKeys keys;
            try { keys = CardKeys.Derive(S(card, "AccessCode"), S(card, "ChipId")); }
            catch (ArgumentException) { rep.InvalidIdentity++; rep.Problems.Add($"old card #{localId}: no access code or chip id; not imported"); continue; }
            if (!seenUids.Add(keys.Uid)) { rep.DuplicateIdentityInSource++; rep.Problems.Add($"old card #{localId}: same card as an earlier row; not imported twice"); continue; }

            long wire = (long)rep.SourceServerId * WireIdStride + localId;
            if (wire <= 0 || wire > uint.MaxValue) { rep.InvalidIdentity++; rep.Problems.Add($"old card #{localId}: pilot id out of range"); continue; }
            uint pilot = (uint)wire;

            if (S(card, "UserName").Trim().Length > 0) rep.NamedPlayers++;
            if (o.LinkOnly)
            {
                LinkExisting(store, c, tx, src, card, keys, localId, rep, o, perCard, children, linked);
                continue;
            }
            if (o.FreshIdentity)
            {
                // [2026-12-02 item 3] never a takeover, never a second copy: skip what an earlier import already brought
                // in and an old card that is already on this Client; everything else goes onto a new identity.
                if (IdOf(c, tx, "SELECT card_id FROM legacy_cards WHERE source_server_id = $v AND source_card_id = " + localId.ToString(CultureInfo.InvariantCulture), rep.SourceServerId) is not null
                    || IdOf(c, tx, "SELECT card_id FROM cards WHERE card_uid = $v", keys.Uid) is not null) { rep.AlreadyPresent++; continue; }
                CardKeys? fk = null; string fAccess = "", fChip = "";
                for (int t = 0; t < 50 && fk is null; t++)
                {
                    var (a, ch) = NewRandomIdentity();
                    var k = CardKeys.Derive(a, ch);
                    if (IdOf(c, tx, "SELECT card_id FROM cards WHERE card_uid = $v", k.Uid) is not null || (o.IdentityTaken?.Invoke(a, ch) ?? false)) continue;
                    fk = k; fAccess = a; fChip = ch;
                }
                if (fk is null) { rep.InvalidIdentity++; rep.Problems.Add($"old card #{localId}: couldn't make a new card that isn't already used; not imported"); continue; }
                uint fPilot = 0;
                for (int t = 0; t < 64 && fPilot == 0; t++)
                {
                    var cand = fk.PilotIdCandidate(o.PilotIdMin, o.PilotIdMax, t);
                    if (IdOf(c, tx, "SELECT card_id FROM cards WHERE pilot_id = $v", (long)cand) is null) fPilot = cand;
                }
                if (fPilot == 0) { rep.PilotIdConflicts++; rep.Problems.Add($"old card #{localId}: no free pilot id here; not imported"); continue; }

                rep.Importable++;
                var fdata = Gather(src, card, perCard, children, rep);
                var frec = BuildRecord(fk, fPilot, rep.SourceServerId, fdata, o.Label, now, rep, localId);
                rep.SourceTotalWin += frec.Profile.TotalWin;
                rep.SourceTotalLose += frec.Profile.TotalLose;
                rep.TagTeams += fdata.T("exvs2ob_tag_team_data").Count;
                frec.SyncColumns();
                frec.Name = NewCardFactory.Sanitize(frec.Name);
                long fid = CardStore.Insert(c, tx, frec);
                rep.Imported++; rep.FreshCards++;
                importedIds.Add(fid);
                if (store.Access.Hash(fAccess) is { } fHash) CardStore.SetAccessHash(c, tx, fid, fHash);   // sign-in with the NEW card only
                fresh.Add((frec.Name.Length > 0 ? frec.Name : "Imported card", fAccess, fChip));
                // the code this player already uses keeps working for the card it became (owner proof: they hold the old code)
                if (store.Access.Hash(S(card, "AccessCode")) is { } oldHash)
                {
                    CardStore.AddLinkedAccessHash(c, tx, fid, oldHash);
                    rep.LinkedOldCodes++;
                    linked.Add((S(card, "AccessCode"), fk.Uid));
                }
                WriteLegacyRow(c, tx, fid, rep.SourceServerId, localId, (long)pilot, now, fdata);
                WriteBattles(c, tx, fid, keys, rep, o, fdata, now);
                continue;
            }
            var existingId = IdOf(c, tx, "SELECT card_id FROM cards WHERE card_uid = $v", keys.Uid);
            // the same card already here (imported earlier or made on a cab): make sure its access code is indexed
            if (existingId is { } known && store.Access.Hash(S(card, "AccessCode")) is { } knownHash) CardStore.SetAccessHash(c, tx, known, knownHash);
            var legacyOwner = IdOf(c, tx, "SELECT card_id FROM legacy_cards WHERE source_server_id = $v AND source_card_id = " + localId.ToString(CultureInfo.InvariantCulture), rep.SourceServerId);
            if (existingId is null && legacyOwner is not null) { rep.AlreadyPresent++; continue; }
            if (existingId is { } ex0 && legacyOwner is { } lo && lo != ex0) { rep.AlreadyPresent++; continue; }
            bool overwrite = false;
            if (existingId is { } ex)
            {
                var (existingName, hint, imported, untouched) = ExistingInfo(c, tx, ex);
                string? why = null;
                bool can = o.OverwriteAnyCard || (imported && untouched);
                if (!can) why = imported ? "played on this server since it was imported" : "made on this server, not imported";
                if (rep.Conflicts.Count < 200)
                    rep.Conflicts.Add(new ImportConflictInfo(NewCardFactory.Sanitize(S(card, "UserName")), existingName, hint, can, why));
                if (o.Conflict == ImportConflict.Skip) { rep.AlreadyPresent++; continue; }
                if (!can) { rep.AlreadyPresent++; rep.OverwriteRefused++; continue; }
                overwrite = true;
            }
            uint? keepPilot = null;
            if (IdOf(c, tx, "SELECT card_id FROM cards WHERE pilot_id = $v", (long)pilot) is { } pilotOwner && pilotOwner != existingId)
            {
                if (!overwrite) { rep.PilotIdConflicts++; rep.Problems.Add($"old card #{localId}: its pilot id already belongs to another card here; not imported"); continue; }
                keepPilot = (uint)(IdOf(c, tx, "SELECT pilot_id FROM cards WHERE card_id = $v", existingId!.Value) ?? 0);
                rep.Notes.Add($"old card #{localId}: overwritten, but it keeps its current pilot id (the old one belongs to another card here)");
            }

            rep.Importable++;
            var data = Gather(src, card, perCard, children, rep);
            var rec = BuildRecord(keys, keepPilot ?? pilot, rep.SourceServerId, data, o.Label, now, rep, localId);
            rep.SourceTotalWin += rec.Profile.TotalWin;
            rep.SourceTotalLose += rec.Profile.TotalLose;
            rep.TagTeams += data.T("exvs2ob_tag_team_data").Count;

            rec.SyncColumns();
            rec.Name = NewCardFactory.Sanitize(rec.Name);
            long id;
            if (overwrite)
            {
                id = existingId!.Value;
                CardStore.Overwrite(c, tx, id, rec);
                using (var del = c.CreateCommand()) { del.Transaction = tx; del.CommandText = "DELETE FROM legacy_cards WHERE card_id = $c"; del.Parameters.AddWithValue("$c", id); del.ExecuteNonQuery(); }
                rep.Overwritten++;
            }
            else
            {
                id = CardStore.Insert(c, tx, rec);
                rep.Imported++;
            }
            importedIds.Add(id);
            if (o.LeaderboardSalt is { } salt && !CardStore.SetBoardKey(c, tx, id, OldBoardKey(salt, localId), "legacy:" + o.Label, now))
                rep.Problems.Add($"old card #{localId}: it already has a different kept board key here; that one was left");
            // [server package] the boards keep that server's name choice (its leaderboard_hidden.json), not the card's in-game
            // "show level" setting, which the old server never used for the boards
            if (o.LeaderboardSalt is not null && o.HiddenOnBoards is { } hid) CardStore.SetBoardHidden(c, tx, id, hid.Contains((int)localId));
            if (o.LeaderboardSalt is not null) rep.BoardKeysKept++;
            if (store.Access.Hash(S(card, "AccessCode")) is { } accessHash) CardStore.SetAccessHash(c, tx, id, accessHash);   // access-code-only sign-in

            WriteLegacyRow(c, tx, id, rep.SourceServerId, localId, (long)pilot, now, data);
            WriteBattles(c, tx, id, keys, rep, o, data, now);
        }

        // Parity: read the stats back from what was just written (inside the transaction) and compare.
        foreach (var id in importedIds)
        {
            using var q = c.CreateCommand();
            q.Transaction = tx;
            q.CommandText = "SELECT profile FROM cards WHERE card_id = $i";
            q.Parameters.AddWithValue("$i", id);
            var p = LoadPlayer.Parser.ParseFrom((byte[])q.ExecuteScalar()!);
            rep.ImportedTotalWin += p.TotalWin;
            rep.ImportedTotalLose += p.TotalLose;
        }
        rep.ParityOk = rep.ImportedTotalWin == rep.SourceTotalWin && rep.ImportedTotalLose == rep.SourceTotalLose && rep.Imported + rep.Overwritten == rep.Importable;
        if (!rep.ParityOk) { tx.Dispose(); rep.Problems.Add("stats read back did not match the source; nothing was written"); rep.DryRun = true; }
        else if (o.Apply)
        {
            tx.Commit(); Cards.CardStore.Changed(c);
            foreach (var f in fresh) o.SaveFreshCard?.Invoke(f.Label, f.Access, f.Chip);   // after commit only
            foreach (var l in linked) o.OnLinked?.Invoke(l.OldAccess, l.Uid);
        }
        else tx.Dispose();

        rep.SourceUnchanged = src.HashSourceNow() == src.SourceSha256Before;
        if (!rep.SourceUnchanged) rep.Problems.Add("the source file changed while it was being read: something else is writing to it; use a copy");
        if (rep.Problems.Count > 200) rep.Problems.RemoveRange(200, rep.Problems.Count - 200);
        return rep;
    }

    // [2026-12-02] shared by the in-place and the fresh-identity import paths
    private static void WriteLegacyRow(SqliteConnection c, SqliteTransaction tx, long id, int serverId, long localId, long sourcePilot, DateTimeOffset now, CardData data)
    {
        var extra = new JsonObject
        {
            ["format"] = "exvs2-legacy-extra", ["version"] = 1,
            ["sourceServerId"] = serverId, ["sourceCardId"] = localId,
            ["tables"] = data.Preserved,
            ["importRevision"] = IdOf(c, tx, "SELECT revision FROM cards WHERE card_id = $v", id),
        };
        using (var ins = c.CreateCommand())
        {
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO legacy_cards(card_id, source_server_id, source_card_id, source_pilot_id, imported_at, extra) VALUES($c, $s, $l, $p, $t, $x)";
            ins.Parameters.AddWithValue("$c", id);
            ins.Parameters.AddWithValue("$s", serverId);
            ins.Parameters.AddWithValue("$l", localId);
            ins.Parameters.AddWithValue("$p", sourcePilot);
            ins.Parameters.AddWithValue("$t", now.ToUnixTimeSeconds());
            ins.Parameters.AddWithValue("$x", extra.ToJsonString());
            ins.ExecuteNonQuery();
        }

    }

    /// <summary>
    /// [link-only] Links one old card's access code to the card an earlier import made from it. The pair must be proven the
    /// same card: when the old card has battles that were imported with it, at least one imported battle key must match
    /// (the key is built from the old identity); otherwise the old card's name must equal the imported card's name. A
    /// different old server that happens to use the same ServerId and card numbers therefore never links.
    /// </summary>
    private static void LinkExisting(CardStore store, SqliteConnection c, SqliteTransaction tx, LegacySource src, Dictionary<string, object?> card, CardKeys keys, long localId,
        Report rep, LegacyImportOptions o, HashSet<string> perCard, Dictionary<string, List<(string Child, string ChildCol, string Parent, string ParentCol)>> children, List<(string OldAccess, string Uid)> linked)
    {
        var cardId = IdOf(c, tx, "SELECT card_id FROM legacy_cards WHERE source_server_id = $v AND source_card_id = " + localId.ToString(CultureInfo.InvariantCulture), rep.SourceServerId);
        if (cardId is null) { rep.LinkNotImported++; return; }
        string uid, name;
        using (var q = c.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT card_uid, name FROM cards WHERE card_id = $v";
            q.Parameters.AddWithValue("$v", cardId.Value);
            using var r = q.ExecuteReader();
            if (!r.Read()) { rep.LinkNotImported++; return; }
            uid = r.GetString(0); name = r.GetString(1);
        }
        if (uid == keys.Uid) { rep.LinkNotImported++; return; }   // that card kept its old identity: nothing to link
        var stored = new HashSet<string>(StringComparer.Ordinal);
        using (var q = c.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT idem_key FROM results WHERE card_id = $v AND kind = 'legacy-battle'";
            q.Parameters.AddWithValue("$v", cardId.Value);
            using var r = q.ExecuteReader();
            while (r.Read()) stored.Add(r.GetString(0));
        }
        var data = Gather(src, card, perCard, children, rep);
        bool same;
        if (stored.Count > 0 && data.Battles.Count > 0)
            same = data.Battles.Any(b => stored.Contains(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"exvs2-legacy-battle-v1|{keys.Uid}|{rep.SourceServerId}|{b.OldId}|{b.PlayedAt}"))).ToLowerInvariant()));
        else
            same = NewCardFactory.Sanitize(S(card, "UserName")).Trim().Length > 0
                && string.Equals(NewCardFactory.Sanitize(S(card, "UserName")).Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase);
        if (!same) { rep.LinkUnmatched++; return; }
        if (store.Access.Hash(S(card, "AccessCode")) is not { } hash) { rep.LinkUnmatched++; return; }
        using (var q = c.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT COUNT(*) FROM card_access_linked WHERE card_id = $c AND access_hash = $h";
            q.Parameters.AddWithValue("$c", cardId.Value); q.Parameters.AddWithValue("$h", hash);
            if (Convert.ToInt64(q.ExecuteScalar(), CultureInfo.InvariantCulture) == 0) rep.LinkedOldCodes++;
        }
        CardStore.AddLinkedAccessHash(c, tx, cardId.Value, hash);
        linked.Add((S(card, "AccessCode"), uid));
    }

    private static void WriteBattles(SqliteConnection c, SqliteTransaction tx, long id, CardKeys keys, Report rep, LegacyImportOptions o, CardData data, DateTimeOffset now)
    {
        foreach (var b in data.Battles)
        {
            rep.Battles++;
            var payload = Encoding.UTF8.GetBytes(b.Json.ToJsonString());
            var idem = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"exvs2-legacy-battle-v1|{keys.Uid}|{rep.SourceServerId}|{b.OldId}|{b.PlayedAt}"))).ToLowerInvariant();
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO results(card_id, kind, idem_key, played_at, mode, win, matchmaker, applied, payload, received_at)
                VALUES($c, 'legacy-battle', $i, $p, $m, $w, $mm, 0, $b, $r) ON CONFLICT(idem_key) DO NOTHING
                """;
            cmd.Parameters.AddWithValue("$c", id);
            cmd.Parameters.AddWithValue("$i", idem);
            cmd.Parameters.AddWithValue("$p", b.PlayedAt);
            cmd.Parameters.AddWithValue("$m", b.Mode is { } m ? (int)m : DBNull.Value);
            cmd.Parameters.AddWithValue("$w", b.Win ? 1 : 0);
            cmd.Parameters.AddWithValue("$mm", "legacy:" + o.Label);
            cmd.Parameters.AddWithValue("$b", payload);
            cmd.Parameters.AddWithValue("$r", now.ToUnixTimeSeconds());
            if (cmd.ExecuteNonQuery() == 1) rep.HistoryRowsWritten++; else rep.HistoryRowsAlreadyPresent++;
        }
    }

    /// <summary>What the web UI asks for when the ServerId can't be found.</summary>
    public const string WebServerIdHint = "Enter the old server's ServerId under More options (0 if it never used cross-server tags).";

    /// <summary>
    /// OnlineTag.ServerId of the old server: given, or read from its server.json (0 there means tag_server_id.txt).
    /// [2026-11-19] Old Server-Infinite files nest it as CardServerConfig.OnlineTag.ServerId; a top-level OnlineTag is
    /// accepted too. Key names are matched without regard to case.
    /// </summary>
    public static (int Id, string From) ResolveServerId(LegacyImportOptions o)
    {
        var hint = o.WebUi ? WebServerIdHint : "Pass --server-id N (0 if that server never used cross-server tags).";
        if (o.ServerId is { } given)
        {
            if (given < 0 || given > 4000) throw new LegacyImportException(o.WebUi ? "The old server's ServerId must be between 0 and 4000." : "--server-id must be between 0 and 4000.");
            return (given, o.WebUi ? "entered" : "--server-id");
        }
        if (o.OldConfigPath is null)
            throw new LegacyImportException(o.WebUi
                ? "The old server's ServerId is unknown. " + WebServerIdHint + " It decides the pilot id the matchmaker knows each card by."
                : "Tell the importer the old server's OnlineTag.ServerId with --server-id N, or pass its server.json with --old-config. " +
                  "It decides the pilot id the matchmaker knows each card by (ServerId x 1,000,000 + card number). Use --server-id 0 only if the old server never had cross-server tags.");
        JsonNode? root;
        try { root = JsonNode.Parse(File.ReadAllText(o.OldConfigPath), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }); }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { throw new LegacyImportException("Could not read the old server.json: " + ex.GetType().Name + ". " + hint); }
        var tag = OnlineTagOf(root);
        int id = IntOf(Prop(tag, "ServerId")) ?? 0;
        if (id > 4000) throw new LegacyImportException($"The old server.json's OnlineTag.ServerId ({id}) is out of range (0..4000). " + hint);
        if (id > 0) return (id, "server.json OnlineTag.ServerId");
        var fileName = Prop(tag, "ServerIdFile") is JsonValue fv && fv.TryGetValue<string>(out var fn) && fn.Length > 0 ? fn : "tag_server_id.txt";
        var cfgDir = Path.GetDirectoryName(Path.GetFullPath(o.OldConfigPath))!;
        foreach (var dir in new[] { cfgDir, Path.GetDirectoryName(cfgDir) })
        {
            if (dir is null) continue;
            var f = Path.IsPathRooted(fileName) ? fileName : Path.Combine(dir, fileName);
            if (File.Exists(f) && int.TryParse(File.ReadAllText(f).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var fid) && fid is > 0 and <= 4000)
                return (fid, "tag_server_id.txt");
        }
        // [2026-11-20] Upstream Server-Infinite (EXVS2-IB-Server / EXVS2-POC) has no OnlineTag section at all: it never
        // had cross-server tags and sent each card's own number as its pilot id, which is ServerId 0 here.
        if (tag is null && Prop(root, "CardServerConfig") is JsonObject) return (0, "upstream server.json (no OnlineTag: pilot id = card number)");
        throw new LegacyImportException("The old server.json has no OnlineTag.ServerId and no tag_server_id.txt was found next to it. " + hint);
    }

    /// <summary>OnlineTag at the top level, else under CardServerConfig (the old Server-Infinite layout). Case-insensitive.</summary>
    internal static JsonNode? OnlineTagOf(JsonNode? root)
    {
        var top = Prop(root, "OnlineTag");
        var nested = Prop(Prop(root, "CardServerConfig"), "OnlineTag");
        // prefer the one that actually carries a ServerId
        if (IntOf(Prop(top, "ServerId")) is > 0) return top;
        if (IntOf(Prop(nested, "ServerId")) is > 0) return nested;
        return top ?? nested;
    }

    private static JsonNode? Prop(JsonNode? node, string name)
    {
        if (node is not JsonObject o) return null;
        if (o.TryGetPropertyValue(name, out var exact)) return exact;
        foreach (var kv in o) if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase)) return kv.Value;
        return null;
    }

    /// <summary>A JSON number, or a string holding one.</summary>
    private static int? IntOf(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l is >= int.MinValue and <= int.MaxValue ? (int)l : int.MaxValue;
        if (v.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var si)) return si;
        return null;
    }

    private sealed record Battle(long OldId, long PlayedAt, bool Win, OnlineMatchingMode? Mode, JsonObject Json);

    private sealed class CardData
    {
        public required Dictionary<string, object?> Card { get; init; }
        public Dictionary<string, List<Dictionary<string, object?>>> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);
        public JsonObject Preserved { get; } = new();
        public List<Battle> Battles { get; } = new();
        public List<Dictionary<string, object?>> T(string t) => Tables.GetValueOrDefault(t) ?? new();
        public Dictionary<string, object?>? One(string t) => T(t).FirstOrDefault();
        public IEnumerable<string> AllTables() => Tables.Keys;
        public List<Dictionary<string, object?>> ChildrenOf(string table, string col, object? id) =>
            T(table).Where(r => Equals(Norm(r.GetValueOrDefault(col)), Norm(id))).ToList();
        private static object? Norm(object? v) => v is long or int or short ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : v;
    }

    private static CardData Gather(LegacySource src, Dictionary<string, object?> card, HashSet<string> perCard,
        Dictionary<string, List<(string Child, string ChildCol, string Parent, string ParentCol)>> children, Report rep)
    {
        var d = new CardData { Card = card };
        d.Tables[LegacySource.CardTable] = new() { card };
        var queue = new Queue<string>(new[] { LegacySource.CardTable });
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { LegacySource.CardTable };
        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            foreach (var fk in children.GetValueOrDefault(parent) ?? new())
            {
                if (!done.Add(fk.Child)) continue;
                var rows = new List<Dictionary<string, object?>>();
                foreach (var pr in d.T(parent))
                    rows.AddRange(src.Rows(fk.Child, fk.ChildCol, pr.GetValueOrDefault(fk.ParentCol)));
                d.Tables[fk.Child] = rows;
                queue.Enqueue(fk.Child);
            }
        }
        foreach (var (t, rows) in d.Tables)
        {
            rep.RowsPerTable[t] = rep.RowsPerTable.GetValueOrDefault(t) + rows.Count;
            if (IsHistory(t) || rows.Count == 0) continue;
            var arr = new JsonArray();
            foreach (var r in rows)
            {
                var o = new JsonObject();
                foreach (var (k, v) in r) if (!SecretColumns.Contains(k)) o[k] = J(v);
                arr.Add(o);
            }
            d.Preserved[t] = arr;
        }

        foreach (var h in d.T(HistoryTable))
        {
            var hid = h.GetValueOrDefault("Id");
            JsonArray Side(string t)
            {
                var a = new JsonArray();
                foreach (var r in d.ChildrenOf(t, "BattleHistoryId", hid))
                {
                    var o = new JsonObject();
                    foreach (var (k, v) in r) if (!SecretColumns.Contains(k) && k is not ("Id" or "BattleHistoryId" or "CreateTime" or "UpdateTime")) o[k == "CardId" ? "PilotId" : k] = J(v);
                    a.Add(o);
                }
                return a;
            }
            var self = Side("exvs2ob_battle_self"); var ally = Side("exvs2ob_battle_ally"); var target = Side("exvs2ob_battle_target"); var log = Side("exvs2ob_battle_action_log");
            rep.BattleParticipants += self.Count + ally.Count + target.Count;
            rep.BattleActions += log.Count;
            var json = new JsonObject { ["format"] = "exvs2-legacy-battle", ["version"] = 1 };
            foreach (var (k, v) in h) if (k is not ("CardId" or "CreateTime" or "UpdateTime")) json[k == "Id" ? "SourceBattleId" : k] = J(v);
            json["self"] = self; json["allies"] = ally; json["targets"] = target; json["actions"] = log;
            d.Battles.Add(new Battle(L(h, "Id"), L(h, "PlayedAt"), L(h, "IsWin") != 0, ModeOf(S(h, "BattleMode")), json));
        }
        return d;
    }

    private static bool IsHistory(string t) => t.StartsWith("exvs2ob_battle_", StringComparison.OrdinalIgnoreCase)
        && (t.Equals(HistoryTable, StringComparison.OrdinalIgnoreCase) || t.EndsWith("_self", StringComparison.OrdinalIgnoreCase)
            || t.EndsWith("_ally", StringComparison.OrdinalIgnoreCase) || t.EndsWith("_target", StringComparison.OrdinalIgnoreCase)
            || t.EndsWith("_action_log", StringComparison.OrdinalIgnoreCase));

    /// <summary>Observed BattleMode labels to the game's matching mode, for the results list. Unknown labels stay null (kept in the payload).</summary>
    internal static OnlineMatchingMode? ModeOf(string label)
    {
        var l = label.ToLowerInvariant();
        if (l.StartsWith("classmatch", StringComparison.Ordinal)) return OnlineMatchingMode.OmmClass;
        if (l.StartsWith("free", StringComparison.Ordinal)) return OnlineMatchingMode.OmmFree;
        if (l.StartsWith("fes", StringComparison.Ordinal)) return OnlineMatchingMode.OmmFes;
        if (l.StartsWith("private", StringComparison.Ordinal)) return OnlineMatchingMode.OmmPrivate;
        return null;
    }

    private static CardRecord BuildRecord(CardKeys keys, uint pilot, int serverId, CardData d, string label, DateTimeOffset now, Report rep, long localId)
    {
        var card = d.Card;
        long lastPlayed = L(card, "LastPlayedAt");
        var rec = new CardRecord
        {
            Uid = keys.Uid, Key = keys.Key, PilotId = pilot, Origin = "legacy:" + label,
            CreatedAt = now, UpdatedAt = now,
            LastPlayedAt = lastPlayed > 0 ? DateTimeOffset.FromUnixTimeSeconds(lastPlayed) : null,
            Name = S(card, "UserName"),
        };

        // ---- PreLoadCard.load_player ----
        var p = new LoadPlayer { PilotId = pilot, PlayerLevelId = 1 };
        if (lastPlayed > 0) p.LastPlayedAt = (ulong)lastPlayed;
        if (d.One("exvs2ob_battle_win_loss_record") is { } wl)
        {
            p.TotalWin = U(wl, "TotalWin"); p.TotalLose = U(wl, "TotalLose");
            p.ShuffleWin = U(wl, "ShuffleWin"); p.ShuffleLose = U(wl, "ShuffleLose");
            p.TeamWin = U(wl, "TeamWin"); p.TeamLose = U(wl, "TeamLose");
            p.ClassSoloWin = U(wl, "ClassSoloWin"); p.ClassSoloLose = U(wl, "ClassSoloLose");
            p.ClassTeamWin = U(wl, "ClassTeamWin"); p.ClassTeamLose = U(wl, "ClassTeamLose");
            p.FesWin = U(wl, "FesWin"); p.FesLose = U(wl, "FesLose");
            p.FreeWin = U(wl, "FreeWin"); p.FreeLose = U(wl, "FreeLose");
        }
        var user = new PreUser { UserId = pilot, PlayerName = NewCardFactory.Sanitize(S(card, "UserName")), Gp = U(card, "Gp"), AuthFlag = true };
        if (d.One("exvs2ob_battle_player_level") is { } lv)
        {
            p.PlayerLevelId = Math.Max(1u, U(lv, "PlayerLevelId"));
            p.PlayerExp = U(lv, "PlayerExp");
            user.BadgeId = U(lv, "BadgeId");
            user.BadgeExp = (int)L(lv, "BadgeExp");
        }
        if (d.One("exvs2ob_battle_solo_class_record") is { } cs)
        { p.ClassIdSolo = U(cs, "ClassId"); p.RateSolo = (float)D(cs, "Rate"); p.GradeSolo = U(cs, "Grade"); p.TopPointRankNumSolo = U(cs, "TopPointRankEntryCount"); }
        if (d.One("exvs2ob_battle_team_class_record") is { } ct)
        { p.ClassIdTeam = U(ct, "ClassId"); p.RateTeam = (float)D(ct, "Rate"); p.GradeTeam = U(ct, "Grade"); p.TopPointRankNumTeam = U(ct, "TopPointRankEntryCount"); }

        // ---- PreLoadCard.user ----
        if (d.One("exvs2ob_player_profile") is { } pp)
        { user.OpenRecord = U(pp, "OpenRecord"); user.OpenPlayerLevel = B(pp, "OpenEchelon"); user.OpenSkillpoint = B(pp, "OpenSkillpoint"); }
        else { user.OpenRecord = 1; user.OpenPlayerLevel = true; user.OpenSkillpoint = true; }
        var gp = d.One("exvs2ob_gamepad_setting");
        if (gp is not null) user.GamePadStyle = U(gp, "GamePadStyle");
        var cg = new PreUser.Types.CustomizeGroup { BattleNavAdviseFlag = true, BattleNavNotifyFlag = true };
        if (d.One("exvs2ob_user_default_title") is { } title)
        {
            cg.DefaultTitleCustomize = new TitleCustomize { TitleTextId = U(title, "TitleTextId") };
            if (S(title, "CustomText") is { Length: > 0 } txt) cg.DefaultTitleCustomize.CustomText = txt;
        }
        if (d.One("exvs2ob_boost_setting") is { } boost) cg.GuestNavBoost = U(boost, "GuestNavBoost");
        if (d.One("exvs2ob_navi_setting") is { } ns) { cg.BattleNavAdviseFlag = B(ns, "BattleNavAdviseFlag"); cg.BattleNavNotifyFlag = B(ns, "BattleNavNotifyFlag"); }
        var qs = d.One("exvs2ob_quick_start_setting");
        if (qs is not null) cg.QuickStartFlag = B(qs, "QuickStartFlag");
        else if (WithCol(d, "EnableQuickStart") is { } eq) cg.QuickStartFlag = B(eq, "EnableQuickStart");   // older layout
        if (gp is not null) cg.CommandDispConfig = U(gp, "CommandDispConfig");
        user.CustomizeGroup = cg;
        foreach (var n in d.T("exvs2ob_navi"))
            user.GuestNavs.Add(new PreUser.Types.GuestNavGroup
            {
                GuestNavId = U(n, "GuestNavId"), GuestNavSettingFlag = B(n, "GuestNavSettingFlag"), GuestNavRemains = U(n, "GuestNavRemains"),
                BattleNavSettingFlag = B(n, "BattleNavSettingFlag"), GuestNavCostume = U(n, "GuestNavCostume"),
                GuestNavFamiliarity = U(n, "GuestNavFamiliarity"), NewCostumeFlag = B(n, "NewCostumeFlag"),
            });
        var usage = d.T("exvs2ob_ms_usage");
        foreach (var f in d.T("exvs2ob_favourite_ms"))
        {
            var ms = U(f, "MstMobileSuitId");
            // [2026-12-13] Newer card servers keep empty favorite slots as rows with suit 0, to keep 18 slots aligned.
            // They are not suits: skip them so no empty slot reaches the game or the card editor.
            if (ms == 0) continue;
            var fav = new PreUser.Types.FavoriteMSGroup
            {
                MstMobileSuitId = ms, BgmPlayMethod = U(f, "BgmPlayMethod"), BurstType = U(f, "BurstType"),
                MsUsedNum = usage.Where(u => U(u, "MstMobileSuitId") == ms).Select(u => U(u, "MsUsedNum")).FirstOrDefault(),
            };
            fav.BgmSettings.AddRange(Ids(S(f, "BgmSettings")));
            user.FavoriteMobileSuits.Add(fav);
        }
        foreach (var u in usage.Where(u => U(u, "SkinId") != 0))
            user.SkinChangeMobilesuits.Add(new PreUser.Types.SkinChangeMobilesuits { MstMobileSuitId = U(u, "MstMobileSuitId"), SkinId = U(u, "SkinId") });

        // ---- LoadCard ----
        var pilotData = new Pilot();
        foreach (var u in usage)
            pilotData.MsSkills.Add(new Pilot.Types.MSSkillGroup { MstMobileSuitId = U(u, "MstMobileSuitId"), MsUsedNum = U(u, "MsUsedNum"), CostumeId = U(u, "CostumeId"), TriadBuddyPoint = U(u, "TriadBuddyPoint") });
        if (d.One("exvs2ob_training_profile") is { } tr)
            pilotData.Training = new Pilot.Types.TrainingSettingGroup
            {
                MstMobileSuitId = U(tr, "MstMobileSuitId"), BurstType = U(tr, "BurstType"), CpuLevel = U(tr, "CpuLevel"), ExBurstGauge = U(tr, "ExBurstGauge"),
                DamageDisplay = B(tr, "DamageDisplay"), CpuAutoGuard = B(tr, "CpuAutoGuard"), CommandGuideDisplay = U(tr, "CommandGuideDisplay"),
                Armor = U(tr, "Armor"), CpuAutoHeal = B(tr, "CpuAutoHeal"), ExOverLimit = B(tr, "ExOverLimit"), FastReload = B(tr, "FastReload"),
            };
        foreach (var h in d.T("exvs2ob_route_battle_high_score"))
            pilotData.HighScoreInfo.Add(new Pilot.Types.HighScoreInfo
            {
                Difficulty = U(h, "Difficulty"), ClearTime1 = U(h, "ClearTime1"), ClearScore1 = U(h, "ClearScore1"), ClearTime2 = U(h, "ClearTime2"),
                ClearScore2 = U(h, "ClearScore2"), ClearTime3 = U(h, "ClearTime3"), ClearScore3 = U(h, "ClearScore3"),
                TotalClearTime = U(h, "TotalClearTime"), TotalClearScore = U(h, "TotalClearScore"),
            });

        var mu = new LcUser { MobileUserId = pilot, Customize = new LcUser.Types.CustomizeGroup() };
        if (d.One("exvs2ob_customize_profile") is { } cp)
        {
            mu.Customize.DefaultGaugeDesignId = U(cp, "DefaultGaugeDesignId");
            mu.Customize.DefaultBgmSettings.AddRange(Ids(S(cp, "DefaultBgmSettings")));
            mu.Customize.DefaultBgmPlayMethod = U(cp, "DefaultBgmPlayMethod");
            mu.Customize.BgmSafeMode = B(cp, "BgmSafeMode");
        }
        if (mu.Customize.DefaultGaugeDesignId == 0 && WithCol(d, "GaugeDesignId") is { } gd) mu.Customize.DefaultGaugeDesignId = U(gd, "GaugeDesignId");   // older layout
        if (gp is not null)
            mu.Gamepad = new LcUser.Types.GamepadGroup
            {
                XKey = U(gp, "XKey"), YKey = U(gp, "YKey"), AKey = U(gp, "AKey"), BKey = U(gp, "BKey"), LbKey = U(gp, "LbKey"), RbKey = U(gp, "RbKey"),
                LtKey = U(gp, "LtKey"), RtKey = U(gp, "RtKey"), LsbKey = U(gp, "LsbKey"), RsbKey = U(gp, "RsbKey"),
            };
        if (d.One("exvs2ob_general_setting") is { } gs) { mu.RadarType = B(gs, "FixPositionRadar"); mu.MarkerColorId = (int)L(gs, "MarkerColorId"); }
        if (d.One("exvs2ob_message_setting") is { } msg)
        {
            mu.MessagePosition = L(msg, "MessagePosition") == 1 ? CommandMessagePostion.CmpLeft : CommandMessagePostion.CmpCenter;
            mu.CommandMessageAutoFlag = B(msg, "CommandMessageAutoFlag");
        }
        // [2026-12-13] Newer card servers keep several command message sets per mode and record the active set of each mode
        // (SoloActiveSet / TeamActiveSet / InstantTeamActiveSet, rows carry SetIndex). Import the active set of each mode.
        // Older databases have one row per mode and no SetIndex, and keep the earlier behavior.
        var msgSets = d.One("exvs2ob_message_setting");
        long ActiveSet(long mode) => msgSets is null ? 0 : mode switch { 0 => L(msgSets, "SoloActiveSet"), 1 => L(msgSets, "TeamActiveSet"), 2 => L(msgSets, "InstantTeamActiveSet"), _ => 0 };
        var cmRows = d.T("exvs2ob_command_message_data");
        var cmHasSets = cmRows.Any(r => r.ContainsKey("SetIndex"));
        foreach (var cm in cmRows)
        {
            if (cmHasSets && L(cm, "SetIndex") != ActiveSet(L(cm, "Mode"))) continue;
            var data = new LcUser.Types.CommandMessageData
            {
                StartMessageId = U(cm, "StartMessageId"), StartMessageText = S(cm, "StartMessageText"), UpMessageId = U(cm, "UpMessageId"), UpMessageText = S(cm, "UpMessageText"),
                DownMessageId = U(cm, "DownMessageId"), DownMessageText = S(cm, "DownMessageText"), LeftMessageId = U(cm, "LeftMessageId"), LeftMessageText = S(cm, "LeftMessageText"),
                RightMessageId = U(cm, "RightMessageId"), RightMessageText = S(cm, "RightMessageText"), EndMessageId = U(cm, "EndMessageId"), EndMessageText = S(cm, "EndMessageText"),
            };
            switch (L(cm, "Mode"))
            {
                case 0: mu.SoloCommandMessages = data; break;
                case 1: mu.TeamCommandMessages = data; break;
                case 2: mu.InstantTeamCommandMessages = data; break;
            }
        }
        foreach (var st in d.T("exvs2ob_ms_sticker"))
        {
            var ps = new LcUser.Types.PlayerSticker
            {
                MstMobileSuitId = U(st, "MstMobileSuitId"), StickerBackgroundId = U(st, "StickerBackgroundId"), StickerEffectId = U(st, "StickerEffectId"),
                PilotImageDispFlag = B(st, "PilotImageDispFlag"), CutinImageUseFlag = B(st, "CutinImageUseFlag"), SubBackgroundId = U(st, "SubBackgroundId"),
            };
            var poses = Ids(S(st, "PoseIds")).ToList();
            if (poses.Count == 0 && U(st, "PoseId") is var single and > 0) poses.Add(single);
            ps.PoseId.AddRange(poses);
            ps.CostumeId.AddRange(Ids(S(st, "CostumeIds")));
            mu.PlayerSticker.Add(ps);
        }
        if (qs is not null)
            mu.QuickStartInfo = new LcUser.Types.QuickStartInfo
            {
                GameMode = U(qs, "GameMode"), RuleType = U(qs, "RuleType"), TeamType = U(qs, "TeamType"), MstMobileSuitId0 = U(qs, "MstMobileSuitId0"),
                BurstType0 = U(qs, "BurstType0"), MstMobileSuitId1 = U(qs, "MstMobileSuitId1"), BurstType1 = U(qs, "BurstType1"), StageId = U(qs, "StageId"),
            };
        if (d.One("exvs2ob_stage_save_data") is { } sd)
        {
            mu.SaveDataInfo = new LcUser.Types.SaveDataInfo
            {
                PatternId = U(sd, "PatternId"), Difficulty = U(sd, "Difficulty"), StageNum = U(sd, "StageNum"), BossId1 = U(sd, "BossId1"), BossId2 = U(sd, "BossId2"),
                MaxGauge = U(sd, "MaxGauge"), CurrentGauge = U(sd, "CurrentGauge"), MstMobileSuitId = U(sd, "MstMobileSuitId"), SaveDataUrl = "",
            };
            mu.SaveDataInfo.CustomChipIds.AddRange(Ids(S(sd, "CustomChipIds")));
        }
        foreach (var t in d.T("exvs2ob_tag_team_data"))
        {
            long remote = L(t, "RemotePartnerPilotId"), mate = L(t, "TeammateCardId");
            long partner = remote > 0 ? remote : mate > 0 ? (long)serverId * WireIdStride + mate : 0;
            var team = new TagTeamGroup { Id = U(t, "Id"), Name = S(t, "TeamName"), PartnerId = (uint)Math.Clamp(partner, 0, uint.MaxValue), TagStatus = 1, GroupTagPoint = U(t, "OnlineRankPoint") };
            if (S(t, "RemotePartnerName") is { Length: > 0 } pn) team.PartnerName = pn;
            mu.TagTeams.Add(team);
        }

        rec.Profile = ProtoRequired.Fill(p);
        rec.User = ProtoRequired.Fill(user);
        rec.LoadCard = ProtoRequired.Fill(new LoadCardData { PilotDataGroup = pilotData, MobileUserGroup = mu });
        return rec;
    }

    /// <summary>Columns read from whichever table has them (older layouts; see WithCol).</summary>
    private static readonly HashSet<string> AnyTableCols = new(StringComparer.OrdinalIgnoreCase) { "EnableQuickStart", "GaugeDesignId" };

    private static bool IsMapped(string table, string col) =>
        AnyTableCols.Contains(col) || Mapped.TryGetValue(table, out var cols) && (cols.Contains("*") || cols.Contains(col, StringComparer.OrdinalIgnoreCase));

    private static long? IdOf(SqliteConnection c, SqliteTransaction tx, string sql, object value)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$v", value);
        return cmd.ExecuteScalar() is { } v and not DBNull ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : null;
    }

    /// <summary>Name, uid hint, whether an import made it, and whether no cab saved it since that import.</summary>
    private static (string Name, string Hint, bool Imported, bool Untouched) ExistingInfo(SqliteConnection c, SqliteTransaction tx, long cardId)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT c.name, c.card_uid, l.imported_at, c.updated_at,
                   (SELECT COUNT(*) FROM results r WHERE r.card_id = c.card_id AND r.kind NOT IN ('legacy-battle', 'badge')), c.revision,
                   json_extract(l.extra, '$.importRevision')
            FROM cards c LEFT JOIN legacy_cards l ON l.card_id = c.card_id WHERE c.card_id = $c
            """;
        cmd.Parameters.AddWithValue("$c", cardId);
        using var r = cmd.ExecuteReader();
        r.Read();
        bool imported = !r.IsDBNull(2);
        bool untouched = imported && !r.IsDBNull(6) && r.GetInt64(5) == r.GetInt64(6)
            && r.GetInt64(3) <= r.GetInt64(2) && r.GetInt64(4) == 0;
        return (r.GetString(0), r.GetString(1)[..6], imported, untouched);
    }

    private static bool Exists(SqliteConnection c, SqliteTransaction tx, string sql, object value)
    {
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$v", value);
        return cmd.ExecuteScalar() is not null;
    }

    /// <summary>Lists stored as text: JSON arrays ("[1,2]") or separated numbers ("1,2" / "1 2"). Anything else is ignored.</summary>
    internal static IEnumerable<uint> Ids(string s)
    {
        foreach (var part in s.Split(new[] { ',', ' ', ';', '[', ']', '|', '\t', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            if (uint.TryParse(part.Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) yield return v;
    }

    private static long L(Dictionary<string, object?> r, string col) => r.GetValueOrDefault(col) switch
    {
        null => 0, long l => l, int i => i, double d => (long)d, string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) => v, bool b => b ? 1 : 0, _ => 0,
    };
    private static uint U(Dictionary<string, object?> r, string col) => (uint)Math.Clamp(L(r, col), 0, uint.MaxValue);
    private static bool B(Dictionary<string, object?> r, string col) => L(r, col) != 0;
    private static double D(Dictionary<string, object?> r, string col) => r.GetValueOrDefault(col) switch
    {
        null => 0, double d => d, long l => l, string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) => v, _ => 0,
    };
    private static string S(Dictionary<string, object?> r, string col) => r.GetValueOrDefault(col) switch
    {
        null => "", string s => s, var v => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
    };
    private static JsonNode? J(object? v) => v switch
    {
        null => null, long l => JsonValue.Create(l), double d => JsonValue.Create(d), string s => JsonValue.Create(s),
        byte[] b => JsonValue.Create(Convert.ToBase64String(b)), var x => JsonValue.Create(Convert.ToString(x, CultureInfo.InvariantCulture)),
    };
}
