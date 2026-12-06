# Import from the old card server (web UI)

The Client's first-run setup has a step **"Cards from your old card server"**, and the same panel is in
**Settings → Import cards from the old card server**. It brings players' cards over from the card server used before,
with a preview first, a backup of this Client's database before anything is written, and an undo.

The field-level mapping for the previous card server's database is in [LEGACY-IMPORT.md](LEGACY-IMPORT.md) (the
`import-legacy` command uses the same importer). This page covers the web flow and its safety rules.

## What you can point it at

| Source | How it is recognised | What happens |
|---|---|---|
| The previous card server's folder (for example `G:\server`) | `ServerInfinite.db` (or another `*.db`) in the folder or its `data` subfolder | ServerId is read from `Configurations\server.json` next to it (`OnlineTag.ServerId`, top level or under `CardServerConfig` as the old Server-Infinite writes it, any key case; or `tag_server_id.txt`); otherwise you type it under *More options* |
| The previous card server's database file | has the `exvs2ob_card_profile` table | as above |
| A `cardserver.db` from an earlier build of this Client | has `cards`, `meta` and `results` | cards are copied with their game data, pilot id and history; cards already here are left alone |

## Flow

1. **Preview.** The file is copied byte for byte into a private temp folder (opened for reading with full sharing:
   never with SQLite, never for writing, never locked). If the old server is still running and its `-wal` file has
   data, the `-wal` is copied too and folded into *our copy* only; the preview warns that the old server should be
   closed for a guaranteed-complete copy. The copy is checked (`PRAGMA quick_check`), then the real import runs
   against this Client's database in a transaction that is undone. The preview shows:
   - cards in the old database, players with a name, how many would be imported / skipped / overwritten, match history
     rows, tag teams, the stats check, and whether the old file is byte-for-byte unchanged;
   - a table of data types: **imported**, **kept with the card (not used yet)**, or **missing** in the old database;
   - the cards that are already here (old name → name here, a 6-character uid hint), and whether each may be overwritten;
   - what is not carried over, and warnings (missing tables or columns, unreadable cards).
2. **Import** (enabled only for the exact path and options that were previewed, and refused while a cab is running or
   connected). This Client's database is backed up first with the SQLite backup API to
   `data/backups/before-import-YYYYMMDD-HHMMSS-xxxxxx.db`, then the import commits in one transaction (all or nothing;
   on a stats mismatch nothing is written and the backup is removed). An audit row `legacy-import` is written.
3. **Undo last import.** Restores that backup into the live database (SQLite backup API, so the server keeps running),
   after saving the current state as `data/backups/before-undo-*.db`. If cabs saved any card after the import, the
   undo asks for confirmation first because that progress goes back too. Refused while a cab is running or connected.

The temp copy is deleted when the preview or import ends. No copy of the old database (it holds the cards' access
codes and chip ids) is kept in the data folder.

## Conflicts: a card that is already here

- **Default: skip.** The card here is left as it is.
- **Overwrite** (checkbox): the card keeps its row, uid and key; its game data (stats, settings, unlocks, name) is
  replaced with the old server's, and old match history is added without duplicates (history rows carry idempotency
  keys). It keeps the old server's pilot id when that id is free here, otherwise its current one (noted in the warnings).
- **Who can be overwritten.** During first-run setup, any card (nobody has played on this Client yet). After setup,
  only a card that an earlier import created and that no cab has saved since, so "refresh from the old server" works,
  but the import can never be used to change a card a player made or played here. Other cards are listed as
  "not allowed to overwrite" with the reason.

Owner-only card edits are unchanged: this is a one-shot operator import; it adds no operator card-edit route.

## Signing in with the usual access code

A card that is imported onto a fresh identity keeps the access code its player always used as a second sign-in key. Only a
keyed hash is stored (table `card_access_linked`, same HMAC key file as `card_access`); the code itself is never stored.
Typing the old code signs in to the imported card (same trim and upper-case rule as any code). The card keeps its new uid,
pilot id and leaderboard key: only the sign-in changes, so nothing clashes with a board entry.

- **Closed cabs.** After an import, a cab whose `card.ini` holds one of those old codes gets the imported card as its Client
  card (the same swap as Cabs › Swap, reversible with Undo). `card.ini` is never written. A cab whose game is running is left
  alone; a cab whose current Client card has already played is kept as it is. The import note says how many cabs changed.
- **Link my old access codes** (Settings › Import). For cards imported by an earlier build. It re-reads the same old data
  (copy only, read-only, the remembered folder unless another is picked) and adds the code hashes to the cards that were
  already imported. It creates no cards and changes no stats or board keys, and a second press adds nothing. A card is linked
  only when it is proven to be that player's card: a match on the old battle history, or, when it has none, the same name.
  Anything else is counted as "not matched" and left alone. `POST /api/op/import/link {path?, serverId}` (operator only).
- Owner-only edits are unchanged: the code only proves who the player is, and it is already in the old data the operator
  imported from.

## Unknown or missing columns

The old database is read by column name. A mapped column that is missing gives the new-card default for its field
and a WARN in the preview and in the log. A whole table that is missing shows as **missing** in the table and a WARN.
Columns this Client has no field for yet are stored with the card (`legacy_cards.extra`) and listed under
"Kept with the card, not used yet" (logged at WARN with table and column names only).

## Not carried over

- Access code and chip id: used in memory to derive the card key, never stored, logged or shown. The one exception is
  the next section: the access code's keyed hash (never the code) is kept as a second sign-in key.
- Sessions, upload tokens, the last cabinet, visit tokens and addresses, save-data URLs: dropped on purpose.
- `exvs2ob_invalid_visit` and any table not linked to a card.
- Replay and picture files: only the old lists are kept with the card; the files are not copied.
- Friends: not in the old database. The matchmaker keeps them by pilot id, which is kept.
- The old leaderboard key (see LEGACY-IMPORT.md, open points).
- From an earlier build of this Client: sessions, the cabinets list, the audit log, and the old-server extra data
  (`legacy_cards`) of cards it had imported.

## What is never shown or logged

Access codes, chip ids, card keys, old card numbers, pilot ids, serials, IPs and full paths of the old server do not
appear in the preview, the API reply or the log. Problem lines are masked (`old card #…`), and every text goes through
the same `Redact.Text` filter as the rest of the log. Card names (what the cab shows) and a 6-character uid hint are
shown so the operator can tell cards apart.

## API (operator only, same-origin)

| Route | Body | Does |
|---|---|---|
| `POST /api/op/import/preview` | `{ path, serverId?, oldConfig?, overwrite }` | preview, writes nothing |
| `POST /api/op/import` | same + `apply: true` | backup, then import (409 while a cab is busy); `apply: false` = preview |
| `GET /api/op/import/undo` | | last import (backup name, time, cards changed since) and the import/undo backups |
| `POST /api/op/import/undo` | `{ force }` | restore the last import's backup |

## Provenance (clean room)

- Written 2026-11-19 for `feature/old-db-import`, on top of the existing `import-legacy` importer (whose mapping and
  provenance are in [LEGACY-IMPORT.md](LEGACY-IMPORT.md)).
- The old database format was checked again only from the operator's own database copies on the build box, by schema
  (table names and column counts) from a temp copy; no row values were printed. A dry-run preview against those
  copies (counts only) matched the schema the importer expects.
- No source code of the previous card server or any unlicensed upstream tree was opened or copied. The code
  (`OldDbImport`, the overwrite path in `LegacyImport` / `CardStore.Overwrite`, the web routes and the panel) was
  written fresh.
- Tests use synthetic databases built at run time (`LegacyFixture`, fake identifiers); no real database is in the
  repository, the tests or the source bundle.
