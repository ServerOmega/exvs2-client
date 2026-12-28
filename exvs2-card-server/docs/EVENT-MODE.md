# EVENT mode and the mode-select tables

## What the cab needs

- **EVENT on VERSUS MODE select.** The cab shows EVENT (Xross Fes) only while `LoadGameData.fes_setting` holds an open
  window that contains "now". Without `fes_setting` the menu lists only CLASS MATCH G, MIX MATCH and LOCAL MATCH.
- **Mode-select tables.** Picking a mode reads tables the cab got at boot: `LoadGameData` (`on_vs_info` timers and
  damage levels, `free_matching_tables`, `free_match_rank_tables`, `score_display_interval`, released/displayable
  suits and navigators, badge and score points) and `LoadClassMatch` (schedule, patterns, search ratios, request
  table, grade thresholds). With these empty and the rule values 0, a cab crashed twice (access violation in the game
  exe, 2026-11-18 21:48 and 21:49 PT) a few seconds after picking a mode, with no request in between.

## What this server sends (feature/event-mode)

- Full tables from, in order: `gameData.tablesPath` when set, `data/gamedata-defaults.json` next to the program, or
  the copy built into this Client (see "Built-in copy" below). None of them is in the repository (provenance below),
  with `gameData` settings overriding them where set: `releaseMobileSuitIds` (also used as displayable),
  `newMobileSuitIds`, `updatedMobileSuitIds`, `mobileSuitBlocklist` (empty = the file's values),
  `trainingTimeLimitMinutes`, `initialClassRate`, `blacklistThresholdRtt`, `blacklistMax` (0 = the file's values).
  `gameData.tablesPath` overrides the default location. `loadGameDataVersion` 0 or 1 (the old placeholder) means
  version 8 from that file; the same number is returned in `SaveLog`. If no file is readable and the build has no built-in copy, the
  server logs one WARN, keeps running, and sends incomplete tables (a cab may crash after picking a mode).
  The web UI then shows a "Game tables file needed" card on every page: import it from an earlier Client folder,
  or choose the file (it is checked before it is written; any file already there is kept as `.bak-…`).
- `LoadClassMatch`: the hour row 0–27 plus a unix-time row (local day − 10 days to + 365 days).
- `LoadRankMatch`: the same tables with one season over the same span.
- `fes_setting`: one window per local day in `timeZone` (00:00:00–23:59:59), playable for the whole window, timer
  210 s, burst-cross on, matching border 0.

## Settings (`event` in cardserver.json, or the web UI page "Event mode")

```json
"event": {
  "enabled": true, "mode": "weekly", "fixedRule": "attackScoreBattle",
  "monday": "dualSelect", "tuesday": "scoreBattle", "wednesday": "attackScoreBattle", "thursday": "attackBoost",
  "friday": "oneOnOneAllCost", "saturday": "exMugenShooting", "sunday": "unlimitedExBurst",
  "timerSeconds": 210, "burstXross": true, "matchingBorder": 0, "eventDefaultsVersion": 2
}
```

New installs and configs without an `event` section default to the weekday rotation above: a different EVENT rule
each day. Existing installs that still have the untouched daily 1-on-1 default (`mode` fixed, every-day rule
1 on 1 all costs, and the default weekday schedule, timer and flags) are switched back to that weekday rotation
once. A marker (`eventDefaultsVersion`) is saved so this never runs again. Custom event settings are kept. A
player who already chose the weekly rotation stays on weekly. A player who later chooses **The same rule every
day > 1 on 1 (all costs)** in Settings > Event mode is not switched back. Set `mode` to `fixed` to use one rule
every day.

| Rule name | `rule_type` | Suits blocked during the event |
|---|---|---|
| dualSelect | 1 | none |
| scoreBattle | 2 | none |
| attackScoreBattle | 4 | none |
| attackBoost | 5 | none |
| unlimitedExBurst | 6 | 139, 162, 165 |
| exMugenShooting | 7 | 5, 39, 58, 198, 214, 215, 218, 241, 256, 288 |
| oneOnOneAllCost | 10 | 24, 235, 199, 133, 252 |

Unknown names fall back to attackScoreBattle. The web page saves only the `event` section and applies it to the
running server at once; a cab picks it up at its next boot. `enabled: false` hides EVENT.

## Debugging a missing EVENT button

Ordinary game-request logs record the method, status and duration, not entire
protobuf replies: other replies can contain private card/player data. A successful
`LoadGameData` line alone does not say which EVENT window was generated.

Diagnostic logging is best effort: a diagnostic or logger failure does not fail
the game request or change its generated response.

New builds also write one Information-level **Generated LoadGameData event
schedule (not receipt)** line at the final response-generation boundary, after
required fields are filled. Its structured fields come from that response:
`FesPresent`, `RuleType`, `StartDate`, `EndDate`, `PlayableStartDate`,
`PlayableEndDate` and `LoadGameDataVersion`. Absent EVENT settings have
`FesPresent=false` and null schedule fields. Dates are UTC Unix seconds.
`GeneratedUtc`, the effective `TimeZone` resolved from configuration, and
offset-bearing `LocalTime` provide the server's clock context. The existing
exported configuration retains the configured zone name, including any alias;
the log uses the resolved zone rather than copying arbitrary config text.

If the game makes a `CheckTime` request, a separate **Generated CheckTime
response (not receipt)** line records its actual `CheckTimeAt` Unix-seconds value
with the same clock context. It does not generate extra requests or log frequent
Ping replies. Neither line includes request IDs, cabinet serials, addresses,
credentials, card/profile fields, suit lists or a full protobuf body.

After updating to a build with these diagnostics, boot the game normally and use
**Settings > Export logs**, choosing a range that includes that boot. The normal
client log feed and card-server logs include the schedule evidence, with the
existing export redaction and size limits. No trace/packet capture switch is
needed. These are **server-generated values**, not proof that bytes reached the
game or that its mode selector accepted them. Compare them with the time and
timezone of the missing-menu observation. Older exports cannot recover fields
that were never logged; this change does not repair event scheduling or game
clock behavior.

## Card starting values

A card created here starts like a card created by the previous server: class 1 (solo and team), 10000 GP, gamepad
style 2 with the default button layout, training with suit 1 / CPU level 1, one blank sticker with three trackers,
navigator boost 1 / 9999 remaining. Cards created by earlier builds of this server get only the structural gaps
(class 0, no gamepad, all-zero training, no sticker) filled when served; stored data and stats are not changed.

## Provenance (clean-room)

All values were observed on the wire: the previous card server's published build was run on the box as a black box
on a loopback port with an empty database, and fake requests (fake serial, fake card) were sent with our own
protobuf client built from the game's schema. Its replies were decoded and compared with ours field by field. The
weekday rule numbers were read by switching the shipped `server.json` weekday setting and reading the reply each time.
No source was copied. See CLEAN-ROOM.md (2026-11-18, event mode).

The tables file is not in this repository. Ship it only next to the program (or set `gameData.tablesPath`).

## Built-in copy (2026-11-22)

By the owner's decision the Client can ship the tables built in, so a clean install works without importing a file.

- **Build:** `src/Exvs2.CardServer.Core` embeds the file named by the MSBuild property `Exvs2GameTables`, else the
  environment variable `EXVS2_GAME_TABLES`, as the
  resource `Exvs2.GameTables.Bundled.json`. The file always lives outside the repository. If it is missing, a Release
  build (every test or release build) fails; pass `-p:AllowNoGameTables=true` to build one without the tables on purpose.
  A Debug build prints a warning and continues without a built-in copy; the Client then behaves as before (warning
  card, import). A cached "not found" is re-checked when a tables file appears or changes, so the card goes away
  without a restart.
- **Run time:** a readable file (`tablesPath`, else `data/gamedata-defaults.json`) always wins; the built-in copy is
  used only when neither is there, with one INFO line in the log. `/api/status` reports `tablesSource`
  (`file`, `bundled` or `none`); the "Game tables file needed" card shows only for `none`.
- **Notice:** `notices/GAME-TABLES-NOTICE.txt` is copied next to the program in every build and into release
  archives (`tools/release/make-release.sh`). It records where the values came from and that upstream has no license.
- **Tests** never read the real values: the test assembly turns the built-in copy off (`GameTables.Bundled = null`)
  and the load-order tests use invented values.
