# Web UI behavior spec (EXVS2 Client: the all-in-one card server)

Status: spec for P2/P2b, 2026-11-18. Written in our own words (provenance: [CLEAN-ROOM.md](../CLEAN-ROOM.md#web-ui-and-all-in-one-2026-11-18)).
This describes **what the pages must do**, not how any other program does it.

## 1. Where it lives

- Served by the card server on the **game port (28080)**, like the program players already know.
- The cab only ever POSTs a protobuf body; it is still answered by the game endpoint. Every **GET/HEAD** is the web UI,
  and **POST/PUT/DELETE under `/api/`** is the web API. Nothing else changes for cabs.
- No external fonts, scripts or CDNs; works offline. Plain HTML + CSS + one small script per page.

## 2. Who may do what

| Who | How recognised | May |
|---|---|---|
| Operator | Request from this PC (loopback), or a browser signed in with the operator password | Setup, settings, game folders, import, LM mode, logs |
| Card owner | Signed in with their card (access code + chip id, or "the card in this PC's game folder" from loopback) | See and rename **their own** card, stats |
| Anyone on the LAN | — | Status page |

- The operator **can't** edit cards: no operator route takes card credentials or changes card data.
- Operator password: stored only as PBKDF2-SHA256 hash (210 000 iterations, random salt) in the data dir. Session is
  an HttpOnly, SameSite=Strict cookie, 12 h. 5 wrong tries per minute per source, then 429.
- Owner session: HttpOnly SameSite=Strict cookie, 30 min sliding; 10 failed sign-ins a minute per source, then 429.
  The access code / chip id are used once to derive the card key and are never stored, logged or echoed.
- Changing the operator password from another device needs the current one.
- State-changing requests need header `X-Requested-With: exvs2` (blocks cross-site form posts).

## 3. First run (`/setup`)

- Until setup is finished (or **Skip all**), a browser page load **from this PC** for an HTML page goes to `/setup`,
  and the program opens `/setup` in the default browser once at start (Home also shows a "Setup" button). Remote
  visitors see a "this server isn't set up yet" banner instead.
- Setup is a step-by-step wizard (`/setup`, `/setup/{n}` or `/setup/{id}`). Each step except Review can be skipped.
  Progress (current step and which steps were saved or skipped) is stored in `data/client.json` as step ids only;
  never field values or secrets. A step's own Save writes that setting at once. Order:
  1. **Server name** (1-40 chars, shown in the window title and the status page).
  2. **Import cards** (optional): preview and copy from an old card server; the old database is never changed.
  3. **Matchmaking server**: pick from the master list or type an address.
     A bare `host[:port]` becomes `http://host:port/match` (port 28090 when missing). Label is saved with it.
  4. **Online tag secret**: write-only. The page shows only "set / not set"; never returned, logged or put in
     `cardserver.json` (it goes to `data/tag.secret`). If `EXVS2_TAG_SECRET` is set, the page says it wins.
  5. **LM**: Local LM (default), Relay to a hub (host, port, relay token or card sign-in), Official LM, Lite Monitor, or Off.
  6. **Game patches**: which hook DLL patches go into folders you add (all on, pick, or none). Exe patches are listed but not applied here.
  7. **Game folders** (optional, see §5).
  8. **Cab settings** (optional): the same Network, Graphics and Dev menu editor as Cabs / Game folders (including Input latency / keyDelay), with a cab picker and a "Same for all cabs" option. Seat and each cab's IP stay per cab. Preview → confirm, refused while that cab is running; every file is backed up first. Next does not write files.
  9. **Controller** (optional): the same Controls page (Cab controller tab first, keyboard, XInput / DirectInput mapper, live Test input). A Razer Panthera and other DirectInput fight sticks only work in DirectInput, not XInput. Per-cab assignment, preview → confirm, refused while that cab is running. Next does not write files.
  10. **Card server port** (optional, advanced).
  11. **Player region** (optional; saved for the signed-in card).
  12. **Operator password** (optional; needed only to manage from another device).
  13. **Review and finish**.
- **Restart rules**: server name, LM mode and password apply at once. Matchmaking server and tag secret need a
  restart of the card server; the page says so until it happens.

## 4. Settings (`/settings`)

Same items as setup plus the log level. Every write: validate, back up `cardserver.json` to
`cardserver.json.bak-web-yyyyMMdd-HHmmss-fff` (last 20 kept), write a temp file, move it over. Unknown keys kept.

## 5. Game folders (operator)

For cab folders **on this PC**. One entry per cab folder.

- A game folder has `vsac29_Release*.exe` and `config.ini` or `29/testmode_pcb.json`. Relative and network paths
  are refused. Removing an entry never touches the folder.
- P2 edits only:

  | File | Key | Page field |
  |---|---|---|
  | `config.ini` | `[config] Server` | card server address (`this PC:28080` by default, or typed `host[:port]`) |
  | `lmnfig.ini` | `[config] Server` | same, when the file exists ("also for the LM", on by default) |
  | `29/testmode_pcb.json` | `.TestModeParam.game.networkId` | TERMINAL No. 1-16 (stored 0-15; window title `PCB_00` = seat 1) |

- P2b adds (§8): `config.ini [config] IpAddress`, `lmnfig.ini [config] IpAddress`, display keys, every `*.battleMode`
  set to 0, serial randomizer, controls.
- **Flow**: Preview (table: file, setting, before → after) → Confirm applies exactly that preview (a fingerprint of the
  files; changed since → "stale, preview again") → Undo restores the latest save's backups.
- **Only while that cab is closed**: a running game whose executable's **full folder path** equals this folder
  counts; a sibling folder with a longer name (`EXVS2IB_V29_P2` vs `EXVS2IB_V29`) never does.
- **Backups**: `<file>.bak-web-yyyyMMdd-HHmmss-fff` before each write (last 20 per file). Write temp, move, read back;
  if a read-back fails every file of that save is put back.
- **INI edits** keep all other bytes (BOM, line endings, comments, order); a missing key is added at the end of its
  section; a missing section is added at the end.
- **testmode_pcb.json** is an svd1 container (magic `svd1`, u32 version, u64 body length, SHA-1 of header+body, JSON
  body, trailing bytes). Only version 1 with a correct checksum is changed; only the digits of the changed value are
  replaced; the SHA-1 is recomputed; trailing bytes are kept.
- **Privacy**: serial, `card.ini`, access codes never shown or logged; the log names cab, file and key, not values.

## 6. Import cards from the old server (operator)

A button that runs the existing `import-legacy` on a **copy** of the old database: the operator picks the old
`.db` (or its folder); the server copies it to `data/import/` first and only ever opens the copy. Dry run first
(counts, clashes), then "Import". The original is never written.

## 7. Card pages (owner)

- Sign in: access code + chip id, or (from this PC) "Use the card in game folder X" (reads that folder's `card.ini`
  server-side; values never sent to the browser).
- Pages: overview (name, pilot id, last played, total plays/wins), recent results, rename (1-12 characters, the
  game's name rules), the "show me on the matchmaking player list" switch.
- Match-result **Delay** uses hook samples collected by the background room watcher (every 5 seconds),
  without requiring Current room to be open. Only cabs belonging to that room contribute. Adaptive mode,
  or a changing observed delay, shows `Adaptive (min-max f, avg)`; a measured fixed delay stays a plain value.
  Older results with only different start/final values show their **observed** range and `avg not recorded`,
  not an invented average. A lone game reading with no adaptive/fixed history is marked `reported`.

## 8. P2b: launcher basics

- **Serial randomizer**: new random 4-character serial in `config.ini [config] serial` (letters A-Z and digits,
  never one already used by another game folder in the list). Value never shown or logged ("serial changed").
- **Display**: `config.ini [config] Windowed`, `BorderlessWindow` (True/False), `[display] Resolution`
  (the launcher's list: 144p, 240p, 480p, 720p, 1080p, 2k, 4k, 8k), `FramerateLimit` (True/False).
- **PCB / LM IP**: IPv4 for `config.ini [config] IpAddress` and `lmnfig.ini [config] IpAddress`, with a
  "this PC's LAN IP" picker. `lmnfig.ini DisableSocketHook` may only ever be set to `False`.
- **battleMode**: when a game folder is added or configured, every storage key ending in `.battleMode` is set to 0
  (online) in the preview by default (a checkbox, on). No other value is ever written by this option.
- **Controls**: keyboard bindings the game reads, picked from lists in the web UI. The window may offer
  "press a key" binding on this PC.
- **Discord Rich Presence** (opt-out switch, default on, this PC only): a built-in Application ID (optional override
  in Settings). State "Idle", "cabs running", "Searching for a match", "In a match", plus the mode and server region.
  Never IPs, serials, card ids, room codes or player names of others. Uses Discord's local IPC only; fails silently
  and retries if Discord isn't running.
- **Notifications**: opt-in. Window: tray toast for "someone is searching on <server>" and "match found". Web UI:
  browser notifications (permission asked only after the user turns it on). Players who hid themselves are never
  named.
- **Player list connection icons**: an Ethernet icon for wired and a Wi-Fi icon for Wi-Fi, each with a tooltip and
  `aria-label` ("Wired" / "Wi-Fi"); no text badges.

## 9. Status and logs

- `/` status: server name, version, card server / LM / matchmaking state, cabs seen by the LM (seat numbers as
  "Seat N · PCB_xx"), and a link to setup for the operator.
- `/logs` (operator): the same live log as Home, filterable by level, with Copy. Lines are already redacted.

## Server browser (matchmaking servers)

- Operator only (`/servers`). A list of matchmaking servers (`data/servers.json`): label, optional region, match URL,
  live status from each server's public `GET /status` (online / searching), and whether a tag secret is saved for it.
- **Use this server** makes a row active: its match URL and label are written to `cardserver.json`, its own saved
  tag secret becomes the live `tag.secret`, and the card server part restarts in place (the LM keeps running).
  A server with no saved secret gets no live secret at all: one server's secret is never sent to another server.
- **Tag secret per server**: write-only. Saved in `data/server-secrets/<id>.secret` (owner-only file mode on Unix).
  The API only reports "saved / not saved". Saving a secret for the active server applies it at once (restart in
  place). Secrets never appear in responses, logs, `servers.json` or `cardserver.json`. When `EXVS2_TAG_SECRET` is
  set in the environment it overrides everything and switching is refused with a clear message.
- The configured server at start is always in the list. The active server can't be removed; removing another
  also deletes its saved secret. Setup's "matchmaking server" and "tag secret" steps add/update that server's row.

## 10. Exe patches (operator)

- Page `/patches`, operator only (this PC or the operator password). Same nav, style and log as the other pages.
- The program **does not ship patch data**. The operator keeps private JSON/YAML files in a folder on this PC
  (default: `patches` under the data directory; the path is configurable). Import is a file picker or, from this
  PC, a full path. Removing a row deletes only the copy in that folder.
- A patch file names a target relative to the cab folder, the SHA-256 of the unpatched target, and a list of
  offset / original / patched byte ranges. Official hashes and bytes must never be added to this repository
  ([EXE-PATCHES.md](../EXE-PATCHES.md)).
- Apply and restore only while that cab is closed: same exact-folder rule as §5, and also any program whose
  executable lives in that exact folder (for example an LM in the same folder).
- Before a write: current file must be the expected original, or the patch is already fully applied (no write),
  or the request is refused as an unknown version. Every original-byte range is checked. The first original
  backup (`<file>.bak-original-yyyyMMdd-HHmmss-fff`) is never overwritten. Write a temp file in the same folder,
  rename it into place, read it back.
- Status per game folder: **Original**, **Patched** (names of applied patches), or **Unknown version**.
- Restore original puts back the first backup this program made. The log names the patch and the folder, not
  hashes, offsets or bytes.
