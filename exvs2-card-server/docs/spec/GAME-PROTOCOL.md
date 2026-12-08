# Game protocol (card-server role)

Status: **draft, from the game's own schema and our logs. Not yet verified on a real cab against this server.**
Every section marked *capture* still needs a redacted capture (see `exvs2-card-server capture`, below).

## Provenance

- Message schema: the game executable's embedded `FileDescriptorProto` (package `nue.protocol.exvs`), extracted by
  our own analysis and already public in exvs2-matchmaking `analysis/proto/from_exe/`. Copied into
  `src/Exvs2.CardServer.Protocol/Proto/game_server_nue.proto` with only a header comment and a C# namespace option added.
- Request order: our own card-server operational logs from real cabs (2026-11-17), reduced to method names only.
- Matchmaker and room behaviour: the licensed exvs2-matchmaking docs (`ONLINE_MATCHMAKING.md`, `CUSTOM_ROOMS.md`),
  our `docs/spec/CUSTOM-MATCH-ROOMS.md` and `docs/FINDINGS-2026-11-17.md`.
- Not used: the unlicensed upstream card server's source, or the POC repository it came from. See [CLEAN-ROOM.md](../CLEAN-ROOM.md).

## 1. Transport

- Plain HTTP `POST` (any path; cabs use `/`) on the game listener. Default `http://0.0.0.0:28080` (the previous server's port).
- Request and reply bodies are proto2 `Request` / `Response`, `Content-Type: application/x-protobuf`,
  header `X-Nue-Protobuf-Revision: 141` on replies.
- The reply echoes `type` and `request_id`. `error` has no useful default (`ERR_SERVER`), so it is always set.
- The cab parses strictly: **every proto2 `required` field in the reply must be present**, including inside nested
  messages. The server fills unset required fields with their defaults before sending (`ProtoRequired.Fill`) and the
  tests assert nothing is missing (`ProtoRequired.Missing`).
- Body limit 4 MB. Unparseable bodies get HTTP 400. Unknown or unsupported methods get `ERR_REQUEST`.

## 2. Observed order

Boot: `RegisterPcb`, `RegisterPcbAck`, `LoadGameData`, `LoadClassMatch`, `SaveInsideData`, `Ping`, `SaveLog`, `LoadBlackList`.
Card in: `PreLoadCard`, `LoadRanking`, (`RegisterCard` for a new card), `LoadCard`, `CheckCommunication`.
After a game: `SaveBattleLogOn`, `SaveVsmOnResult`; attract-loop reads `LoadSpotInfo`, `CheckTelop`, `LoadTelop`, `CheckResourceData`.
The LM (live monitor) sends `LoadRoom` (418) and `RegisterRoom` (419).

## 3. Key behaviours

- **RegisterPcb**: replies with `server_info`: `SRV_MATCH` carries `matchmaking.matchUrl` (the cab uses it verbatim as
  its matchmaking URL); `SRV_STUN` carries host and port. Nothing is sent when they are not configured.
- **PreLoadCard**: derives the card key from access code + chip id (see [IDENTITY.md](IDENTITY.md)). Unknown card:
  `is_new_card = true` and a pending session. Known card: profile + user group, a session, and `matching_tag` when the
  card has a picked custom room that is open now. A card arriving at another cab ends its older sessions.
- **RegisterCard**: only for a pending session from the same card; creates the card and a pilot id. The request has no name
  field and the game has no call that sets a name: a card's name is whatever the card server holds in `user.player_name`
  (default `PILOT`, or the name the Client gave it, see [IDENTITY.md](IDENTITY.md) "Player name"). The game decides "new card" by the
  absence of `load_player` in the PreLoadCard reply (not by `is_new_card`), so a card that already exists on the card server
  goes straight to the normal login with no registration step.
- **LoadCard**: needs the session and pilot id from PreLoad/Register.
- **SaveVsmOnResult / SaveVsmResult**: stored once in a results ledger (idempotent, see IDENTITY.md) and applied to
  the card's counters in the same transaction. A re-sent result is acknowledged and not counted again.
- **LoadRoom**: always `status = 1` (the LM ignores anything else). Unknown card: `is_new_card = true` (LM shows
  "card cannot be used"). Rooms come from the matchmaker's `/tag/rooms/pilot/{pilotId}`; registry down means an empty
  list, not an error. Tag type 1 is sent as 2.
- **RegisterRoom**: forwards `POST /tag/rooms/register {pilotId, roomId}` with `X-Tag-Secret`; `status 0` = OK, 1 = refused.

## 4. Coverage

Implemented = real behaviour. Partial = real reply, some values are placeholders until captured. Stub = complete,
empty success reply (results are still kept in the ledger where noted). Missing = `ERR_REQUEST`.

| # | Request | State | Notes |
|---|---|---|---|
| 1 | RegisterPcb | Implemented | match URL / STUN from config; cabinet recorded by hashed serial |
| 2 | RegisterPcbAck | Implemented | |
| 3 | SaveInsideData | Implemented | touches cabinet last-seen |
| 4 | LoadGameData | Partial | MS release/new/updated lists and blocklist are config, **empty by default** (*capture*); training limit 60 |
| 5 | LoadRankMatch | Stub | |
| 6 | LoadClassMatch | Partial | only `initial_rate` (*capture*) |
| 100 | PreLoadCard | Implemented | new-card defaults are placeholders (*capture*) |
| 101 | LoadCard | Implemented | |
| 102 | RegisterCard | Implemented | |
| 200 | SaveVsmResult | Implemented | reply is the schema's empty message; ledger (once per match) + player level, suit use count (`ms_skills.ms_used_num`, favourite count), last played |
| 201 | SaveVsmOnResult | Implemented | reply is the schema's empty message; ledger + win/lose per mode, class rate/grade, badge id + `obtained_badge_point` into badge exp, suit use count; mode mapping and `played_at` unit still to confirm on a cab (*capture*) |
| 203 | SaveVscResult | Implemented | ledger + player level, navi familiarity, suit use, badge points; GP is left alone (no field on the request); triad course scores live in card_play_data |
| 204 | SaveVstResult | Implemented | ledger + last-used training settings; not a win/loss stat |
| 205 | SaveVsmToResult | Implemented | ledger + level, navi, suit use; online W/L counters are not changed |
| 206 | SavePracticeResult | Implemented | ledger + practice scene/course high scores only rise |
| 207 | SaveStageResult | Implemented | ledger + stage high scores (best time is the lowest non-zero); continue save data is replaced or cleared on a final-stage clear |
| 210 | SaveCharge | Implemented | acknowledges each charge item and ends this cab's open card session |
| 211 | SaveMedal | Stub | |
| 220, 221, 225 | SaveBattleLog, SaveBattleLogOn, SaveFailedBattleLogOn | Stub | |
| 223 | SaveUserPlayResearchData | Implemented | local badge identity snapshot only, session + pilot scoped; canonical retries are ledgered once; no EXP/points/counter changes or remote telemetry |
| 224 | SaveResultCapture | Stub | |
| 300 | CheckCommunication | Implemented | |
| 303 | LoadAccessCode | **Missing** | never seen in our logs |
| 305, 306 | UsePCoinTicket, RegisterOption | Stub | option settings are owner data (M3/M5) |
| 400 | LoadSpotInfo | Implemented | title/text from config |
| 401 | LoadRanking | Stub | empty ranking |
| 402, 403 | CheckTelop, LoadTelop | Implemented | empty ticker |
| 404, 405 | CheckMovieRelease, LoadSpotUrl | Stub | |
| 406, 407, 409 | LoadReplayCard, PreSaveReplay, LoadMeetingCard | Stub | |
| 410 | SaveTournamentResult | Stub | ledger |
| 416 | LoadBlackList | Partial | thresholds from config, 0 by default (*capture*) |
| 417 | StartTournament | Stub | |
| 418 | LoadRoom | Implemented | |
| 419 | RegisterRoom | Implemented | |
| 500–503 | Ping, CheckTime, SaveLog, CheckResourceData | Implemented | |

The table is the code's `GameService.Table`; `CoverageTests` sends every listed request and checks the reply is complete.

### Badge identity saves

`SaveUserPlayResearchData.badge_id` (required tag 6) is the game's reported badge, including after route play.
It is stored in the card's existing `user_data` and returned by the next `PreLoadCard`; an explicit zero resets
the badge, while an absent badge field is rejected without changing the card. The session must be active and
its card must match `pilot_id`. The `badge` ledger row is not a second battle and does not change player EXP,
class/rate, wins/losses, badge points or last-played time. This game request does not enable remote research telemetry.

Online results likewise apply a present `badge_id`, including zero, and retain the existing badge-point floor,
overflow and no-reset policies. Each result kind uses the existing canonical ledger (session ID excluded), so
an exact retry after a later badge change cannot restore the old badge or add points twice, even across sessions
or a restart. Distinct snapshots are applied in commit/receipt order: research `play_time` has not been established
as the online result's `played_at`, and there is no verified cross-message sequence key. A first-seen conflicting
delayed snapshot cannot safely be classified as old; no timestamp conversion, monotonic badge assumption or
source-priority rule is invented here.

Behavioral reference: MMMIYon/EXVS2-IB-Server's
[`SaveUserPlayResearchData` handler at ddbd45a](https://github.com/MMMIYon/EXVS2-IB-Server/blob/ddbd45a90a389da3b8844b4c41a3932a75285156/Server-Infinite/Handlers/Game/SaveUserPlayResearchDataCommandHandler.cs#L29-L43).
This implementation uses our existing protocol and persistence; no fork code, protocol definitions or artwork are imported.

### Player level, legacy prestige and route difficulty

The current schema carries `player_level_id` and `player_exp`, not a separate PreLoad prestige/EX-round field.
Result application already accepts game-reported levels past 200; it does not add a level-200 cap or reset a card
to level 1. Imported `PrestigeId` remains legacy metadata, not an offset to add to the protocol level.
The [parent's current level handler](https://github.com/Chiang-17/EXVS2-IB-Server/blob/7f4b28057631dbd7801c0b079b8455dcaa9c9a7b/Server-Infinite/Commands/SaveBattle/Common/SavePlayerLevelCommand.cs#L17-L28)
also removes legacy caps/resets, and its
[old round-up endpoint is disabled](https://github.com/Chiang-17/EXVS2-IB-Server/blob/7f4b28057631dbd7801c0b079b8455dcaa9c9a7b/Server-Infinite/Handlers/UI/Player/UpdatePlayerLevelRoundCommandHandler.cs#L7-L13).
Neither source establishes a separate compatible IB1.13.30 EX-round transition or its display thresholds.
Do not introduce legacy tags, guessed level offsets, round-up buttons or data-loss migrations for that purpose.

Route difficulty is distinct from player level, badge and online class. The
[official route update notes](https://web.vsmobile.jp/exvs2ib/news/detail/54) describe higher difficulties
(five stars and above) as requiring a card and a clear of the previous difficulty. The
[community route guide](https://w.atwiki.jp/exvs2infiniteboost/?page=VS.%E3%83%AB%E3%83%BC%E3%83%88%E3%83%90%E3%83%88%E3%83%AB)
specifies a nine-star Stage 3 clear for EXTREME. These describe gameplay conditions, not verified IB1.13.30
numeric difficulty IDs or a protocol unlock predicate. This server already saves per-difficulty stage records
and returns them as `LoadCard.pilot_data_group.high_score_info`; the boot schema has route point parameters and
`root_pattern_id`, not an explicit EXTREME-enable field. A known-eligible, redacted result/next-load fixture or
an authoritative compatible field mapping is needed before changing server behavior. Do not grant fabricated
clears, rewrite badges or patch game/hook binaries as an assumed unlock.

## 5. Unknowns that need a capture

1. `LoadGameData` MS id lists and `OnVsInfo` time limits. With empty lists the cab may show no unlocked suits.
2. New-card defaults in `PreLoadCard` / `LoadCard` (navigators, BGM, gauges, options).
3. `SaveVsmOnResult` mode values per game mode, and whether `played_at` is seconds or milliseconds (both accepted now).
4. `LoadBlackList` values.
5. The error code the cab expects when a card is in use on another cab (today: the older session is ended).

How to capture without touching the running server: `exvs2-card-server capture --listen http://127.0.0.1:28101 --upstream http://127.0.0.1:28080 --out captures/`
forwards everything to the existing server and writes redacted request/reply pairs (secret fields hashed). `captures/` is git-ignored.
