using System.Globalization;
using System.Text;

namespace Exvs2.CardServer.Local.GameFiles;

/// <summary>One in-memory patch the hook DLL (XINPUT9_1_0.dll) can apply, and whether xinput-hook.ini has it on.</summary>
public sealed record HookPatchState(string Key, string Label, string Note, bool On);

/// <summary>A folder's hook DLL options: xinput-hook.ini [hook] (every patch is on unless its key says 0).</summary>
/// <summary>Kind is "onoff", "int", "text" or "choice"; <paramref name="Options"/> lists the allowed values of a "choice" key.</summary>
public sealed record HookSettingState(string Key, string Label, string Note, string Value, string Kind, string Default, IReadOnlyList<string>? Options = null);
public sealed record HookDllOptions(bool DllPresent, bool IniPresent, bool Enabled, IReadOnlyList<HookPatchState> Patches, IReadOnlyList<HookSettingState> Settings, bool CanInstall, string? ShippedVersion);

/// <summary>
/// [2026-11-20] The hook DLL's switches per game folder, for the Exe patches page. The DLL reads
/// <c>xinput-hook.ini</c> next to the exe once at start. The three in-memory patches
/// (<c>PairKeepSearching, FreePlayNoEnd, DynamicInputDelay</c>) and <c>Enabled</c>/<c>Log</c> default on if missing.
/// Newer netcode switches and the ping overlay default off. This only writes that ini (backed up first)
/// and, on request, copies the DLL that ships with this Client into a folder; never while that cab runs. The DLL itself
/// verifies the exact original bytes of every site before it writes anything in memory, and logs to xinput-hook.log.
/// </summary>
public sealed class HookDllSettings
{
    /// <summary>Single sidecar backup (<c>xinput-hook.ini.bak</c>). Older builds used a new <c>.bak-web-</c> name on every write.</summary>
    public const string IniName = "xinput-hook.ini", Section = "hook", BackupTag = ".bak", FrametimingIniName = "exvs2-frametiming.ini";
    /// <summary>The folder next to the Client's exe that holds the shipped hook DLL (and its default ini).</summary>
    public const string ShippedDirName = "hook";

    /// <summary>
    /// Shipped hook folder next to the Client. Single-file / AppImage / /opt installs look next to
    /// <see cref="Environment.ProcessPath"/> as well as <see cref="AppContext.BaseDirectory"/> (the extract dir).
    /// </summary>
    public static string DefaultShippedDir
    {
        get
        {
            foreach (var root in new[] { Path.GetDirectoryName(Environment.ProcessPath), AppContext.BaseDirectory })
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                var dir = Path.Combine(root, ShippedDirName);
                if (File.Exists(Path.Combine(dir, ExeFingerprints.HookDllName))) return dir;
            }
            var fallback = Path.GetDirectoryName(Environment.ProcessPath);
            return Path.Combine(string.IsNullOrWhiteSpace(fallback) ? AppContext.BaseDirectory : fallback, ShippedDirName);
        }
    }

    public static readonly (string Key, string Label, string Note)[] Known =
    {
        ("PairKeepSearching", "Partner queue: keep searching", "When a pair's search ends without a battle, the leader keeps searching instead of the PARTNER prompt."),
        ("FreePlayNoEnd", "Free play never ends", "A win or loss never ends free play."),
        ("DynamicInputDelay", "Improved delay netcode", "Input delay can rise from 4 up to 8 frames when the connection stalls, so a match keeps going smoothly. Part of the shared netcode profile: every cab uses the same rules."),
    };

    /// <summary>
    /// Every other ini key the hook DLL reads, with its built-in default and a one-line note. Kind is "onoff", "int" or "text".
    /// These are switches, not the three in-memory patches in <see cref="Known"/>. New netcode and ping overlay keys default off.
    /// </summary>
    public static readonly (string Key, string Label, string Note, string Default, string Kind)[] Extra =
    {
        ("Log", "Write xinput-hook.log", "Writes xinput-hook.log in the cab folder when the cab starts.", "1", "onoff"),
        ("Trace", "Trace log", "A more detailed hook log. Off by default.", "0", "onoff"),
        ("PairKeepContinuePair", "Keep a continuing pair together", "When winners carry on as a pair, keep them together for the next search. Off by default.", "0", "onoff"),
        // [2026-12-15] Hook 1.3.14 ini switch (release/hook-140). The key name must match the hook. On by default; a missing key means on. Not a netcode key, so a player's off stays off.
        ("PairTransportLease", "Keep the pair connected after practice", "Keeps a paired team's connection while they search again after practice. 1 = on (default); a missing key means on; 0 = off.", "1", "onoff"),
        ("DelayBattleOnly", "Delay changes in battle only", "Input-delay changes apply during battle, not in menus.", "1", "onoff"),
        ("FreePlayNoLimit", "Free play: no credit limit", "Free play is not ended by a credit or play-count limit.", "1", "onoff"),
        ("NameProbe", "Name probe", "Optional debug name probe. Leave blank unless you were asked to set it.", "", "text"),
        // Hook 1.3.0-dev6 NameWatch: read-only debug watch for the blank-names bug (needs Trace=1; older hooks ignore these keys).
        ("NameWatch", "Name watch (debug)", "Debug only, needs Trace=1: logs where every copy of the listed pilot names is written or cleared, read only. Off by default.", "0", "onoff"),
        ("NameWatchNames", "Name watch: names", "Comma-separated pilot names for NameWatch, such as every cab's card name. Blank uses NameProbe.", "", "text"),
        // Hook 1.3.0-dev7 CardTrace: read-only trace of the card reader reset / re-read on continue (needs Trace=1; older hooks ignore it).
        ("CardTrace", "Card trace (debug)", "Debug only, needs Trace=1: logs when the game drops and re-asks for the card after a match, read only. Off by default.", "0", "onoff"),
        // Hook 1.3.0-dev8 NameRestore: puts the cab's own name back after the result save clears it (needs Trace=1, CardTrace=1 and NameProbe; older hooks ignore it).
        ("NameRestore", "Name restore (test)", "Test only, needs Trace=1, Card trace and NameProbe set to this cab's card name: writes the player's name back after a match clears it, outside battle and only for the same card. Off by default.", "0", "onoff"),
        ("SelfSerial", "This cab's serial", "Leave blank to use the serial in config.ini (recommended).", "", "text"),
        ("StartDelayFromPing", "Start delay from ping", "Picks a starting input delay from the measured ping.", "1", "onoff"),
        ("LivePing", "Live ping", "Measures live ping to peers during a match (for the log, overlay and Current room).", "1", "onoff"),
        ("PingStartDelay", "Ping start delay", "An older start-delay helper. Off by default; AgreedStartDelay replaces it.", "0", "onoff"),
        ("LivePingOrdinal", "Live ping by roster order", "Identify peers by roster order instead of the serial in config.ini. Off by default.", "0", "onoff"),
        ("ResultCapture", "Capture the result screen", "Saves the post-match result screen for Current room and history.", "1", "onoff"),
        ("ResultCaptureFix", "Fix result-screen capture", "Applies the capture fix so the result screen is saved cleanly.", "1", "onoff"),
        ("ResultCaptureSource", "Result capture size (WxH)", "Optional source size such as 1920x1080. Leave blank for the default.", "", "text"),
        ("MaxInputDelay", "Maximum input delay (frames)", "Cap for SmartDelay and related delay features. Built-in default is 9.", "9", "int"),
        ("StallTrigger", "Stall trigger (frames)", "How many stall frames before DynamicInputDelay may raise the delay. Built-in default is 8.", "8", "int"),
        ("FramePacer", "Frame pacer", "An experimental frame pacer. Off by default; every cab in a match should use the same setting.", "0", "onoff"),
        // [2026-12-09] Hook fpc1 (older hooks ignore this key). On by default, as the user chose 2026-12-09.
        ("FramePacerAlways", "Always hold 60 fps", "1 = always hold the game at 60 fps, even when config.ini has no FramerateLimit (or is exclusive full screen), so the game never runs fast on a high-refresh monitor. 0 = off. Needs FramePacer=1. On by default.", "1", "onoff"),
        ("TimeSync", "Time sync", "An experimental time-sync switch. Off by default; every cab in a match should use the same setting.", "0", "onoff"),
        ("TimeSyncTarget", "Time sync target", "Time-sync target. Used only when TimeSync is on. Built-in default is 1.", "1", "int"),
        ("TimeSyncMaxUs", "Time sync max (µs)", "Maximum time-sync adjustment in microseconds. Used only when TimeSync is on. Built-in default is 1000.", "1000", "int"),
        // [2026-12-12] Hooks with sub-frame time sync (older hooks ignore this key). Part of the shared netcode profile: on for every cab.
        ("SubFrameTimeSync", "Sub-frame time sync", "1 = in an online match, hooked cabs time each other's frames and gently even out frame timing (within 59.4-60.6 fps) so inputs arrive with room to spare; on by default; 0 = off.", "1", "onoff"),
        ("SmartDelay", "Smart delay", "Raises input delay when peer ping needs it, up to MaxInputDelay. Off by default; every cab in a match should use the same setting.", "0", "onoff"),
        ("SmartDelayMargin", "Smart delay margin (frames)", "Extra frames SmartDelay adds on top of the ping-based delay. Built-in default is 1.", "1", "int"),
        ("SmartDelayJitter", "Smart delay jitter (%)", "How much ping jitter SmartDelay counts, as a percent. Built-in default is 100.", "100", "int"),
        ("SmartDelayConfirmMs", "Smart delay confirm (ms)", "How long a higher delay must be needed before SmartDelay raises it. Built-in default is 1000.", "1000", "int"),
        ("SmartDelaySpacingMs", "Smart delay spacing (ms)", "Minimum time between SmartDelay raises. Built-in default is 1000.", "1000", "int"),
        ("SmartDelayLower", "Smart delay may lower", "Lets SmartDelay lower the delay again after it was raised. Off by default; needs SmartDelay on.", "0", "onoff"),
        ("SmartDelayLowerMs", "Smart delay lower wait (ms)", "How long conditions must stay good before SmartDelay lowers the delay. Built-in default is 10000.", "10000", "int"),
        ("AgreedStartDelay", "Agreed start delay", "Cabs agree a starting input delay from ping before the battle. Off by default; every cab in a match should use the same setting.", "0", "onoff"),
        ("AgreedStartDelayMargin", "Agreed start delay margin (frames)", "Extra frames added to the agreed start delay. Built-in default is 1.", "1", "int"),
        ("AgreedStartDelayPct", "Agreed start delay percentile", "Which ping percentile the agreed start delay uses (50-100). Built-in default is 90.", "90", "int"),
        ("InputRedundancy", "Input redundancy (0-4)", "Sends extra copies of recent inputs so a lost packet can be recovered sooner. 0 is off; 2 is the usual on value. Off by default; every cab in a match should use the same setting.", "0", "int"),
        // [2026-12-02] Keys from the shipped delay-netcode hook (dly3 / 1.3.0-dev21). Older 1.1.0 ignores them.
        ("MinInputDelay", "Minimum input delay (frames)", "Floor for SmartDelay and related delay features. Built-in default is 2.", "2", "int"),
        ("InputRedundancyFill", "Fill a missed input from the extra copies", "When InputRedundancy is on, a late or missing input can be filled from the extra copies that were already sent. Off by default; every cab in a match should use the same setting.", "0", "onoff"),
        ("FillOverdueMs", "Fill a missed input after (ms)", "How late an input may be before InputRedundancyFill uses an extra copy. Built-in default is 85.", "85", "int"),
        ("JitterAwareDelay", "Delay lowering watches jitter", "Lets the delay come down again only when jitter stays low, so a match doesn't bounce the delay up and down. Off by default; every cab in a match should use the same setting.", "0", "onoff"),
        ("JitterDelayPct", "Delay lowering jitter percentile", "Which jitter percentile Delay lowering watches (50-100). Built-in default is 95.", "95", "int"),
        // [2026-12-09] Hook sdly1 (older hooks ignore this key). Off by default: this cab keeps its own delay. On: every cab in the match uses the highest delay any of them picked.
        ("SharedInputDelay", "Shared input delay", "1 = in an online match this cab tells the other cabs the input delay it picked and plays at the highest delay any of them picked (never above MaxInputDelay), so every cab uses the same delay; needs SmartDelay=1. 0 = each cab keeps its own delay. Off by default.", "0", "onoff"),
        ("JitterHoldMs", "Hold a raised delay after a late input (ms)", "After JitterAwareDelay raises the input delay because an input arrived late, do not lower it again for this many ms (another late input restarts the wait). 0 = off; 1000-120000. The Client default is 10000. Needs JitterAwareDelay on; every cab in a match should use the same setting.", "10000", "int"),
        ("JitterLowerStepMs", "Gap between delay lowers (ms)", "Gap in ms between JitterAwareDelay lowers after the first one. 0 = off (the gap is SmartDelaySpacingMs). 1000-60000. The Client default is 5000. Needs JitterAwareDelay on; every cab in a match should use the same setting.", "5000", "int"),
        ("JitterRaiseBurst", "Raise delay by 2 frames when far behind", "When an input arrives late and the wanted delay is 3 or more frames above the current one, raise by 2 frames instead of 1 (never above MaxInputDelay). Off by default. Needs JitterAwareDelay on; every cab in a match should use the same setting.", "0", "onoff"),
        ("EarlyInputSend", "Send inputs a little earlier", "Sends each input a little sooner so a short hitch is less likely to stall the other cab. Off by default; every cab in a match should use the same setting.", "0", "onoff"),
        // ExactMath (hook 1.3.6 turns it on by default; 13.30 exe). Part of the locked netcode profile so mixed cabs never match.
        ("ExactMath", "Exact math (Intel/AMD parity)", "Replaces the game's CPU-approximate reciprocal math so Intel and AMD cabs compute identical physics. On by default; every cab in a match should use the same setting, and it needs hook 1.3.5-nnm1 or newer.", "1", "onoff"),
        // Hook 1.3.0-dev13 mods (older hooks ignore these keys). Off by default; the cab inis can turn them on.
        ("TimeRentalInfinite", "Infinite time rental", "Time Rental never runs out (the timer stays at 30:00). Off by default.", "0", "onoff"),
        ("NoMenuTimers", "No menu timers", "Menu and select countdowns stop at 0 and wait for a button. Off by default; every cab in a match should use the same setting.", "0", "onoff"),
        // Hook 1.3.0-dev16 (older hooks ignore this key).
        ("ClearRentalOnTestReset", "Clear rental on test reset", "After a test-menu reset, skip the resume interrupted time rental screen and go to the normal card login (the interrupted rental is dropped). On by default; needs hook 1.3.0-dev16.", "1", "onoff"),
        // Hook 1.3.0-dev18 (older hooks ignore this key).
        ("TeamUpPracticeHold", "Team Up: hold practice", "Team Up pair practice: when the practice is stuck loading after a results-screen Team Up, hold the 10 s partner lost countdown so the pair keeps searching (gives up after 120 s). Off by default; set it on every cab; needs hook 1.3.0-dev18.", "0", "onoff"),
        // Hook 1.3.0-dev19 (older hooks ignore this key).
        ("PracticeNetTrace", "Practice network trace", "Team Up practice diagnosis: while searching or in the waiting practice, write every peer's UDP packet counts to xinput-hook-trace.log every 2 s (read-only, needs Trace=1 and LivePing=1). Off by default; set it on both cabs of the pair for a test; needs hook 1.3.0-dev19.", "0", "onoff"),
        // Hook 1.3.0-dev20 (older hooks ignore this key).
        ("TeamUpLanRedirect", "Team Up: LAN redirect", "Team Up practice fix for cabs behind the same router: packets the game sends to this cab's own public address go to the partner's LAN address instead, and the partner's replies are shown as coming from the public address (needs LivePing=1). On by default; set it on both cabs of the pair; needs hook 1.3.0-dev20.", "1", "onoff"),
        // RelayFallback (older hooks ignore these keys). The matchmaker offers the relay; the Client passes it to the hook.
        ("RelayFallback", "Relay fallback", "When the Client passes a relay for the room, a player this cab can't reach directly (CGNAT or strict NAT) is reached through the matchmaker's relay; everyone else stays direct (needs LivePing=1). On by default.", "1", "onoff"),
        ("RelayTestBlockDirect", "Test: block direct packets to seats", "Test only. Seat numbers (for example 3 or 2,4) whose direct packets are dropped so the relay takes over; 0 = none. Keep 0 for normal play.", "0", "text"),
        ("HolePunch", "Coordinated hole punch", "always on (setting kept for reference); the hook ignores 0 and the Client writes 1 each time it starts a cab. Before using the relay, both cabs send small punch packets to each other at the same moment (with port guessing for routers that change ports), so more players connect directly (needs RelayFallback=1). On by default.", "1", "onoff"),
        // [2026-12-10] Hook v6d1 (older hooks ignore this key).
        ("Ipv6Direct", "IPv6 direct", "always on (setting kept for reference); the hook ignores 0 and the Client writes 1 each time it starts a cab. When this PC and another player both have IPv6, the game's data to that player goes straight over IPv6 (no port forwarding, no relay; the game itself stays on IPv4); anything else stays as before (needs RelayFallback=1). On by default.", "1", "onoff"),
        // [2026-12-09] Hook frf (older hooks ignore these keys). [2026-12-10] FastRoomFail on by default (template and hook).
        ("FastRoomFail", "Fast room fail", "always on (setting kept for reference); the hook ignores 0 and the Client writes 1 each time it starts a cab. Before a battle starts, a player this cab cannot hear (on the relay 4 s with nothing back once the connection is 8 s old, or silent 3 s after being heard) ends the connection early through the game's own connection-failed path (back to matching in seconds instead of 15-30 s) and tells the matchmaker, which never hands out that room again; needs RelayFallback=1. Never acts after a battle starts. On by default.", "1", "onoff"),
        ("RelayTestSilenceSeat", "Test: silence seats", "Test only. Seat numbers (for example 3) this cab stops talking to 3 s into the connection, on every path, to act out a crashed cab; this cab's own seat = it acts as the crashed cab. 0 = none. Keep 0 for normal play.", "0", "text"),
        // SharedIpReuseAddr (older hooks ignore this key). A one-cab setup no longer needs it; the Client leaves it as it is.
        ("SharedIpReuseAddr", "Share this PC's LAN address with the stand-in LM", "Sets SO_REUSEADDR on this cab's discovery (UDP 49000-49015) and session (UDP 48001-48016) binds so a stand-in LM can use the same ordinary LAN address as this cab. Off by default; a one-cab setup no longer needs it (the stand-in shares the address by itself). Two or more cabs on this PC still need separate addresses.", "0", "onoff"),
        // [2026-12-03] Hook lmalt1 (older hooks ignore this key). Linux (Wine/Proton) single IP only.
        ("LmDiscoveryAltPort", "Single IP: also send LM discovery to this port", "Under Wine/Proton the stand-in LM can't share UDP 49000 with the cab, so the hook also sends the cab's LM discovery to this port (the stand-in listens on 49001). 0 = off. The Client sets 49001 for a one-cab setup on Linux; Windows doesn't need it. Needs the hook with LmDiscoveryAltPort.", "0", "int"),
        // [2026-12-04] Hook 1.3.1 (older hooks ignore this key). Official LM only.
        ("LmSingleCab", "Official LM: work with one cab", "Official LM only: the LM 21-15 two-cab check never fires, so the LM menu and replays work with only one cab running (the exe build and bytes are checked first, else nothing is changed). On by default since hook 1.3.1.", "1", "onoff"),
        // [2026-12-05] Hook clientcard1 (older hooks ignore this key). The Client gives the cab its card.
        ("ClientCard", "Card from the Client", "When the Client starts this cab, the Client gives the game its card, so the card.ini in the game folder is not needed. Started any other way, the card reader works as usual. On by default.", "1", "onoff"),
        // [0.1.0-pre.4] Hook 1.3.2 (older hooks ignore this key). Same switch as "Tap my card automatically" on Home and Cards in cabs.
        ("ClientCardAutoTap", "Tap my card automatically", "1 = the cab taps your Client card by itself after a short wait. 0 = you tap with the same key or button the card reader already uses. Off by default.", "0", "onoff"),
        // Hook 1.3.0 frame-timing / window / render / clean-quit (older hooks ignore these keys).
        ("FrameTiming", "Smoother frame timing", "Uses exvs2-frametiming.ini. Offline it evens out a slow GPU by skipping some presents when the cab falls behind; game logic stays at 60. Online it only skips when that is safe, and otherwise just logs. On by default since hook 1.3.1, including HalfRateDraw, VariableRate and AllowOnlineSkip. Enabled=0 in that file turns it off.", "1", "onoff"),
        ("CleanQuit", "Clean quit", "How F4 Kill exits: 0 = at once, 1 = stop hook threads and flush logs first, 2 = also wait to exit between frames. Built-in default is 0.", "0", "choice"),
        ("WindowScaleWidth", "Window width (pixels)", "Width of the game window in pixels while the game itself stays at 1080p. 0 = off (the window follows the game resolution).", "0", "int"),
        ("WindowScaleHeight", "Window height (pixels)", "Height of the game window in pixels while the game itself stays at 1080p. 0 = off.", "0", "int"),
        ("RenderScale", "3D render scale (%)", "3D scene resolution as a percent of 1080p, 50-100. 100 = full quality (off). The HUD stays at 1080p. Built-in default is 100.", "100", "int"),
        ("RenderLog", "Render log", "Writes D3D12 resource sizes, viewports and copies to exvs2-render.log (for telling the 3D scene from the HUD). Off by default.", "0", "onoff"),
        // [2026-12-05] Hook res-test1 (older hooks ignore this key). Hidden with the scaler keys until it is finished.
        ("NativeResolution", "3D view follows the game resolution", "Makes the 3D view follow the game resolution set in config.ini (0 = off, 1 = on, 2 = also smaller passes, 3 = log only). On by default.", "1", "int"),
        // [2026-12-06] Hook nofs1 (older hooks ignore this key). [2026-12-08] On by default.
        ("NoFullscreenFlash", "No fullscreen flash at launch", "With Windowed on and a resolution other than 1080p, the game briefly switches to exclusive fullscreen at launch and back, which blanks the screen. 1 = skip that switch, 2 = skip it without resize events, 0 = off. On by default.", "1", "int"),
        // [2026-12-09] Hook mg1 (older hooks ignore this key). Off in the template while it is tested; set on each cab by hand.
        ("MapGuard", "Texture upload guard", "1 = if the game cannot get a texture's upload memory from the graphics card (a failed ID3D12Resource::Map, shown as a crash), skip that one upload and keep playing instead of crashing; each failure is written to xinput-hook.log (at most one line every 10 seconds). 0 = off (the game crashes as before). Off by default while it is tested.", "0", "onoff"),
        // [2026-12-06] Hook 1.3.5 (older hooks ignore this key). Diagnostic log only; off by default.
        ("LoadHitchLog", "Loading timings log", "1 = write boot and loading timings to xinput-hook.log, 0 = off. Off by default.", "0", "onoff"),
        // [2026-12-08] Hook lat1/esc1 (older hooks ignore these keys). LatencyProbe is a timing log only and changes no timing.
        // [2026-12-12] LateFrameStart is on (1) by default; its margin stays held at 2 (see HeldKeys).
        // [2026-12-08] EarlySendDelayCredit is on by default (input delay defaults approved after an online test with all three on).
        ("LatencyProbe", "Input timing log", "1 = log input-to-display timing (pad read, frame start, present, display time) to exvs2-frametiming\\latency-* files; it changes no timing. 0 = off. Off by default.", "0", "onoff"),
        ("LatencyProbeSummarySec", "Input timing log: summary every (s)", "Seconds per input timing log summary entry, 2-60. Built-in default is 10.", "10", "int"),
        ("LateFrameStart", "Late frame start", "1 = start each frame later so the pad is read closer to the moment the frame is shown, 2 = same plus lined up with the display refresh offline (online it acts like 1), 0 = off. Needs FramePacer=1 and HalfRateDraw=0. Works together with VsyncOff=1. On by default.", "1", "int"),
        ("LateFrameStartMarginMs", "Late frame start: margin (ms)", "Safety margin in ms added to the measured frame work for LateFrameStart, 0.5-8. Built-in default is 2.", "2", "text"),
        // [2026-12-12] ShortWaitRescueMs and UltraLowDelayRttMs (older hooks ignore these keys). Not player switches; set in the cab ini by hand.
        ("ShortWaitRescueMs", "Short wait rescue (ms)", "In an online match, when a frame would freeze because another player's input is a little late, keep checking for it for up to this many ms before giving up the frame. auto (default) = follow the match ping profile (Low 0, Mid 5, High 5); 0 = off; 1-10 = that many ms in every match.", "auto", "text"),
        ("UltraLowDelayRttMs", "Ultra low delay: max ping (ms)", "Max p95 ping (RTT, ms) that lets online battles step input delay down to 1 frame while EarlyInputSend works; needs MinInputDelay 1 or 2; back to 2 or more above this + 4 ms or after 2 stalls in 10 s. 0 = off; 26 = default (on).", "26", "int"),
        // [2026-12-12] Hook lrt1 (older hooks ignore these keys). Not player switches; set in the cab ini by hand.
        ("LateFrameStartMarginMinMs", "Late frame start: lowest margin (ms)", "On fast, steady PCs LateFrameStart lowers its margin step by step (0.25 ms per 10 s of clean frames) down to this many ms and goes straight back to LateFrameStartMarginMs on any late frame; 0 = keep the margin fixed; 1 = default.", "1", "text"),
        ("MicroDupOnLossMs", "Second send after a lost packet (ms)", "In an online match where MicroDupSendMs gives 0 (Low profile), send each input packet a second time this many ms later for 10 s after a lost packet is seen, and always while the match runs at 1 frame of input delay; 0 = off; 2 = default; MicroDupSendMs=0 turns this off too.", "2", "int"),
        // [2026-12-12] Hook loss resilience and low latency keys (older hooks ignore them). Not player switches; set in the cab ini by hand.
        ("SmartDelayLossMargin", "Smart delay: margin while packets are lost", "Loss-time minimum SmartDelayMargin during a battle while a lost packet was seen in the last 5 s (back to normal after 5 s clean): it adds only what brings the margin up to this value, so 1 adds +1 only while SmartDelayMargin is 0 (Low profile); 0 = off; 1 = default; max 2.", "1", "int"),
        ("MicroDupSendMs", "Second send of each input (ms)", "In an online match, send each input packet a second time this many ms later so one lost packet does not freeze the game for a frame; uses a little more upload. auto (default) = follow the match ping profile (Low 0, Mid 3, High 3); 0 = off; 1-8 = that many ms in every match.", "auto", "text"),
        ("LowLatencyPresent", "Low latency present", "1 = while VsyncOff=1 is running, the game's swap chain queues at most 1 frame (MaximumFrameLatency 1) and each frame waits a moment (50 ms at most) for the previous one to be shown, so no hidden frames pile up; it switches itself off again if frames stop coming at 60 fps, and does nothing without VsyncOff=1. 0 = leave the game's own frame queue (3) alone. On by default.", "1", "onoff"),
        ("StuckResultsRescueMs", "Stuck results screen rescue (ms)", "After a battle, if the results screen is stuck because the other players left and the game will not close the room by itself, leave it through the game's own room-close path after this many ms; 0 = off; 3000-10000; 4000 = default.", "4000", "int"),
        ("EarlySendDelayCredit", "Early send delay credit", "1 = while EarlyInputSend is on and working in a match, SmartDelay and JitterAwareDelay leave out the extra frame of delay that early send already saves (it comes back at once if early send stops working; the start delay is not changed). 0 = off. On by default.", "1", "onoff"),
        // [2026-11-27 ping overlay] In-game ping overlay drawn by the hook itself into the game's own frame (D3D12 Present
        // hook). Needs the hook build that adds PingOverlay; older hooks
        // ignore these keys. Master switch off by default; when it is off the hook installs nothing for it.
        ("PingOverlay", "In-game ping overlay", "Draws ping (and, by profile, FPS or every netcode number) inside the game picture. If its hook cannot be set up safely the cab plays normally with no overlay. On by default; needs the hook build with PingOverlay.", "1", "onoff"),
        ("PingOverlayProfile", "Ping overlay: start profile", "What the overlay shows first: simple (ping only), fps (ping + FPS) or all (every number: delay, FPS, frame time, stalls, switches and per-peer details). Built-in default is simple.", "simple", "choice"),
        ("PingOverlayKey", "Ping overlay: hotkey", "Key that changes the overlay (no Ctrl/Shift/Alt; only while this cab's window is in front). Built-in default is F10.", "F10", "choice"),
        ("PingOverlayKeyMode", "Ping overlay: hotkey mode", "cycle: each press goes Simple > Ping+FPS > All > hidden > Simple. toggle: each press hides or shows the start profile. Built-in default is cycle.", "cycle", "choice"),
        ("PingOverlayShow", "Ping overlay: visible at start", "1 shows the start profile as soon as the cab starts; 0 keeps it hidden until the hotkey. Built-in default is 1.", "1", "onoff"),
        ("PingOverlayWhen", "Ping overlay: when", "battle: only from battle sync to the result (when there is a ping to show). always: also in menus and while searching. Built-in default is battle.", "battle", "choice"),
        ("PingOverlayPos", "Ping overlay: corner", "Where the overlay sits: bottomleft (next to FREE PLAY), tl, tr, bl, br or bc. Built-in default is bottomleft.", "bottomleft", "choice"),
        ("PingOverlayScale", "Ping overlay: size (%)", "Text size in percent of the automatic size (which follows the game resolution), 50-300. Built-in default is 70.", "70", "int"),
        ("PingOverlayOpacity", "Ping overlay: background (%)", "Opacity of the dark panel behind the text, 0-100 (0 = text only). 50 and up is a solid panel. Built-in default is 0.", "0", "int"),
        ("PingOverlayGoodMs", "Ping overlay: green up to (ms)", "Ping at or below this is green. Built-in default is 60.", "60", "int"),
        ("PingOverlayWarnMs", "Ping overlay: yellow up to (ms)", "Ping at or below this is yellow; above it is red. Built-in default is 130.", "130", "int"),
        // Hook 1.3.0-dev5 PingProfiles: one Low/Mid/High netcode profile per match from the pre-battle ping (older hooks ignore these keys).
        ("PingProfiles", "Ping profiles per match", "Picks a Low, Mid or High netcode profile per match from the pre-battle ping and restores these settings after the match. Off by default; every cab in a match should use the same setting.", "0", "onoff"),
        ("PingProfileLowMaxMs", "Ping profiles: Low up to (ms)", "Highest match ping (ms) that still uses the Low profile. Built-in default is 60.", "60", "int"),
        ("PingProfileMidMaxMs", "Ping profiles: Mid up to (ms)", "Highest match ping (ms) that uses the Mid profile; above it is High. Built-in default is 130.", "130", "int"),
        ("PingProfilePct", "Ping profiles: ping percentile", "Which percentile of the pre-battle ping samples counts as the match ping (50-100). Built-in default is 50 (median).", "50", "int"),
        ("PingProfileSuggest", "Ping profiles: accept a suggestion", "Also reads xinput-hook-suggest.ini and uses the higher of it and the cab's own pick. Nothing writes that file yet. Off by default.", "0", "onoff"),
        ("PingProfileLow.MaxInputDelay", "Low profile: maximum input delay", "MaxInputDelay while a match uses the Low profile (8-14). Blank uses the main setting. Built-in default is 9.", "9", "int"),
        ("PingProfileLow.StallTrigger", "Low profile: stall trigger", "StallTrigger while a match uses the Low profile. Blank uses the main setting. Built-in default is 4.", "4", "int"),
        ("PingProfileLow.InputRedundancy", "Low profile: input redundancy", "InputRedundancy (0-4) while a match uses the Low profile. Blank uses the main setting. Built-in default is 2.", "2", "int"),
        ("PingProfileLow.SmartDelayMargin", "Low profile: smart delay margin", "SmartDelayMargin (0-3) while a match uses the Low profile. Blank uses the main setting. Built-in default is 1.", "1", "int"),
        ("PingProfileLow.SmartDelayJitter", "Low profile: smart delay jitter", "SmartDelayJitter (%) while a match uses the Low profile. Blank (the built-in default) uses the main setting.", "", "int"),
        ("PingProfileLow.SmartDelayLower", "Low profile: smart delay may lower", "SmartDelayLower while a match uses the Low profile. Built-in default is off.", "0", "onoff"),
        ("PingProfileLow.AgreedStartDelayMargin", "Low profile: agreed start delay margin", "AgreedStartDelayMargin (0-3) while a match uses the Low profile. Blank uses the main setting. Built-in default is 1.", "1", "int"),
        ("PingProfileMid.MaxInputDelay", "Mid profile: maximum input delay", "MaxInputDelay while a match uses the Mid profile (8-14). Blank uses the main setting. Built-in default is 9.", "9", "int"),
        ("PingProfileMid.StallTrigger", "Mid profile: stall trigger", "StallTrigger while a match uses the Mid profile. Blank uses the main setting. Built-in default is 4.", "4", "int"),
        ("PingProfileMid.InputRedundancy", "Mid profile: input redundancy", "InputRedundancy (0-4) while a match uses the Mid profile. Blank uses the main setting. Built-in default is 3.", "3", "int"),
        ("PingProfileMid.SmartDelayMargin", "Mid profile: smart delay margin", "SmartDelayMargin (0-3) while a match uses the Mid profile. Blank uses the main setting. Built-in default is 2.", "2", "int"),
        ("PingProfileMid.SmartDelayJitter", "Mid profile: smart delay jitter", "SmartDelayJitter (%) while a match uses the Mid profile. Blank (the built-in default) uses the main setting.", "", "int"),
        ("PingProfileMid.SmartDelayLower", "Mid profile: smart delay may lower", "SmartDelayLower while a match uses the Mid profile. Built-in default is off.", "0", "onoff"),
        ("PingProfileMid.AgreedStartDelayMargin", "Mid profile: agreed start delay margin", "AgreedStartDelayMargin (0-3) while a match uses the Mid profile. Blank uses the main setting. Built-in default is 1.", "1", "int"),
        ("PingProfileHigh.MaxInputDelay", "High profile: maximum input delay", "MaxInputDelay while a match uses the High profile (8-14). Blank uses the main setting. Built-in default is 9.", "9", "int"),
        ("PingProfileHigh.StallTrigger", "High profile: stall trigger", "StallTrigger while a match uses the High profile. Blank uses the main setting. Built-in default is 4.", "4", "int"),
        ("PingProfileHigh.InputRedundancy", "High profile: input redundancy", "InputRedundancy (0-4) while a match uses the High profile. Blank uses the main setting. Built-in default is 4.", "4", "int"),
        ("PingProfileHigh.SmartDelayMargin", "High profile: smart delay margin", "SmartDelayMargin (0-3) while a match uses the High profile. Blank uses the main setting. Built-in default is 2.", "2", "int"),
        ("PingProfileHigh.SmartDelayJitter", "High profile: smart delay jitter", "SmartDelayJitter (%) while a match uses the High profile. Blank (the built-in default) uses the main setting.", "", "int"),
        ("PingProfileHigh.SmartDelayLower", "High profile: smart delay may lower", "SmartDelayLower while a match uses the High profile. Built-in default is off.", "0", "onoff"),
        ("PingProfileHigh.AgreedStartDelayMargin", "High profile: agreed start delay margin", "AgreedStartDelayMargin (0-3) while a match uses the High profile. Blank uses the main setting. Built-in default is 2.", "2", "int"),
        // Hook 1.3.5-nnm1 (older hooks ignore this key). On by default.
        ("NoNightMixMatch", "No night-time Mix Match for an unverified card", "A card without VS. Mobile data never gets Mix Match, at night too (the game opens it 00:00-06:59 for such cards); a verified card is unaffected. On by default; needs hook 1.3.5-nnm1.", "1", "onoff"),
        // [2026-12-17] UnlimitedReturnMatch: a hook patch (older hooks ignore this key). On by default; a missing key means on, and a player can turn it off on the Hook settings page.
        ("UnlimitedReturnMatch", "Unlimited return matches", "No limit on return matches in a row (the game normally stops offering RETURN MATCH after two in a row). Custom rooms still need Rematch turned on for the room, and every player needs a card. On by default.", "1", "onoff"),
        // [2026-12-08] Hook vso1 (older hooks ignore this key). Shown in each cab's Graphics tab, not in Hook settings.
        ("VsyncOff", "VSync on (Graphics tab)", "1 = show each frame as soon as it is drawn, without waiting for the display refresh, which lowers input lag but can show a tear line. 0 = wait for vsync. On by default (for testing), so VSync is off by default.", "1", "onoff"),
        // [0.1.0-pre.9] Hook dsf3 (older hooks ignore this key). A diagnostic for testers; not shown in the player UI. Off by default.
        ("DesyncFinder", "Desync finder", "1 = every battle frame, compare per-object state hashes with the other cabs and log the first frame, object and field that differ to the dsf-* files in the frame-timing folder (read only; small UDP side channel on the game port + 1000; needs LivePing=1 and FrameTiming=1). 0 = off. Off by default.", "0", "onoff"),
        // [2026-12-13] Hook dsg1 (older hooks ignore these keys). DesyncGuard on by default; ending the match stays off until it is tested.
        ("DesyncGuard", "Desync guard", "In online matches, compare a small game snapshot (HP, positions, time, team costs, randomizer states) with the other cabs twice a second; 2 differing checks in a row = out of sync: log line, overlay notice, Client warning; 1 = on (default); 0 = off.", "1", "onoff"),
        ("DesyncGuardEndMatch", "Desync guard: end the match", "When DesyncGuard finds the match out of sync, end it for everyone through the game's own disconnect exit (partner lost); 0 = off (default until tested); 1 = on.", "0", "onoff"),
        ("DesyncGuardTest", "Desync guard test", "TEST ONLY - this cab fakes an out-of-sync snapshot from 15 s into every online match, to test the notice and DesyncGuardEndMatch; 0 = off (default).", "0", "onoff"),
        // [2026-12-13] Hook 1.3.12 (lli1 low-latency input, pr1 post-results rescue, lag1 lag-wait report; older hooks ignore these keys). On the Hook options screen since 2026-12-13.
        ("RawInputPump", "Raw input pump", "1 = right after each frame starts, hand the queued raw input (DirectInput / Mode=xinput sticks through bngrw.dll) to the game so it is as fresh as XInput pads; 0 = off; 1 = default.", "1", "onoff"),
        ("JvsFreshInput", "Fresh stick sample", "1 = take a fresh JVS (stick / keyboard) sample right when the game reads it instead of the one from the frame before (turns itself off if it is ever slow); 0 = off; 1 = default.", "1", "onoff"),
        ("TapLatch", "Tap latch", "1 = a button tap shorter than one frame on an XInput pad is kept for the next read instead of being lost; 0 = off; 1 = default.", "1", "onoff"),
        // [2026-12-13] Hook fok1 (older hooks ignore this key): bngrw.dll's GetAsyncKeyState import answers "not pressed" while another window is focused.
        ("FocusOnlyKeyboard", "Keyboard only when focused", "Ignore keyboard keys while the game window isn't focused; 1 = default; 0 = the old behavior (keys typed in another window reach the game).", "1", "onoff"),
        ("PostResultsRescueMs", "Post-results rescue (ms)", "After a battle, if the search entry never comes back because the transition effect is stuck loading (black screen), switch that effect off after this many ms so the game rebuilds the entry itself; 0 = off; 3000-30000; 8000 = default.", "8000", "int"),
        ("SmartDelayLowerRttFloor", "Mid profile delay floor", "In the Mid ping profile SmartDelay / JitterAwareDelay never lower the input delay below ceil(worst peer RTT / 2 / 16.7) + 1 frames (116 ms -> 5); raises and each cab's own delay are not affected; 0 = off; 1 = default.", "1", "onoff"),
        // [2026-12-14] Hook 1.3.13 (pkpe1 / rdg1 from ahhlun; older hooks ignore these keys). Set by hand in the cab ini, not player switches.
        ("RoomDiag", "Room diagnostics", "Read-only room diagnostics for players with RelayFallback=0: FastRoomFail does not run then, but its log lines about the connection step, the practice / training wait and the end of a room (mediator shutdown flags, entry redo, commit to the battle) still go to xinput-hook.log; nothing acts, nothing is sent. 0 = off; 1 = default.", "1", "onoff"),
        ("PairKeepAfterPracticeError", "Keep the pair after a practice-wait error", "After a battle that started despite a partner-lost error in the pre-battle practice wait, keep the pair together so both cabs re-enter as a duo instead of each with a CPU partner. On by default; 0 turns it off, and a player can change it on the Hook settings page.", "1", "onoff"),
        ("PeerStallReport", "Lag-wait report", "Per battle, log which remote pad each stalled frame waited on (rescued or not) plus one REPORT-PEER line per peer (RTT p50 / p95 / max, jitter, loss); logging only, changes no timing; 0 = off; 1 = default.", "1", "onoff"),
    };

    /// <summary>
    /// The compiled hook this Client ships: the delay-netcode hook 1.3.11 (1.3.10 plus lower-latency frame timing and display, a short-wait input rescue, a fix for loading stalls over mixed local and internet addresses and native resolution on by default; the game
    /// starts with ExactMath installed). Full version string is
    /// <see cref="ShippedHookVersion"/>. The first line of hook/VERSION.txt is shown in the UI (<see cref="ShippedHookLabel"/>).
    /// </summary>
    public const string ShippedHookLabel = "1.3.18 delay netcode";   // [0.1.0-pre.20] 1.3.17 + sr1v6 + gp1 (release/hook-140 5a9e0e2)
    // [0.1.0-pre.19] 1.3.16 + psd1 / pp1 + sr1 + fpo1 + ads1 (release/hook-140 f731ec6)
    // [0.1.0-pre.18] 1.3.15 + UnlimitedReturnMatch default on + pkpe crash guard + packet auth (feat/default-unlimited-return-match 128f35e)
    public const string ShippedHookVersion = "1.3.7-dly3-lmalt1-lsc1-smo1-cc4-lat1-esc1-dsf3-vso1-fpc1-rly1-hp1-frf5-mg1-frf6d2-sdly1-pc1-v6d1-on2-swr4-rp1-lfs1f-dxl1-lrt2c-pb1-dad1-nres1-pr1-lli1-lag1-dsg1-sdup1-ncl1-fok1-pkpe1-rdg1-lease1-ptl1-pkpe2-ro1-v6c1-v6h1-gt1-psd1-pp1-sr1-fpo1-sr1v6-gp1";

    /// <summary>The first non-empty line of a hook VERSION.txt (a short label). Null when the file is missing or blank.</summary>
    public static string? ReadShippedVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            if (line.Trim().Length > 0) return line.Trim();
        return null;
    }

    /// <summary>
    /// [2026-12-02 items 14 and 15] The shared netcode profile: every player's cabs use these values, so matches agree.
    /// Taken from the delay-netcode hook this Client ships (dly3 / 1.3.0-dev21) as the user's cabs ran it
    /// (SmartDelay on, PingProfiles on, max delay 9 with the over-154 ms High profile at 10, stall trigger 4, AgreedStartDelay on: needs a hook that retries the start delay until GO, older hooks only try once at the battle start). Players can't change these; an operator can
    /// unlock them under Advanced for testing (<see cref="LockNetcode"/>).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> NetcodeProfile = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["DynamicInputDelay"] = "1",
        ["DelayBattleOnly"] = "1",
        ["StartDelayFromPing"] = "0",
        ["LivePing"] = "1",
        ["LivePingOrdinal"] = "1",
        ["PingStartDelay"] = "0",
        ["MaxInputDelay"] = "9",
        ["MinInputDelay"] = "2",
        ["StallTrigger"] = "4",
        ["SmartDelay"] = "1",
        ["SmartDelayMargin"] = "2",
        ["SmartDelayJitter"] = "100",
        ["SmartDelayConfirmMs"] = "1000",
        ["SmartDelaySpacingMs"] = "1000",
        ["SmartDelayLower"] = "0",
        ["SmartDelayLowerMs"] = "2000",
        ["AgreedStartDelay"] = "1",
        ["AgreedStartDelayMargin"] = "2",
        ["AgreedStartDelayPct"] = "99",
        ["InputRedundancy"] = "4",
        ["InputRedundancyFill"] = "1",
        ["FillOverdueMs"] = "85",
        ["JitterAwareDelay"] = "1",
        ["JitterDelayPct"] = "95",
        ["EarlyInputSend"] = "1",
        ["ExactMath"] = "1",
        ["FramePacer"] = "1",
        ["TimeSync"] = "1",
        ["TimeSyncTarget"] = "1.0",
        ["TimeSyncMaxUs"] = "1000",
        ["SubFrameTimeSync"] = "1",   // [2026-12-12] hooks that have it time each other's frames in an online match; older hooks ignore the key
        ["PingProfiles"] = "1",
        ["PingProfileLowMaxMs"] = "89",
        ["PingProfileMidMaxMs"] = "154",
        ["PingProfilePct"] = "50",
        ["PingProfileSuggest"] = "0",
        ["PingProfileLow.MaxInputDelay"] = "9",
        ["PingProfileLow.StallTrigger"] = "3",
        ["PingProfileLow.InputRedundancy"] = "3",
        ["PingProfileLow.SmartDelayMargin"] = "1",
        ["PingProfileLow.SmartDelayJitter"] = "",
        ["PingProfileLow.SmartDelayLower"] = "1",
        ["PingProfileLow.AgreedStartDelayMargin"] = "1",
        ["PingProfileMid.MaxInputDelay"] = "9",
        ["PingProfileMid.StallTrigger"] = "3",
        ["PingProfileMid.InputRedundancy"] = "4",
        ["PingProfileMid.SmartDelayMargin"] = "1",
        ["PingProfileMid.SmartDelayJitter"] = "",
        ["PingProfileMid.SmartDelayLower"] = "1",
        ["PingProfileMid.AgreedStartDelayMargin"] = "1",
        ["PingProfileHigh.MaxInputDelay"] = "10",
        ["PingProfileHigh.StallTrigger"] = "4",
        ["PingProfileHigh.InputRedundancy"] = "4",
        ["PingProfileHigh.SmartDelayMargin"] = "1",
        ["PingProfileHigh.SmartDelayJitter"] = "50",
        ["PingProfileHigh.SmartDelayLower"] = "1",
        ["PingProfileHigh.AgreedStartDelayMargin"] = "1",
    };

    /// <summary>[2026-12-06] Ping overlay defaults for a new ini (the in-game ping overlay is on). Players can still change
    /// the overlay on Exe patches without unlocking netcode.</summary>
    public static readonly IReadOnlyDictionary<string, string> OverlayDefaults = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["PingOverlay"] = "1",
        ["PingOverlayProfile"] = "simple",
        ["PingOverlayKey"] = "F10",
        ["PingOverlayKeyMode"] = "cycle",
        ["PingOverlayShow"] = "1",
        ["PingOverlayWhen"] = "battle",
        ["PingOverlayPos"] = "bottomleft",
        ["PingOverlayScale"] = "70",
        ["PingOverlayOpacity"] = "0",
        ["PingOverlayGoodMs"] = "60",
        ["PingOverlayWarnMs"] = "130",
    };

    /// <summary>The value a new ini gets for <paramref name="key"/>: the shared profile, then the overlay default, then the DLL built-in default.</summary>
    public static string RecommendedDefault(string key, string builtIn) =>
        NetcodeProfile.TryGetValue(key, out var v) ? v : OverlayDefaults.TryGetValue(key, out var o) ? o : builtIn;

    public const string NetcodeLockedMessage = "Netcode settings are the same for every player, so they can't be changed here. An operator can unlock them under Advanced for testing.";

    /// <summary>[2026-11-27 ping overlay] Allowed values of every "choice" key (the first matching value, case-insensitive, is written).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Choices = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["PingOverlayProfile"] = new[] { "simple", "fps", "all" },
        ["PingOverlayKey"] = new[] { "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12", "Insert", "Home", "End", "PageUp", "PageDown", "Pause", "ScrollLock" },
        ["PingOverlayKeyMode"] = new[] { "cycle", "toggle" },
        ["PingOverlayWhen"] = new[] { "battle", "always" },
        ["PingOverlayPos"] = new[] { "bottomleft", "tl", "tr", "bl", "br", "bc" },
        ["CleanQuit"] = new[] { "0", "1", "2" },
    };

    /// <summary>[2026-11-27 ping overlay] Number ranges the hook accepts (a value outside is refused here rather than clamped by the DLL).</summary>
    public static readonly IReadOnlyDictionary<string, (int Min, int Max)> Ranges = new Dictionary<string, (int, int)>(StringComparer.Ordinal)
    {
        ["PingOverlayScale"] = (50, 300),
        ["PingOverlayOpacity"] = (0, 100),
        ["PingOverlayGoodMs"] = (1, 999),
        ["PingOverlayWarnMs"] = (1, 999),
        ["MinInputDelay"] = (2, 4),   // [2026-12-08] the hook accepts 2-4 only; any other value quietly stays at the arcade floor of 4
        ["JitterDelayPct"] = (50, 100),
        ["JitterHoldMs"] = (0, 120000),
        ["JitterLowerStepMs"] = (0, 60000),
        ["FillOverdueMs"] = (1, 1000),
        ["PostResultsRescueMs"] = (0, 30000),   // [2026-12-13] hook pr1: 0 = off, the hook clamps 1-2999 up to 3000
        ["PingProfileLowMaxMs"] = (1, 999),
        ["PingProfileMidMaxMs"] = (1, 999),
        ["PingProfilePct"] = (50, 100),
        ["WindowScaleWidth"] = (0, 7680),
        ["WindowScaleHeight"] = (0, 4320),
        ["RenderScale"] = (50, 100),
        ["NativeResolution"] = (0, 3),
        ["NoFullscreenFlash"] = (0, 2),
        ["LatencyProbeSummarySec"] = (2, 60),
        ["LateFrameStart"] = (0, 2),
        ["UltraLowDelayRttMs"] = (0, 60),   // [2026-12-12] 0 = off, 26 = default
        ["MicroDupOnLossMs"] = (0, 8),   // [2026-12-12] 0 = off, 2 = default
        ["SmartDelayLossMargin"] = (0, 2),   // [2026-12-12] 0 = off, 1 = default
        ["StuckResultsRescueMs"] = (0, 10000),   // [2026-12-12] 0 = off, 4000 = default
        ["LmDiscoveryAltPort"] = (0, 65535),
    };

    /// <summary>[2026-12-08] Marker the Client writes into a cab's xinput-hook.ini once it has switched that cab to the
    /// 2026-12-08 hook defaults (NoFullscreenFlash, ClearRentalOnTestReset and TeamUpLanRedirect on, PairKeepContinuePair off).
    /// The hook ignores it. With the marker present, the player's own later choices for these keys are left alone.</summary>
    public const string Defaults20261208Marker = "ClientHookDefaults20261208";
    const string Defaults20261208MarkerNote = "Set by the EXVS2 Client after it switched this cab once to the new defaults (NoFullscreenFlash, ClearRentalOnTestReset and TeamUpLanRedirect on, PairKeepContinuePair off). Changing them again stays as you set it.";

    /// <summary>The 2026-12-08 defaults: key and the value the one-time move writes.</summary>
    public static readonly (string Key, string Value)[] Defaults20261208 =
    {
        ("NoFullscreenFlash", "1"),
        ("ClearRentalOnTestReset", "1"),
        ("TeamUpLanRedirect", "1"),
        ("PairKeepContinuePair", "0"),
    };

    /// <summary>
    /// [2026-12-08] One-time move of an existing xinput-hook.ini to the 2026-12-08 defaults: an ini without
    /// <see cref="Defaults20261208Marker"/> gets the four keys set to their new defaults (a missing key is added with its
    /// comment), then the marker, so this never runs again for that ini. NoFullscreenFlash=2 ("On, without resize events")
    /// is already on and is kept. Every other line stays as it is. <paramref name="changes"/> lists what changed
    /// ("Key old -> new", or "Key added=new"). True when the document changed.
    /// </summary>
    public static bool ApplyDefaults20261208(IniText doc, out List<string> changes)
    {
        changes = new List<string>();
        if (doc.Get(Section, Defaults20261208Marker) is not null) return false;
        foreach (var (key, value) in Defaults20261208)
        {
            var have = doc.Get(Section, key);
            if (have is null)
            {
                doc.AddMissing(Section, key, value, Extra.Single(k => k.Key == key).Note);
                changes.Add($"{key} added={value}");
                continue;
            }
            var cur = have.Trim();
            if (string.Equals(cur, value, StringComparison.Ordinal)) continue;
            // NoFullscreenFlash: 1 and 2 are both on; only 0 (or off) is moved to 1
            if (key == "NoFullscreenFlash" && Truthy(cur)) continue;
            if (doc.Set(Section, key, value)) changes.Add($"{key} {(cur.Length == 0 ? "(blank)" : cur)} -> {value}");
        }
        doc.AddMissing(Section, Defaults20261208Marker, "1", Defaults20261208MarkerNote);
        return true;
    }

    /// <summary>
    /// [2026-12-08] Runs <see cref="ApplyDefaults20261208"/> on one cab folder's xinput-hook.ini, after a backup. A cab that is
    /// running is skipped and nothing is marked, so it is moved the next time the Client checks it while it is closed. A missing
    /// ini is left alone (a new one is written from <see cref="DefaultIni"/>, which already has the new defaults and the marker).
    /// Returns one plain log line when the move ran for this folder; otherwise null.
    /// </summary>
    public string? MigrateDefaults20261208(string folder)
    {
        folder = Path.GetFullPath(folder);
        var path = Path.Combine(folder, IniName);
        if (!File.Exists(path)) return null;
        if (Busy(folder) is not null) return null;
        var doc = IniText.Parse(File.ReadAllBytes(path));
        var movedEarlier = ApplyDefaults20261208(doc, out var changes);
        var movedDelay = ApplyInputDelayDefaults(doc, out var delayChanges);   // [2026-12-08] input delay defaults, its own marker
        var movedFrf = ApplyFastRoomFailDefaultOn(doc, out var frfChange);   // [2026-12-10] FastRoomFail on once, its own marker
        var movedHpV6 = ApplyHolePunchIpv6DefaultOn(doc, out var hpV6Changes);   // [2026-12-10] HolePunch and Ipv6Direct on once, its own marker
        var movedLow = ApplyLowLatencyDefaults(doc, out var lowChanges);   // [2026-12-12] low latency defaults, its own marker
        var movedUl26 = ApplyUltraLow26(doc, out var ul26Changes);   // [2026-12-12] UltraLowDelayRttMs 20 -> 26 once, its own marker
        var moved1212 = ApplyDefaults20261212(doc, out var d1212Changes);   // [2026-12-12] shipped netcode/latency/recovery/display defaults once, its own marker
        var movedLock = ApplyNetcodeLock(doc, out var lockChanges);   // [2026-12-13] netcode lock: every start, no marker
        if (!movedEarlier && !movedDelay && !movedFrf && !movedHpV6 && !movedLow && !movedUl26 && !moved1212 && !movedLock) return null;
        if (Busy(folder) is not null) return null;   // started while we read: leave it for the next chance
        var next = CrlfNoBom(doc.ToBytes());   // [2026-12-08] a saved hook ini is always CRLF without BOM
        var note = movedEarlier || movedDelay ? "Before the 2026-12-08 hook defaults" : movedFrf ? "Before the 2026-12-10 FastRoomFail default" : movedHpV6 ? "Before the 2026-12-10 hole punch and IPv6 defaults" : movedLow ? "Before the 2026-12-12 low latency defaults" : movedUl26 ? "Before the 2026-12-12 ultra low delay 26 ms default" : moved1212 ? "Before the 2026-12-12 hook defaults" : "Before the delay netcode lock";
        if (!CommitFile(folder, path, next, note)) return null;
        var name = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var notes = new List<string>();
        if (movedEarlier)
            notes.Add(changes.Count == 0
                ? $"{name}: hook settings were already at the new defaults; marked as done so they are not changed again."
                : $"{name}: switched hook settings to the new defaults once ({string.Join(", ", changes)}).");
        if (movedDelay)
            notes.Add(delayChanges.Count == 0
                ? $"{name}: input delay settings were already at the new defaults (MinInputDelay=2, EarlyInputSend=1, EarlySendDelayCredit=1); marked as done so they are not changed again."
                : $"{name}: switched input delay settings to the new defaults once ({string.Join(", ", delayChanges)}).");
        if (movedFrf)
            notes.Add(frfChange is null
                ? $"{name}: FastRoomFail is always on."
                : $"{name}: turned FastRoomFail back on; it is always on ({frfChange}).");
        if (movedHpV6)
            notes.Add(hpV6Changes.Count == 0
                ? $"{name}: HolePunch and Ipv6Direct are always on."
                : $"{name}: turned hole punching and IPv6 direct back on; they are always on ({string.Join(", ", hpV6Changes)}).");
        if (movedLow)
            notes.Add(lowChanges.Count == 0
                ? $"{name}: low latency settings were already at the new defaults (LateFrameStart=1, UltraLowDelayRttMs=26, ShortWaitRescueMs=auto); marked as done so they are not changed again."
                : $"{name}: switched low latency settings to the new defaults once ({string.Join(", ", lowChanges)}).");
        if (movedUl26 && ul26Changes.Count > 0)
            notes.Add($"{name}: raised the ultra low delay ping limit to the new default once ({string.Join(", ", ul26Changes)}).");
        if (moved1212 && d1212Changes.Count > 0)
            notes.Add($"{name}: switched netcode, latency and display settings to the new shared defaults once ({string.Join(", ", d1212Changes)}).");
        if (movedLock)
            notes.Add($"{name}: improved delay netcode is always on; removed its setting from {IniName} ({string.Join(", ", lockChanges)}).");
        if (notes.Count == 0) return null;   // only the marker was added: nothing to tell the player
        return string.Join(" ", notes);
    }

    /// <summary>[2026-12-08] Marker the Client writes into a cab's xinput-hook.ini once it has switched that cab to the input delay
    /// defaults (MinInputDelay=2, EarlyInputSend=1, EarlySendDelayCredit=1). The hook ignores it. With the marker present, the player's
    /// own later choices for these keys are left alone.</summary>
    public const string InputDelayDefaultsMarker = "ClientInputDelayDefaultsOn";
    const string InputDelayDefaultsMarkerNote = "Set by the EXVS2 Client after it switched this cab once to the input delay defaults (MinInputDelay=2, EarlyInputSend=1, EarlySendDelayCredit=1). Changing them again stays as you set it.";

    /// <summary>The input delay defaults: key and the value the one-time move writes.</summary>
    public static readonly (string Key, string Value)[] InputDelayDefaults =
    {
        ("MinInputDelay", "2"),
        ("EarlyInputSend", "1"),
        ("EarlySendDelayCredit", "1"),
    };

    /// <summary>
    /// [2026-12-08] One-time move of an existing xinput-hook.ini to the input delay defaults: an ini without
    /// <see cref="InputDelayDefaultsMarker"/> gets the three keys set to MinInputDelay=2, EarlyInputSend=1 and
    /// EarlySendDelayCredit=1 (a missing key is added with its comment), then the marker, so this never runs again for that ini.
    /// Every other line stays as it is. <paramref name="changes"/> lists what changed ("Key old -> new", or "Key added=new").
    /// True when the document changed.
    /// </summary>
    public static bool ApplyInputDelayDefaults(IniText doc, out List<string> changes)
    {
        changes = new List<string>();
        if (doc.Get(Section, InputDelayDefaultsMarker) is not null) return false;
        foreach (var (key, value) in InputDelayDefaults)
        {
            var have = doc.Get(Section, key);
            if (have is null)
            {
                doc.AddMissing(Section, key, value, Extra.Single(k => k.Key == key).Note);
                changes.Add($"{key} added={value}");
                continue;
            }
            var cur = have.Trim();
            if (string.Equals(cur, value, StringComparison.Ordinal)) continue;
            if (doc.Set(Section, key, value)) changes.Add($"{key} {(cur.Length == 0 ? "(blank)" : cur)} -> {value}");
        }
        doc.AddMissing(Section, InputDelayDefaultsMarker, "1", InputDelayDefaultsMarkerNote);
        return true;
    }

    /// <summary>[2026-12-10] Marker the Client writes into a cab's xinput-hook.ini once it has turned FastRoomFail on once (its new
    /// default, in the template and in the hook). The hook ignores it. With the marker present, a player who sets FastRoomFail=0
    /// afterwards is left alone.</summary>
    public const string FastRoomFailDefaultMarker = "ClientFastRoomFailDefaultOn";
    const string FastRoomFailDefaultMarkerNote = "Set by the EXVS2 Client after it turned FastRoomFail on once (its new default). Turning FastRoomFail off again stays off.";

    /// <summary>
    /// [2026-12-10] FastRoomFail is always on: FastRoomFail is set to 1 wherever it is anything else, every time (the old marker
    /// <see cref="FastRoomFailDefaultMarker"/> is no longer read or written). A missing key is left to the key backfill, which adds it at 1. <paramref name="change"/> is "FastRoomFail 0 -> 1" when the value was raised, else null.
    /// True when the document changed.
    /// </summary>
    public static bool ApplyFastRoomFailDefaultOn(IniText doc, out string? change)
    {
        // [2026-12-10] FastRoomFail is always on: a 0 (or any value other than 1) is set back to 1 every time, marker or not.
        change = null;
        if (doc.Get(Section, "FastRoomFail") is { } have && have.Trim() != "1")
        {
            var cur = have.Trim();
            if (doc.Set(Section, "FastRoomFail", "1")) { change = $"FastRoomFail {(cur.Length == 0 ? "(blank)" : cur)} -> 1"; return true; }
        }
        return false;
    }

    /// <summary>[2026-12-10] Marker the Client writes into a cab's xinput-hook.ini once it has turned HolePunch and Ipv6Direct on once
    /// (their new default, in the template and in the hook, like RelayFallback). The hook ignores it. With the marker present, a
    /// player who sets HolePunch=0 or Ipv6Direct=0 afterwards is left alone.</summary>
    public const string HolePunchIpv6DefaultMarker = "ClientHolePunchIpv6DefaultOn";
    const string HolePunchIpv6DefaultMarkerNote = "Set by the EXVS2 Client after it turned HolePunch and Ipv6Direct on once (their new default). Turning either off again stays off.";

    /// <summary>The hole punch and IPv6 defaults: key and the value the one-time move writes.</summary>
    public static readonly (string Key, string Value)[] HolePunchIpv6Defaults =
    {
        ("HolePunch", "1"),
        ("Ipv6Direct", "1"),
    };

    /// <summary>
    /// [2026-12-10] HolePunch and Ipv6Direct are always on: each is set to 1 wherever it is anything else, every time (the old marker
    /// <see cref="HolePunchIpv6DefaultMarker"/> is no longer read or written). A missing key is left to the key backfill, which adds it at 1.
    /// RelayTestBlockDirect and every other key are never touched. <paramref name="changes"/> lists what changed
    /// ("HolePunch 0 -> 1"). True when the document changed.
    /// </summary>
    public static bool ApplyHolePunchIpv6DefaultOn(IniText doc, out List<string> changes)
    {
        // [2026-12-10] HolePunch and Ipv6Direct are always on: a 0 (or any value other than 1) is set back to 1 every time, marker or not.
        changes = new List<string>();
        var changed = false;
        foreach (var (key, value) in HolePunchIpv6Defaults)
        {
            if (doc.Get(Section, key) is not { } have || have.Trim() == value) continue;
            var cur = have.Trim();
            if (doc.Set(Section, key, value)) { changed = true; changes.Add($"{key} {(cur.Length == 0 ? "(blank)" : cur)} -> {value}"); }
        }
        return changed;
    }

    /// <summary>[2026-12-10] Hook ini keys that are always on. The hook ignores a 0 for them, and the Client writes 1 into each
    /// cab's xinput-hook.ini every time it starts or sets up a cab (the keys stay in every ini for reference). RelayTestBlockDirect,
    /// RelayFallback and FramePacerAlways are not in this list.</summary>
    public static readonly string[] AlwaysOnKeys = { "HolePunch", "Ipv6Direct", "FastRoomFail" };

    /// <summary>True for a key in <see cref="AlwaysOnKeys"/>.</summary>
    public static bool IsAlwaysOn(string key) => AlwaysOnKeys.Contains(key, StringComparer.OrdinalIgnoreCase);

    /// <summary>[2026-12-13] Netcode lock: hook ini keys that are always on and hidden. The hook ignores any value for them, and
    /// every hook this Client has shipped turns them on when the line is missing, so the Client never writes them and removes the
    /// line (with its comment) from each cab's xinput-hook.ini every time it starts or sets up a cab. Unlocking netcode under
    /// Advanced doesn't change this: players can't turn the delay netcode off.</summary>
    public static readonly string[] HiddenAlwaysOnKeys = { "DynamicInputDelay" };

    /// <summary>True for a key in <see cref="HiddenAlwaysOnKeys"/>.</summary>
    public static bool IsHiddenAlwaysOn(string key) => HiddenAlwaysOnKeys.Contains(key, StringComparer.OrdinalIgnoreCase);

    public const string NetcodeAlwaysOnMessage = "Improved delay netcode is always on for every player, so it can't be turned off.";

    /// <summary>[2026-12-13] Removes every <see cref="HiddenAlwaysOnKeys"/> line (and its "; Key: ..." comment) from the document, so
    /// the delay netcode runs at the hook's built-in on. <paramref name="changes"/> lists what was removed ("DynamicInputDelay=0 removed").
    /// True when the document changed.</summary>
    public static bool ApplyNetcodeLock(IniText doc, out List<string> changes)
    {
        changes = new List<string>();
        foreach (var key in HiddenAlwaysOnKeys)
            while (doc.Get(Section, key) is { } have && doc.RemoveWithComment(Section, key))
                changes.Add($"{key}={(have.Trim().Length == 0 ? "(blank)" : have.Trim())} removed");
        return changes.Count > 0;
    }

    /// <summary>[2026-12-14] Netcode keys: every hook ini key that changes how inputs are sent, timed, delayed or routed. On every start of a
    /// cab (and every time the Client sets one up) each of these is put back to the shipped default, so a leftover value from an old test
    /// or an old Client (for example MicroDupSendMs=0) never stays. The PingProfile keys are picked up by their prefix, so a new
    /// PingProfile key is covered without editing this list. A key that is new in <see cref="Extra"/> must be listed here or in
    /// <see cref="NotNetcodeKeys"/> (a test fails until it is).</summary>
    static readonly string[] NetcodeKeyNames =
    {
        // input delay, ping-based delay and start delay
        "DelayBattleOnly", "StartDelayFromPing", "PingStartDelay", "LivePing", "LivePingOrdinal",
        "MaxInputDelay", "MinInputDelay", "StallTrigger", "UltraLowDelayRttMs",
        "SmartDelay", "SmartDelayMargin", "SmartDelayLossMargin", "SmartDelayJitter", "SmartDelayConfirmMs", "SmartDelaySpacingMs",
        "SmartDelayLower", "SmartDelayLowerMs", "SmartDelayLowerRttFloor",
        "AgreedStartDelay", "AgreedStartDelayMargin", "AgreedStartDelayPct",
        "JitterAwareDelay", "JitterDelayPct", "JitterHoldMs", "JitterLowerStepMs", "JitterRaiseBurst", "SharedInputDelay",
        "PingProfiles",
        // sending and recovering inputs
        "InputRedundancy", "InputRedundancyFill", "FillOverdueMs", "EarlyInputSend", "EarlySendDelayCredit",
        "MicroDupSendMs", "MicroDupOnLossMs", "ShortWaitRescueMs",
        // frame timing and time sync between cabs
        "FramePacer", "FramePacerAlways", "TimeSync", "TimeSyncTarget", "TimeSyncMaxUs", "SubFrameTimeSync",
        "LateFrameStart", "LateFrameStartMarginMs", "LateFrameStartMarginMinMs", "ExactMath",
        // reaching other players
        "RelayFallback", "HolePunch", "Ipv6Direct", "FastRoomFail", "TeamUpLanRedirect",
    };

    /// <summary>Every <see cref="NetcodeKeyNames"/> entry plus every PingProfile* key of <see cref="Extra"/> (Low, Mid and High).</summary>
    public static readonly string[] NetcodeKeys =
        NetcodeKeyNames.Concat(Extra.Select(k => k.Key).Where(k => k.StartsWith("PingProfile", StringComparison.Ordinal) && k != "PingProfiles" && !NetcodeKeyNames.Contains(k, StringComparer.Ordinal)))
            .Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>Hook ini keys the reset leaves alone, on purpose: display, window and resolution, overlay, controller and keyboard input,
    /// card and LM setup, logs and diagnostics, test-only switches, after-match rescues, free play and mods, and the Hook patches players
    /// pick. Together with <see cref="NetcodeKeys"/> this covers every key of <see cref="Known"/> and <see cref="Extra"/>.</summary>
    public static readonly string[] NotNetcodeKeys =
    {
        "Enabled", "PairKeepSearching", "FreePlayNoEnd", "DynamicInputDelay" /* always on; ApplyNetcodeLock removes the line */,
        "Log", "Trace", "PairKeepContinuePair", "FreePlayNoLimit", "NameProbe", "NameWatch", "NameWatchNames", "CardTrace", "NameRestore",
        "SelfSerial", "ResultCapture", "ResultCaptureFix", "ResultCaptureSource",
        "TimeRentalInfinite", "NoMenuTimers", "ClearRentalOnTestReset", "TeamUpPracticeHold", "PracticeNetTrace",
        "RelayTestBlockDirect", "RelayTestSilenceSeat", "SharedIpReuseAddr", "LmDiscoveryAltPort", "LmSingleCab",
        "ClientCard", "ClientCardAutoTap", "FrameTiming", "CleanQuit",
        "WindowScaleWidth", "WindowScaleHeight", "RenderScale", "RenderLog", "NativeResolution", "NoFullscreenFlash", "VsyncOff", "LowLatencyPresent",
        "MapGuard", "LoadHitchLog", "LatencyProbe", "LatencyProbeSummarySec",
        "PingOverlay", "PingOverlayProfile", "PingOverlayKey", "PingOverlayKeyMode", "PingOverlayShow", "PingOverlayWhen", "PingOverlayPos",
        "PingOverlayScale", "PingOverlayOpacity", "PingOverlayGoodMs", "PingOverlayWarnMs",
        "NoNightMixMatch", "DesyncFinder", "DesyncGuard", "DesyncGuardEndMatch", "DesyncGuardTest",
        "RawInputPump", "JvsFreshInput", "TapLatch", "FocusOnlyKeyboard",
        "PostResultsRescueMs", "StuckResultsRescueMs", "RoomDiag", "PairKeepAfterPracticeError", "PairTransportLease", "PeerStallReport",
        "UnlimitedReturnMatch",   // [2026-12-17] play option, on by default, player can turn it off; not netcode
    };

    /// <summary>[2026-12-14] The reset table: each <see cref="NetcodeKeys"/> key with the value a new ini gets, which is the shipped template
    /// value (<see cref="RecommendedDefault"/>: the shared netcode profile, else the built-in default in <see cref="Extra"/>). Derived, so the
    /// template stays the one place a default is changed. DynamicInputDelay is never written (see <see cref="HiddenAlwaysOnKeys"/>).</summary>
    public static IReadOnlyList<(string Key, string Value)> NetcodeResetDefaults =>
        NetcodeKeys.Where(k => !IsHiddenAlwaysOn(k))
            .Select(k => (Key: k, Value: RecommendedDefault(k, Extra.FirstOrDefault(e => e.Key == k).Default ?? "")))
            .ToList();

    /// <summary>True for a key in <see cref="NetcodeKeys"/>.</summary>
    public static bool IsNetcodeResetKey(string key) => NetcodeKeys.Contains(key, StringComparer.OrdinalIgnoreCase);

    /// <summary>The value a locked netcode key must have (the shared profile, else the reset table); false for a key that is free.</summary>
    public static bool TryLockedValue(string key, out string value)
    {
        if (NetcodeProfile.TryGetValue(key, out var p)) { value = p; return true; }
        foreach (var (k, v) in NetcodeResetDefaults)
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) { value = v; return true; }
        value = "";
        return false;
    }

    /// <summary>True when a netcode key is held at the shipped value (<see cref="TryLockedValue"/>).</summary>
    public static bool IsNetcodeLocked(string key) => TryLockedValue(key, out _);

    /// <summary>
    /// [2026-12-14] Puts every <see cref="NetcodeKeys"/> key back to its shipped default (<see cref="NetcodeResetDefaults"/>), whatever the
    /// ini had (a missing key is added with its comment). Every other line stays as it is: display, overlay, controller and card keys, keys
    /// the Client doesn't know, comments and order. <paramref name="changes"/> lists what changed ("MicroDupSendMs 0 -> auto", or
    /// "Key added=value"). True when the document changed. <paramref name="microDupSend"/> false writes MicroDupSendMs=0,
    /// <paramref name="sharedInputDelay"/> true writes SharedInputDelay=1, and every other netcode key is still reset.
    /// </summary>
    public static bool ApplyNetcodeReset(IniText doc, out List<string> changes) => ApplyNetcodeReset(doc, out changes, microDupSend: true);

    /// <summary>Like <see cref="ApplyNetcodeReset(IniText, out List{string})"/>, with the player's micro duplicate send choice.</summary>
    public static bool ApplyNetcodeReset(IniText doc, out List<string> changes, bool microDupSend)
        => ApplyNetcodeReset(doc, out changes, microDupSend, sharedInputDelay: false);

    /// <summary>Like <see cref="ApplyNetcodeReset(IniText, out List{string}, bool)"/>, with the player's shared input delay choice.</summary>
    public static bool ApplyNetcodeReset(IniText doc, out List<string> changes, bool microDupSend, bool sharedInputDelay)
    {
        changes = new List<string>();
        foreach (var (key, shipped) in NetcodeResetDefaults)
        {
            var value = PlayerResetValue(key, shipped, microDupSend, sharedInputDelay);
            var have = doc.Get(Section, key);
            if (have is null)
            {
                var note = Extra.FirstOrDefault(k => k.Key == key).Note ?? Known.FirstOrDefault(k => k.Key == key).Note ?? "";
                if (doc.AddMissing(Section, key, value, note)) changes.Add($"{key} added={value}");
                continue;
            }
            var cur = have.Trim();
            if (string.Equals(cur, value, StringComparison.OrdinalIgnoreCase)) continue;
            if (doc.Set(Section, key, value)) changes.Add($"{key} {(cur.Length == 0 ? "(blank)" : cur)} -> {(value.Length == 0 ? "(blank)" : value)}");
        }
        return changes.Count > 0;
    }

    /// <summary>[2026-12-14] Netcode keys of <paramref name="folder"/>'s xinput-hook.ini whose value is not the shipped default, read only
    /// (nothing is written). A key missing from the ini is not a difference: the hook then runs its built-in default. Each entry reads
    /// "MicroDupSendMs 0 -> auto". Empty when the ini is missing, or when an operator unlocked netcode (<see cref="LockNetcode"/> off,
    /// then the values are theirs on purpose, unless <paramref name="includeUnlocked"/> asks for them anyway). <paramref name="ignoreExactMath"/> leaves ExactMath out, which a matchmaker ignores too.
    /// Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when the file can't be read.</summary>
    public IReadOnlyList<string> NetcodeDifferences(string folder, bool ignoreExactMath = false, bool includeUnlocked = false)
    {
        if (!LockNetcode && !includeUnlocked) return Array.Empty<string>();
        var path = Path.Combine(folder, IniName);
        if (!File.Exists(path)) return Array.Empty<string>();
        var bytes = CabFileIo.ReadShared(path) ?? throw new IOException("The hook ini can't be read.");
        var doc = IniText.Parse(bytes);
        ApplyNetcodeReset(doc, out var changes, MicroDupSend, SharedInputDelay);
        return changes.Where(c => c.Contains(" -> ", StringComparison.Ordinal)
            && !(ignoreExactMath && c.StartsWith(NetcodeFingerprint.ExactMathKey + " ", StringComparison.Ordinal))).ToList();
    }

    /// <summary>[2026-12-15] One netcode setting of a cab that isn't the shipped template value: the ini key, the plain setting name a player
    /// sees, the value the cab has (null = the line is missing) and the template value.</summary>
    public sealed record NetcodeMismatch(string Key, string Setting, string? Current, string Template);

    /// <summary>[2026-12-15] The plain name of a hook ini key (its label in the hook settings), or the key itself when it has none.</summary>
    public static string SettingName(string key)
    {
        var extra = Extra.FirstOrDefault(k => string.Equals(k.Key, key, StringComparison.OrdinalIgnoreCase)).Label;
        if (!string.IsNullOrWhiteSpace(extra)) return extra;
        var known = Known.FirstOrDefault(k => string.Equals(k.Key, key, StringComparison.OrdinalIgnoreCase)).Label;
        return string.IsNullOrWhiteSpace(known) ? key : known.Split(':')[0];
    }

    /// <summary>
    /// [2026-12-15] Every netcode key of <paramref name="folder"/>'s xinput-hook.ini that is not exactly the shipped template value
    /// (<see cref="NetcodeResetDefaults"/>), read only. Unlike <see cref="NetcodeDifferences"/> this ignores the operator unlock and counts a
    /// missing line as a difference too: every Client start writes every netcode key, so a missing one means the reset didn't run.
    /// The always-on keys (<see cref="HiddenAlwaysOnKeys"/>) are left out: the hook ignores any value for them. Empty when there is no ini
    /// (no hook in that folder). Throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when the file can't be read.
    /// </summary>
    public static IReadOnlyList<NetcodeMismatch> NetcodeMismatches(string folder) => NetcodeMismatches(folder, microDupSend: true);

    /// <summary>Like <see cref="NetcodeMismatches(string)"/>, with the player's micro duplicate send choice (off expects MicroDupSendMs=0).</summary>
    public static IReadOnlyList<NetcodeMismatch> NetcodeMismatches(string folder, bool microDupSend)
        => NetcodeMismatches(folder, microDupSend, sharedInputDelay: false);

    /// <summary>Like <see cref="NetcodeMismatches(string, bool)"/>, with the player's shared input delay choice (off expects SharedInputDelay=0).</summary>
    public static IReadOnlyList<NetcodeMismatch> NetcodeMismatches(string folder, bool microDupSend, bool sharedInputDelay)
    {
        var path = Path.Combine(Path.GetFullPath(folder), IniName);
        if (!File.Exists(path)) return Array.Empty<NetcodeMismatch>();
        var bytes = CabFileIo.ReadShared(path) ?? throw new IOException("The hook ini can't be read.");
        return NetcodeMismatches(IniText.Parse(bytes), microDupSend, sharedInputDelay);
    }

    /// <summary>[2026-12-15] <see cref="NetcodeMismatches(string)"/> for an ini document already read.</summary>
    public static IReadOnlyList<NetcodeMismatch> NetcodeMismatches(IniText doc) => NetcodeMismatches(doc, microDupSend: true);

    /// <summary>Like <see cref="NetcodeMismatches(IniText)"/>, with the player's micro duplicate send choice.</summary>
    public static IReadOnlyList<NetcodeMismatch> NetcodeMismatches(IniText doc, bool microDupSend)
        => NetcodeMismatches(doc, microDupSend, sharedInputDelay: false);

    /// <summary>Like <see cref="NetcodeMismatches(IniText, bool)"/>, with the player's shared input delay choice.</summary>
    public static IReadOnlyList<NetcodeMismatch> NetcodeMismatches(IniText doc, bool microDupSend, bool sharedInputDelay)
    {
        var list = new List<NetcodeMismatch>();
        foreach (var (key, shipped) in NetcodeResetDefaults)
        {
            var value = PlayerResetValue(key, shipped, microDupSend, sharedInputDelay);
            var have = doc.Get(Section, key)?.Trim();
            if (have is not null && string.Equals(have, value, StringComparison.OrdinalIgnoreCase)) continue;
            list.Add(new NetcodeMismatch(key, SettingName(key), have, value));
        }
        return list;
    }

    /// <summary>This Client's mismatch list for <paramref name="folder"/>, using <see cref="MicroDupSend"/> and <see cref="SharedInputDelay"/>.</summary>
    public IReadOnlyList<NetcodeMismatch> FolderNetcodeMismatches(string folder) => NetcodeMismatches(folder, MicroDupSend, SharedInputDelay);

    /// <summary>[2026-12-14] How the check before a cab starts ended: Ok (nothing differs), Reset (the settings differed and were put back) or
    /// CouldNotReset (they differ and the reset couldn't run; <see cref="NetcodeStartCheck.Message"/> says why in one plain line).</summary>
    public enum NetcodeStartState { Ok, Reset, CouldNotReset }

    public sealed record NetcodeStartCheck(NetcodeStartState State, string Message, IReadOnlyList<string> Changes);

    /// <summary>One plain line for the player when the netcode settings differ and can't be put back (a running program, or a locked file).</summary>
    public const string NetcodeBusyMessage = "Your netcode settings aren't the standard settings and couldn't be put back because a program from the game folder is still running, so this cab plays offline until they match. Close it and start the cab again.";
    public const string NetcodeLockedFileMessage = "Your netcode settings aren't the standard settings and couldn't be put back because the settings file is locked or read-only, so this cab plays offline until they match. Close anything that uses it and start the cab again.";

    /// <summary>
    /// [2026-12-14] The check before a cab starts: compares the folder's hook ini netcode keys with the shipped defaults and, when any
    /// differ, puts them back with the same reset every Client start uses (<see cref="EnsureIniKeys(string, bool)"/>). It never touches a
    /// folder that has a program running from it, and never throws: when the reset can't run it says why in <see cref="NetcodeStartCheck.Message"/>.
    /// </summary>
    public NetcodeStartCheck CheckNetcodeBeforeStart(string folder)
    {
        folder = Path.GetFullPath(folder);
        IReadOnlyList<string> diff;
        try { diff = NetcodeDifferences(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(NetcodeStartState.CouldNotReset, NetcodeLockedFileMessage, Array.Empty<string>()); }
        if (diff.Count == 0) return new(NetcodeStartState.Ok, "", Array.Empty<string>());
        if (Busy(folder) is not null) return new(NetcodeStartState.CouldNotReset, NetcodeBusyMessage, diff);
        try
        {
            EnsureIniKeys(folder);
            diff = NetcodeDifferences(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(NetcodeStartState.CouldNotReset, NetcodeLockedFileMessage, diff); }
        return diff.Count == 0
            ? new(NetcodeStartState.Reset, "", LastNetcodeReset)
            : new(NetcodeStartState.CouldNotReset, NetcodeLockedFileMessage, diff);
    }

    /// <summary>[2026-12-14] What the last <see cref="EnsureIniKeys(string, out IniKeysChange, bool)"/> reset ("MicroDupSendMs 0 -> auto"), for the log and the install note. Empty when nothing was reset.</summary>
    public IReadOnlyList<string> LastNetcodeReset { get; private set; } = Array.Empty<string>();

    static string NetcodeResetText(IReadOnlyList<string> reset) =>
        reset.Count == 0 ? "" : " Netcode settings were put back to the defaults (" + string.Join(", ", reset.Take(8)) + (reset.Count > 8 ? $", and {reset.Count - 8} more" : "") + ").";

    /// <summary>Hook ini keys of the old separate overlay window. The hook no longer reads them; the Client removes them (with their
    /// comment line) from a cab's xinput-hook.ini the next time it writes that file.</summary>
    public static readonly string[] RetiredKeys = { "Overlay", "OverlayShow", "OverlayKey", "OverlayPos" };

    /// <summary>[2026-12-12] Marker the Client writes into a cab's xinput-hook.ini once it has switched that cab to the low latency
    /// defaults (LateFrameStart=1, UltraLowDelayRttMs=26, ShortWaitRescueMs=auto). The hook ignores it. With the marker present, the
    /// player's own later choices for these keys are left alone.</summary>
    public const string LowLatencyDefaultsMarker = "ClientLowLatencyDefaultsOn";
    const string LowLatencyDefaultsMarkerNote = "Set by the EXVS2 Client after it switched this cab once to the low latency defaults (LateFrameStart=1, UltraLowDelayRttMs=26, ShortWaitRescueMs=auto). Changing them again stays as you set it.";

    /// <summary>
    /// [2026-12-12] One-time move of an existing xinput-hook.ini to the low latency defaults: an ini without
    /// <see cref="LowLatencyDefaultsMarker"/> gets LateFrameStart=1, UltraLowDelayRttMs=26 and ShortWaitRescueMs=auto where the key
    /// is missing or 0 (or blank). LateFrameStart=2 and any other
    /// value stay as they are. Then the marker is added, so this never runs again for that ini. Every other line stays as it is.
    /// <paramref name="changes"/> lists what changed ("Key old -> new", or "Key added=new"). True when the document changed.
    /// </summary>
    public static bool ApplyLowLatencyDefaults(IniText doc, out List<string> changes)
    {
        var list = new List<string>();
        changes = list;
        if (doc.Get(Section, LowLatencyDefaultsMarker) is not null) return false;
        void Raise(string key, string value, bool addIfMissing)
        {
            var have = doc.Get(Section, key);
            if (have is null)
            {
                if (!addIfMissing) return;
                doc.AddMissing(Section, key, value, Extra.Single(k => k.Key == key).Note);
                list.Add($"{key} added={value}");
                return;
            }
            var cur = have.Trim();
            if (cur.Length != 0 && cur != "0") return;
            if (doc.Set(Section, key, value)) list.Add($"{key} {(cur.Length == 0 ? "(blank)" : cur)} -> {value}");
        }
        Raise("LateFrameStart", "1", addIfMissing: true);
        Raise("UltraLowDelayRttMs", "26", addIfMissing: true);
        Raise("ShortWaitRescueMs", "auto", addIfMissing: true);
        doc.AddMissing(Section, LowLatencyDefaultsMarker, "1", LowLatencyDefaultsMarkerNote);
        return true;
    }

    /// <summary>[2026-12-12] Marker the Client writes into a cab's xinput-hook.ini once it has moved that cab to the 2026-12-12
    /// shipped netcode, latency, recovery and display defaults. The hook ignores it. With the marker present (and not 0), the
    /// player's own later choices for these keys are left alone.</summary>
    public const string Defaults20261212Marker = "ClientHookDefaults20261212";
    const string Defaults20261212MarkerNote = "Set by the EXVS2 Client after it switched this cab once to the 2026-12-12 netcode, latency, recovery and display defaults, so every player starts from the same settings. Changing them again stays as you set it.";

    /// <summary>The 2026-12-12 shipped defaults: key and the value the one-time move writes over whatever the ini had.</summary>
    public static readonly (string Key, string Value)[] Defaults20261212 =
    {
        ("DynamicInputDelay", "1"), ("MinInputDelay", "2"), ("MaxInputDelay", "9"), ("UltraLowDelayRttMs", "26"), ("StallTrigger", "4"),
        ("SmartDelay", "1"), ("SmartDelayMargin", "2"), ("SmartDelayLossMargin", "1"), ("SmartDelayJitter", "100"),
        ("SmartDelayConfirmMs", "1000"), ("SmartDelaySpacingMs", "1000"), ("SmartDelayLower", "0"), ("SmartDelayLowerMs", "2000"),
        ("JitterAwareDelay", "1"), ("JitterDelayPct", "95"), ("AgreedStartDelay", "1"), ("AgreedStartDelayMargin", "2"),
        ("AgreedStartDelayPct", "99"), ("PingProfiles", "1"),
        ("InputRedundancy", "4"), ("InputRedundancyFill", "1"), ("FillOverdueMs", "85"),
        ("EarlyInputSend", "1"), ("EarlySendDelayCredit", "1"), ("ExactMath", "1"),
        ("LateFrameStart", "1"), ("LateFrameStartMarginMs", "2"), ("LateFrameStartMarginMinMs", "1"),
        ("ShortWaitRescueMs", "auto"), ("MicroDupSendMs", "auto"), ("MicroDupOnLossMs", "2"),
        ("FramePacer", "1"), ("FramePacerAlways", "1"), ("TimeSync", "1"), ("SubFrameTimeSync", "1"), ("LowLatencyPresent", "1"),
        ("TeamUpLanRedirect", "1"), ("RelayFallback", "1"), ("StuckResultsRescueMs", "4000"), ("NativeResolution", "1"),
    };

    /// <summary>
    /// [2026-12-12] One-time move of an existing xinput-hook.ini to the 2026-12-12 shipped defaults, so every player is on the same
    /// settings: an ini whose <see cref="Defaults20261212Marker"/> is missing or 0 gets every key in <see cref="Defaults20261212"/>
    /// set to its new value, whatever it was before (a missing key is added with its comment), then the marker is set to 1, so this
    /// never runs again for that ini. HolePunch, Ipv6Direct and FastRoomFail stay forced on by their own rule; VsyncOff and every
    /// other line stay as they are. <paramref name="changes"/> lists what changed ("Key old -> new", or "Key added=new").
    /// True when the document changed.
    /// </summary>
    public static bool ApplyDefaults20261212(IniText doc, out List<string> changes)
    {
        changes = new List<string>();
        if (doc.Get(Section, Defaults20261212Marker) is { } mark && mark.Trim() is { Length: > 0 } m && m != "0") return false;
        foreach (var (key, value) in Defaults20261212)
        {
            if (IsHiddenAlwaysOn(key)) continue;   // [2026-12-13] netcode lock: never written, always on
            var have = doc.Get(Section, key);
            if (have is null)
            {
                var note = Extra.FirstOrDefault(k => k.Key == key).Note ?? Known.FirstOrDefault(k => k.Key == key).Note ?? "";
                doc.AddMissing(Section, key, value, note);
                changes.Add($"{key} added={value}");
                continue;
            }
            var cur = have.Trim();
            if (string.Equals(cur, value, StringComparison.Ordinal)) continue;
            if (doc.Set(Section, key, value)) changes.Add($"{key} {(cur.Length == 0 ? "(blank)" : cur)} -> {value}");
        }
        if (doc.Get(Section, Defaults20261212Marker) is not null) doc.Set(Section, Defaults20261212Marker, "1");
        else doc.AddMissing(Section, Defaults20261212Marker, "1", Defaults20261212MarkerNote);
        return true;
    }

    /// <summary>[2026-12-12] Marker the Client writes into a cab's xinput-hook.ini once it has moved UltraLowDelayRttMs from the first
    /// low latency default (20) to the new one (26). The hook ignores it. With the marker present, the player's own later choices stay.</summary>
    public const string UltraLow26Marker = "ClientUltraLow26On";
    const string UltraLow26MarkerNote = "Set by the EXVS2 Client after it raised UltraLowDelayRttMs from 20 to its new default 26 once. Changing it again stays as you set it.";

    /// <summary>
    /// [2026-12-12] One-time move of UltraLowDelayRttMs to 26 (the hook now keeps 1 frame of input delay up to 26 ms ping and leaves it
    /// above 30 ms). An ini without <see cref="UltraLow26Marker"/> whose UltraLowDelayRttMs is exactly 20 (the first default, which a cab
    /// that already ran the low latency move holds) gets 26; a missing key is added at 26. 0 (off), blank and every other value
    /// (including anything above 26) stay as they are. Then the marker is added, so this never runs again for that ini.
    /// <paramref name="changes"/> lists what changed. True when the document changed (the marker alone counts).
    /// </summary>
    public static bool ApplyUltraLow26(IniText doc, out List<string> changes)
    {
        var list = new List<string>();
        changes = list;
        if (doc.Get(Section, UltraLow26Marker) is not null) return false;
        var have = doc.Get(Section, "UltraLowDelayRttMs");
        if (have is null)
        {
            doc.AddMissing(Section, "UltraLowDelayRttMs", "26", Extra.Single(k => k.Key == "UltraLowDelayRttMs").Note);
            list.Add("UltraLowDelayRttMs added=26");
        }
        else if (have.Trim() == "20" && doc.Set(Section, "UltraLowDelayRttMs", "26")) list.Add("UltraLowDelayRttMs 20 -> 26");
        doc.AddMissing(Section, UltraLow26Marker, "1", UltraLow26MarkerNote);
        return true;
    }

    /// <summary>[2026-12-06] Marker the Client writes once it has applied the ping overlay's new default (on) to a cab's
    /// xinput-hook.ini. The hook ignores it. With the marker present, a player's PingOverlay=0 is left alone.</summary>
    public const string PingOverlayDefaultMarker = "ClientPingOverlayDefaultOn";
    const string PingOverlayDefaultMarkerNote = "Set by the EXVS2 Client after it turned the in-game ping overlay on once (its new default). Turning PingOverlay off again stays off.";

    /// <summary>
    /// [2026-12-06] One-time move to the ping overlay's new default: an ini without <see cref="PingOverlayDefaultMarker"/>
    /// that has PingOverlay=0 (the old default) gets PingOverlay=1, then the marker is added so this never runs again for
    /// that ini. True when the document changed.
    /// </summary>
    public static bool ApplyPingOverlayDefaultOn(IniText doc)
    {
        if (doc.Get(Section, PingOverlayDefaultMarker) is not null) return false;
        var changed = false;
        if (doc.Get(Section, "PingOverlay") is { } have && !Truthy(have)) changed |= doc.Set(Section, "PingOverlay", "1");
        changed |= doc.AddMissing(Section, PingOverlayDefaultMarker, "1", PingOverlayDefaultMarkerNote);
        return changed;
    }

    /// <summary>[2027-01-01] Marker the Client writes once it has moved PingOverlayPos from the old default (tr) to
    /// bottomleft. The hook ignores it. With the marker present, a player who picks tr again keeps tr.</summary>
    public const string PingOverlayPosMigratedMarker = "ClientPingOverlayPosBottomLeft";
    const string PingOverlayPosMigratedMarkerNote = "Set by the EXVS2 Client after it moved the ping overlay from the old top-right default to bottom left once. Choosing top right again stays top right.";

    /// <summary>
    /// [2027-01-01] One-time move of PingOverlayPos: an ini without <see cref="PingOverlayPosMigratedMarker"/> whose
    /// position is missing or tr (the old shipped default) gets bottomleft, then the marker is added so this never
    /// runs again for that ini. tl, bl, br, bc and bottomleft are left alone. True when the document changed.
    /// </summary>
    public static bool ApplyPingOverlayPosBottomLeft(IniText doc)
    {
        if (doc.Get(Section, PingOverlayPosMigratedMarker) is not null) return false;
        var changed = false;
        var have = doc.Get(Section, "PingOverlayPos");
        if (have is null || string.Equals(have.Trim(), "tr", StringComparison.OrdinalIgnoreCase))
            changed |= doc.Set(Section, "PingOverlayPos", "bottomleft");
        changed |= doc.AddMissing(Section, PingOverlayPosMigratedMarker, "1", PingOverlayPosMigratedMarkerNote);
        return changed;
    }

    /// <summary>Marker the Client writes into xinput-hook.ini once it has applied the tester defaults (spike hold, online catch-up
    /// and the in-sync log) to a game folder. The hook ignores it. With the marker present, a tester who turns these off keeps them off.</summary>
    public const string TesterDefaultsMarker = "ClientTesterNetcodeDefaultsOn";
    const string TesterDefaultsMarkerNote = "Set by the EXVS2 Client after it moved this folder to the tester defaults once (spike hold, online catch-up and the in-sync log). Turning them off again stays off.";

    /// <summary>The tester default values: hook ini keys (<see cref="ApplyTesterDefaults"/>) and frametiming ini keys.</summary>
    public const string SpikeHoldMsDefault = "10000", SpikeLowerStepMsDefault = "5000", SpikeRaiseBurstDefault = "0";
    static readonly string[] TesterFrametimingKeys = { "DesyncLog" };   // [0.1.0-pre.8] LogicCatchUp / LogicCatchUpOnline are no longer turned on here (see ApplyLogicCatchUpOffDefaults)

    /// <summary>
    /// One-time move of an existing xinput-hook.ini to the tester defaults: an ini without <see cref="TesterDefaultsMarker"/> gets
    /// JitterHoldMs=10000 and JitterLowerStepMs=5000 where the key is missing or 0, JitterRaiseBurst=0 where it is missing, and then the
    /// marker, so this never runs again for that ini. Values other than 0 are the tester's own and are kept. True when the document changed.
    /// </summary>
    public static bool ApplyTesterDefaults(IniText doc)
    {
        if (doc.Get(Section, TesterDefaultsMarker) is not null) return false;
        var changed = false;
        foreach (var (key, value) in new[] { ("JitterHoldMs", SpikeHoldMsDefault), ("JitterLowerStepMs", SpikeLowerStepMsDefault) })
        {
            var have = doc.Get(Section, key);
            if (have is null) changed |= doc.AddMissing(Section, key, value, Extra.Single(k => k.Key == key).Note);
            else if (have.Trim() is "" or "0") changed |= doc.Set(Section, key, value);
        }
        changed |= doc.AddMissing(Section, "JitterRaiseBurst", SpikeRaiseBurstDefault, Extra.Single(k => k.Key == "JitterRaiseBurst").Note);
        changed |= doc.AddMissing(Section, TesterDefaultsMarker, "1", TesterDefaultsMarkerNote);
        return changed;
    }

    /// <summary>
    /// The frametiming half of the one-time tester move: sets DesyncLog=1 in an existing
    /// exvs2-frametiming.ini (missing keys are added, everything else stays), after a backup. A missing file is left alone
    /// (<see cref="EnsureFrametimingIni"/> writes it with these values). Written as CRLF without a BOM. True when the file changed.
    /// Called only when <see cref="ApplyTesterDefaults"/> has just added the marker, so it runs once per game folder.
    /// </summary>
    bool MoveFrametimingToTesterDefaults(string folder)
    {
        var path = Path.Combine(folder, FrametimingIniName);
        var before = CabFileIo.ReadShared(path);
        if (before is null) return false;
        var doc = IniText.Parse(before);
        var changed = false;
        foreach (var key in TesterFrametimingKeys)
        {
            var have = doc.Get(FrametimingSection, key);
            if (have is null) changed |= doc.AddMissing(FrametimingSection, key, "1", TesterFrametimingNote(key));
            else if (!Truthy(have)) changed |= doc.Set(FrametimingSection, key, "1");
        }
        changed |= ApplyParticleSafeFrametimingDefaults(doc);
        changed |= ApplyLogicCatchUpOffDefaults(doc);   // [0.1.0-pre.8] last, so the tester move never leaves catch-up on
        if (!changed) return false;
        var bytes = doc.ToBytes();
        var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var text = Encoding.UTF8.GetString(bytes, start, bytes.Length - start).Replace("\r\n", "\n").Replace("\n", "\r\n");
        return CommitFile(folder, path, new UTF8Encoding(false).GetBytes(text), "Before tester defaults");
    }

    const string FrametimingSection = "frametiming";

    static string TesterFrametimingNote(string key) =>
        "1 = write a once-a-second game-state check CSV (h_core and h_full) so cabs can be compared; 0 = off. On by default.";

    /// <summary>Marker the Client writes into exvs2-frametiming.ini once it has applied the particle-safe defaults. The hook ignores it.
    /// With the marker present, a player who turns these off keeps them off.</summary>
    public const string ParticleSafeDefaultsMarker = "ClientParticleSafeDefaultsOn";
    const string ParticleSafeDefaultsMarkerNote = "Set by the EXVS2 Client after it applied the particle-safe defaults once (SkipStages=none, LogicCatchUpEffectBegin=3). Values you change afterwards are kept.";
    const string SkipStagesSafeDefault = "none", EffectBeginSafeDefault = "3";
    const string SkipStagesOldDefault = "23";
    /// <summary>[0.1.0-pre.8] SkipMethod written when the key is missing. The hook uses 2 when the key is missing, so 2 keeps what the
    /// file already does.</summary>
    const string SkipMethodMissingDefault = "2";
    const string SkipStagesNote = "none = skip only the screen update (default). 23 dropped the render submit and hid particles with SkipMethod=2. Leave at none.";
    const string SkipMethodNote = "How a skipped picture is done. 0 = no present-skip (the cab draws every frame; safe). 2 = no-vsync present (the picture is still presented, only the vsync wait is dropped). A missing SkipMethod or 1 also means no present-skip.";
    const string EffectBeginNote = "How effects (particles) are handled on a catch-up step. 3 = run the full effect begin after each catch-up step (default; particles stay correct). 0 = off (particles can go missing during catch-up). Leave at 3.";

    /// <summary>
    /// One-time move of an existing exvs2-frametiming.ini to the particle-safe defaults: SkipStages=23 becomes none,
    /// and a missing LogicCatchUpEffectBegin (or SkipStages / SkipMethod) is added. [0.1.0-pre.8] An existing SkipMethod is
    /// never changed (pre.6/pre.7 turned SkipMethod=0 into 2; 0 is no present-skip, which is safe). A missing SkipMethod is
    /// added as 2, the value the hook uses when the key is missing. Any other value is the player's own and is kept. A marker is written so this never runs again for that
    /// file. True when the document changed.
    /// </summary>
    public static bool ApplyParticleSafeFrametimingDefaults(IniText doc)
    {
        if (doc.Get(FrametimingSection, ParticleSafeDefaultsMarker) is not null) return false;
        var changed = false;
        var stages = doc.Get(FrametimingSection, "SkipStages");
        if (stages is null) changed |= doc.AddMissing(FrametimingSection, "SkipStages", SkipStagesSafeDefault, SkipStagesNote);
        else if (string.Equals(stages.Trim(), SkipStagesOldDefault, StringComparison.OrdinalIgnoreCase))
            changed |= doc.Set(FrametimingSection, "SkipStages", SkipStagesSafeDefault);
        if (doc.Get(FrametimingSection, "SkipMethod") is null)
            changed |= doc.AddMissing(FrametimingSection, "SkipMethod", SkipMethodMissingDefault, SkipMethodNote);   // [0.1.0-pre.8] never rewrites an existing value
        changed |= doc.AddMissing(FrametimingSection, "LogicCatchUpEffectBegin", EffectBeginSafeDefault, EffectBeginNote);
        changed |= doc.AddMissing(FrametimingSection, ParticleSafeDefaultsMarker, "1", ParticleSafeDefaultsMarkerNote);
        return changed;
    }

    /// <summary>
    /// The file half of the one-time particle-safe move: applies <see cref="ApplyParticleSafeFrametimingDefaults"/> to an
    /// existing exvs2-frametiming.ini after a backup. A missing file is left alone (<see cref="EnsureFrametimingIni"/>
    /// writes it with these values). Written as CRLF without a BOM. True when the file changed.
    /// </summary>
    bool MoveFrametimingToParticleSafeDefaults(string folder) => MoveFrametimingToParticleSafeDefaults(folder, out _, out _);

    /// <summary>[0.1.0-pre.8] Like <see cref="MoveFrametimingToParticleSafeDefaults(string)"/>, and reports which one-time moves changed the
    /// file. The particle-safe move and the logic catch-up off move are written together, so the file is backed up once.</summary>
    bool MoveFrametimingToParticleSafeDefaults(string folder, out bool particleSafe, out bool catchUpOff)
    {
        particleSafe = false;
        catchUpOff = false;
        var path = Path.Combine(folder, FrametimingIniName);
        var before = CabFileIo.ReadShared(path);
        if (before is null) return false;
        var doc = IniText.Parse(before);
        particleSafe = ApplyParticleSafeFrametimingDefaults(doc);
        catchUpOff = ApplyLogicCatchUpOffDefaults(doc);
        if (!particleSafe && !catchUpOff) return false;
        WriteFrametimingDoc(folder, path, doc, particleSafe ? "Before particle-safe defaults" : "Before logic catch-up off");
        return true;
    }

    /// <summary>[0.1.0-pre.8] Marker the Client writes into exvs2-frametiming.ini once it has turned logic catch-up off (LogicCatchUp=0,
    /// LogicCatchUpOnline=0) until a hook fix for the white flashes lands. The hook ignores it. With the marker present, a player who turns
    /// catch-up on again keeps it on.</summary>
    public const string LogicCatchUpOffMarker = "ClientLogicCatchUpOff";
    const string LogicCatchUpOffMarkerNote = "Set by the EXVS2 Client after it turned logic catch-up off once (LogicCatchUp=0, LogicCatchUpOnline=0) while a hook fix for white flashes is pending. Turning catch-up on again stays on.";
    static readonly string[] LogicCatchUpKeys = { "LogicCatchUp", "LogicCatchUpOnline" };

    /// <summary>
    /// [0.1.0-pre.8] One-time move of an existing exvs2-frametiming.ini to logic catch-up off: an ini without
    /// <see cref="LogicCatchUpOffMarker"/> gets LogicCatchUp=0 and LogicCatchUpOnline=0 (a missing key is added as 0), then the marker, so
    /// this never runs again for that file. LogicCatchUpEffectBegin and every other value are left alone. True when the document changed.
    /// </summary>
    public static bool ApplyLogicCatchUpOffDefaults(IniText doc)
    {
        if (doc.Get(FrametimingSection, LogicCatchUpOffMarker) is not null) return false;
        var changed = false;
        foreach (var key in LogicCatchUpKeys)
        {
            var have = doc.Get(FrametimingSection, key);
            if (have is null) changed |= doc.AddMissing(FrametimingSection, key, "0", LogicCatchUpOffNote(key));
            else if (Truthy(have)) changed |= doc.Set(FrametimingSection, key, "0");
        }
        changed |= doc.AddMissing(FrametimingSection, LogicCatchUpOffMarker, "1", LogicCatchUpOffMarkerNote);
        return changed;
    }

    static string LogicCatchUpOffNote(string key) => key == "LogicCatchUp"
        ? "1 = when the cab is behind, catch up by running extra game-logic steps; 0 = off. Off by default until a hook fix for white flashes lands."
        : "1 = also catch up in an online match, only when every peer already has the next frame of input (never predicts). 0 = offline only. Off by default until a hook fix for white flashes lands.";

    /// <summary>[0.1.0-pre.8] What an existing exvs2-frametiming.ini update changed, for the install note.</summary>
    static string FrametimingUpdateText(bool particleSafe, bool catchUpOff)
    {
        var parts = new List<string>();
        if (particleSafe) parts.Add("moved to the particle-safe defaults (SkipStages=none, LogicCatchUpEffectBegin=3)");
        if (catchUpOff) parts.Add("logic catch-up turned off (LogicCatchUp=0, LogicCatchUpOnline=0)");
        return string.Join("; ", parts) + ".";
    }

    void WriteFrametimingDoc(string folder, string path, IniText doc, string snapshotNote)
    {
        var bytes = doc.ToBytes();
        var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var text = Encoding.UTF8.GetString(bytes, start, bytes.Length - start).Replace("\r\n", "\n").Replace("\n", "\r\n");
        CommitFile(folder, path, new UTF8Encoding(false).GetBytes(text), snapshotNote);
    }

    /// <summary>
    /// Writes <paramref name="next"/> only when it differs from the file on disk (a UTF-8 BOM and CR/LF do not count).
    /// The previous bytes replace <c>path.bak</c>. A same-contents write does not snapshot and does not back up.
    /// </summary>
    bool CommitFile(string folder, string path, byte[] next, string snapshotNote)
    {
        if (File.Exists(path))
        {
            var before = File.ReadAllBytes(path);
            if (SidecarBackup.Same(before, next)) return false;
            Catalog?.Snapshot(folder, path, force: false, move: false, note: snapshotNote);
        }
        return SidecarBackup.WriteIfChanged(path, next);
    }

    /// <summary>The ping overlay keys that the Patches page can set on every cab at once.</summary>
    public static readonly string[] PingOverlayKeys = Extra.Select(k => k.Key).Where(k => k.StartsWith("PingOverlay", StringComparison.Ordinal)).ToArray();

    private readonly ICabRunningCheck _running;
    private readonly string _shippedDir;
    private readonly Func<DateTime> _now;

    public HookDllSettings(ICabRunningCheck? running = null, string? shippedDir = null, Func<DateTime>? now = null)
    {
        _running = running ?? new CabRunningCheck();
        _shippedDir = shippedDir ?? DefaultShippedDir;
        _now = now ?? (() => DateTime.Now);
    }

    /// <summary>Optional catalog of timestamped hook and config copies under exvs2-backups/. When set, an existing different hook is moved there (never deleted) before a new one is written.</summary>
    public FolderBackups? Catalog { get; set; }

    /// <summary>[2026-12-08] One plain line per cab that <see cref="AutoInstallAll"/> moved to the 2026-12-08 hook defaults
    /// (the Client logs them). Cleared at the start of each AutoInstallAll.</summary>
    public List<string> DefaultsMigrationNotes { get; } = new();

    /// <summary>[2026-12-02 item 15] True (default): the <see cref="NetcodeProfile"/> keys are written on install and can't be
    /// changed. False only when the operator ticks Advanced › Unlock netcode settings.</summary>
    public bool LockNetcode { get; set; } = true;

    /// <summary>Hook ini key for the second send of each input. The hook treats 0 as off.</summary>
    public const string MicroDupSendKey = "MicroDupSendMs";

    /// <summary>True (default): every start writes <see cref="MicroDupSendKey"/>=auto. False: every start writes 0, and the
    /// netcode check accepts that off value. Every other netcode key is still reset.</summary>
    public bool MicroDupSend { get; set; } = true;

    /// <summary>The ini value for the current <see cref="MicroDupSend"/> choice: auto when on, 0 when off.</summary>
    public string MicroDupSendIniValue => MicroDupSend ? "auto" : "0";

    /// <summary>True when <paramref name="key"/> is the micro duplicate send switch.</summary>
    public static bool IsMicroDupSendKey(string key) => string.Equals(key, MicroDupSendKey, StringComparison.OrdinalIgnoreCase);

    /// <summary>Hook ini key for shared input delay. The hook treats 0 as off.</summary>
    public const string SharedInputDelayKey = "SharedInputDelay";

    /// <summary>False (default): every start writes <see cref="SharedInputDelayKey"/>=0. True: every start writes 1, and the
    /// netcode check accepts that on value. Every other netcode key is still reset.</summary>
    public bool SharedInputDelay { get; set; } = false;

    /// <summary>The ini value for the current <see cref="SharedInputDelay"/> choice: 1 when on, 0 when off.</summary>
    public string SharedInputDelayIniValue => SharedInputDelay ? "1" : "0";

    /// <summary>True when <paramref name="key"/> is the shared input delay switch.</summary>
    public static bool IsSharedInputDelayKey(string key) => string.Equals(key, SharedInputDelayKey, StringComparison.OrdinalIgnoreCase);

    /// <summary>True for a netcode key the player can change in Hook settings without unlocking netcode.</summary>
    public static bool IsPlayerNetcodeToggleKey(string key) => IsMicroDupSendKey(key) || IsSharedInputDelayKey(key);

    /// <summary>The reset value for one netcode key, using the player's optional-toggle choices.</summary>
    static string PlayerResetValue(string key, string shipped, bool microDupSend, bool sharedInputDelay)
    {
        if (IsMicroDupSendKey(key) && !microDupSend) return "0";
        if (IsSharedInputDelayKey(key)) return sharedInputDelay ? "1" : "0";
        return shipped;
    }

    /// <summary>The reset table for this Client: shipped defaults, except the player's optional netcode toggles.</summary>
    public IReadOnlyList<(string Key, string Value)> ResetDefaults =>
        NetcodeResetDefaults.Select(d => (d.Key, PlayerResetValue(d.Key, d.Value, MicroDupSend, SharedInputDelay))).ToList();

    public string ShippedDirectory => _shippedDir;
    public string ShippedDll => Path.Combine(_shippedDir, ExeFingerprints.HookDllName);
    public bool HasShipped => File.Exists(ShippedDll);

    public HookDllOptions Read(string folder)
    {
        var ini = Path.Combine(folder, IniName);
        IniText? doc = null;
        try { if (File.Exists(ini)) doc = IniText.Parse(File.ReadAllBytes(ini)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        bool On(string key) => doc?.Get(Section, key) is not { } v || Truthy(v);
        string? ver = null;
        try { if (HasShipped) ver = ReadShippedVersion(File.ReadAllText(Path.Combine(_shippedDir, "VERSION.txt"))); } catch (IOException) { }
        HookSettingState Setting((string Key, string Label, string Note, string Default, string Kind) k) =>
            new(k.Key, k.Label, k.Note, doc?.Get(Section, k.Key) ?? k.Default, k.Kind, k.Default, Choices.TryGetValue(k.Key, out var opts) ? opts : null);
        return new HookDllOptions(File.Exists(Path.Combine(folder, ExeFingerprints.HookDllName)), doc is not null, On("Enabled"),
            Known.Select(k => new HookPatchState(k.Key, k.Label, k.Note, IsHiddenAlwaysOn(k.Key) || On(k.Key))).ToList(),
            Extra.Where(k => !IsHiddenScalerKey(k.Key) && !IsHeldKey(k.Key)).Select(Setting).ToList(), HasShipped, ver);
    }

    /// <summary>[2026-12-05] The hook is installed and on and a free play session never ends (FreePlayNoEnd or FreePlayNoLimit on): the cab
    /// then plays on after a loss without a card read, so the stand-in LM keeps that player's name (LmBootSettings.KeepNamesOnLeave).</summary>
    public static bool KeepsPlaying(HookDllOptions o) =>
        o.DllPresent && o.Enabled
        && (o.Patches.Any(p => p.Key == "FreePlayNoEnd" && p.On)
            || o.Settings.Any(x => x.Key == "FreePlayNoLimit" && Truthy(x.Value)));

    /// <summary>The DLL's own words: 0 / false / no / off are off, anything else is on.</summary>
    public static bool Truthy(string v)
    {
        v = v.Trim().ToLowerInvariant();
        return !(v.StartsWith('0') || v.StartsWith("false") || v.StartsWith("no") || v.StartsWith("off"));
    }

    private string? Busy(string folder) => _running.RunningIn(folder) ?? CabRunningCheck.ProgramRunningFrom(folder);

    /// <summary>
    /// [2026-12-04 0.1.0-pre.1] The window size and 3D render scale (the scaler) is not finished, so the Client hides it: it is not
    /// listed in the hook options, the card editor or the setup wizard, and the Client only ever writes its off defaults
    /// (0, 0, 100). Values a player already has in an ini are never changed or removed. Set this to true to show them again.
    /// </summary>
    public static readonly bool ShowScalerSettings = false;
    public static readonly string[] ScalerKeys = { "WindowScaleWidth", "WindowScaleHeight", "RenderScale", "NativeResolution" };
    public static bool IsHiddenScalerKey(string key) => !ShowScalerSettings && ScalerKeys.Contains(key, StringComparer.Ordinal);
    static string ScalerOffValue(string key) => key == "RenderScale" ? "100" : key == "NativeResolution" ? "1" : "0";   // [2026-12-12] NativeResolution is on (1) by default

    /// <summary>
    /// [2026-12-08] Hook timing keys that stay at their off values until they are decided: the Client lists them in every ini
    /// (template and key backfill) but does not offer them in Settings, and only ever writes their off values. A value a player
    /// already has in an ini is never changed or removed.
    /// </summary>
    public static readonly string[] HeldKeys = { "LateFrameStartMarginMs" };   // [2026-12-12] LateFrameStart is no longer held: on (1) by default
    public static bool IsHeldKey(string key) => HeldKeys.Contains(key, StringComparer.Ordinal);
    static string HeldOffValue(string key) => key == "LateFrameStartMarginMs" ? "2" : "0";

    /// <summary>[2026-12-12] ShortWaitRescueMs: auto (follow the match ping profile), or a whole number 0-10.</summary>
    public static string NormalizeShortWaitRescue(string value)
    {
        if (value.Length == 0 || string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase)) return "auto";
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < 0 || n > 10)
            throw new GameFolderException("ShortWaitRescueMs is auto or a number from 0 to 10.");
        return n.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>[2026-12-12] MicroDupSendMs: auto (follow the match ping profile), or a whole number 0-8.</summary>
    public static string NormalizeMicroDupSend(string value)
    {
        if (value.Length == 0 || string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase)) return "auto";
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < 0 || n > 8)
            throw new GameFolderException("MicroDupSendMs is auto or a number from 0 to 8.");
        return n.ToString(CultureInfo.InvariantCulture);
    }

    public static bool IsKnownKey(string key) =>
        key == "Enabled" || Known.Any(k => k.Key == key) || Extra.Any(k => k.Key == key);

    /// <summary>Checks one hook ini key and value and returns the value as written (trimmed; choices in their own case; numbers plain).
    /// Throws <see cref="GameFolderException"/> for an unknown key or a value the hook would not accept.</summary>
    public static string Normalize(string key, string value)
    {
        if (!IsKnownKey(key)) throw new GameFolderException($"Unknown hook setting '{key}'.");
        value = (value ?? "").Trim().Replace("\r", "").Replace("\n", "");
        if (IsHiddenScalerKey(key) && value != ScalerOffValue(key)) throw new GameFolderException("Window size and 3D render scale are not available yet.");
        if (IsHeldKey(key) && value != HeldOffValue(key)) throw new GameFolderException("That hook setting is not available yet.");
        if (key == "ShortWaitRescueMs") return NormalizeShortWaitRescue(value);
        if (key == "MicroDupSendMs") return NormalizeMicroDupSend(value);
        if (value.Length > 128) throw new GameFolderException("That hook setting is too long.");
        if ((key == "InputRedundancy" || key.EndsWith(".InputRedundancy", StringComparison.Ordinal)) && value.Length > 0)
        {
            if (!int.TryParse(value, out var n) || n < 0 || n > 4) throw new GameFolderException("InputRedundancy is 0 (off) to 4.");
            value = n.ToString();
        }
        if (Choices.TryGetValue(key, out var allowed) && value.Length > 0)
        {
            var hit = allowed.FirstOrDefault(a => string.Equals(a, value, StringComparison.OrdinalIgnoreCase))
                ?? throw new GameFolderException($"{key} is one of: {string.Join(", ", allowed)}.");
            value = hit;
        }
        if (Ranges.TryGetValue(key, out var range) && value.Length > 0)
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) || m < range.Min || m > range.Max)
                throw new GameFolderException($"{key} must be a number from {range.Min} to {range.Max}.");
            value = m.ToString(CultureInfo.InvariantCulture);
        }
        return value;
    }

    /// <summary>Turns one patch, Enabled, or an on/off hook setting on or off in the folder's xinput-hook.ini. Backs the ini up first.</summary>
    public string Set(string folder, string key, bool on) => SetValue(folder, key, on ? "1" : "0");

    /// <summary>Writes one known hook ini key (patch, flag, number or text). Backs the ini up first. The cab reads it when it starts.</summary>
    public string SetValue(string folder, string key, string value)
    {
        value = Normalize(key, value);
        if (IsHiddenAlwaysOn(key) && !Truthy(value)) throw new GameFolderException(NetcodeAlwaysOnMessage);   // [2026-12-13] netcode lock
        if (IsAlwaysOn(key)) value = "1";   // [2026-12-10] HolePunch, Ipv6Direct and FastRoomFail are always on
        if (LockNetcode && IsMicroDupSendKey(key))
        {
            if (!string.Equals(MicroDupSendIniValue, value, StringComparison.OrdinalIgnoreCase))
                throw new GameFolderException(NetcodeLockedMessage);
        }
        else if (LockNetcode && IsSharedInputDelayKey(key))
        {
            if (!string.Equals(SharedInputDelayIniValue, value, StringComparison.OrdinalIgnoreCase))
                throw new GameFolderException(NetcodeLockedMessage);
        }
        else if (LockNetcode && TryLockedValue(key, out var locked) && !string.Equals(locked, value, StringComparison.OrdinalIgnoreCase))
            throw new GameFolderException(NetcodeLockedMessage);
        var ini = Path.Combine(folder, IniName);
        var before = CabFileIo.ReadShared(ini);
        var doc = before is null ? IniText.Parse(Encoding.ASCII.GetBytes(DefaultIni(lockNetcode: LockNetcode))) : IniText.Parse(before);
        if (before is null && LockNetcode && !MicroDupSend) doc.Set(Section, MicroDupSendKey, "0");
        if (before is null && LockNetcode && SharedInputDelay) doc.Set(Section, SharedInputDelayKey, "1");
        ApplyPingOverlayDefaultOn(doc);   // before the player's own value, so turning the overlay off here stays off
        ApplyPingOverlayPosBottomLeft(doc);   // same rule: migrate tr once, then the player's own PingOverlayPos below wins
        ApplyDefaults20261208(doc, out _);   // [2026-12-08] same rule: the one-time move first, then the player's own value below wins
        ApplyInputDelayDefaults(doc, out _);   // [2026-12-08] input delay defaults: same rule
        ApplyFastRoomFailDefaultOn(doc, out _);   // [2026-12-10] FastRoomFail: same rule
        ApplyHolePunchIpv6DefaultOn(doc, out _);   // [2026-12-10] HolePunch and Ipv6Direct: same rule
        ApplyLowLatencyDefaults(doc, out _);   // [2026-12-12] low latency defaults: same rule
        ApplyUltraLow26(doc, out _);   // [2026-12-12] UltraLowDelayRttMs 26: same rule
        ApplyDefaults20261212(doc, out _);   // [2026-12-12] shipped defaults: same rule
        var firstTesterMove = before is not null && doc.Get(Section, TesterDefaultsMarker) is null;
        if (before is not null) ApplyTesterDefaults(doc);   // same rule for the spike hold: the player's own value written below wins
        doc.Set(Section, key, value);
        DropRetiredKeys(doc);
        ApplyNetcodeLock(doc, out _);   // [2026-12-13] the delay netcode line is never kept
        var after = CrlfNoBom(doc.ToBytes());   // [2026-12-08] a saved hook ini is always CRLF without BOM
        if (before is not null && SidecarBackup.Same(before, after)) return $"{key} was already {value}.";
        try
        {
            if (!CommitFile(folder, ini, after, "Before hook ini change")) return $"{key} was already {value}.";
            if (firstTesterMove) MoveFrametimingToTesterDefaults(folder);
            MoveFrametimingToParticleSafeDefaults(folder);
        }
        catch (Exception ex) when (CabFileIo.IsLock(ex))
        {
            throw new GameFolderException(CabFileIo.LockedMessage(IniName));
        }
        return $"{key} is {value} in {IniName}" + (before is null ? " (created)" : " (backed up first)") + ". The cab reads it when it starts.";
    }

    /// <summary>[2026-12-08] Hook ini bytes as CRLF without BOM. Line content is unchanged; only a UTF-8 BOM and bare LF
    /// line endings (an ini saved by a Linux editor) are fixed.</summary>
    public static byte[] CrlfNoBom(byte[] bytes)
    {
        var start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var text = Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\r", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>One result per cab folder when a hook key is written to every cab at once.</summary>
    public sealed record SetAllResult(string Folder, bool Ok, string Message);

    /// <summary>
    /// Writes one known hook ini key to every cab folder's xinput-hook.ini (each backed up first; a missing ini is created
    /// from <see cref="DefaultIni"/>). A locked netcode key or a value the hook would not accept is refused before any cab
    /// is written. A folder that can't be written (locked file, missing) is reported and the others still get it. Running
    /// cabs read it when they restart.
    /// </summary>
    public IReadOnlyList<SetAllResult> SetEverywhere(IEnumerable<(string Name, string Path)> folders, string key, string value)
    {
        if (!IsKnownKey(key)) throw new GameFolderException($"Unknown hook setting '{key}'.");
        value = Normalize(key, value);   // a bad value is the same for every cab: refuse it before writing any
        if (IsHiddenAlwaysOn(key) && !Truthy(value)) throw new GameFolderException(NetcodeAlwaysOnMessage);   // [2026-12-13] netcode lock
        if (LockNetcode && IsMicroDupSendKey(key))
        {
            if (!string.Equals(MicroDupSendIniValue, value, StringComparison.OrdinalIgnoreCase))
                throw new GameFolderException(NetcodeLockedMessage);
        }
        else if (LockNetcode && IsSharedInputDelayKey(key))
        {
            if (!string.Equals(SharedInputDelayIniValue, value, StringComparison.OrdinalIgnoreCase))
                throw new GameFolderException(NetcodeLockedMessage);
        }
        else if (LockNetcode && TryLockedValue(key, out var locked) && !string.Equals(locked, value, StringComparison.OrdinalIgnoreCase))
            throw new GameFolderException(NetcodeLockedMessage);
        var list = new List<SetAllResult>();
        foreach (var (name, path) in folders)
        {
            if (!Directory.Exists(path)) { list.Add(new(name, false, "Folder not found.")); continue; }
            try { list.Add(new(name, true, SetValue(path, key, value))); }
            catch (GameFolderException ex) { list.Add(new(name, false, ex.Message)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { list.Add(new(name, false, ex.Message)); }
        }
        return list;
    }

    /// <summary>Copies the hook DLL that ships with this Client into the folder (an existing different DLL is backed up), and
    /// writes the default ini (all patches on) if there is none. The exe is never touched.</summary>
    public string Install(string folder, IReadOnlyDictionary<string, bool>? switches = null)
    {
        if (!HasShipped) throw new GameFolderException($"This Client has no hook DLL to install ({ShippedDirName}\\{ExeFingerprints.HookDllName} is missing next to exvs2-client.exe).");
        if (Busy(folder) is { } why) throw new GameFolderException("Close the cab first: " + why + ".");
        if (!File.Exists(Path.Combine(folder, Exvs2.CardServer.Local.Parity.ExactExeRunningCheck.CabExe))) throw new GameFolderException($"{Exvs2.CardServer.Local.Parity.ExactExeRunningCheck.CabExe} isn't in this folder.");
        var dst = Path.Combine(folder, ExeFingerprints.HookDllName);
        var src = File.ReadAllBytes(ShippedDll);
        var notes = new List<string>();
        if (File.Exists(dst))
        {
            var cur = File.ReadAllBytes(dst);
            if (cur.AsSpan().SequenceEqual(src)) notes.Add("The hook DLL was already this version.");
            else
            {
                // One sidecar, overwritten when this DLL is different. The catalog copy is separate and is not a file next to the exe.
                var bakNote = Path.GetFileName(SidecarBackup.PathOf(dst));
                if (Catalog?.Snapshot(folder, dst, force: true, move: true, note: "Replaced by Client hook") is { } moved)
                    bakNote = moved.RelPath;
                else if (File.Exists(dst))
                    SidecarBackup.Atomic(SidecarBackup.PathOf(dst), File.ReadAllBytes(dst));
                CabFileIo.ReplaceWithRetry(dst, src);
                notes.Add($"The old {ExeFingerprints.HookDllName} was backed up as {bakNote}.");
            }
        }
        SnapshotOtherHooks(folder);
        if (notes.Count == 0 || !notes[0].StartsWith("The hook DLL was already"))
        {
            if (!File.Exists(dst))
            {
                CabFileIo.ReplaceWithRetry(dst, src);
                notes.Insert(0, $"Installed {ExeFingerprints.HookDllName}.");
            }
        }
        var ini = Path.Combine(folder, IniName);
        if (!File.Exists(ini))
        {
            File.WriteAllText(ini, DefaultIni(switches, LockNetcode), Encoding.ASCII);
            ApplyPlayerNetcodeChoicesToIni(folder);
            notes.Add(switches is null || switches.Values.All(v => v) ? $"Wrote {IniName} with every patch on." : $"Wrote {IniName} with {OnText(switches)}.");
        }
        else if (EnsureIniKeys(folder, out var iniChange) && IniKeysChangeText(iniChange) is { Length: > 0 } iniNote)
            notes.Add(iniNote + NetcodeResetText(LastNetcodeReset));
        if (EnsureFrametimingIni(folder))
            notes.Add($"Wrote {FrametimingIniName} with smoother frame timing on (HalfRateDraw, VariableRate, SkipStages=none and LogicCatchUpEffectBegin=3) and logic catch-up off.");
        else
        {
            var frametimingUpdated = MoveFrametimingToParticleSafeDefaults(folder, out var particleSafe, out var catchUpOff);
            if (frametimingUpdated)
                notes.Add($"Updated {FrametimingIniName}: " + FrametimingUpdateText(particleSafe, catchUpOff) + " Your other values were kept.");
        }
        notes.Add("The cab reads it when it starts; xinput-hook.log in this folder shows what was patched.");
        return string.Join(" ", notes);
    }

    /// <summary>True when a cab (or the game exe) is running from <paramref name="folder"/>, so the hook file must not be replaced.</summary>
    public bool FolderIsRunning(string folder) => Busy(folder) is not null;

    /// <summary>
    /// Adds any missing hook ini keys at their built-in defaults, with a one-line comment, using the file's
    /// existing line endings when it already has some (new files are CRLF). Existing values are not changed.
    /// Keys the hook no longer reads (<see cref="RetiredKeys"/>) are removed with their comment line, unless
    /// <paramref name="dropRetired"/> is false (a kept test hook may still read them).
    /// The previous ini is renamed first when anything is added. True when the file changed.
    /// </summary>
    public bool EnsureIniKeys(string folder, bool dropRetired = true) => EnsureIniKeys(folder, out _, dropRetired);

    /// <summary>[2026-12-08] What <see cref="EnsureIniKeys(string, out IniKeysChange, bool)"/> did to an existing ini, so the
    /// install message says what really happened (keys added, old keys removed, or values brought up to date).</summary>
    [Flags]
    public enum IniKeysChange { None = 0, Added = 1, Removed = 2, Updated = 4, Written = 8 }

    /// <summary>One sentence for an install note that matches <paramref name="change"/> (empty when nothing changed).</summary>
    public static string IniKeysChangeText(IniKeysChange change)
    {
        var added = change.HasFlag(IniKeysChange.Added);
        var removed = change.HasFlag(IniKeysChange.Removed);
        if (added && removed) return $"Missing {IniName} keys were added at their built-in defaults and old keys the hook no longer reads were removed (existing values were kept).";
        if (added) return $"Missing {IniName} keys were added at their built-in defaults (existing values were kept).";
        if (removed) return $"Old {IniName} keys the hook no longer reads were removed (your other values were kept).";
        if (change.HasFlag(IniKeysChange.Updated)) return $"{IniName} was brought up to date with this Client's defaults.";
        return "";
    }

    public bool EnsureIniKeys(string folder, out IniKeysChange change, bool dropRetired = true)
    {
        change = IniKeysChange.None;
        LastNetcodeReset = Array.Empty<string>();
        folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, IniName);
        if (!File.Exists(path))
        {
            File.WriteAllText(path, DefaultIni(lockNetcode: LockNetcode), Encoding.ASCII);
            ApplyPlayerNetcodeChoicesToIni(folder);
            MoveFrametimingToParticleSafeDefaults(folder);
            change = IniKeysChange.Written;
            return true;
        }
        var doc = IniText.Parse(File.ReadAllBytes(path));
        var updated = false;
        var added = false;
        var removed = false;
        var firstTesterMove = doc.Get(Section, TesterDefaultsMarker) is null;
        updated |= ApplyTesterDefaults(doc);   // before AddMissing so a present 0 is raised once; later changes stay
        added |= doc.AddMissing(Section, "Enabled", "1", "1 = the hook runs; 0 = the DLL changes nothing.");
        foreach (var k in Known)
            if (!IsHiddenAlwaysOn(k.Key)) added |= doc.AddMissing(Section, k.Key, RecommendedDefault(k.Key, "1"), k.Note);
        foreach (var k in Extra)
            added |= doc.AddMissing(Section, k.Key, RecommendedDefault(k.Key, k.Default), k.Note);
        updated |= ApplyPingOverlayDefaultOn(doc);
        updated |= ApplyPingOverlayPosBottomLeft(doc);   // [2027-01-01] tr / missing -> bottomleft once; later tr stays
        updated |= ApplyDefaults20261208(doc, out _);   // [2026-12-08] one-time move; callers reach here only for a closed cab
        updated |= ApplyInputDelayDefaults(doc, out _);   // [2026-12-08] input delay defaults, one-time move
        updated |= ApplyFastRoomFailDefaultOn(doc, out _);   // [2026-12-10] FastRoomFail on once, one-time move
        updated |= ApplyHolePunchIpv6DefaultOn(doc, out _);   // [2026-12-10] HolePunch and Ipv6Direct on once, one-time move
        updated |= ApplyLowLatencyDefaults(doc, out _);   // [2026-12-12] low latency defaults, one-time move
        updated |= ApplyUltraLow26(doc, out _);   // [2026-12-12] UltraLowDelayRttMs 20 -> 26, one-time move
        updated |= ApplyDefaults20261212(doc, out _);   // [2026-12-12] shipped netcode/latency/recovery/display defaults, one-time move
        if (LockNetcode)
            foreach (var (k, v) in NetcodeProfile)
                if (doc.Get(Section, k) is { } have && !string.Equals(have.Trim(), v, StringComparison.Ordinal)) updated |= doc.Set(Section, k, v);
        var netcodeReset = new List<string>();
        if (LockNetcode)   // [2026-12-14] every start: every other netcode key goes back to the shipped default too (an operator who unlocked netcode keeps their own values)
            updated |= ApplyNetcodeReset(doc, out netcodeReset, MicroDupSend, SharedInputDelay);
        LastNetcodeReset = netcodeReset;
        if (dropRetired) removed |= DropRetiredKeys(doc);
        updated |= ApplyNetcodeLock(doc, out _);   // [2026-12-13] netcode lock: the delay netcode line is removed (hook built-in on)
        var changed = added || removed || updated;
        change = (added ? IniKeysChange.Added : 0) | (removed ? IniKeysChange.Removed : 0) | (updated ? IniKeysChange.Updated : 0);
        if (!changed || !CommitFile(folder, path, doc.ToBytes(), "Before hook ini keys added"))
        {
            // Same settings as the file already has (line endings and a BOM do not count): do not write and do not back up.
            change = IniKeysChange.None;
            LastNetcodeReset = Array.Empty<string>();
            MoveFrametimingToParticleSafeDefaults(folder);
            return false;
        }
        if (firstTesterMove) MoveFrametimingToTesterDefaults(folder);
        MoveFrametimingToParticleSafeDefaults(folder);
        return true;
    }

    /// <summary>Writes the player's optional netcode choices into a newly created ini. No-op when both toggles are at the shipped defaults.</summary>
    void ApplyPlayerNetcodeChoicesToIni(string folder)
    {
        if (!LockNetcode || (MicroDupSend && !SharedInputDelay)) return;
        var path = Path.Combine(folder, IniName);
        if (!File.Exists(path)) return;
        var doc = IniText.Parse(File.ReadAllBytes(path));
        var changed = false;
        if (!MicroDupSend && !string.Equals(doc.Get(Section, MicroDupSendKey)?.Trim(), "0", StringComparison.OrdinalIgnoreCase))
        {
            doc.Set(Section, MicroDupSendKey, "0");
            changed = true;
        }
        if (SharedInputDelay && !string.Equals(doc.Get(Section, SharedInputDelayKey)?.Trim(), "1", StringComparison.OrdinalIgnoreCase))
        {
            doc.Set(Section, SharedInputDelayKey, "1");
            changed = true;
        }
        if (changed) File.WriteAllBytes(path, CrlfNoBom(doc.ToBytes()));
    }

    /// <summary>Removes <see cref="RetiredKeys"/> and the "; Key: ..." comment above each. True when the document changed.</summary>
    static bool DropRetiredKeys(IniText doc)
    {
        var changed = false;
        foreach (var k in RetiredKeys) changed |= doc.RemoveWithComment(Section, k);
        return changed;
    }

    /// <summary>
    /// Installs or updates the shipped hook in every game folder that is not running, and backfills missing ini keys.
    /// Running folders are skipped (never touch a live process or delete its hook).
    /// </summary>
    public IReadOnlyList<(string Folder, AutoResult? Result, string? Skip)> AutoInstallAll(IEnumerable<string> folders, HookTrust? trust = null)
    {
        var list = new List<(string, AutoResult?, string?)>();
        DefaultsMigrationNotes.Clear();
        foreach (var raw in folders)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var folder = Path.GetFullPath(raw);
            if (!Directory.Exists(folder)) continue;
            try { if (MigrateDefaults20261208(folder) is { } moved) DefaultsMigrationNotes.Add(moved); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (!HasShipped) { list.Add((folder, null, "This Client has no bundled hook DLL.")); continue; }
            list.Add((folder, AutoInstall(folder, trust: trust), null));
        }
        return list;
    }

    /// <summary>[2026-11-20 auto-install] What happened to one folder: installed / already / updated (an older EXVS2 hook, official or
    /// a test build, was backed up first) / replaced (a DLL that isn't ours was backed up first) / kept-test (a test-hook override) / skipped (cab running, no cab exe, nothing shipped) / error.</summary>
    public sealed record AutoResult(string State, string Message, bool KeptIni);

    /// <summary>
    /// [2026-11-20 auto-install] The hook DLL for a folder that was just added (Setup or Game folders), all patches on.
    /// Never throws: a running cab, a missing cab exe or a Client without the DLL is "skipped" with the reason. The exe is
    /// never touched; a DLL that isn't ours is renamed first (never deleted); an existing xinput-hook.ini (the player's switches) is kept and missing keys are added.
    /// </summary>
    public AutoResult AutoInstall(string folder, IReadOnlyDictionary<string, bool>? switches = null, HookTrust? trust = null)
    {
        if (!HasShipped) return new("skipped", $"Patches not installed: this Client has no hook DLL ({ShippedDirName}\\{ExeFingerprints.HookDllName} is missing).", false);
        if (Busy(folder) is { } why) return new("skipped", $"Patches not installed: the game in this folder is running ({why}). Close it, then press Install the hook.", false);
        LastNetcodeReset = Array.Empty<string>();
        var dst = Path.Combine(folder, ExeFingerprints.HookDllName);
        var hadIni = File.Exists(Path.Combine(folder, IniName));
        string state = "installed";
        try
        {
            if (File.Exists(dst))
            {
                var cur = File.ReadAllBytes(dst);
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(cur)).ToLowerInvariant();
                if (trust?.DevOverride(hash) == true)
                {
                    string tail;
                    if (!hadIni)
                    {
                        File.WriteAllText(Path.Combine(folder, IniName), DefaultIni(switches, LockNetcode), Encoding.ASCII);
                        ApplyPlayerNetcodeChoicesToIni(folder);
                        tail = switches is null || switches.Values.All(v => v) ? $" Wrote {IniName} with every patch on." : $" Wrote {IniName} with {OnText(switches)}.";
                    }
                    else
                        tail = EnsureIniKeys(folder, out var keptChange, dropRetired: false) && IniKeysChangeText(keptChange) is { Length: > 0 } keptNote
                            ? " " + keptNote + NetcodeResetText(LastNetcodeReset)
                            : $" Your {IniName} switches were kept.";
                    if (EnsureFrametimingIni(folder))
                        tail += $" Wrote {FrametimingIniName} with smoother frame timing on (HalfRateDraw, VariableRate, SkipStages=none and LogicCatchUpEffectBegin=3) and logic catch-up off.";
                    else
                    {
                        var frametimingUpdated = MoveFrametimingToParticleSafeDefaults(folder, out var particleSafe, out var catchUpOff);
                        if (frametimingUpdated)
                            tail += $"Updated {FrametimingIniName}: " + FrametimingUpdateText(particleSafe, catchUpOff) + " Your other values were kept.";
                    }
                    return new("kept-test", HookTrust.KeptTestHook(hash) + tail, hadIni);
                }
                state = cur.AsSpan().SequenceEqual(File.ReadAllBytes(ShippedDll)) ? "already"
                    : (ExeFingerprints.KnownHookDllSha256.Contains(hash) || ExeFingerprints.RetiredHookDllSha256.Contains(hash) || ExeFingerprints.LooksLikeExvs2Hook(cur)) ? "updated" : "replaced";
            }
            Install(folder, switches);
            var lead = state switch
            {
                "already" => "Patches already installed (hook DLL is this version).",
                "updated" => "Patches updated. An older EXVS2 hook was here; it was backed up first.",
                "replaced" => $"Patches installed. A different {ExeFingerprints.HookDllName} that isn't the EXVS2 hook was here; it was backed up first.",
                _ => "Patches installed (hook DLL).",
            };
            return new(state, lead + (hadIni ? $" Your {IniName} switches were kept." : switches is null || switches.Values.All(v => v) ? $" Wrote {IniName} with every patch on." : $" Wrote {IniName} with {OnText(switches)}.") + NetcodeResetText(LastNetcodeReset) + " The game reads it when it starts.", hadIni);
        }
        catch (GameFolderException ex) { return new("skipped", "Patches not installed: " + ex.Message, hadIni); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new("error", "Patches not installed: " + ex.Message, hadIni); }
    }

    /// <summary>"only Partner queue and Free play on" style text for a picked set.</summary>
    private static string OnText(IReadOnlyDictionary<string, bool> sw)
    {
        var on = Known.Where(k => sw.GetValueOrDefault(k.Key, true)).Select(k => k.Label.Split(':')[0]).ToList();
        return on.Count == 0 ? "every patch off" : "only " + string.Join(", ", on) + " on";
    }

    /// <summary>The ini a new folder gets, listing every hook key. <paramref name="switches"/> null = the three patches on; a missing patch key = on. Other keys use the DLL built-in default.</summary>
    void SnapshotOtherHooks(string folder)
    {
        if (Catalog is null || !Directory.Exists(folder)) return;
        foreach (var path in Directory.GetFiles(folder, "*.dll"))
        {
            var name = Path.GetFileName(path);
            if (name.Equals(ExeFingerprints.HookDllName, StringComparison.OrdinalIgnoreCase)) continue;
            if (!FolderBackups.IsProxyDll(name)) continue;
            try { Catalog.Snapshot(folder, path, force: false, move: false, note: "Other hook or proxy DLL"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or GameFolderException) { }
        }
    }


    /// <summary>
    /// Writes <see cref="FrametimingIniName"/> at the hook 1.3.1 built-in defaults when the file is missing.
    /// An existing file is never changed (missing keys are also left alone). True when a new file was written.
    /// </summary>
    public bool EnsureFrametimingIni(string folder)
    {
        var path = Path.Combine(folder, FrametimingIniName);
        if (File.Exists(path)) return false;
        File.WriteAllText(path, DefaultFrametimingIni(), Encoding.ASCII);
        return true;
    }

    /// <summary>The exvs2-frametiming.ini a new folder gets. Smoothing matches the hook 1.3.1 built-in defaults (real smoothing on; Enabled=0 turns the module off). Online catch-up and the once-a-second game-state check log are on. CRLF, no BOM.</summary>
    public static string DefaultFrametimingIni()
    {
        var sb = new StringBuilder();
        void L(string t) => sb.Append(t).Append("\r\n");
        L("[frametiming]");
        L("; exvs2-frametiming.ini for hook 1.3.1. Enabled=0 turns the whole frame-timing module off.");
        L("; With no file, or a missing key, the hook uses its own built-in value for that key.");
        L("Enabled=1");
        L("; Stop the per-frame CSV after this many minutes (the summary keeps updating); 0 = no limit.");
        L("MaxCsvMinutes=15");
        L("; 1 = skip a drawn present when the cab falls behind so game logic stays at 60 steps/s; 0 = off. On by default since hook 1.3.1.");
        L("HalfRateDraw=1");
        L("; Test only: 1 = always draw every other frame (30 fps picture, full-speed game). 0 = off (default).");
        L("DrawCap30=0");
        L("; none = skip only the screen update (default). 23 dropped the render submit and hid particles with SkipMethod=2. Leave at none.");
        L("SkipStages=none");
        L("; Frames after start-up before any skipping (600 = about 10 s).");
        L("WarmupFrames=600");
        L("; 1 = skip presents only after a few seconds of steady battle (never in menus, loading or cut-ins). 0 = whenever HalfRateDraw would skip.");
        L("SkipOnlyInBattle=1");
        L("; 1 = variable picture rate: draw up to 60 pictures/s; when behind, hold a steady 30 pictures/s until caught up; game logic stays at 60 steps/s. 0 = off. On by default since hook 1.3.1.");
        L("VariableRate=1");
        L("; VariableRate: normal lowest picture rate (10-60, default 20).");
        L("VariableRateMinFps=20");
        L("; VariableRate: skip a present only when the game is behind by at least this many milliseconds (default 8).");
        L("VariableRateBehindMs=8");
        L("; VariableRate: 1 = when more than one frame behind, catch up with real presents. 0 = off (default). Always off in an online match.");
        L("VariableRateCatchUp=0");
        L("; Test only: forced picture-rate dips. 0 = off (default). Always off in an online match.");
        L("DipMode=0");
        L("DipFps=45");
        L("DipDelayMs=25");
        L("DipDelayUnskippable=0");
        L("DipEverySec=10");
        L("DipLengthSec=3");
        L("; 1 = in an online match, keep plain present-skip configured (dips, the 30 fps cap, stage skip and catch-up stay off). A present-skip is still blocked while peers are connected (hang guard) unless AllowOnlineSkipM2=1. 0 = online is logging only. On by default since hook 1.3.1.");
        L("AllowOnlineSkip=1");
        L("; TEST ONLY: 1 = with AllowOnlineSkip=1, DipMode dips also run in online matches. 0 = off (default).");
        L("AllowOnlineDipTest=0");
        L(string.Concat("; SkipMethod: ", SkipMethodNote));
        L("SkipMethod=2");
        L("HangDump=0");
        L("HangDumpFull=0");
        L("MaxConsecutiveSkips=1");
        L("MaxBehindFrames=3");
        L("; 1 = SkipMethod=2 may skip (no-vsync) while peers are connected. 0 = off (default). Leave off unless testing.");
        L("AllowOnlineSkipM2=0");
        L("; 1 = write a once-a-second game-state check CSV (h_core and h_full) so cabs can be compared; 0 = off. On by default.");
        L("DesyncLog=1");
        L("DesyncEveryFrame=0");
        L("StallCatchUp=0");
        L("StallCatchUpPct=50");
        L("FdDiag=0");
        L("FdDiagDivider=0");
        L(string.Concat("; LogicCatchUp: ", LogicCatchUpOffNote("LogicCatchUp")));
        L("LogicCatchUp=0");
        L(string.Concat("; LogicCatchUpOnline: ", LogicCatchUpOffNote("LogicCatchUpOnline")));
        L("LogicCatchUpOnline=0");
        L("LogicCatchUpProbe=0");
        L("; How effects (particles) are handled on a catch-up step. 3 = run the full effect begin after each catch-up step (default; particles stay correct). 0 = off (particles can go missing during catch-up). Leave at 3.");
        L("LogicCatchUpEffectBegin=3");
        L(string.Concat("; ", ParticleSafeDefaultsMarker, ": ", ParticleSafeDefaultsMarkerNote));
        L(string.Concat(ParticleSafeDefaultsMarker, "=1"));
        L(string.Concat("; ", LogicCatchUpOffMarker, ": ", LogicCatchUpOffMarkerNote));
        L(string.Concat(LogicCatchUpOffMarker, "=1"));
        L("LoadLight=0");
        L("LoadLightHoldMs=2000");
        var text = sb.ToString();
        if (text.Contains("'")) throw new InvalidOperationException("frametiming comments must not use apostrophes.");
        return text;
    }

        public static string DefaultIni(IReadOnlyDictionary<string, bool>? switches = null, bool lockNetcode = true)
    {
        // [2026-12-02 items 14-16] the shared netcode profile wins over a per-player switch while it's locked
        string V(string k) => lockNetcode && NetcodeProfile.TryGetValue(k, out var p) ? p : switches is null || switches.GetValueOrDefault(k, true) ? "1" : "0";
        var sb = new StringBuilder();
        sb.Append("; EXVS2 hook DLL (XINPUT9_1_0.dll) options. 1 = on, 0 = off unless a comment says otherwise. Read when the cab starts.\r\n");
        sb.Append("; Every site is checked against the exact original bytes first; if one doesn't match, nothing is patched (see xinput-hook.log).\r\n");
        sb.Append("; Every hook setting is listed here at its built-in default. New experimental switches start off.\r\n");
        sb.Append("[hook]\r\n");
        sb.Append("Enabled=1\r\n");
        sb.Append($"; PairKeepSearching: when a pair's search ends without a battle, the leader keeps searching instead of the PARTNER prompt.\r\n");
        sb.Append($"PairKeepSearching={V("PairKeepSearching")}\r\n");
        sb.Append($"; FreePlayNoEnd: a win or loss never ends free play.\r\n");
        sb.Append($"FreePlayNoEnd={V("FreePlayNoEnd")}\r\n");
        sb.Append("; Improved delay netcode is always on for every player (built into the hook; there is no setting for it).\r\n");
        foreach (var k in Extra)
        {
            sb.Append($"; {k.Key}: {k.Note}\r\n");
            sb.Append($"{k.Key}={(lockNetcode ? RecommendedDefault(k.Key, k.Default) : OverlayDefaults.GetValueOrDefault(k.Key, k.Default))}\r\n");
        }
        sb.Append($"; {PingOverlayDefaultMarker}: {PingOverlayDefaultMarkerNote}\r\n");
        sb.Append($"{PingOverlayDefaultMarker}=1\r\n");
        sb.Append($"; {PingOverlayPosMigratedMarker}: {PingOverlayPosMigratedMarkerNote}\r\n");
        sb.Append($"{PingOverlayPosMigratedMarker}=1\r\n");
        sb.Append($"; {TesterDefaultsMarker}: {TesterDefaultsMarkerNote}\r\n");
        sb.Append($"{TesterDefaultsMarker}=1\r\n");
        sb.Append($"; {Defaults20261208Marker}: {Defaults20261208MarkerNote}\r\n");
        sb.Append($"{Defaults20261208Marker}=1\r\n");
        sb.Append($"; {InputDelayDefaultsMarker}: {InputDelayDefaultsMarkerNote}\r\n");
        sb.Append($"{InputDelayDefaultsMarker}=1\r\n");
        sb.Append($"; {LowLatencyDefaultsMarker}: {LowLatencyDefaultsMarkerNote}\r\n");
        sb.Append($"{LowLatencyDefaultsMarker}=1\r\n");
        sb.Append($"; {UltraLow26Marker}: {UltraLow26MarkerNote}\r\n");
        sb.Append($"{UltraLow26Marker}=1\r\n");
        sb.Append($"; {Defaults20261212Marker}: {Defaults20261212MarkerNote}\r\n");
        sb.Append($"{Defaults20261212Marker}=1\r\n");
        return sb.ToString();
    }
}

