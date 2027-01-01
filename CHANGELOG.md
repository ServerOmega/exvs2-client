# Changelog

All notable changes to the EXVS2 Client are listed here.
The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the Client uses [Semantic Versioning](https://semver.org/spec/v2.0.0.html).
Releases before 0.1.0-pre.6 are described on the [GitHub Releases page](https://github.com/ServerOmega/exvs2-client/releases).

## [Unreleased]

### Fixed

- **Wired Ethernet with Hyper-V is no longer reported as Wi-Fi:** a PC on a cable, with Wi-Fi switched off and Hyper-V virtual adapters installed, was shown as Wi-Fi in Network diagnostics and sent to the matchmaker as Wi-Fi, so wired-only searches skipped it. The Client now follows a Hyper-V switch to the network card actually bound to it. A switched-off Wi-Fi adapter, or a Wi-Fi Direct virtual adapter, is not treated as that card. A Default Switch or internal switch uses the adapter that carries this PC's default route. Network diagnostics names the switch and the card it judged by, so you can check the result.

### Changed

- **In-game ping overlay feed includes player names:** while a cab is in a live room, the Client writes each human peer's card or player name from the room roster into `xinput-hook-overlay.ini` as `nameN=` lines. Existing `peerN=` fields stay in the same order so older hooks still parse the file. CPU seats stay unlabeled here (the hook shows CPU), and a hidden or unknown name is left empty (the hook falls back to P1-P4). Names keep UTF-8, drop newlines, `=` and control characters, and are capped at 24 characters.
- **Ping overlay default position is bottom left:** new installs and the shipped hook ini template use `PingOverlayPos=bottomleft` (next to FREE PLAY). Top left, top right, bottom left, bottom right and bottom center stay selectable. On Client start, an existing cab whose position is still the old default `tr`, or missing, is moved to `bottomleft` once. After that, choosing top right again stays. Other saved positions are left alone. The every-launch netcode reset still leaves overlay settings untouched.
- **Event mode defaults to the weekday rotation again:** new installs, and configs with no event section, use a different EVENT rule each day (Monday Dual Select, Tuesday Score Battle, Wednesday Attack Score Battle, Thursday Attack Boost, Friday 1 on 1 all costs, Saturday EX Mugen Shooting, Sunday Unlimited EX Burst). Existing installs that still have the untouched daily 1-on-1 default are switched back to that rotation once. Custom event settings are kept, and Settings > Event mode can still choose the same rule every day, including daily 1-on-1.
- **Netcode settings are checked before a cab starts:** right before a cab starts, the Client compares its netcode settings with the defaults and puts back any that differ. If it can't (a program from the game folder is still running, or the settings file is locked), the cab still starts and the Start result says so in one plain line, so you know to close that program and start again.
- **Searching tells you when different netcode settings keep you from finding players:** while a card is searching, if its cab's netcode settings aren't the defaults, a line at the top of the page says so and what to do ("Close the game and start it again from the Client to fix them."). Matchmakers that say they are keeping you apart from some players for this reason get a line too.
- **Current room names the cause when a player couldn't connect:** when other players couldn't connect to you, the banner ("Trouble connecting" or "Match didn't start") and the "Why" line now say why when the Client is sure: "because this PC has no IPv6", "because your router didn't open the game port automatically", "because your router changed your game port", or a mix of these. For another player whose own Client reported no IPv6, it says their PC has no IPv6. If the Client can't tell, the general wording stays. The "Why" line no longer ends in a double period.

### Added

- **Watch a replay with the official LM:** the Replays page Watch button checks the replay, puts it first in the official LM and cab replay lists (the old list is backed up), writes a one-shot `lm_auto_replay.flag` next to `vsac29_Release_LM.exe`, and starts that LM. The replay should start automatically in the LM window. If it doesn't, open Replay → Local in the LM and pick the first entry. Watch refuses while a cab is running, and it does not change the saved LM setting. Official LM replay playback needs hook 1.3.19 or newer (`LmExactMath`).

- **A ban puts every cab offline:** when the matchmaking server says this card or this PC is banned or timed out, every cab this Client manages plays offline, including cabs that are already running and cabs started later. The ban banner stays, and a red banner says the reason (and when a timeout ends). A failed ban check does not change that. When a later check says the ban is over, the ban offline mode is cleared so cabs can go online again. The netcode settings offline mode is separate: clearing one does not clear the other.

- **Keep the built-in LM on when another LM is on the LAN:** Settings → LM has a switch, off by default, that lets the built-in stand-in LM start and stay running even if another LM is announcing on the same local network. A cab that hears two LMs can still show error 21-11.

- **Keep a pair connected after practice:** Settings > Hook, under Fixes, has a switch that keeps a paired team's connection while they search again after practice. It is on by default, and a missing key in the cab's xinput-hook.ini means on. Turning it off is kept.

- **Shared input delay:** Settings > Hook, under Advanced, has a switch that is off by default. On, every cab in the match plays at the highest input delay any of them picked. Off, this cab keeps its own delay. Players with it on and players with it off can still match each other.

- **Players page: filter note:** when another player has a filter on and your connection does not meet it (for example they only match wired players and you are on Wi-Fi), their row now says "You can't connect to this player because of a filter." The Client asks the matchmaking server about your own players with your server key, so it only shows on servers that support this; the filter itself is never shown and is not on the public player list.

## [0.1.0-pre.23] - 2027-01-01

### Added

- **Hook 1.3.21:** bundled in place of 1.3.20. Adds a compact named ping overlay at the bottom-left (FREE PLAY credit line) by default, official LM auto-replay when Watch starts a replay, optional `MicroDupSendMs=0` and `SharedInputDelay` toggles, opt-in packet timing diagnostics (`PairTimingDiagnostics=0` by default), and connection/protocol hardening.
- **Replay Watch flow:** clicking Watch on a replay launches the official LM and lists that match first with one-shot auto-replay.
- **Hook settings toggles:** players can now toggle micro duplicate sends (on by default) and shared input delay (off by default) in Settings > Hook, and their choice is preserved across launches.
- **Ping overlay:** sends peer names to the hook overlay and defaults to the bottom-left position (with a one-time migration from the old top-right default).

### Fixed

- **Wired Ethernet detection with Hyper-V:** machines with Hyper-V virtual switches installed now report wired Ethernet correctly instead of Wi-Fi.
- **Networking on VPN and virtual adapters:** preserved router leases and cab/LM addressing across network changes.
- **Ban handling:** every cab now goes offline when the server ban check reports blocked.
- **Medium player cards:** separated card labels so they no longer overlap.
- **Event rotation:** restored the weekday EVENT rotation as the default.

### Compatibility

- Hook **1.3.20** (from 0.1.0-pre.22), **1.3.19** (from 0.1.0-pre.21), and older official hooks remain official, so players on earlier Clients can still play online together.
## [0.1.0-pre.14] - 2026-12-14

### Changed

- **Current room explains a failed practice prepare:** when a match doesn't start while the game is preparing it (before loading) and no player can be named, Current room now says how the game's own connection check ended in one plain line: it timed out, no packets came through, or a game stopped the check. A player is still only named when the matchmaker or your own cab is sure.
- **Netcode settings reset on every start:** each time the Client starts a cab, every netcode setting in its xinput-hook.ini (second send of each input, input redundancy, smart delay, ping profiles, time sync, frame pacer, late frame start, short wait rescue, relay and hole punch, and the rest of the delay and send settings) goes back to the shipped default, so a leftover value from an old test or an old Client no longer makes a match laggier. Display, window, overlay, controller and card settings are not touched. These settings now show as locked in Settings > Hook, the same as the other shared netcode settings.

### Compatibility

- Hook 1.3.13 is unchanged, so players on 0.1.0-pre.13 and 0.1.0-pre.14 are matched together.

## [0.1.0-pre.13] - 2026-12-14

### Added

- **Hook 1.3.13:** bundled in place of 1.3.11. Your pad is read closer to the start of each frame, raw input from sticks is handed over right away, a button tap shorter than one frame is no longer lost, and the stick is sampled fresh when the game reads it. Duplicate input packets are much smaller (about 40 bytes instead of the whole packet), so matches use less upload. In the Mid ping profile the input delay never drops below what the ping can carry. A live check makes sure every cab in a match is still in sync, with a notice in the in-game overlay and in the Client if a match goes out of sync. A rescue brings the search screen back when it stays black after results. Keyboard keys no longer reach the game while another window is in front. Play replaces your cab's hook with 1.3.13 when the cab is closed.
- **Español and Português:** the web UI can now be shown in Spanish or Portuguese (machine-translated for now, so corrections are welcome). Pick it in the language menu, or let the Client follow your browser's language.
- **New Home:** a wider two-column Home with a compact status strip at the top. In Customize you can drag the cards into the order you like (with the mouse or the arrow keys), and Reset layout puts them back. The Client's window remembers its size and position.
- **Cabs page, tidied up:** a status strip, one card per cab, an Add cab menu and tabs across the top (Cabs, Cards, Seat map, Arrange windows, Advanced). Each cab's settings are split into Play, Controls, Card & Network and Advanced. Each cab card shows its game folder; click it, or use ... > Open folder, to open it in your file manager.
- **Who's in each custom room:** Custom rooms has a Players tab that lists everyone in each room, grouped by room, with your own room first. On the Players page, your own custom room shows as a "Room" chip.
- **Profile tab in Stats:** Stats opens on a new Profile tab. In My card > Player settings, your profile now shows right on the page instead of in a pop-up, and Player settings is listed above Customize.
- **Players page:** each player's real class and grade (worked out from their rate, so not everyone shows the same badge) and a new Level column. The Server column says "Your server", "Cross-server" or "Not linked" after the server's name, with a one-line legend. The page refreshes much more lightly and fits any window width: tables stay inside their card, and a very narrow window shows one card per player.
- **Real names on Leaderboards:** every pilot is listed by their real name, with favorite suit, class and suit rank filled in, even for cards that switched off "Show player level" in the game (that setting still works in the game itself).
- **Manage my keys on the Master list:** see and revoke the keys your address holds on a server. When a server is full, the Master list says so in one plain line and waits instead of retrying over and over.
- **Better Settings search:** it searches the real pages, copes with typos, synonyms and your language, lists each cab's settings under Cabs, and works from the keyboard.
- **Continuation notes after paired matches:** after a match with a human partner, the Client reads only the new lines of that cab's own hook log for a few minutes and writes short notes to its log for five events: the practice mediator shutting down or closing, the game redoing or committing to the entry, and the practice error step. Each event is counted once. Nothing is sent anywhere and no raw log text is kept. It is on by default; turn it off under Settings with "Read existing hook continuation diagnostics after paired matches". Thanks to ahhlun for the original change.
- **More network facts in exported logs:** system-info.txt now lists the Windows Firewall state per profile, whether the connection is on a Public or Private network, the network adapters that are up (only the address range is shown, never the address) and any VPN adapter, and says so when no LM traffic log exists because the LM heard nothing.
- **"No IPv6" tag in Current room:** when a player had trouble connecting and their PC has no IPv6, a small "No IPv6" tag appears next to their name, for everyone in the room. Your Client tells your matchmaking server a yes or no (never an address). Players on an older Client or server simply show no tag.
- **"Ping too high" in Current room:** when the game itself refused to start a match because the ping to a player was over its limit, that player gets a "Ping too high" tag and the card says so in one line, with the rough ping. Finished rooms keep the game's pre-battle ping in the Game ping column. Your Client also tells your matchmaking server those pings, so a newer server stops putting the same far-apart players in rooms that can never start.
- **Suit usage for any server:** Stats > Suit usage now has the same Server menu as Leaderboards: All servers (every server on your server list added together), each server on your list by the name you see there, This Client (the cards on this PC) and My card. Servers that are too old, down or short of data say so in one line. Suit usage on a server counts the online battles of the cards players shared with it, so a server needs the matching matchmaker update before it shows numbers.
- **More hook options:** Settings > Hook now has a Controls section at the top (keyboard only when the game is in front, keep very short button taps, fresher DirectInput sticks, fresher stick and keyboard reads), after-match rescues and an out-of-sync warning under Fixes, and netcode tuning and logs in the collapsed Advanced section. Each has a one-line hint, and every default matches the bundled hook.

### Changed

- **Clearer disconnect reasons in Current room:** each seat gets one sentence saying whether the player lost connection, couldn't connect, left, or was part of a pair that split up. Router advice is shown only for your own seat, and only when there is a reason to think your router is involved.
- **Room card counts only real waits:** the room card and the summary after a match count only the lag waits the hook couldn't rescue, and differences in input delay between players are shown as plain information instead of a warning.
- **Clearer "the cab can't reach the LM" banner:** the Client now checks first whether the game ever contacted it. If it did not (the game is stuck loading, on a black screen, or held by security software), the banner says so in one line and tells you to close the game and press Play again. Only when the game did reach the Client but the LM heard nothing does it talk about a firewall or VPN: it names vsac29_Release.exe and exvs2-client.exe, on both Private and Public networks, and says to turn off any VPN. It no longer says the cab reached the card server unless it really did.
- **Improved delay netcode is always on:** it is the same for every player, so it can no longer be turned off. The Client removes its old on/off line from each cab's xinput-hook.ini when it starts, and the bundled hook ignores an off value.
- **An out-of-date Client plays offline:** when a newer Client release is out (for example 0.1.0-pre.14 while you are on 0.1.0-pre.13), or your matchmaking server says your Client is too old, online play turns off until you update. The banner across the top says so and has the Update button right there. Cabs you start while it is off get no online matchmaking, and the Cabs page and Play say "Online play is off because this Client is out of date." Offline play, including Local Match through the stand-in LM, keeps working. A cab that is already running keeps its connection until you close it. Updating clears it. Developer and test builds are not held back by the release check.
- **Linux AppImage window:** the Client's own window now runs on a small built-in Chromium window (Electron) instead of WebKitGTK, so it no longer opens black or feels slow on NVIDIA + Wayland. Closing it, the tray icon and a second launch work as before, and Settings › This PC can still open the web UI in your browser instead. Windows is unchanged.

### Fixed

- **Linux: controls bind with your own stick:** on Linux the Client now reads controllers itself, so Controls shows your stick (a Razer Panthera, an Xbox pad, a PlayStation pad) and Bind captures the same button numbers the game uses, in any browser. Before, Linux only had the browser's pad test, and a Razer Panthera showed "not bindable" on some buttons (and Circle bound as the wrong button). If Linux won't let the Client read a controller, Controls says so and the browser test still works. Firefox's own 19-button layout for such a stick is also numbered correctly now.
- **Linux: fight stick buttons are no longer scrambled:** Proton only gives the game a raw controller for PlayStation 4, PlayStation 5 and Switch Pro pads; a Razer Panthera or other fight stick went through a layer that renumbered its buttons (Cross 1, Circle 2, Square 3 ...), so Start, Coin / Card and Test landed on the wrong buttons. When the Client starts a Proton or umu cab it now asks Proton to use the stick directly (`PROTON_ENABLE_HIDRAW`, filled in for each connected non-Xbox stick Linux lets the game open), unless you already set `PROTON_ENABLE_HIDRAW`, `PROTON_DISABLE_HIDRAW` or `PROTON_PREFER_SDL`. If Linux won't let the game open the stick, Controls numbers it the way the game will see it and says so in one line.

### Compatibility

- Once your matchmaking server has the matching update, everyone needs 0.1.0-pre.13 to be matched together. The server only puts players in a room when their cabs run the same hook build, and this release ships hook 1.3.13. Players on 0.1.0-pre.12 can still play, but they are not matched with players on 0.1.0-pre.13 until they update, and their in-app updater offers this release.
- Suit usage for a server, the "No IPv6" and "Ping too high" tags, player levels, real names on community boards and Manage my keys need a matchmaking server with the matching update. Without it, those parts look as before.

## [0.1.0-pre.12] - 2026-12-12

### Added

- **Hook 1.3.11:** bundled in place of 1.3.10. It starts each frame later so your pad is read closer to when the frame is shown, lets a very fast connection use 1 frame of input delay, rescues short input waits so fewer frames stall, and queues fewer frames before they reach your display. It also fixes loading stalls when a player connects over a mix of local and internet addresses. Play replaces 1.3.10 with 1.3.11 when the cab is closed.
- **Pick one server on the Leaderboards tab:** the Server menu lists "All servers" first (still the default), then every server on your server list by the name you see there. Pick a server and its own board loads right then, so the page opens as fast as before. If that server can't be reached or doesn't share its board, you get one plain line saying so.
- **"Use this server" on the Master list tab:** a listed server that is already on your server list now has a Use this server button, or says Active when it is the one in use, so you can switch without going to the Server tab. A server that needs an invite code says so.
- **Who had trouble, and why:** when a room fails to start or a player drops out, Current room now names the player and says why in plain words, on the banner and on that player's row: "never joined", "never connected to the relay", "couldn't be reached", "stopped responding" or "is on an older hook". A player is only named when the matchmaker or your own cab is sure, so one bad moment never blames the wrong person. The words stay on the finished room after you search again. This needs a matchmaking server with the matching update; without it, your own cab's view still names players it couldn't hear.
- **Help for your own connection:** if the matchmaker could not reach your game port, the room card says so in one line and recommends enabling IPv6 (when your PC has none), turning on UPnP, or forwarding your UDP port. While you are on the relay and your PC has no IPv6, a short tip says that IPv6 or UPnP lets other players reach you directly. If a player's router isn't letting connections through, everyone in the room sees "Port closed" or "Port changed" next to that player's name, so nobody has to guess who has the bad network setup. Only that player is told how to fix it; no addresses or port numbers are ever shown.
- **Show access code:** in Cabs > Cards in cabs, each cab card and each saved card has a Show access code button. It asks first, then shows the full code with Copy and Hide. It works only on the PC running the Client, and the code is never kept in the page.

### Changed

- **VSync on box:** each cab's Graphics tab now has a "VSync on" box instead of "Vsync off". Checked means VSync is on. VSync is still off by default, and each cab keeps the VSync setting it already had.
- **Lower-latency hook defaults:** new xinput-hook.ini files turn on late frame start (LateFrameStart=1, which starts each frame later so the pad is read closer to when the frame is shown) and let online battles on a very fast connection (ping up to 26 ms) use 1 frame of input delay (UltraLowDelayRttMs=26; it goes back to 2 frames or more above 30 ms). ShortWaitRescueMs stays at auto. An existing cab's xinput-hook.ini is switched to these once (a cab that was already switched to 20 ms by an earlier test build is raised to 26 once; a value you chose yourself after the switch, such as 0 or 30, stays), the next time the Client checks it while the cab is closed (the ini is backed up first); changing any of them by hand afterwards stays as you set it. LateFrameStart=2 is kept. None of these is a switch in Hook settings.
- **Everyone on the same settings:** the first time the Client checks a closed cab, it moves that cab's xinput-hook.ini once to the shared netcode, latency, recovery and display defaults (the ini is backed up first). The shared netcode profile now also includes sub-frame time sync. After the one-time move, any setting you change by hand stays as you set it.
- **Native resolution on by default:** the game starts at your screen's native resolution. Existing cabs get it with the one-time move above.
- **Play repairs a cab's LM address:** if a cab has no usable LM address, the Client writes the stand-in LM's address into the cab's lmnfig.ini (with a backup) instead of refusing Play with "no LM address yet". Fix does the same for the cab Play just refused, and only says "Fixed" when Play would now pass.

### Compatibility

- Once your matchmaking server has the matching update, everyone needs 0.1.0-pre.12 to be matched together. The server only puts players in a room when their cabs run the same hook build, and this release ships hook 1.3.11. Players on earlier pre-releases can still play, but they are not matched with players on 0.1.0-pre.12 until they update, and their in-app updater offers this release.
- Who had trouble, Port closed / Port changed and the Leaderboards server picker need a matchmaking server with the matching update. Without it, those parts look as before.

## [0.1.0-pre.11] - 2026-12-10

### Added

- **Hook 1.3.10:** bundled in place of 1.3.9. It adds direct IPv6 connections between players, a hole punch that helps two players reach each other directly, and a faster recovery when a room fails. Play replaces 1.3.9 with 1.3.10 when the cab is closed.
- **Update notice in the Client:** the Client looks for a newer release when it starts, and a banner across the top of every page says "A new version of the Client is available" with the version number. On Windows and Linux builds that can update themselves, the button installs it. AppImage, Flatpak and distro-package copies get one plain line on how to update, plus a link to the release page. Anyone who opens the Client in a browser sees the notice; the Update button is for the operator.
- **Team-up status:** one plain line for each card that is waiting for a partner: your partner is waiting in Team Up, you are waiting for your partner to start searching, your partner is in another mode, or your partner was found. If the matchmaker says your Client is too old, there is one "please update" line with an Update button. While a card is searching or waiting for its partner, the Client reports its status every 8 seconds instead of every 30. This needs a matchmaking server with the matching update.
- **Direct IPv6 connections:** when your PC and another player both have IPv6, the game's data goes straight between you over IPv6, with no port forwarding and no relay. Anyone without IPv6 connects as before.
- **Hole punching and faster recovery when a room fails:** both are on by default. Two players who can't reach each other directly try a coordinated hole punch, and a room with a player your cab can't hear now fails in seconds instead of 15 to 30 seconds, so you are back to searching sooner.

### Changed

- **Connection bars:** a server that doesn't measure connection quality now shows a dash with "This server doesn't measure connection quality" in the Players page instead of dim "Not measured yet" bars. On servers that do measure, your Client shows its own bars too.
- **Clearer Current room card:** the card says "Searching · N of M players" while the matchmaker is filling a room, and "Match didn't start" with a plain reason when no battle was played or a player never joined. An older finished room is labeled "Earlier room" while you search again.
- **Modified game files keep the cab offline:** a modified game exe, hook or bngrw.dll can no longer be allowed online. The cab stays offline, the red banner and the cab's row name the file, and offline and local play still work. The Client also tells the matchmaker whether the cab's hook and bngrw.dll pass the check.
- **Controller checks match the game:** the Controls page now says exactly when a controller section gets no pad, warns when two cabs are both set to XInput (every cab reads every Xbox-style pad), and adds a short hint that in-game button layout is set on the card, with a Steam Input tip for PlayStation-mode pads.
- **Always-on network settings:** HolePunch, Ipv6Direct and FastRoomFail are on in every cab's xinput-hook.ini, and the Client sets them back to 1 each time it sets up a cab. They are not in the Hook settings page.

### Compatibility

- Once your matchmaking server has the matching update, everyone needs 0.1.0-pre.11 to be matched together. The server only puts players in a room when their cabs run the same hook build, and this release ships hook 1.3.10. Players on earlier pre-releases can still play, but they are not matched with players on 0.1.0-pre.11 until they update, and their in-app updater offers this release. Servers you run yourself choose whether to turn the hook lock on (the HookLock setting).
- Team-up status, the room card's player count and the connection bars' dash need a matchmaking server with the matching update. Without it, those parts look as before.
- Online play needs a game exe, hook and bngrw.dll that this Client supports. If a cab shows the red banner, check which file it names. Offline play always works.

## [0.1.0-pre.10] - 2026-12-09

### Added

- **Hook 1.3.9:** bundled in place of 1.3.8. It holds the game at a steady 60 fps (FramePacerAlways, on by default) and can reach a player you can't connect to directly through the matchmaker's relay (RelayFallback, on by default). It also has a few tester switches, all off unless the ini turns them on. Play replaces 1.3.8 with 1.3.9 when the cab is closed.
- **Relay fallback:** when a player in your room is behind a strict router or a carrier-shared address and your cab can't reach them directly, the Client hands your cab a relay pass for that room and the game data goes through the matchmaker's relay. Everyone you can reach directly stays direct. The pass goes to the cab your card is in, and it is cleared when the room is over. This needs a matchmaking server with the matching update; until then matches connect directly as before.
- **Relay tag in Current room and Players:** a small "Relay" tag shows next to a player whose game data goes through the server relay. Your Client also tells the matchmaker which of its cabs use the relay, so other players see the tag too.

### Changed

- **Online tag teams update on their own:** when you put your card in a cab, and right after your card comes out or the cab closes, the Client brings your card's online tag teams up to date. Friends you add during a session show up as Online Tag partners the next time you put your card in, with no need to open the Teams tab. The in-cab note on Friends and Teams now says so in plain words.
- **No VPN address for the cab or LM:** the Client never picks a Radmin VPN, Hamachi or Tailscale address for a cab or the LM. A copied game folder that already holds one is moved to your real network address by itself (the cab's config.ini is backed up first), and Home says so in one line. A PC that has only a VPN address says that in one line instead.
- **Plain line when a cab can't reach the online matchmaker:** after a cab starts, the Client checks from the cab's own address that it can reach the matchmaker's network check, and Home shows one plain line if it can't. The log also names the status code and reason when a matchmaker refuses a call, never a player, card or key.
- **Cab rows show the seat and folder:** cabs are listed in one order everywhere (the main game folder first, then _P2, _P3 and so on), so the top row and "Cab 1" always agree. Cab rows and pickers say "Seat N · folder", the save preview names the cab, and Setup starts on cab 1.
- **Frame limit hint:** the Graphics tab says that the game reads the frame limit only in a window or borderless, once at start, and the save note says so when you turn it on for a full screen cab.
- **Port mapping message:** when no router method works, the message names UPnP, PCP and NAT-PMP and what each one said, instead of only the last one tried.
- **Hook settings file:** new xinput-hook.ini files list every setting the bundled hook knows, each with a one-line comment. The new tester switches are off and are not shown in the player options.

### Compatibility

- Once your matchmaking server has the matching update, everyone needs 0.1.0-pre.10 to be matched together. The server only puts players in a room when their cabs run the same hook build, and this release ships hook 1.3.9. Players on earlier pre-releases can still play, but they are not matched with players on 0.1.0-pre.10 until they update, and their in-app updater offers this release. Until your server updates, matches work as before. Servers you run yourself choose whether to turn the hook lock on (the HookLock setting).
- The relay and the Relay tag need a matchmaking server with the matching update. Servers you run yourself need that update too. Without it, matches connect directly as before and no Relay tag is shown.

## [0.1.0-pre.9] - 2026-12-08

### Added

- **Badge, cost, mastery and player-level pictures in the card editor:** from the pictures you imported. The card's level shows its level picture, the Titles page shows the badge picture, cost icons sit beside suits, and suit mastery shows its mastery picture. Each picture falls back to text when it isn't in your imported files. Nothing is shipped with the Client.

- **Hook 1.3.8:** bundled in place of 1.3.7. It adds an input timing log (off), the Vsync off option, a desync finder for testers (off), and it reads the whole xinput-hook.ini, not just the first part. Play replaces 1.3.7 with 1.3.8 when the cab is closed.
- **Vsync off, per cab:** each cab's Graphics tab has a Vsync off switch. It shows each frame as soon as it is drawn instead of waiting for the display refresh, which lowers input lag but can show a tear line. On by default for testing (VsyncOff=1 in new hook inis); a cab that already has VsyncOff keeps its own value.
- **Players and Servers page:** one page with the server browser, filters, rooms, your room's players first, connection bars, the game's own class plates (read from your game files, never bundled) and a wide player profile popup with live status and suit mastery.
- **Open rooms and private rooms:** the Custom rooms page has an Open rooms tab with today's public rooms from every saved server. Private rooms show as locked, and a room on a server that isn't linked to yours says so instead of offering a Join that fails.
- **Cross-match links:** the Servers page shows which servers cross-match with each other (only links both servers confirm), and servers on a master list you added list themselves and follow it.
- **Settings search:** a search box that filters every Settings tab as you type.
- **Import pictures from a .zip, and from a server and its pictures pack:** the Import pictures box now takes a folder or a .zip: a server's release zip, its separate pictures pack zip, or a download of its repository. Import them one after the other. Only pictures and name lists are copied; the server's programs are ignored. Pictures are stored on your PC only and never shipped with the Client.
- **No duplicate pictures:** a picture you already have is kept and never replaced or added twice. Importing again only adds the missing ones, and the result shows how many pictures were added and how many were already here. Name lists are still refreshed when they differ.
- **Server-Infinite 1.13 card databases** are recognized by the card import (shown as "Server-Infinite 1.13 (MMMIYon build)"), and every Route Battle difficulty row in them is kept.
- **Badge points and Route Battle records on My card:** the Titles page shows your badge (your VS. Route Battle rank), its points, and your best Route Battle score and clear time for each difficulty.
- **Tag team partner details for the game:** when your partner's card is on this Client, the game now gets their level, badge, team class and grade with the team.

### Changed

- **Input delay defaults:** new and existing cabs get MinInputDelay=2, EarlyInputSend=1 and EarlySendDelayCredit=1 (existing cabs once, with a backup, and your later changes stay). Minimum input delay, Early input send and the early send delay credit are in Settings > Hook > Advanced.
- **Hook option defaults:** No fullscreen flash at launch, Clear rental after a test-menu reset and Team Up same-router fix are on by default, and Keep a continuing pair together is off. Existing cabs are moved once and then keep your choices.
- **Card names:** only characters from the game's own font are allowed; older cards are renamed once, with a backup of the card database first.
- **Stand-in LM follows this PC's addresses:** turning Multi-cab IPs on or off, or a changed PC address, moves the built-in LM onto the right address (never while a cab runs). The "no default server" wording is plainer.
- **Player list status:** the main menu or practice status is sent to the matchmaking server, and a running cab's card stays on the server the cab started with until the cab is closed.
- **Hook settings:** the shared-address setting is hidden from Advanced.

- **Every profile is always shared:** the "Share my profile with other players" checkbox in Player settings > Profile is gone, and other players can always open your level, class rates, suits, win rates, title, gauge and recent matches. The Profile page keeps the "View my profile" button. Cards that had sharing turned off before are shared too.
- **A play report sent again no longer brings back an old badge:** each badge the game reports after a play is remembered, so if the cab sends an earlier report again (a retry, a new session or after a restart), the badge the card has now stays. A reported badge of 0 still changes nothing, and the cab always gets a success answer. Thanks to @ahhlun for the idea and tests ([#17](https://github.com/ServerOmega/exvs2-client/pull/17)).
- **Safer reads of public servers from your master list:** when the Client reads a public master list you added, or the status and player list of a server that master lists for you (a row you haven't used or edited yet), it connects only to the public address it just checked. If that name points to this PC or your LAN, the read is refused. These reads also check the server's reply signature without saving or changing a remembered server identity. Master lists and saved servers on this PC or your LAN work exactly as before. Thanks to @ahhlun for the idea ([#15](https://github.com/ServerOmega/exvs2-client/pull/15)).
- **A reply without a player list is no list:** when a server answers without a player list, the Players page shows a dash instead of "nobody on this server". Thanks to @ahhlun for the idea ([#15](https://github.com/ServerOmega/exvs2-client/pull/15)).
- **Card out clears your online status:** when the game reports the end of a play (card out), your card drops off the matchmaking server's player list right away, instead of after the idle time or when the cab closes. Thanks to @ahhlun for the idea ([#15](https://github.com/ServerOmega/exvs2-client/pull/15)).
- **Badges are kept the way the game reports them:** the badge the game gives you after a play (Route Battle included) is now saved, so a Route Battle rank up or down sticks. Badge points can go below zero after losses, as the game counts them.
- **Badges can't be picked in the card editor:** a badge is earned in play, like on other Server-Infinite servers.
- **Route Battle continue:** when a route ends without a save point (lost or given up), there is no longer a stale "continue" left on the card.
- **Top-class leaderboard position:** a top-class (Extreme) card now gets its place on the matchmaker's class solo and class team leaderboards in the card reply, instead of its place among the cards on this Client only. If no matchmaker is connected or it doesn't answer, the card shows no position and still loads.

### Fixed

- **Short server restarts no longer offer "Connect without encryption?":** the prompt appears only after a real TLS or certificate failure, not when a server is briefly unreachable.
- **Home status cards** no longer show a red error when the status answer lacks the LM or matchmaking part.
- **Earlier cards fixed once at start:** local versus results that never counted now count, online results filed under the wrong record move to the right one, and a card with a menu navigator but no battle navigator gets the battle flag. A backup is saved first.
- **Players page highlight:** the blue row for the players of your room shows for as long as the room is live, in the battle too (before, it only showed on the versus screen while the room was being formed).

## [0.1.0-pre.8] - 2026-12-07

### Fixed

- **Game failing to start with error 0xc0000142:** hook 1.3.7 is bundled in place of 1.3.6. In 1.3.6, turning on exact math could crash the game while it started, and Windows showed "unable to start correctly (0xc0000142)". Hook 1.3.7 fixes that, and exact math stays on. Play replaces 1.3.6 with 1.3.7 when the cab is closed.

### Changed

- **White flash mitigation:** logic catch-up (LogicCatchUp and LogicCatchUpOnline in exvs2-frametiming.ini) is now off by default until a hook fix for the white flashes is ready. New cabs get it off. Existing cabs are moved to off once, and the Client backs up the old file first. If you turn catch-up on again afterwards, it stays on. LogicCatchUpEffectBegin stays at 3.
- **Frame-timing defaults:** the Client no longer changes an existing SkipMethod in exvs2-frametiming.ini. 0.1.0-pre.6 and pre.7 changed SkipMethod=0 to 2 once. With the current hooks, 0 means no present-skip, which is safe, so a value you have now is kept. The comment in the frame-timing file no longer says to leave SkipMethod at 2.

## [0.1.0-pre.7] - 2026-12-07

### Added

- **Hook 1.3.6** is bundled. It's the 0.1.0-pre.6 hook (1.3.5-nnm1) with exact math turned on.

### Changed

- **Exact math is on for everyone:** the game's physics uses a few fast math instructions whose results differ slightly between Intel and AMD processors, so two cabs on different processors can drift apart during a match. Hook 1.3.6 replaces them with exact math, so every processor gets the same results. It's on by default and part of the shared netcode settings, so you no longer need a custom game exe for this (online play already needs the original exe). It hasn't been through a real Intel vs AMD match yet. If you play on an Intel PC against AMD players, or the other way around, please report any desyncs.
- **Exact math is part of matchmaking:** a cab with exact math on is never matched with a cab that has it off. Players still on 0.1.0-pre.6 or pre.5 count as off, so they aren't matched with 0.1.0-pre.7 players until they update.
- **Older hooks:** hooks 1.3.5-nnm1, 1.3.5, 1.3.4, 1.3.3, 1.3.2 and 1.3.1 still work online. Play replaces them with 1.3.6 when the cab is closed. Hooks 1.3.5 and older can't run exact math, so a cab that still has one counts as off until its hook is replaced.
- **Netcode settings notice:** the notice for cabs that use different settings now says "netcode settings" instead of "delay settings", because it covers more than delay.

## [0.1.0-pre.6] - 2026-12-07

### Added

- **One name per card:** the name you give a card in the Client is now its in-game name. Renaming a card in the Client changes the name in game too, and a name changed in game shows up in the Client. Names can be 1 to 12 characters and can use any character the game can draw, kanji included (no emoji).
- **New cards are ready to play:** a card made in the Client is registered at once, so the game goes straight to the normal login instead of the new-card screens. A blank card gets the name PILOT.
- **Game file check for online play:** the Client now checks each cab's game exe (`vsac29_Release.exe`) as well as its hook and card reader file (`bngrw.dll`). If any of them is modified, missing or unsupported, that cab stays off online play and the game shows only Local Match. The cab's row says "Online play is off for this cab. Use Local Match." Offline and local play still work.
- **See which file failed and why:** the banner, the cab's row on Home and Cabs, and the Client log name the failing file and show the SHA-256 the Client found next to the approved one, with a Copy button. You can dismiss the banner; it comes back while the file is still wrong.
- **Netcode check before online play:** a cab can queue online only when its hook reports that the netcode is on. The cab's row shows one plain line while it checks, and says what to do if it's off.
- **Players searching on Home:** Home shows how many players are searching each mode, for example "3 of 4 players searching Mix Match".
- **Ask before connecting without encryption:** once a saved server has answered securely, the Client never quietly drops to an unencrypted connection. If the secure connection stops answering, it asks you first, and "Not now" keeps trying the secure connection.
- **Route Battle hint:** under the hub LM picker in **Settings > LM**, a short line explains that Route Battle partners need to be on the same home network.
- **Hook 1.3.5-nnm1** is bundled. It adds a cab netcode status report, a start delay that keeps retrying until the match starts, and the frame-timing and Mix Match fixes below.

### Changed

- **No Mix Match at night for unverified cards:** the game normally opens Mix Match between 00:00 and 06:59 to cards without VS. Mobile data. The new hook option NoNightMixMatch keeps Mix Match off for those cards at every hour. It's on by default, and verified cards aren't affected.
- **Netcode profile:** both sides now agree on a start delay before the match begins. High-ping matches (over 154 ms) can go up to 10 frames of input delay, with one frame of margin.
- **Particle-safe frame timing:** new cabs get frame-timing settings that keep particle effects visible. Existing cabs still on the old default settings are moved to them once, and the Client backs up the old file first. Values you changed yourself are kept.
- **Event mode defaults to daily 1-on-1:** new installs, and installs that still use the old untouched weekly schedule, now run the 1 on 1 (all costs) event every day. Custom event settings are kept.
- **Setup:** detected game folders start unticked, so you pick the ones you want. Setting up several cabs on a Windows network adapter that gets its address automatically now asks you to confirm first, because the connection may drop for a moment.
- **Clearer update notice:** the out-of-date message now says "Your online play files are out of date".
- **Older hooks:** hooks 1.3.5, 1.3.4, 1.3.3, 1.3.2 and 1.3.1 still work online. Play replaces them with the bundled hook when the cab is closed.

### Removed

- **Hide me from the player list:** the My card switch is gone, and anyone who had hidden themselves shows up again. Every online cab now appears on the player list. The operator's Players page switch only shows or hides the list on that Client.

### Fixed

- Two identical controllers could both move the same cab. Controls now lists them as "Name (1)" and "Name (2)", and each one can be picked for its own cab.
- Particle effects could go missing with the old frame-timing settings.
- A cab could freeze and be closed as "not responding" when it skipped frames in offline battles (training, tutorial or CPU).
- A cab waiting in practice between searches could show as Idle on the player list.
- **Forget** in the My card sign-in list didn't remove a card that was also in Your cards.
- The My card **Show all** list closed by itself every few seconds.
- An imported card couldn't be signed in with its old access code. **Link my old access codes** repairs cards imported by an earlier build.

[0.1.0-pre.7]: https://github.com/ServerOmega/exvs2-client/compare/v0.1.0-pre.6...v0.1.0-pre.7
[0.1.0-pre.6]: https://github.com/ServerOmega/exvs2-client/compare/v0.1.0-pre.5...v0.1.0-pre.6
