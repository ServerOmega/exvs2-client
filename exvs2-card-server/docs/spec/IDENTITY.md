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

- **Rule** (`PlayerNames`): 1 to 12 characters as the player sees them, from the set the cab can render (Latin letters and digits in
  half- or full-width, hiragana, katakana in full- or half-width, a few symbols, a space between characters), no space at the ends.
  The same rule applies to the Client's new-card box, its rename, Setup's card name and the web card editor's rename. Names that arrive
  from elsewhere (an import, an old database) are fitted rather than refused: hidden characters dropped, cut to 12 characters.
- **New card in the Client**: the typed name becomes the in-game name and the card is created on the Client's own card server at
  once, with the same record the game's registration would make (pilot id, uid and leaderboard key come from the card's values, so
  they are identical). The game's first read then finds a known card and logs in normally. Nothing is registered on a matchmaker:
  it learns a pilot when the card first plays online, as before. If the card server isn't taking new cards, the card is saved
  but not registered, and the game's own registration applies.
- **Rename in the Client** changes the in-game name (refused while the card is in a cab session) and the list names. Only a
  holder of the card's values can do this: the key they derive must be the key stored for the card. A change made elsewhere shows
  in the Client list. The Client's saved names (list labels) are only a stand-in for a card the card server doesn't have yet:
  the game registers such a card under its saved name instead of `PILOT`.
- **Older cards**: the in-game name is shown wherever the card has a real one. A card named only in the Client, whose in-game
  name is still `PILOT`, keeps showing its saved name with a one-tap "use it in the game". Nothing is renamed automatically.
