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
