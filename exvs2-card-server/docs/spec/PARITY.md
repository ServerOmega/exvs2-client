# Client launcher parity (branch `feature/aio-parity`, 2026-11-18)

Status: local only, unit and HTTP tests; not yet tried on real cabs. Written in our own words
(provenance: [CLEAN-ROOM.md](../CLEAN-ROOM.md#launcher-parity-2026-11-18)).

Code lives in its own files so it merges cleanly with the update-channel and patcher branches:
`src/Exvs2.CardServer.Local/Parity/*`, `src/Exvs2.CardServer/Web/ClientParity.cs`, `wwwroot/{players,cabs,replays}.html`,
`wwwroot/parity.{js,css}`, `src/Exvs2.Client/CabsWindow.cs`. Hooks into existing files are one or two lines each
(`GameService.CardSeen`, `ClientRuntime.Parity`, `ClientWeb.Map`, one `<script>` line at the end of each page,
one window button).

## 1. Starting cabs

- From the web UI (**Play** on the top toolbar, or **Cabs**) or the window (**Play** / **Start cabs…**). Play starts every configured cab that isn't already running; on Cabs you can tick a subset and press Start. Operator / this PC only.
- The exe is always `vsac29_Release.exe` inside that game folder. The Client never starts `Server.exe`, the game LM
  or any typed command, and never closes, kills or restarts a cab.
- **Order:** card server (this process, must be running) → LM/relay → cabs. Before the first cab the built-in LM
  is started if it is Local/Relay and not running, and the Client waits until it is Running. When the built-in LM is
  Off, cabs still start: the log gets a warning that they will have no LM unless one is running elsewhere. Tick
  "Another LM or relay is already running" when you are using a separate LM or relay (the warning is not logged then).
  If another LM/relay is on the LAN so the built-in LM stays blocked, the operator must tick that box; otherwise
  nothing starts (409 with a message). The check is repeated before each next cab.
- Cabs start one after another, `cabDelaySeconds` apart (default 3, 0–60).
- **Running check = exact path.** A cab counts as running only when a process named exactly `vsac29_Release.exe`
  has that exact full path (Windows: the process image; Linux: the Wine/Proton command line mapped back from `Z:\`).
  `EXVS2IB_V29` and `EXVS2IB_V29_P2` never match each other, and `vsac29_Release_LM.exe` is never the cab. A game
  process whose path can't be told counts as running. A cab started in the last 20 s is not started again.
- Linux: per-cab runner (Wine / Proton / umu, runner path, prefix, Steam folder) in `data/cab-launch.json`, same
  shape as exvs2-launcher-linux profiles. Paths must be full paths (the runner may be a plain command name).
- The game-folder editor keeps its own, stricter check (any game process in that folder blocks saving).

## 2. Player list

- **Who:** cards put in at this Client's cabs (LoadCard), until 10 minutes idle, plus the matchmaker's public
  `GET {base}/players` list for the active server. On by default (`playerList` in `data/client-parity.json`;
  Players page → Player list, operator only).
- **Presence:** with a matchmaking server and its tag secret set, the Client POSTs `{base}/tag/presence` with
  `X-Tag-Secret` on each LoadCard and every 30 s while the card is active. Body: `pilotId, name, hidden` (always
  `false`), `connection, quality, classId, …, connFilter, probeSession`. No secret → nothing is sent. Presence is
  sent even when this Client's Players page is turned off, so every online cab stays visible and reports hook and
  netcode data. A leftover `data/playerlist-hidden.json` is backed up as `playerlist-hidden.json.bak-web-…` and
  removed, so a previously hidden player becomes visible.
- **Badges:** Wired / Wi-Fi / Unknown is the worst adapter across the game's routes (see Connection filter below).
  Stable / Unstable comes from the relay's hub ping window (Relay mode, hub connected), and is otherwise Unknown.
- **Connection filter (2026-11-20):** My card > Player settings > Connection offers Anyone (default), Wired or
  unknown, or Wired only. It is set per card in `data/connection-filter.json`, using local card ids only, and only the
  signed-in owner can change it (`GET/POST /api/card/connfilter`, same origin). It is sent as `connFilter` with
  presence.
  - Detection (`Local/Net/GameLink.cs`): the Client checks the routes to the matchmaker, to the relay hub (relay mode)
    and to the default route that peer traffic uses, and the worst one wins. It re-checks every 30 s and right after
    any adapter change (then re-sends presence). Windows uses `NetworkInterfaceType` and the `wlanapi` interface list,
    which catches USB Wi-Fi dongles that report Ethernet. Linux uses sysfs. VPN, tunnel, PPP, virtual, tethering and
    powerline adapters count as unknown. Only the word is sent.
  - Server check: when the matchmaker answers with a `probe` session, the Client starts `Local/Net/LinkProbeClient.cs`
    (UDP hello every 2 s, and echoes each ping right away). The matchmaker times the echoes, and a "wired" whose jitter
    or loss looks wireless counts as unknown. The page shows this PC's result, the server's verdict and what others
    see. The protocol, thresholds and what can still be spoofed are in exvs2-lobbies ONLINE_MATCHMAKING.md, section
    "Connection filter".
- **Filter note (2026-12-15):** the public `GET /players` rows say nothing about filters. A newer matchmaker answers
  `POST {base}/tag/players/filtered` (tag secret, body `{"pilotId": n}`, one call per active card of this Client on that server, cached
  5 s here; no answer cached 60 s) with `{"enabled": true, "blocked": [{"name", "profileKey"}]}`: the listed players whose connection
  filters (connection type, minimum bars, same region, after their search widening) keep that card from being matched with them.
  `enabled: false`, a 404 (older matchmaker) or any error is no answer. A row is marked (`Local/Parity/PlayerFilters.cs`) when every card
  here is kept apart from it; matching is by profile key, else by a name that is on one row only. The page row gets only
  `blockedByFilter: true` and says "You can't connect to this player because of a filter." Rows in a match or a custom room, and the
  Client's own cards, are left alone. The raw answer never reaches the page and is never logged.
- **Never shown or sent:** IPs, card ids, access codes, chip ids, serials, exact ping. Rows from the matchmaker are
  re-filtered to name/state/mode/connection/quality/classId; names are cut to 24 printable characters.
- `GET /api/players` is readable on the LAN (like the Status page).

## 3. Replays (read-only)

- Replays page (operator only) lists each game folder's `29/replay_store`: entries of `replay_list.json` plus any
  `*.bin` that isn't in the list, newest first. Per replay: time (the game's own clock, shown as written), players
  (name, CPU or human, suit number, level), teams and winner, store name, stage number, game version, file name, size,
  whether the file is present.
- Format: both files are svd1 (magic, u32 version 1, u64 length, SHA-1 of header + body); the body is a 16-byte inner
  header (8 unknown bytes, u32 compressed length, 4 bytes) and a zlib stream of svd1 JSON. A bad checksum or length is
  reported and the file left alone.
- **Never writes** replay files or the list (the 8 inner bytes are an unknown check, and a list the game rejects
  greys out the store replay menu). Chip ids and pilot ids inside replays are never read out.
- Size caps: list 32 MiB, replay 16 MiB, 96 MiB decompressed, 2000 list entries, 300 unlisted files.

## 4. Other launcher basics (already in `feature/aio-mvp`)

Serial randomize, resolution / windowed / borderless / frame limit, TERMINAL No., card server / PCB / LM IP changes
(preview → backup → undo, only while the cab is closed), keyboard controls, Discord Rich Presence, queue and match
notifications (window toasts and browser notifications). Unchanged here.

## Real-cab checklist

1. Add the four game folders; Cabs shows each one Closed with the exe found.
2. LM Local or Relay: Start one cab. The log shows the LM starting (or already running) before "Started".
3. Start the same cab again while it runs: "Not started: this cab is already running". Start `_P2` while `V29` runs:
   it starts (no prefix confusion).
4. Built-in LM Off: Start without the tick → starts, with a warning that cabs will have no LM unless one is running elsewhere; with the tick → starts and that warning is not logged. Built-in LM Local/Relay blocked by another LM on the LAN: Start without the tick → refused; with the tick → starts.
5. Card in on a cab: Players shows the pilot name with a Wired/Wi-Fi icon. My card → untick "Show me" → the row goes.
6. With the updated matchmaker: the server section lists the same player; hidden players don't appear there either.
7. Replays: a folder with a real LM's replay_store lists the matches with times matching the file names; file hashes
   unchanged afterwards.
