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
