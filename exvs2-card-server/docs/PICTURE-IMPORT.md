# Importing pictures from a Server-Infinite server or its pictures pack

The card editor, Current room, the post-match summary, Friends, Teams and the leaderboard show the game's pictures and
name lists. The Client never ships them. You import them from your own copy of a Server-Infinite style server, and the
Client stores them under `data/pictures` (images and JSON name lists only) on your PC.

## What you can point it at

| Source | Notes |
|---|---|
| A server folder, its `wwwroot`, or an `images` folder | A folder that has only `images` (a pictures pack) or only `data` (name lists) is accepted. |
| A repository checkout | `WebUIInfinite/Client/wwwroot/data` is found automatically. |
| A `.zip` | The server's release zip (name lists), its separate pictures pack zip, or a repository download. `images/` or `data/` may be at the root of the zip, under its single top folder, or under `wwwroot`. |

A server and its pictures pack are usually two downloads. Import them one after the other, in any order. Everything
that is not a picture (`.webp`, `.png`, `.jpg`, `.jpeg`, `.gif`) under an `images` folder or a `.json` name list under a
`data` folder is ignored: programs, certificates, logs, compressed copies and the server's own web files.

## No duplicates, nothing overwritten

A picture is identified by its place in the folder, which is how the pictures are mapped to IDs (for example
`mobile_suits/<suit id>.webp`, `pilots/<suit id>_<costume>.webp`, `Badge/<badge id>.png`,
`player_level/<variant>/<level>.webp`).

- If that picture is already in the local copy, it is **skipped**: never replaced, whatever the source holds, and never
  added a second time. A second source cannot change a picture an earlier import brought in.
- Only missing pictures are **added**. Each file is written to a temporary name and moved into place without
  overwriting, so a stopped import leaves no half-written pictures.
- Importing the same source again adds nothing and changes nothing. The import result and the preview report
  *pictures added* and *pictures skipped (already here)*.
- Name lists (JSON) are the exception: they are refreshed when their content differs, so a newer server's longer lists
  replace a shorter older one.
- The local copy keeps one record (`data/pictures/import.json`) with each source listed once and the current count of
  files on disk by category.

## Safety

Entries are mapped to a path under the local folder and checked (no `..`, no absolute paths, no links out, no
characters Windows refuses). Pictures over 16 MB and name lists over 8 MB are skipped, a zip may not hold more than
200,000 files or 6 GB, and a zip that lists the same name twice is read once. The source is only read.

## Provenance (clean room)

Only the layout of the pictures pack (folder and file names, which are IDs) and the name-list file names were looked at,
from a public file listing. No source code of the server was opened or copied. Pictures and name lists are the
operator's own downloads, read at run time; none are in this repository.

## Card database import

The card import reads a Server-Infinite 1.13 database by column name like the earlier layouts (see
[LEGACY-IMPORT.md](LEGACY-IMPORT.md)); the preview names its format "Server-Infinite 1.13 (MMMIYon build)". Route Battle
high scores are copied row by row with their difficulty, so extra difficulties are kept. That server has no online tags,
so its ServerId is 0 (pilot id = card number).

## Using the imported badge, cost, mastery and player-level pictures

`wwwroot/card-pics.js` is a small shared helper. It only builds `/api/img/...` paths; the pictures themselves are read at
runtime from the player's imported files. It is loaded by the My card page (`card.html`) before `cardedit.js`.

| Call | Paths tried, in order | Notes |
|---|---|---|
| `window.exvs2CardPics.paths.playerLevel(level)` | `player_level/0/<level>.webp` | level 1..1000; optional second argument = variant folder |
| `window.exvs2CardPics.paths.badge(id)` | `Badge/<id>.png`, then `badges/<id>.webp` | pictures pack uses `Badge/*.png`; id 0 = no badge |
| `window.exvs2CardPics.paths.cost(cost)` | `cost/<cost>.webp` | cost 1500, 2000, 2500, 3000 |
| `window.exvs2CardPics.paths.mastery(id)` | `mastery/mobile_suit/<id>.webp` | mastery id 0..22 |
| `window.exvs2CardPics.masteryRowForUses(uses, rows)` / `masteryIdForUses(...)` | | row / id of the mastery for a suit's usage count, from `data/mastery/MobileSuitFamiliarity.json` (highest `MinimumPoint` reached; the filler row past MASTER is ignored) |
| `window.exvs2CardPics.pic(kind, id, text, { width, variant })` | | an `<img>` that tries each path in turn and then becomes a text tile with `text` (hidden when `text` is empty) |

Card editor spots: player-level picture on the Name page and in the card header; badge picture on the Titles page
(display only); cost icons in the suit picker and the Favorite suits table; mastery picture in the Favorite suits table and
the Pilot costumes page. The player profile popup is not changed by this; it can call the same helper.

## Badges, ranks and Route Battle (2026-12-08)

Behavior was compared with the Server-Infinite 1.13.3 card server (MMMIYon's build). That repository has no license, so
nothing was copied from it; the rules below were written from what it sends the game.

- **Badge** (`PreLoadCard.MobileUserGroup.badge_id` 13) is the VS. Route Battle rank. The game decides rank up and down
  itself and reports the result in `SaveUserPlayResearchData.badge_id` (sent after every play, Route Battle included)
  and `SaveVsmOnResult.badge_id`; the card keeps what it reports. It can't be picked in the card editor (a `badgeId`
  in the save body is ignored). The pictures pack has `Badge/0.png` .. `Badge/53.png`.
- **Badge points** (`badge_exp` 14, signed) add up `obtained_badge_point` from SaveVscResult and SaveVsmOnResult and
  may go below zero. They are never reset on a rank change (Server-Infinite's shipped setting). The per-play amounts
  come from LoadGameData 21-36 in `data/gamedata-defaults.json` (class win 20 / lose -10, route win 10/20/30/40 by
  difficulty, route lose -5, difficulty bonus 0/5/10), the same values that server sends.
- **Route Battle** best records are kept per difficulty, for any difficulty number the game sends
  (`LoadCard.pilot_data_group.high_score_info`). Continue data (`save_data_info`) is replaced when a stage result
  carries one and cleared when it doesn't.
- **Tag team partner** fields (`partner_player_level_id`, `partner_badge_id`, `partner_class_id`, `partner_grade_id`,
  `partner_name`) are filled in the LoadCard reply when the partner's card is on this Client.
- **Class and grade** (Pilot, Valiant, Ace, Extreme; grades 1-10) work as before. The pictures pack has no class or
  grade icons, so those stay text.
- **Top-class point rank** (`PreLoadCard.LoadPlayer.top_point_rank_solo` / `top_point_rank_team`): Server-Infinite 1.13.3
  counts a top-class (class 4) card's place by rate among its own cards. By the user's choice, this Client instead sends
  the card's place on the class solo / class team leaderboard of the matchmaker the cab uses (POST
  `{tag}/leaderboard/position` with the card's board key, answered with the number that board shows). Only a side where
  the card is top class gets a place, only up to 1000. No matchmaker connected, a matchmaker without this call, or no
  answer: 0, no position, no error. Only the reply changes.
