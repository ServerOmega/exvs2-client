# Importing cards from the previous card server

`exvs2-card-server import-legacy` is a one-time import from the database of the card server people run today
(`ServerInfinite.db`). It moves every card with its stats, settings, teams and match history, keeps each card's
identity, and is safe to run more than once. This file is the field-level mapping spec required by
[MIGRATION.md](MIGRATION.md).

## Provenance (clean room)

- Source of the mapping: the game's own schema ([GAME-PROTOCOL.md](spec/GAME-PROTOCOL.md), rendered from the game
  executable), plus **read-only inspection of the operator's own database copies** on 18 Nov 2026 (two copies taken
  with the old servers running; WAL files were empty). Only table names, column names, types and value shapes were
  looked at. No source code of the previous server was opened or copied.
- The wire pilot id rule (`ServerId x 1,000,000 + card number`) is documented in the licensed
  [exvs2-matchmaking](https://github.com/ServerOmega/exvs2-matchmaking) docs (ONLINE_MATCHMAKING.md, cross-server
  online tag) and matches what the copies show.
- No real card values are in this repository. Tests build a synthetic database at run time
  (`tests/Exvs2.CardServer.Tests/LegacyFixture.cs`) with obviously fake identifiers.

## How to run it

In the Client's web UI the same importer runs from the first-run setup step and from Settings, with a preview, a
backup and an undo: see [OLD-DB-IMPORT.md](OLD-DB-IMPORT.md). The command line:

1. Close the old card server (so nothing writes while you copy).
2. Copy `ServerInfinite.db` to another folder. Leave the original where it is; you can switch back to the old server at any time.
3. Dry run (writes nothing):

   ```bash
   exvs2-card-server import-legacy D:\copies\ServerInfinite.db --old-config "D:\old-server\Configurations\server.json"
   # or, if you know it: --server-id 1
   ```

4. Check the report: card counts, history counts, "stats parity: OK", "source file unchanged: yes".
5. Run it again with `--apply`. Running it a third time imports nothing ("already here").
6. Start this server (it uses port 28080 by default, like the old one).

`--old-config` reads only `OnlineTag.ServerId` (top level or under `CardServerConfig`, any key case) (and, when that is 0, the `tag_server_id.txt` next to it). It does not
read or copy the tag secret; use `import-config` for the matchmaker settings. `--label NAME` sets the origin label
(default `legacy`). `--json` prints the report as JSON. The exit code is 0 only when parity is OK and the source file
did not change.

## Safety rules the importer enforces

- **Never the live file.** It refuses a database that sits next to `Server.exe` / `Server.dll` or a `Configurations`
  folder, and one with a non-empty `-wal` file (still open, or the copy is missing recent writes). These checks cannot
  be overridden. It also refuses this server's own database and anything that is not SQLite or has no card table.
- **Read-only.** The file you point at is opened once for reading (shared) and copied to a private temporary snapshot
  (mode 0600 on Linux); every query runs on the snapshot in SQLite read-only mode, and the snapshot is deleted
  afterwards. The source's SHA-256 is checked before and after.
- **No secrets copied.** Access code and chip id are used in memory only to derive the card key; they are never
  stored, logged or printed. (Fresh-identity imports also keep a keyed hash of the old access code as a second sign-in
  key, see OLD-DB-IMPORT.md.) Session ids, upload tokens, team-formation tokens, the last cabinet, visit tokens/IPs and
  save-data URLs are dropped.
- **All or nothing.** The whole run is one transaction. After inserting, it reads each card's stats back and compares
  them with the source; on any mismatch nothing is written.

## Identity

| What | How | Why |
|---|---|---|
| Card key K, uid, owner key, leaderboard key | derived from `AccessCode` + `ChipId` exactly like a card that registers here ([IDENTITY.md](spec/IDENTITY.md)) | the cab and the owner's launcher recognise it as the same card; only the owner can edit it |
| Pilot id | `ServerId x 1,000,000 + exvs2ob_card_profile.Id` (the id the old server sent to cabs and the matchmaker) | friends, tag teams and boards on the matchmaker are keyed on it, so nothing duplicates or resets |
| Re-runs | skipped when the uid is already here, or the same (old server id, card number) was imported before | idempotent |

Friends are not in the old database (the matchmaker keeps them, keyed on the pilot id), so they carry over because the
pilot id does.

## Field mapping

Tables are linked to a card through their foreign keys (found at run time), so child tables such as command messages
or titles follow their card. `PreLoad` = `PreLoadCard` reply, `LoadCard` = `LoadCard` reply.

| Old table.column | New field | Notes |
|---|---|---|
| card_profile.UserName | PreLoad user.player_name, card name | cleaned, max 12 characters |
| card_profile.Gp | user.gp | |
| card_profile.LastPlayedAt | load_player.last_played_at, card last played | Unix seconds |
| battle_win_loss_record.* (14 counters) | load_player total/shuffle/team/class_solo/class_team/fes/free win and lose | 1:1 |
| battle_player_level.PlayerLevelId / PlayerExp | load_player.player_level_id / player_exp | |
| battle_player_level.BadgeId / BadgeExp | user.badge_id / badge_exp | |
| battle_solo_class_record.ClassId / Rate / Grade / TopPointRankEntryCount | load_player class_id_solo / rate_solo / grade_solo / top_point_rank_num_solo | |
| battle_team_class_record.(same) | the `_team` fields | |
| player_profile.OpenRecord / OpenEchelon / OpenSkillpoint | user.open_record / open_player_level / open_skillpoint | Echelon = player level (the one left over) |
| gamepad_setting.GamePadStyle / CommandDispConfig | user.game_pad_style / customize_group.command_disp_config | |
| gamepad_setting.XKey…RsbKey | LoadCard gamepad keys | 1:1 |
| user_default_title.TitleTextId / CustomText | customize_group.default_title_customize | |
| boost_setting.GuestNavBoost | customize_group.guest_nav_boost | |
| navi_setting.BattleNavAdviseFlag / NotifyFlag | customize_group battle_nav flags | |
| quick_start_setting.QuickStartFlag | customize_group.quick_start_flag | |
| quick_start_setting.(mode, rule, team, suits, bursts, stage) | LoadCard quick_start_info | |
| navi.* | user.guest_navs | 1:1 except BattleNavRemains |
| favourite_ms.MstMobileSuitId / BgmSettings / BgmPlayMethod / BurstType | user.favorite_mobile_suits (ms_used_num from ms_usage) | |
| ms_usage.MstMobileSuitId / MsUsedNum / CostumeId / TriadBuddyPoint | LoadCard pilot_data_group.ms_skills | |
| ms_usage.SkinId (non-zero) | user.skin_change_mobilesuits | |
| training_profile.* | pilot_data_group.training | 1:1 |
| route_battle_high_score.* | pilot_data_group.high_score_info | 1:1 |
| customize_profile.DefaultGaugeDesignId / DefaultBgmSettings / DefaultBgmPlayMethod / BgmSafeMode | LoadCard customize | |
| general_setting.FixPositionRadar / MarkerColorId | LoadCard radar_type / marker_color_id | |
| message_setting.MessagePosition / CommandMessageAutoFlag | LoadCard message_position / command_message_auto_flag | 1 = left |
| command_message_data (Mode 0 / 1 / 2) | solo / team / instant_team command messages | Mode order to verify on a cab |
| ms_sticker.* | LoadCard player_sticker | trackers kept, not mapped |
| stage_save_data.* | LoadCard save_data_info | save_data_url dropped |
| tag_team_data.Id / TeamName / OnlineRankPoint / RemotePartnerName | tag_teams id / name / group_tag_point / partner_name | tag_status = 1 (the documented value that shows the list) |
| tag_team_data.RemotePartnerPilotId, else TeammateCardId | tag_teams.partner_id | a same-server teammate gets its wire id |
| battle_history + battle_self / ally / target / action_log | one `results` row per battle (`kind = legacy-battle`, stored only, not re-counted) | payload is JSON with the battle and its participants; `mode` from BattleMode where known |

Text lists (BGM settings, pose and costume ids, custom chip ids) are read as JSON arrays or separated numbers.

### Kept but not sent to the cab yet

Everything else that belongs to a card is stored unchanged (minus secrets) as JSON in `legacy_cards.extra`, so nothing
is lost and a later version can map it. The dry-run report lists these columns. Today that is: per-suit PvP stats,
player battle and burst statistics, challenge mission, license score, triad (course, partner, scores), titles other
than the default title (ornament, effect, background, sub titles, class-match and triad titles), opening / playing /
result / shuffle messages, the default sticker, private match room settings, online pair and quick-online tag
settings, team cosmetics (emblem, BGM, effect, background, name colour, skill points, boosts, shared tag code),
prestige, class change status, max position, weekly counts, upload replay/image file lists and a few flags.
`exvs2ob_invalid_visit` is not card data and is skipped.

## Open points

- Confirm on a real cab: the command-message Mode order, `top_point_rank_num_*`, and that imported tag teams show.
- Leaderboard continuity: the old server's board key is a salted hash of the local card number. The new server's key
  is server-independent. When the leaderboard submit is built (M4), either the matchmaker merges by pilot id or the
  importer also carries the old salt; the old card number and pilot id are already kept in `legacy_cards`.
