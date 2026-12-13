# EXVS2 Client and EXVS2 Server

Decision 2026-11-18. Two programs that share libraries:

| Program | Who runs it | What is inside |
|---|---|---|
| **EXVS2 Client** (`exvs2-client`, `client.exe`) | Players, on the cab PC | Card server, web UI, built-in stand-in LM (Local / Relay / Off), launcher features (game folders, controls, display, IPs, serial, battleMode), Discord presence, notifications, one window + log |
| **EXVS2 Server** (`exvs2-server`, `server.exe`, planned) | Hosts, on a VPS or home PC | Matchmaking server + stand-in LM hubs, setup pages, reachability checks |

`exvs2-card-server` (the headless CLI) stays: `serve` for a plain card server, `client` for the Client without a
window, and the operator commands (`import-legacy`, `admin`, ...).

## Client

- One process: card server (game port, default 28080, plain HTTP as the cab expects), web UI on the same port
  (`GET`/`HEAD` and `/api/*`; the cab only POSTs protobuf), admin API 127.0.0.1:28105, owner API 127.0.0.1:28106.
- LM module (`src/Exvs2.CardServer.Local/Lm`): embeds the stand-in library (`RelayNode`; empty hub = local only).
  Modes switch without a restart. Before starting it listens for another LM on the LAN and turns itself Off with a
  message if one is found; a per-LAN-IP lock is shared with the standalone stand-in and relay. With `lanIp` set to
  `auto`, the built-in LM never binds an address used as a cab's `config.ini` IpAddress (that cab would fail to
  connect and show 21-01). It prefers the address already in that folder's `lmnfig.ini` when it is assigned to this
  PC; otherwise a free local address on the same subnet; otherwise it stays in Error and tells you to add an extra
  IPv4 address to the adapter. The status line says which address was chosen and why. A manually set `lanIp` that
  matches a cab IP is still used, but a warning is logged.
- Window (`src/Exvs2.Client`, Avalonia, WinExe, no console): kept small on purpose. Lights for Card server / LM /
  Matchmaking, buttons Play, Open web UI, Setup, Start/Stop LM, Restart card server, a seat picker per cab
  ("Change seat and restart", "Undo"), filterable log with Copy, closes to the tray. Every setting (controls,
  graphics, IPs, serials, servers, Discord, notifications) lives in the web UI; the old Controls…/Updates…/Start
  cabs… windows were removed.
- Restart card server (Home and the Status page, operators only): restarts only the card server inside this
  program; the LM, relay and cabs keep running. The confirm dialog warns when a cab is running, cabs are connected to
  the LM, or a match looks active (a card came in within 15 minutes and no result since). Logged with what was running.
- Matchmaking server switch is live (Servers page, Setup, tag secrets): the URL, label and tag secret are swapped at
  runtime, no card server restart. While a cab is queued or in a match the switch is held as pending ("switches when
  the current match ends") and applied after the next result or once nothing is busy; "Switch now anyway" applies it
  at once. Each server keeps its own tag secret and only the active server's is sent. Logged without secrets. Cabs
  read the matchmaking address at boot (RegisterPcb), so a running cab uses the new server from its next start.
  Presence and hook metadata stay with that running cab's boot server. A new cabinet registration rebinds them to
  the matchmaking URI actually generated for that boot, even when a quick restart falls between process-down checks.
  This prevents an unnamed searcher with an unknown hook on the new server while the named presence stays on the old
  one. A boot that a gate holds offline, supplies no matchmaking URI, or has no usable scoped presence key keeps the
  cab's earlier binding instead of falling back to the selected server. The cab's folder is found by its PCB tag first,
  then its address. Live-monitor registrations do not rebind
  cabinets; hook compatibility and authentication checks are unchanged.
- Change seat and restart cab (Cabs page and Home): confirm (warns if that cab is queued or in a match;
  refuses a seat another cab uses, the same seat, or when the card server or LM isn't running) → close only that cab's
  exact exe (graceful close first, exact-PID kill as fallback; V29 and V29_P2 are separate) → wait for it to exit →
  back up and write `29\testmode_pcb.json` TERMINAL No. (battleMode untouched) → start it again from its folder.
  Every step is logged. Undo puts the backup back and restarts the cab the same way.
- Post-match diagnostics: after a successful online-result request, Information-level `Post-match observation v1`
  lines record the handled request and generated response status, not delivery or a player's button choice.
  The result line includes the actual room, numeric matching mode, win, shuffle, consecutive wins, presence of a
  tag-team ID and partner message, the partner CPU flag, instant-team and partner-recruit flags. Missing flags are
  `null`, not false. Later lines cover cabinet registration, card preload/load, charge, practice results and the
  first communication-check states, with receipt UTC and elapsed milliseconds from the result.
  `DiagnosticRun` is random per service instance; cab, observed boot, session and result-episode numbers are local
  counters, not identities. Session tokens and exact cabinet request tags are used only in bounded memory, never logged.
  Counters do not identify
  the same player across Clients or restarts; correlate with server logs using room ID and receipt UTC.
  At most 32 cab contexts are retained, with a ten-minute post-result window and at most 16 observations per result.
  Retries of the 32 most recent result keys and repeated same-state polls do not extend the window or spam the logs. Waiting-practice
  pseudo-results do not start an episode. A diagnostic/logger failure cannot fail a game request.
  Existing Settings log export includes these lines with its usual redaction and retention. No raw PCB/card/pilot
  identifiers, addresses, session tokens, partner names, settings payloads or additional network traffic are added.
  The Client does **not** receive the game's MMS `IssueNodeId` / queue / cancel requests or a definitive Continue,
  disband or credit-button event. A handled charge is not a recorded button press; card preload is not proof of
  voluntary quitting. Hook options such as `PairKeepContinuePair` are not inferred from these request flags.
  Room/time correlation can still be ambiguous between cabinets; never assign an actor from a loose identifier or name match.
  The **Read existing hook continuation diagnostics after paired matches** setting is on by default, preserves
  a saved explicit off choice, and can be turned off. It adds normalized
  `continue-diagnostic` log/feed entries for mediator shutdown/close, entry redo/commit and practice-error callbacks.
  It reads only new bytes after the paired result, at most 64 KiB per check, eight folders, 32 transitions per result
  and three minutes of coverage. Reset/truncated/unreadable files are marked; ambiguous local DST timestamps are
  omitted. These entries reach the normal Settings export. Raw hook lines, pointers, peer addresses and caller
  stacks are never copied into the normalized entries. A result's human/CPU partner composition is recorded,
  not guessed from an entry-redo line. Continue-button, credit-button and subsequent partner-loss actions still
  require real game fields or separate hook instrumentation; no such events are invented.
  Hook 1.3.10's existing detailed FastRoomFail diagnostics require `Log=1`, `RelayFallback=1`, attached LivePing
  send/receive hooks and a passing diagnostic byte plan. `Trace=1` / `PracticeNetTrace=1` is not required.
  There is no separate narrow diagnostic gate. The reader does not change any hook/network setting:
  a cab with `RelayFallback=0` reports unavailable coverage rather than silently enabling networking.
  For a separately approved `PairKeepContinuePair=1` test, close the game, back up the hook ini, use the supported
  Hook setting with `PairKeepSearching=1`, then restart that game. The option affects the local leader's continuing
  pair path, not all loss/credit screens. The Client's one-time defaults set it off only before their marker exists;
  supported later choices are preserved. There is no cross-cab negotiation requiring both settings in the reviewed
  hook source; test both cabs consistently if leadership is uncertain, without claiming a proven disband repair.
- `--headless`, or no `DISPLAY`/`WAYLAND_DISPLAY` on Linux: no window, log to the terminal.
- Single instance per data folder (`data/client.lock`) plus a busy-port check (the old card server on 28080 is
  reported clearly).
- First run opens `/setup` in the browser (a 13-step wizard). One step imports cards from the old card server (preview, backup, undo; see [OLD-DB-IMPORT.md](OLD-DB-IMPORT.md)). After Game folders, optional Cab settings and Controller steps reuse the Cabs and Controls editors (preview and backup before writing; refused while a cab is running).
- Settings: `data/client.json` (+ `cardserver.json` for the matchmaking URL); secrets in their own owner-only files.
- Updates: Stable (default) or Beta channel from GitHub Releases; Ask (default), Auto or Off. Signed + checksummed,
  installs only when no cab is busy (including cabs started from the Cabs page, an exe being patched, a game-folder
  save, or a card import), keeps the previous version so one click goes back to it. The installer only swaps program files:
  it never touches the private patches folder or data/. See [RELEASES.md](RELEASES.md) and the Updates page.
- Update banner (2026-12-10): the Client looks for a newer release in the background as soon as it starts (unless
  "Check when the Client starts" or Updates is Off), with a 20 s limit and one quiet log line if the feed is offline.
  The same signed-feed check is used, unchanged. When a newer Client version is out, a big banner across the very top of
  every page says "A new version of the Client is available (vX.Y.Z)" with one **Update** button (the existing
  download, verify and install flow) and a small **Dismiss** that hides it until the Client starts again (kept in memory
  only). Copies that can't replace themselves (AppImage, Flatpak, AUR / distro package, developer builds) also check, but
  never download or install; their banner shows one plain line on how to update (and "Open the release page" when the feed
  gives one). It follows the existing "Show a banner when a new version is out" setting. Everyone who opens the web UI
  sees the banner text (and the Linux how-to line or release link where it applies). **Update** and the Client-side
  **Dismiss** are operator-only, in the page and on the server (`POST /api/op/update/banner/dismiss` and
  `/api/op/update/install` refuse anyone who isn't the operator). The operator's Dismiss is kept in the Client's memory and
  hides the banner for the operator only. Someone who isn't the operator can Dismiss it for their own browser tab only
  (sessionStorage, never localStorage; it never reaches the Client). The team-up "out of date" line and this banner can
  both show.
  The older slim update bar under the top bar leaves the Client out while the big banner shows it.
- Exe patches (operator web page): applies private patch files the operator keeps on this PC. No patch data is
  shipped. The cab-is-running check uses the same exact-path rule as cab launching. See [EXE-PATCHES.md](EXE-PATCHES.md).
- Launcher parity: a Play button on the web toolbar and in the window, and the Cabs page, start configured cabs
  in order after the card server and LM (skipping any that are already running; never closing or restarting one),
  a Players page, and a read-only Replays browser. Play is operator / this-PC only.
  See [spec/PARITY.md](spec/PARITY.md).
- Game folders: on this PC (loopback operator), Add folder can open a native folder picker (owned by the Client's web UI window, or a tiny helper window in browser mode).
  From another device the path is typed. Headless builds keep the typed path box.
- Versions (2026-11-19): the window title and a line under the server name show this Client's version (semver +
  short git commit, e.g. `0.0.1-proto+993b916`), the game version and the matchmaking server's version. The web UI
  shows the same on the Status page (Versions card), in every page footer, a Version column on Servers, and Client /
  Game columns on Players. Presence sent to the matchmaker carries `clientVersion` (`exvs2-client/<version>`) and
  `gameVersion`; requests to matchmaking servers send `User-Agent: exvs2-client/<version>`. Older matchmakers ignore
  the new fields, and players from older Clients show as "unknown". The game version is **`IB-1.13-b106547`**
  (IB 1.13, build 106547, as the test menu shows for `vsac29_Release.exe`; other exe numbers report `vNN`) (override with `"gameVersion"` in `data/client-parity.json` or
  `POST /api/op/parity {"gameVersion":"…"}`, `""` = automatic). TODO: the game itself reports `m_GameVersion`
  (major/minor/micro) with replay/result data (ReplayStore parses it); check that its 13.x maps to 1.13 and use it
  once read.
- File checks (2026-12-10): presence also sends `hookOk` and `readerOk`, next to `exeOk`: whether the cab's hook DLL is on the Client's
  approved list and whether its `bngrw.dll` is a supported one (the same verdict as the red banner and the cab row; a change on disk that
  only takes effect at the cab's next start still says true). Flags only, never a hash or path; omitted when the folder isn't judged.
  A matchmaker may refuse a card where either is false. A cab that fails is already cut off here (no matchmaker, no presence at all), so
  this is the matchmaker's second check. Older matchmakers ignore both.
- Hook and game DLL fingerprints (2026-12-05): presence also sends `hookKey` (SHA-256 of the hook DLL at the cab the
  card is in), `cardDllKey` (SHA-256 of that folder's `bngrw.dll`) and `lmDllKey` (SHA-256 of `lmgrw.dll`). Hashes only,
  never the file or its path. Older matchmakers ignore the new fields. A log export's `manifest.txt` (and system-info)
  lists the same hashes per cab, so two players' exports can be compared after a disputed match. Custom `bngrw.dll`
  builds (some add a dev menu) show up as a different hash. The bngrw hash shares the Client's existing file memo, so a
  status poll does not re-read the DLL until it changes.
  (2026-12-07) The hook DLL's hash in presence and the hook/netcode reports now uses the same size-and-write-time memo
  (`HookTrust.CachedHashOf`), so the 30-second heartbeat no longer reads it from disk each time; launch and integrity checks
  still read the file. The out-of-date notice reads "Your online play files are out of date…" (no "hook" for new players).
- Supported `bngrw.dll` (2026-12-06, Phase 1): like the hook, online play needs a `bngrw.dll` whose SHA-256 is on the Client's list
  (`ExeFingerprints.KnownCardDllSha256`, hashes only). An unknown or missing file blocks online play only: the top banner, "Use this
  server", a cab that would go online, and the cab's row each say so in one line, and offline play starts as before (an unknown file
  adds a warning). The Client never ships or bundles a `bngrw.dll`. When the folder's file isn't supported, the cab row offers to
  use a supported copy already on this PC (another game folder, a folder the Client can find, or a file the player picks, hash
  checked first). The current file is copied into that folder's `exvs2-backups/` catalog first and can be restored in one click.
  The player's file is never deleted. `card.ini`, `card.txt`, the card store and `bngrw_orig.dll` are never written. After a swap,
  the game still reads the card file in the folder (`card.ini` or `card.txt`). Presence already sends `cardDllKey`; a
  Client that doesn't send it counts as unknown on a matchmaker, never as a refusal. No matchmaker rule uses it yet.
- Player flair (2026-11-19): presence also sends the card's `classId` (solo class; team only when solo is 0) and
  optional `grade`, `favMsId` (first non-zero favorite slot, not LoadCard's Triad partner suit) and `badgeId`. A hidden
  player sends none of it (and is left off the list). The Players page shows Favorite suit, Badge and Class/Grade for
  this Client's cards and the matchmaker's list. Names come from `data/playerlist-labels.json` (created empty; text
  only, `{"suits":{"1234":"name"},"badges":{"12":"name"}}`), else `MS #id` / `Badge #id`. No art or game names ship.

## Platforms

Builds: win-x64, linux-x64, linux-arm64 (self-contained). Everything above runs natively on Linux. Game-specific
parts on Linux treat the game as a Proton/Wine process (like exvs2-launcher-linux): the "cab is running" check reads
`/proc/*/cmdline` and maps `Z:\` paths; Discord presence uses the `discord-ipc-N` Unix socket. Windows-only or
Windows-different parts are listed in the build report and kept behind `OperatingSystem.IsWindows()` checks.

## Ports (defaults)

| Port | Use |
|---|---|
| 28080/tcp | card server + web UI (LAN) |
| 28105/tcp | admin API (loopback) |
| 28106/tcp | owner API (loopback) |
| 49000/udp, 48000/udp | stand-in LM discovery / session (LAN) |

## Web-UI-only Client (2026-12-01)

- The desktop Client has no window of its own any more. Everything it showed is on **Home** (`/home`, operator on this
  PC only): versions, the Card server / Live Monitor / Matchmaking lights, the master list, Play, Open in browser,
  Start / Stop LM, Arrange cabs, Restart card server, LM IP…, Port…, the startup options, one row per cab (Start with
  Play, Play / Stop / Force stop, seat, Change seat and restart, Undo, Settings) and the live log (filter, level, Copy).
- The built-in web view window is the main window. It opens Home at start (Settings › This PC › Open the web UI when
  the Client starts), has no top bar, and shows Back / Reload / Open in browser at the foot of the sidebar (only in that
  window; Alt+Left, F5 and Ctrl+R work too). Every page of this web UI, Current room included, opens in it; other sites
  open in the default browser.
- Closing the window keeps the Client running in the tray (Settings › This PC, on by default); with that off, closing it
  quits. The tray menu: Open EXVS2 Client, Open in browser, Quit EXVS2 Client.
- If the web view can't start, or Settings picks "My default browser", Home opens in the browser instead. `--headless`
  and `--no-browser` are unchanged. `--screenshot` is gone (there is no window to capture).
