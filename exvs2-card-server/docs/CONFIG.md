# Configuration

`cardserver.json` is read from the working directory, then next to the executable (or `--config <path>`).
Comments and trailing commas are allowed. On first run the Client (and `exvs2-card-server client`) creates the
file next to the program from the built-in example, with `timeZone` set to this PC's local zone, and continues
to the setup page. `exvs2-card-server init` writes the same starter file.
[config/cardserver.example.json](../config/cardserver.example.json) documents every key.

`timeZone` accepts IANA ids (`America/Los_Angeles`) and Windows ids (`Pacific Standard Time`). Leave it empty
(or omit it) to use this PC's local zone. An unknown value is logged as a warning and local time is used;
startup never fails because of it. Published Windows builds include ICU so IANA ids resolve (invariant
globalization is off).

Files in the data directory (`dataDir`, default `data/`, git-ignored): `cardserver.db` (SQLite, WAL),
`admin.token` (operator token, created on first start, mode 0600), `tag.secret` (the active server's shared secret or own key, or env `EXVS2_TAG_SECRET`), `server-secrets/` (one per saved server),
`logs/cardserver-YYYYMMDD.jsonl`, `backups/`, `exports/`, `imports/`.

Mode-select tables (suit lists, rates, thresholds) are read at runtime from `gameData.tablesPath` if set, else
`data/gamedata-defaults.json` next to the program, else the copy built into this Client when the build had one
(docs/EVENT-MODE.md "Built-in copy"; set `Exvs2GameTables` / `EXVS2_GAME_TABLES` at build time). The values are not
in the repository. If no source exists, startup still succeeds: one warning is logged, and mode-select replies are incomplete. Every web UI
page (Setup too) then shows a "Game tables file needed" card with **Import from an earlier Client** (lists earlier
Client folders next to this one) and **Choose a gamedata-defaults.json file**; the full path is under "Where the file goes".

Cab boot reply (2026-11-24): `gameData.sramClear` (default true), `gameData.nextMaintenanceStartAt` /
`nextMaintenanceEndAt` (default 2005364002 / 2005364004, unix seconds, year 2033) and `gameData.ipv4Flag` (default true)
are sent in RegisterPcb, as the previous card server sent them. Builds before 2026-11-24 sent false / 0 / 0 / unset; set
`sramClear` to false to go back to that. LoadGameData already matches the previous server's reply on the wire: its
point values (base_win_point, win_bonus, ob_pass_bonus_gp and so on), CPU scenes, player-level, triad-course and
wanted-level fields were never serialized (no field number) and the game's IB schema has no such fields. With
`trainingTimeLimitMinutes` 12 (the previous server's setting; the example uses 60) the reply is byte-identical.

Class promotion and demotion (2026-11-25): `cards.classProgression` (default false; the Client's Settings switch
"Class promotion and demotion" overrides it). Off keeps every class result exactly as the cab sent it. On, this server
promotes and demotes cards from their class match results, solo and team separately: docs/CLASS-PROGRESSION.md.

Rules checked at start: listen URLs must be `http(s)://IP:port`; `listen.admin` must be loopback (manage remote
servers over SSH with the CLI); `cards.pilotIdMax > pilotIdMin`.

## Tag keys: the online tag secret is optional (2026-11-22)

Friends, custom rooms, partner codes, leaderboards, profiles, presence and the current-room view use the matchmaker's
`/tag` API. It needs either a **shared secret** pasted from the matchmaker's operator (as before) or **this Client's own
key**, which the Client now gets by itself:

- When you add a server, pick one, finish the Setup matchmaking step, or start with a server that has nothing saved, the
  Client calls the matchmaker's `POST {tag}/keys/register` (`{tag}` = `matchmaking.tagUrl`, or the match URL with
  `/match` → `/tag`) with your Client's own name as the label. The key is saved write-only in the same per-server file
  a pasted secret uses (`data/server-secrets/<id>.secret`, and `data/tag.secret` for the active server). It is never
  shown, returned by the API or logged.
- **Invite-only** matchmakers answer "invite required": the Servers page (and Setup step 5) then shows an
  **Invite code** box. The code is sent once and not saved.
- A matchmaker that hands out no keys (`legacy-only`) or is older says so ("Needs a shared secret"): paste the
  operator's secret under **Advanced: paste a shared secret**.
- A pasted shared secret is never replaced automatically. **Switch to own key** on the Servers page trades it in (the
  secret is sent once with that request, so the matchmaker gives a trusted key; if it hands out no keys, the secret stays).
- If the matchmaker later refuses the key (401), the Client asks `GET {tag}/keys/check` why: a key the server no longer
  knows (reset) is replaced by a new one automatically (at most every 10 minutes); a key the operator **revoked** is not,
  and the page says "Blocked by the server". Failed tries back off (2 minutes up to an hour; 6 hours when a person has
  to act, e.g. an invite code).
- Status words on the Servers / Settings / Setup pages: Connected (own key), Shared secret saved, Needs invite code,
  Invite code not accepted, Needs a shared secret, Rejected, re-register, Blocked by the server, Not reachable yet,
  Not registered yet. With no key, the Friends and Custom rooms pages say so instead of "didn't answer".
- **Too many keys from your address (2026-12-13):** a matchmaker keeps at most a set number of keys per address, and a
  Client started with an empty `data` folder (a test build, a reinstall) registers a new one each time. At the limit the
  server answers `429 source-full`; the Servers page then says "This server has too many keys from your address. Open
  Manage my keys to remove old ones." (not "Waiting to retry") and the Client waits 15 minutes before asking again.
  **Manage my keys** (server row, ⋮ menu or the line under the name) lists the keys the server holds from your address
  (`GET {tag}/keys/mine`: name, last used, never a secret; this Client's own is marked "This Client", keys used in the
  last few minutes "In use now"). Tick some and **Revoke selected**, or use **Revoke all unused** (all except this
  Client's own and any in use now); both ask first (`POST {tag}/keys/revoke`). Afterwards the Client registers again by
  itself. It works without a key of its own, so a stuck player can clean up. Anyone sharing an address (a household,
  CGNAT) sees the same list; in-use keys are skipped unless ticked by hand, and a Client whose key was removed gets a
  new one by itself. An older server without this says "This server can't remove keys from here. Ask its operator."
- `EXVS2_TAG_SECRET` still overrides everything (no keys are fetched while it is set).
- Keys don't touch cards or stats: pilot ids and results are the same whichever server or key is used, and card edits
  stay with the card's owner on this Client.

Matchmaker side: the matchmaker's tag-key docs (`OnlineTag.TagAccess` = `open` / `invite` / `legacy-only`).

## Importing an existing server.json

`exvs2-card-server import-config <server.json>` copies only these documented matchmaker settings:
`OnlineMatching.MatchUrl`, `StunHost`, `StunPort`, `OnlineTag.InviteUrl` (→ `matchmaking.tagUrl`) and `OnlineTag.TagSecret`
(→ `tag.secret`, never into the JSON). Game-data sections are deliberately not imported: they are the upstream
project's format. Set `gameData` values from captures instead.

## Ports: drop-in replacement

| Listener | Default | Notes |
|---|---|---|
| game (`listen.game`) | `0.0.0.0:28080` | The same port the previous card server listens on, so cabs' `Server=` lines do not change. In the desktop Client an any-address game listener (and each `listen.extraGame` port) answers on `127.0.0.1` only while every cab's `Server=` is loopback and Settings › This PC › **Allow other devices on the LAN to open this page** is off (the default). A cab on another PC or on this PC's LAN address keeps it on the LAN. The file is not changed; a specific address here is always used as written. |
| admin (`listen.admin`) | `127.0.0.1:28105` | Loopback only. Not used by the previous server. |
| owner (`listen.owner`) | `127.0.0.1:28106` | Card-owner API. Not used by the previous server. |
| `listen.muchaActivation` | `false` | When true, the game listener answers the Test Menu network activation posts (`/mucha_activation/otk` and `/signature`) with harmless placeholders. Off by default (those paths return 404). No certificates or secrets are stored. |

The previous card server binds one port (its Kestrel URL: 28080, or 28090 for a second copy; its built-in STUN is off
by default), so 28105/28106 never clash with it. Only one program can hold a port: close the old card server before
starting this one. If a port is taken, `serve` stops before starting and says which one, for example
"Port 28080 (game) is already in use. Close the old card server first …" (exit code 3).

To move a second old server that runs on 28090, set `listen.game` to `http://0.0.0.0:28090` in its own config file
and data directory.

## Running beside the current server

Set `listen.game` to a free port (for example `http://0.0.0.0:28100`) and point a single test cab's `Server=` at
`<this host>:28100`; every other cab keeps using the current card server on 28080/28090.

## Importing cards

`exvs2-card-server import-legacy COPY.db --server-id N [--apply]` imports the previous server's cards from a copy of
its database. See [LEGACY-IMPORT.md](LEGACY-IMPORT.md).
