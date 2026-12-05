namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// In-game TEST menu settings that map to a plain integer in 29/testmode_pcb.json with a known range.
/// Writes go through <see cref="GameFolderService"/> (preview, backup; if the cab is running, changes apply after it restarts). See also
/// docs/research/testmenu.md and the omitted list in <see cref="Omitted"/>.
/// </summary>
public static class TestMenuOptions
{
    public const string Toggle = "toggle", Int = "int";

    public sealed record Option(string Key, string Group, string Setting, int Min, int Max, string Kind, string? Help = null);

    public const string GameGroup = "Game options";
    public const string CoinGroup = "Coin options";
    public const string CloseGroup = "Close time setting";
    public const string PcbsGroup = "Game PCBs setting";
    public const string LiveGroup = "Livemonitor options";
    public const string DevGroup = "Development settings";

    /// <summary>TEST menu items that are not editable here, and why.</summary>
    public static readonly (string Item, string Reason)[] Omitted =
    {
        ("I/O TEST", "Interactive test screen; not a stored setting."),
        ("CARD R/W TEST", "Interactive test screen; not a stored setting."),
        ("DISPLAY TEST", "Interactive test screen; not a stored setting."),
        ("SOUND TEST playback", "Plays sounds; the only persisted SOUND TEST fields we could map with a known range are listed under Livemonitor sound (master volume). Cabinet type / position and attract sound have no confirmed range."),
        ("NETWORK STATUS", "Status display; not a stored setting."),
        ("SOFTWARE UPDATE", "Action / status; not a stored setting."),
        ("ACTIVATION", "Dongle / one-time key flow; not a stored setting."),
        ("BACKUP MEMORY INITIALIZE", "Destructive action, not a stored value."),
        ("BOOKKEEPING", "Counters live in 29/bookkeeping_pcb.json and bookkeeping_lm.json, not testmode_pcb.json. Initialize is destructive; we do not edit or reset them."),
        ("CLOCK SETTING (timeOffset)", "Stored as a type-3 array, not a plain integer. The existing svd1 writer only patches plain non-negative integers."),
        ("GAME OPTIONS: Attract sound (attractSound)", "Seen as 2 (PCB) and 3 (LM) in live files, but the maximum is not confirmed."),
        ("GAME OPTIONS: Sound cabinet type (soundCabinetType)", "Present under SOUND TEST as Cabinet type; valid range not confirmed (live files are 0)."),
        ("COIN OPTIONS: Start / Plus coin / Continue / Time rental cost", "Keys exist, but the valid credit range is not confirmed (live files are 1, 1, 1 and 5)."),
        ("CLOSE TIME SETTING: Schedule type and time zone", "Keys exist (scheduleType=1, timezone=16 in live files) but the enums are not confirmed. The UTC+%d label is not enough to map 16."),
        ("GAME PCBs SETTING: battleMode, cpuMode, trainingMode, timeRental, LAN time limit, event fields, network group, attract/BGM/costs", "Only useSettingFile (0-4), totalConnectionNum and per-group connectionNum (1-16) and per-group freePlay (0-1) are confirmed. battleMode 0 (online) stays on the existing 'change to online' checkbox; other mode numbers are not a complete enum."),
        ("LIVEMONITOR: auto/manual/movie/tournament sound", "Values are 2 in live files; the range is not confirmed."),
        ("LIVEMONITOR: livemonitorType, liveRelayLimitMode, tournament date/time and entry type", "Enums or signed times (entryHour/startHour can be -1). The writer cannot patch negative integers."),
        ("Development settings: ipMode, classMatchSearchId, liveInitialBufferSize, locateTestDebugValue", "Named debug fields whose ranges are not confirmed. locateTestEnable (0-1) is included."),
    };

    public static Option? Find(string key) => All.FirstOrDefault(o => o.Key == key);

    public static string Format(Option o, long v)
    {
        if (o.Kind == Toggle) return v == 0 ? "0 (off)" : "1 (on)";
        return v.ToString();
    }

    private static Option[] Build()
    {
        var list = new List<Option>
        {
            // GAME OPTIONS (PCB). Game PCB ID is TERMINAL No. (networkId, already edited as Terminal). Game pad is UseGamePad.
            T(".TestModeParam.coin.remoteSetup", CoinGroup, "Remote setup", "COIN OPTIONS → REMOTE SETUP. Off = this cab's own coin settings; on = the LM can push coin settings."),
            T(".TestModeParam.coin.freePlay", CoinGroup, "Free play", "COIN OPTIONS → FREE PLAY."),
        };

        var days = new[] { "index 0", "index 1", "index 2", "index 3", "index 4", "index 5", "index 6" };
        for (var d = 0; d < 7; d++)
        {
            list.Add(new(".TestModeParam.closeTimeSetting.hours.[" + d + "]", CloseGroup, "Close time hour (" + days[d] + ")", 0, 23, Int,
                "closeTimeSetting.hours[" + d + "], 0–23. The first day of this array is not confirmed (the game lists Monday–Sunday elsewhere)."));
            list.Add(new(".TestModeParam.closeTimeSetting.minutes.[" + d + "]", CloseGroup, "Close time minute (" + days[d] + ")", 0, 59, Int,
                "closeTimeSetting.minutes[" + d + "], 0–59."));
        }

        list.Add(new(UseSettingFileKey, PcbsGroup, "Use setting file", 0, 4, Int,
            "gameServerPcb.useSettingFile, 0–4. Selects which of the five GAME PCBs SETTING files is active. The connection and free-play fields below are file 0, the usual default."));
        list.Add(new(SettingFile0 + ".totalConnectionNum", PcbsGroup, "Total connections (file 0)", 1, 16, Int,
            "settingFile[0].totalConnectionNum, 1–16. One LM has 16 seats."));
        for (var g = 0; g < 3; g++)
        {
            list.Add(new(SettingFile0 + ".group.[" + g + "].connectionNum", PcbsGroup, "Group " + g + " connections (file 0)", 1, 16, Int,
                "settingFile[0].group[" + g + "].connectionNum, 1–16."));
            list.Add(T(SettingFile0 + ".group.[" + g + "].freePlay", PcbsGroup, "Group " + g + " free play (file 0)", "settingFile[0].group[" + g + "].freePlay."));
        }

        foreach (var (key, label) in LiveToggles)
            list.Add(T(key, LiveGroup, label, null));
        list.Add(new(".TestModeParam.livemonitor.soundSetting.masterVolume", LiveGroup, "Master volume", 0, 10, Int,
            "livemonitor.soundSetting.masterVolume, 0–10. Live PCB files use 10; LM files use 0. SOUND TEST shows VOLUME."));
        list.Add(new(".TestModeParam.livemonitor.tournamentSetting.entryMaxTeam", LiveGroup, "Tournament entry max teams", 1, 16, Int,
            "tournamentSetting.entryMaxTeam, 1–16 (same seat cap as one LM)."));

        list.Add(T(LocateTestEnableKey, DevGroup, "Location test enable", "debugParam.locateTestEnable."));
        for (var i = 0; i < 62; i++)
            list.Add(T(DevMenuSupport.DebugParamKey(i), DevGroup, DebugLabels[i], "debugParams[" + i + "], on/off in Development settings → Debug parameter editor."));

        return list.ToArray();
    }

    public const string UseSettingFileKey = ".TestModeParam.gameServerPcb.useSettingFile";
    public const string LocateTestEnableKey = ".TestModeParam.debugParam.locateTestEnable";
    public const string SettingFile0 = ".TestModeParam.gameServerPcb.settingFile.[0]";
    public const string FreePlayKey = ".TestModeParam.coin.freePlay";
    public const string RemoteSetupKey = ".TestModeParam.coin.remoteSetup";
    public const string MasterVolumeKey = ".TestModeParam.livemonitor.soundSetting.masterVolume";

    private static Option T(string key, string group, string setting, string? help) => new(key, group, setting, 0, 1, Toggle, help);

    private static readonly (string Key, string Setting)[] LiveToggles =
    {
        (".TestModeParam.livemonitor.menuSelect", "Menu select"),
        (".TestModeParam.livemonitor.onlineEventCup", "Online event cup"),
        (".TestModeParam.livemonitor.extreamMatch", "Extreme match"),
        (".TestModeParam.livemonitor.contentSetting.liveChangeEye", "Content: live change eye"),
        (".TestModeParam.livemonitor.contentSetting.liveBattle", "Content: live battle"),
        (".TestModeParam.livemonitor.contentSetting.replayBattle", "Content: replay battle"),
        (".TestModeParam.livemonitor.contentSetting.replayBattleStore", "Content: store replay battle"),
        (".TestModeParam.livemonitor.contentSetting.replayBattleWorld", "Content: world replay battle"),
        (".TestModeParam.livemonitor.contentSetting.gameDemoMovie", "Content: game demo movie"),
        (".TestModeParam.livemonitor.contentSetting.storeInfo", "Content: store info"),
        (".TestModeParam.livemonitor.contentSetting.officialInfo", "Content: official info"),
        (".TestModeParam.livemonitor.rankingSetting.storeOnlinePlayer", "Ranking: store online player"),
        (".TestModeParam.livemonitor.rankingSetting.storeGroup", "Ranking: store group"),
        (".TestModeParam.livemonitor.rankingSetting.store", "Ranking: store"),
        (".TestModeParam.livemonitor.rankingSetting.global", "Ranking: global"),
        (".TestModeParam.livemonitor.rankingSetting.globalClassmatchPlayer", "Ranking: global class match player"),
        (".TestModeParam.livemonitor.rankingSetting.globalClassmatchTag", "Ranking: global class match tag"),
        (".TestModeParam.livemonitor.rankingSetting.globalClassmatchSolo", "Ranking: global class match solo"),
        (".TestModeParam.livemonitor.rankingSetting.globalClassmatchTeam", "Ranking: global class match team"),
        (".TestModeParam.livemonitor.rankingSetting.globalGroup", "Ranking: global group"),
        (".TestModeParam.livemonitor.rankingSetting.machineUseRate", "Ranking: machine use rate"),
        (".TestModeParam.livemonitor.rankingSetting.machineUseRateCost", "Ranking: machine use rate (cost)"),
        (".TestModeParam.livemonitor.rankingSetting.routeBattlePoint", "Ranking: route battle points"),
        (".TestModeParam.livemonitor.rankingSetting.routeBattleTimeAttack", "Ranking: route battle time attack"),
        (".TestModeParam.livemonitor.tournamentSetting.live", "Tournament: live"),
        (".TestModeParam.livemonitor.tournamentSetting.reserve", "Tournament: reserve"),
        (".TestModeParam.livemonitor.tournamentSetting.takeSecondMatch", "Tournament: take second match"),
    };

    /// <summary>English labels from the IB debug-menu research (exe CAcSeqParamEditor, analysis/debug-menu.md).</summary>
    public static readonly string[] DebugLabels =
    {
        "#0 Work meter",
        "#1 Performance counters",
        "#2 Convenience mode",
        "#3 Fix input delay (use keyDelay)",
        "#4 Treat as special cabinet",
        "#5 Fastest HTTP rate",
        "#6 Connect during ALL.Net maintenance (JST 2-7)",
        "#7 Always offline (All.Net auth fails)",
        "#8 Disable storage writes",
        "#9 Virtual card-touch menu",
        "#10 Allow clock change while online",
        "#11 Generate billing data",
        "#12 Generate billing data (2)",
        "#13 Keep other-version replays",
        "#14 Group-play switch without sub-LM",
        "#15 Always show resident (network) task status",
        "#16 Replay tx/rx status",
        "#17 Relay tx/rx status",
        "#18 WAN matching log",
        "#19 Crash runtime handler",
        "#20 Replay / reserved-file option",
        "#21 Replay / reserved-file option (2)",
        "#22 Replay / reserved-file option (3)",
        "#23 Sync child clock to LM",
        "#24 Debug battle mode",
        "#25 Result-capture sequence every time",
        "#26 Result-capture upload status",
        "#27 No error when PCB 1/2 are absent",
        "#28 Force error on result-save request",
        "#29 Stop replay on bad value",
        "#30 Show LM address list",
        "#31 Rank-match bonus info",
        "#32 Shorten billing time limit (1 hour)",
        "#33 Shorten rental (5 min)",
        "#34 Shorten rental end command",
        "#35 Shorten training (20 s)",
        "#36 Tutorial skip command",
        "#37 Quick skin change",
        "#38 Random adjusted suits",
        "#39 Show thrown-game info",
        "#40 OVER class after 15:00",
        "#41 PCB info overlay",
        "#42 Stop out-effect",
        "#43 Out-effect status",
        "#44 Fake 1-min delay on result-save response",
        "#45 Unlimited return matches",
        "#46 Battle FPS log (Profile builds only)",
        "#47 Stuck / progress-blocked check",
        "#48 Practice-battle shortcut",
        "#49 Practice-battle shortcut (2)",
        "#50 Retry test on suit-select",
        "#51 Route Battle debug save",
        "#52 Route Battle easy win",
        "#53 Show titles on card-touch screen",
        "#54 Route Battle no time limit",
        "#55 Stop ALL timers",
        "#56 Hide UPDATE SERVER AUTH TOKEN error",
        "#57 Team info log",
        "#58 Route Battle bug codes",
        "#59 Route Battle no chips",
        "#60 Route Battle shop reroll",
        "#61 Check sub-tasks after the match is decided",
    };

    public static readonly Option[] All = Build();
}
