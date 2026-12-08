# Card identity, results and migration

Goal: a card keeps the same stats, pilot id and leaderboard identity on any card server and behind any matchmaker.

## Card key

`K = HMAC-SHA256(key = AccessCode, msg = "exvs2-card-owner-key-v1|" + ChipId)`, both trimmed and upper-cased
(same as the admin-API prototype, [ADMIN-API.md](../ADMIN-API.md) §2). The server stores `K` only, never the raw
access code or chip id. The owner's launcher derives the same `K` from `card.ini` to sign in.

| Derived value | Formula | Used for |
|---|---|---|
| card uid | first 16 bytes of `HMAC(K, "exvs2-card-lookup-v1")`, base64url | database key, owner sign-in lookup, export bundles |
| leaderboard key | first 16 bytes of `HMAC(K, "exvs2-leaderboard-v1")`, hex | the same on every server: what a matchmaker should dedupe on |
| pilot id | `HMAC(K, "exvs2-pilot-id-v1|" + attempt)` mapped into `cards.pilotIdMin..Max`; next attempt on a local clash | the id the cab and matchmaker see |

Imported cards keep their pilot id. A clash on import is reported, never overwritten.

## Results

Each result is stored in a ledger with `idem_key = SHA256("exvs2-result-v1|" + uid + "|" + kind + "|" + body)`,
where `body` is the game's result message with the server-issued `session_id` cleared. The ledger has a UNIQUE index;
the insert and the stat change happen in one transaction. A re-sent result (cab retry, card moved servers, import then
replay) is acknowledged and not counted again. Each row records the matchmaker label in use.

## Export / import

`admin export` writes a JSON-lines bundle (`exvs2-card-bundle` v1: header, then one card per line with K, protos,
and its ledger). It holds card keys: treat it like a backup. `admin import <file>` is a dry run unless `--apply`;
it is copy-only, skips cards already present, keeps pilot ids and ledger keys, and checks every uid against its key.

Importing from the current (upstream) card server's database: `import-legacy` (dry run unless `--apply`). Cards keep
their identity (K from the same access code and chip id) and the wire pilot id the old server used
(`ServerId x 1,000,000 + card number`). Mapping spec: [LEGACY-IMPORT.md](../LEGACY-IMPORT.md).

## Player name

A card has one name: the in-game player name (`user.player_name`; the card server's `CardRecord.Name` is a copy for lists).
The game never sets it: no request carries a name and the game has no name-entry screen, so it shows what the card server sends.

- **Rule** (`PlayerNames`, 2026-12-08): 1 to 12 characters, counted as UTF-16 code units (what the game's text drawing steps through),
  no space at the ends. A character is allowed only if the game's own font has a glyph for it. The allowed set is the glyph table of the
  game's "Normal" bitmap font (see below): all printable ASCII, Latin-1 letters and symbols from U+00A1 to U+00FF (not U+00A0), a few
  Latin letters with accents (ı Ł ł Œ œ Š š Ÿ Ž ž), Greek and Cyrillic letters, hiragana and katakana (U+3041–3093, U+309B–309E,
  U+30A1–30F6, U+30FB–30FE), 6,356 kanji, full-width Latin and digits, and common symbols (for example ・ ★ ☆ ♪ ∞ ← →). It does
  **not** include half-width katakana (U+FF61–FF9F), emoji or anything above U+FFFF, control or invisible characters. 7,084 characters
  in all. A refused name gets one plain line ("That name has a character the game can't show." or the emoji line). The same rule applies
  to the Client's new-card box, its rename, Setup's card name and the web card editor's rename. Names that arrive from elsewhere (an
  import, an old database) are fitted rather than refused: characters the font can't draw are dropped, cut to 12 units.
- **Where the set comes from** (fast-decomp on the game exe, and the game's data): the exe's text code is a bitmap-font renderer
  (`VDK::ENG::CBitmapFont`). Its glyph lookup takes one 16-bit UTF-16 code unit and finds a 32-byte entry by the unit's high and low byte;
  a code unit with no entry is drawn with the asterisk's glyph. The game's data packs hold three font files in the "NUF" format: one
  "Bold" (229 glyphs, Latin only) and two "Normal" fonts (7,084 glyphs each, identical sets). The allowed set is the "Normal" set. The
  packs that the reader couldn't fully unpack (906 of 17,536) showed no font file at the start of any item that could be read, and no
  uncompressed font header anywhere. The game has no name-entry screen, so there is no separate list of characters a player may type.
  12 is this project's limit (from the original editor spec), not one found in the game code or protocol.
- **New card in the Client**: the typed name becomes the in-game name and the card is created on the Client's own card server at
  once, with the same record the game's registration would make (pilot id, uid and leaderboard key come from the card's values, so
  they are identical). The game's first read then finds a known card and logs in normally. Nothing is registered on a matchmaker:
  it learns a pilot when the card first plays online, as before. If the card server isn't taking new cards, the card is saved
  but not registered, and the game's own registration applies.
- **Rename in the Client** changes the in-game name (refused while the card is in a cab session) and the list names. Only a
  holder of the card's values can do this: the key they derive must be the key stored for the card. A change made elsewhere shows
  in the Client list. The Client's saved names (list labels) are only a stand-in for a card the card server doesn't have yet:
  the game registers such a card under its saved name instead of `PILOT`.
- **Client cards on cabs**: every Client card of a cab that uses this Client's card server is registered here (`SettleCardNames`), under
  the name given to it or `PILOT` if none, so the game never shows its set-up screen for it. It runs at start, when Play starts, after
  a card is made or swapped in, and (at most every 20 seconds) when "Your cards" is read; registering twice changes nothing.
- **Older cards** (once per card, automatic): the wanted name is the card's in-game name, or the Client's list name when the in-game name
  is missing (empty or the default `PILOT`; a made-up list label such as "Cab 1 card" doesn't count). It is made to fit the allowed set
  (characters the font can't draw are dropped, cut to 12, `PILOT` if nothing is left). If it differs from the in-game name, the in-game
  name is set to it. A backup of the card database is saved first (`backups/before-card-names-<time>.db`), once per run. A card in a cab
  session is skipped and tried again later, and so is a card whose stored key isn't the key of the card values this Client holds. Only the
  name changes: pilot id, uid and leaderboard key stay, and no row is added. Each change is logged as one plain line. The check is flagged
  done per card (`NameChecked`), so a name set back to `PILOT` later is not overridden again.
