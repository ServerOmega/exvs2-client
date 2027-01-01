namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>
/// [2026-12-03] Player-facing hook options for Setup's hook step and Settings › Hook. Internal debug and test knobs
/// (traces, dumps, name probes) stay out of this list and are not shown in the player UI.
/// </summary>
public static class HookPlayerOptions
{
    public const string LockedNote = "Required for online play. The same for every player, so it can't be turned off here.";

    public sealed record Group(string Id, string Title, string Note);
    public sealed record Option(
        string Key, string Group, string Label, string Note, string Kind, string Default,
        IReadOnlyList<string>? Options = null, IReadOnlyList<string>? OptionLabels = null,
        bool Locked = false, string? LockedNote = null, string? Parent = null);

    public static readonly Group[] Groups =
    {
        // [2026-12-13] The Online group (improved delay netcode, always on) is gone from the screen: forced-on keys are not shown.
        new("controls", "Controls", "How the game reads your keyboard, stick and pad. All on by default."),
        new("fixes", "Fixes", "Quality-of-life fixes the hook can apply. Defaults are safe for new players."),
        new("play", "Play", "Optional changes to how a session plays. Most start off; the free play options and unlimited return matches start on."),
        new("visual", "Visual", "Frame timing for a slow GPU."),
        new("overlay", "Overlays", "Drawn by the hook inside the game picture. The ping overlay is on by default."),
        new("advanced", "Advanced", "Less common options. Leave these unless you need them."),
    };

    /// <summary>Every option, including the hidden scaler ones (see <see cref="HookDllSettings.ShowScalerSettings"/>).</summary>
    static readonly Option[] AllWithHidden =
    {
        // [2026-12-13] Controls (hook 1.3.12 lli1 and fok1): all on by default, plain switches for new players.
        new("FocusOnlyKeyboard", "controls", "Keyboard only when the game is in front",
            "Ignore keyboard keys while the game window isn't focused, so typing in another window doesn't move your character. On by default.", "onoff", "1"),
        new("TapLatch", "controls", "Keep very short button taps",
            "A pad button tap shorter than one frame still counts instead of being missed. On by default.", "onoff", "1"),
        new("RawInputPump", "controls", "Fresher DirectInput sticks",
            "Arcade sticks and DirectInput pads are read right as each frame starts, as fresh as Xbox pads. On by default.", "onoff", "1"),
        new("JvsFreshInput", "controls", "Fresher stick and keyboard reads",
            "The stick and keyboard are read right when the game needs them, not a frame early. Turns itself off if it is ever slow. On by default.", "onoff", "1"),

        new("PairKeepSearching", "fixes", "Partner queue: keep searching",
            "When a pair's search ends without a battle, the leader keeps searching instead of the PARTNER prompt.", "onoff", "1"),
        new("PairKeepContinuePair", "fixes", "Keep a continuing pair together",
            "When winners carry on as a pair, keep them together for the next search. Off by default.", "onoff", "0"),
        new("PairTransportLease", "fixes", "Keep the pair connected after practice",
            "Keeps a paired team's connection while they search again after practice. On by default.", "onoff", "1"),
        // [2026-12-17] PairKeepAfterPracticeError: on by default, and players can turn it off here (no longer forced back to 1 on each start).
        new("PairKeepAfterPracticeError", "fixes", "Keep the pair together after a practice error",
            "After a partner-lost error in the practice wait, if the battle still starts, both cabs go back in as a pair, not each with a CPU partner. On by default.", "onoff", "1"),
        new("TeamUpPracticeHold", "fixes", "Team Up: hold practice",
            "If Team Up practice gets stuck loading, hold the partner-lost countdown so the pair keeps searching (gives up after 120 s). Off by default; set it on every cab.", "onoff", "0"),
        new("TeamUpLanRedirect", "fixes", "Team Up: same-router fix",
            "For two cabs behind the same router: packets sent to this cab's public address go to the partner's LAN address instead. On by default; set it on both cabs of the pair.", "onoff", "1"),
        new("ClearRentalOnTestReset", "fixes", "Clear rental after a test-menu reset",
            "After a test-menu reset, skip the resume interrupted time rental screen and go to the normal card login. On by default.", "onoff", "1"),
        new("ResultCapture", "fixes", "Save the result screen",
            "Saves the post-match result screen for Current room and match history.", "onoff", "1"),
        new("ResultCaptureFix", "fixes", "Clean result-screen capture",
            "Applies the capture fix so the result screen is saved cleanly.", "onoff", "1"),
        new("CleanQuit", "fixes", "Clean quit (F4 Kill)",
            "How F4 Kill exits the game.", "choice", "0",
            Options: new[] { "0", "1", "2" },
            OptionLabels: new[] { "Exit at once", "Flush logs first", "Wait for a frame, then exit" }),
        new("NoFullscreenFlash", "fixes", "No fullscreen flash at launch",
            "In a window at a resolution other than 1080p, the game briefly goes fullscreen at launch and back, which blanks the screen. This skips that. On by default.", "choice", "1",
            Options: new[] { "0", "1", "2" },
            OptionLabels: new[] { "Off", "On", "On, without resize events" }),

        // [2026-12-13] After-match rescues (hook pr1 and srr) and the out-of-sync warning (hook dsg1). Choices are in ms; a value set by hand still shows.
        new("PostResultsRescueMs", "fixes", "Fix a black screen after a match",
            "If the screen stays black after a battle, the hook clears it after this long so the game can go on. 8 seconds by default.", "choice", "8000",
            Options: new[] { "0", "5000", "8000", "15000" },
            OptionLabels: new[] { "Off", "5 seconds", "8 seconds", "15 seconds" }),
        new("StuckResultsRescueMs", "fixes", "Leave a stuck results screen",
            "If the results screen is stuck because the other players left, leave it after this long. 4 seconds by default.", "choice", "4000",
            Options: new[] { "0", "3000", "4000", "6000", "10000" },
            OptionLabels: new[] { "Off", "3 seconds", "4 seconds", "6 seconds", "10 seconds" }),
        new("DesyncGuard", "fixes", "Out-of-sync warning",
            "In online matches, checks that every cab sees the same match and warns you on screen and in the Client if they drift apart. On by default.", "onoff", "1"),

        new("TimeRentalInfinite", "play", "Infinite time rental",
            "Time Rental never runs out (the timer stays at 30:00).", "onoff", "0"),
        new("NoMenuTimers", "play", "No menu timers",
            "Menu and select countdowns stop at 0 and wait for a button. Every cab in a match should use the same setting.", "onoff", "0"),
        new("FreePlayNoEnd", "play", "Free play never ends",
            "A win or loss never ends free play, so you don't get the game over screen.", "onoff", "1"),
        new("FreePlayNoLimit", "play", "Free play: no credit limit",
            "Free play is not ended by a credit or play-count limit.", "onoff", "1"),
        // [2026-12-17] UnlimitedReturnMatch (hook patch, on by default). Players can turn it off here.
        new("UnlimitedReturnMatch", "play", "Unlimited return matches",
            "Keep offering RETURN MATCH after a match, with no limit of two in a row. Custom rooms still need Rematch on, and every player needs a card. On by default.", "onoff", "1"),

        new("WindowScaleWidth", "visual", "Window width (pixels)",
            "Width of the game window while the game itself stays at 1080p. 0 = off (the window follows the game's resolution).", "int", "0"),
        new("WindowScaleHeight", "visual", "Window height (pixels)",
            "Height of the game window while the game itself stays at 1080p. 0 = off.", "int", "0"),
        new("RenderScale", "visual", "3D render scale (%)",
            "3D scene resolution as a percent of 1080p, 50–100. 100 = full quality (off). The HUD stays at 1080p.", "int", "100"),
        new("FrameTiming", "visual", "Smoother frame timing",
            "Evens out a slow GPU by skipping some presents when the cab falls behind; game logic stays at 60. Online it only skips when that is safe, and otherwise just logs. Uses exvs2-frametiming.ini. On by default.", "onoff", "1"),

        new("PingOverlay", "overlay", "In-game ping overlay",
            "Draws ping (and, by profile, FPS or every netcode number) inside the game picture during online battles, bottom left next to FREE PLAY. Press F10 in game to change or hide it. On by default.", "onoff", "1"),
        new("PingOverlayProfile", "overlay", "Start profile",
            "What the overlay shows first.", "choice", "simple", Parent: "PingOverlay",
            Options: new[] { "simple", "fps", "all" },
            OptionLabels: new[] { "Simple (ping only)", "Ping + FPS", "All data" }),
        new("PingOverlayKey", "overlay", "Hotkey",
            "Key that changes the overlay (no Ctrl/Shift/Alt; only while this cab's window is in front).", "choice", "F10", Parent: "PingOverlay",
            Options: HookDllSettings.Choices["PingOverlayKey"]),
        new("PingOverlayKeyMode", "overlay", "Hotkey mode",
            "Cycle walks Simple, Ping+FPS, All, then hidden. Toggle only hides or shows the start profile.", "choice", "cycle", Parent: "PingOverlay",
            Options: new[] { "cycle", "toggle" },
            OptionLabels: new[] { "Cycle profiles", "Show / hide" }),
        new("PingOverlayShow", "overlay", "Visible when the cab starts",
            "On: show the start profile as soon as the cab starts. Off: keep it hidden until the hotkey.", "onoff", "1", Parent: "PingOverlay"),
        new("PingOverlayWhen", "overlay", "When to show",
            "In battle only, or also in menus and while searching.", "choice", "battle", Parent: "PingOverlay",
            Options: new[] { "battle", "always" },
            OptionLabels: new[] { "In battle only", "Always" }),
        new("PingOverlayPos", "overlay", "Corner",
            "Where the overlay sits on the game picture. Bottom left sits next to FREE PLAY.", "choice", "bottomleft", Parent: "PingOverlay",
            Options: new[] { "bottomleft", "tl", "tr", "bl", "br", "bc" },
            OptionLabels: new[] { "Bottom left (next to FREE PLAY)", "Top left", "Top right", "Bottom left", "Bottom right", "Bottom center" }),
        new("PingOverlayScale", "overlay", "Size (%)",
            "Text size in percent of the automatic size, 50–300.", "int", "70", Parent: "PingOverlay"),
        new("PingOverlayOpacity", "overlay", "Background (%)",
            "Opacity of the dark panel behind the text, 0–100 (0 = text only). 50 and up is a solid panel.", "int", "0", Parent: "PingOverlay"),

        new("Log", "advanced", "Write xinput-hook.log",
            "Writes xinput-hook.log in the cab folder when the cab starts.", "onoff", "1"),
        new("LmDiscoveryAltPort", "advanced", "Single IP: LM discovery port (Linux)",
            "Linux (Wine/Proton) only: the cab also sends its LM discovery to this port so the stand-in LM can share this PC's address. 0 = off. The Client sets 49001 for a one-cab setup on Linux.", "int", "0"),
        new("LmSingleCab", "advanced", "Official LM: work with one cab",
            "Official LM only: the LM menu and replays keep working with just one cab running. On by default.", "onoff", "1"),
        new("ClientCard", "advanced", "Card from the Client",
            "When the Client starts this cab, the Client gives the game its card, so the card.ini in the game folder is not needed. Started any other way, the card reader works as usual. On by default.", "onoff", "1"),
        new("ResultCaptureSource", "advanced", "Result capture size (WxH)",
            "Optional source size such as 1920x1080. Leave blank for the default.", "text", ""),
        new("PingOverlayGoodMs", "advanced", "Ping overlay: green up to (ms)",
            "Ping at or below this is green.", "int", "60"),
        new("PingOverlayWarnMs", "advanced", "Ping overlay: yellow up to (ms)",
            "Ping at or below this is yellow; above it is red.", "int", "130"),
        new("DelayBattleOnly", "advanced", "Delay changes in battle only",
            "Input-delay changes apply during battle, not in menus. Part of the shared netcode profile.", "onoff", "1", Locked: true, LockedNote: LockedNote),
        new("LivePing", "advanced", "Live ping",
            "Measures live ping to peers during a match (for the log, overlay and Current room). Part of the shared netcode profile.", "onoff", "1", Locked: true, LockedNote: LockedNote),

        // [2026-12-08] Input delay options (online tested with all three on). MinInputDelay and EarlyInputSend are part of the
        // shared netcode profile, so the UI shows them read-only until an operator unlocks netcode settings.
        new("MinInputDelay", "advanced", "Minimum input delay (frames)",
            "The lowest input delay an online match can use: 2, 3 or 4 frames. 4 is the arcade setting; a lower number feels more responsive on a good connection. Part of the shared netcode profile.",
            "choice", "2", Options: new[] { "2", "3", "4" }, OptionLabels: new[] { "2 frames", "3 frames", "4 frames (arcade)" }),
        new("EarlyInputSend", "advanced", "Send inputs a little earlier",
            "Sends each input in the same frame instead of the next, which saves 1 frame of network lag. Part of the shared netcode profile.", "onoff", "1"),
        new("EarlySendDelayCredit", "advanced", "Early send: allow 1 frame less delay",
            "While Send inputs a little earlier is on and working in a match, the input delay can drop 1 frame lower than it otherwise would. It goes back up at once if early send stops working. On by default.",
            "onoff", "1", Parent: "EarlyInputSend"),

        // [2026-12-13] Netcode and frame timing tuning (collapsed Advanced). SubFrameTimeSync is in the shared netcode profile, so it shows read-only while netcode is locked.
        new("LateFrameStart", "advanced", "Late frame start",
            "Starts each frame a little later so your input is read closer to when the frame is shown. On by default.", "choice", "1",
            Options: new[] { "0", "1", "2" },
            OptionLabels: new[] { "Off", "On", "On, lined up with the display (offline)" }),
        new("LowLatencyPresent", "advanced", "Low latency present",
            "With vsync off, the game queues only 1 frame, so the picture is less behind your inputs. On by default.", "onoff", "1"),
        new("ShortWaitRescueMs", "advanced", "Short wait rescue",
            "Waits a few ms for a slightly late input from another player before a frame freezes. Auto follows the match ping.", "choice", "auto",
            Options: new[] { "auto", "0", "3", "5", "8", "10" },
            OptionLabels: new[] { "Auto (by ping)", "Off", "3 ms", "5 ms", "8 ms", "10 ms" }),
        new("MicroDupSendMs", "advanced", "Micro duplicate sends",
            "Sends each input twice so one lost packet is less likely to freeze the match. Uses a little more upload. On by default.", "onoff", "1"),
        new("SharedInputDelay", "advanced", "Shared input delay",
            "On, every cab in the match plays at the highest input delay any of them picked. Off, this cab keeps its own delay. Needs smart delay, already on.", "onoff", "0"),
        new("SmartDelayLossMargin", "advanced", "Extra delay while packets are lost",
            "For 5 s after a lost packet, low-ping matches add up to this many frames of input delay. 1 frame by default.", "choice", "1",
            Options: new[] { "0", "1", "2" },
            OptionLabels: new[] { "Off", "1 frame", "2 frames" }),
        new("UltraLowDelayRttMs", "advanced", "1-frame delay: max ping (ms)",
            "At or under this ping, a match can drop to 1 frame of input delay. 0 = off; 26 by default.", "int", "26"),
        new("SmartDelayLowerRttFloor", "advanced", "Mid ping: keep delay above the ping",
            "In mid-ping matches, input delay never drops below what the ping needs, which avoids stutter. On by default.", "onoff", "1"),
        new("SubFrameTimeSync", "advanced", "Sub-frame time sync",
            "Cabs in an online match gently line up their frame timing so inputs arrive with room to spare. On by default.", "onoff", "1"),
        // [2026-12-13] Diagnostics: logging only, no timing change.
        new("PeerStallReport", "advanced", "Lag report in the log",
            "After each battle, logs which player each lag pause waited on. Logging only; changes no timing. On by default.", "onoff", "1"),
        new("LatencyProbe", "advanced", "Input timing log",
            "Logs how long your inputs take to reach the screen, for troubleshooting. Changes no timing. Off by default.", "onoff", "0"),
    };

    /// <summary>The options the player UI lists. The scaler (window size, 3D render scale) is left out until it is finished.</summary>
    public static readonly Option[] All = AllWithHidden.Where(o => !HookDllSettings.IsHiddenScalerKey(o.Key)).ToArray();

    /// <summary>Prefixes and exact keys kept out of the player UI (debug, test, dumps).</summary>
    public static readonly string[] ExcludedPrefixes =
    {
        "NameWatch", "PingProfile",
    };

    public static readonly string[] ExcludedKeys =
    {
        "Trace", "PadLog", "RenderLog", "NameProbe", "NameWatchNames", "CardTrace", "NameRestore",
        "ExceptionDumpFull", "PracticeNetTrace", "SelfSerial", "Enabled",
        // [2026-12-06] loading timings log (diagnostic; set in the cab ini by hand)
        "LoadHitchLog",
        // [2026-12-08] input timing log (diagnostic) and the held timing keys; set in the cab ini by hand
        "LatencyProbeSummarySec", "LateFrameStartMarginMs",   // [2026-12-13] LatencyProbe and LateFrameStart are on the Hook options screen (Advanced)
        // [2026-12-12] low latency fine-tuning; set in the cab ini by hand. [2026-12-13] ShortWaitRescueMs, UltraLowDelayRttMs, SmartDelayLossMargin,
        // MicroDupSendMs, LowLatencyPresent and StuckResultsRescueMs are on the Hook options screen now
        "LateFrameStartMarginMinMs", "MicroDupOnLossMs",
        // [2026-12-07] on for every cab; set in the cab ini by hand (not a player switch)
        "NoNightMixMatch",
        // [0.1.0-pre.7] exact reciprocal math: part of the locked netcode profile, on for every cab (not a player switch)
        "ExactMath",
        // [0.1.0-pre.4] set by the "Tap my card automatically" toggle on Home and Cards in cabs (one place to change it)
        "ClientCardAutoTap",
        // [2026-12-08] per cab, in that cab's Graphics tab (not in Hook settings, which writes every cab)
        "VsyncOff",
        // [0.1.0-pre.9] testers turn it on in the cab ini by hand (not a player switch)
        "DesyncFinder",
        // [2026-12-13] hook dsg1: DesyncGuard is on the Hook options screen (Fixes); EndMatch stays off until tested and Test is test only (not shown)
        "DesyncGuardEndMatch", "DesyncGuardTest",
        // [2026-12-14] hook 1.3.13 (rdg1): set by hand in the cab ini (not a player switch). [2026-12-17] PairKeepAfterPracticeError is on the Hook options screen (Fixes).
        "RoomDiag",
        // [2026-12-13] improved delay netcode: always on for every player (hook ncl1), so it is not shown
        "DynamicInputDelay",
        "RelayTestBlockDirect",   // test only: drops direct packets to the listed seats
        "HolePunch",              // [2026-12-09] set by hand in the cab ini (not a player switch); [2026-12-10] on by default
        "Ipv6Direct",             // [2026-12-10] set by hand in the cab ini (no player switch); on by default
        "FramePacerAlways",       // [2026-12-09] from fix/fps-cap-hint: on by default on every cab, not a player switch
        "FastRoomFail", "MapGuard", "RelayTestSilenceSeat",   // [2026-12-09] being tested; set by hand in the cab ini. SharedInputDelay is on the Hook options screen now
        "RelayFallback",          // [2026-12-16] always on in the hook (it ignores 0); the Client writes 1 on every cab start, so no switch
        // [2026-12-08] hidden from Hook settings (user decision); the key, its default and how the ini is written are unchanged
        "SharedIpReuseAddr",
        "PingStartDelay", "StartDelayFromPing", "LivePingOrdinal",
        "MaxInputDelay", "StallTrigger", "FramePacer", "TimeSync", "TimeSyncTarget", "TimeSyncMaxUs",
        "SmartDelay", "SmartDelayMargin", "SmartDelayJitter", "SmartDelayConfirmMs", "SmartDelaySpacingMs", "SmartDelayLower", "SmartDelayLowerMs",
        "AgreedStartDelay", "AgreedStartDelayMargin", "AgreedStartDelayPct",
        "InputRedundancy", "InputRedundancyFill", "FillOverdueMs", "JitterAwareDelay", "JitterDelayPct", "JitterHoldMs", "JitterLowerStepMs", "JitterRaiseBurst",
        "PingProfiles", "PingProfileSuggest", "PingProfileLowMaxMs", "PingProfileMidMaxMs", "PingProfilePct",
    };

    public static bool IsPlayerFacing(string key) => All.Any(o => o.Key == key);

    public static bool IsExcluded(string key) =>
        ExcludedKeys.Contains(key, StringComparer.Ordinal) || HookDllSettings.IsHiddenScalerKey(key)
        || ExcludedPrefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal));

    /// <summary>Every Known or Extra hook key that is neither shown in the player UI nor listed as excluded.</summary>
    public static IEnumerable<string> UnclassifiedKeys()
    {
        var shown = All.Select(o => o.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var k in HookDllSettings.Known.Select(x => x.Key).Concat(HookDllSettings.Extra.Select(x => x.Key)).Append("Enabled"))
            if (!shown.Contains(k) && !IsExcluded(k)) yield return k;
    }

    public static string EffectiveDefault(string key, string builtIn) =>
        HookDllSettings.IsMicroDupSendKey(key) ? "1" : HookDllSettings.RecommendedDefault(key, builtIn);
}
