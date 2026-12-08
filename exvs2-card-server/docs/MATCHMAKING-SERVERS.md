# Switching matchmaking servers

This document is the plan for pointing a cabinet at **any** matchmaking server — one the operator runs themselves (for example Server A or EU) or one run by another person or community — **without breaking card data, match history, or the operator's global leaderboard identity**.

"Region" is not the unit of switching. A saved **matchmaking server** is: a label, a MatchUrl, and the tag secret that operator gave you. Server A and EU are only examples of servers this operator already runs. The same rules apply to a third-party matchmaker.

This is not a database migration. Player stats live on the **player's own card server**. Changing which matchmaker a cabinet uses must not rewrite that data, move it off this server, or expose it beyond what the match protocol already needs. Moving from the previous card server software to this one is covered in [MIGRATION.md](MIGRATION.md).

Related documents: [PLAN.md](PLAN.md), [ARCHITECTURE.md](ARCHITECTURE.md), [ROADMAP.md](ROADMAP.md).

## Automatic public discovery

Automatic discovery is enabled by default, with no bundled operational master
address. Fresh installs require a one-time public master configuration under
**Servers > Master list**. Once a master is configured, Servers and **Players > All servers**
use a shared saved-plus-discovered catalog: no Master list Save, Add-to-my-list
or per-region key is required just to see compatible public player feeds.
Startup/background refresh uses the same bounded cache as the web pages.
This needs a future Client update; stock pre.8 only aggregates saved servers.

**Servers > Master list** enables/disables discovery and changes custom master
addresses. `data/master_list.json` version 1 records the explicit enabled state
and up to five masters. Missing settings leave automatic discovery enabled with
no master; the UI explains where to configure one and does not invent or contact
a fallback endpoint. Legacy custom URLs
survive and a legacy explicitly empty file remains disabled. Corrupt or
unsupported-version settings fail closed with a notice instead of resetting
preferences. Existing saved settings are never replaced with a default.
For example, `https://master.example.net/` is a documentation placeholder, not a
service to contact. Public IP URLs supplied by the user remain supported.
Saving discovery settings never selects a matchmaker.

Discovered rows are not bulk-written to `ServerBook`. Saved labels, addresses,
keys, TLS/HTTP choices and IDs win. Optional **Save to my list** only saves that
row without registering a key. **Use this server** saves only the chosen row and
uses the normal connection/key/integrity/pending-switch flow. Discovery itself
never changes active/selected/pending LA, acquires Client keys, copies card data,
changes pin/trust state or enables federation. A removed saved copy can remain
visible as a discovered row; a master disappearance never deletes saved rows.
Stable URL-derived discovery IDs map to saved IDs so favorites follow a save.

Normal HTTP/HTTPS upgrade twins are deduplicated by the existing canonical URL
key, not by IP address or unverified master-provided identity. Source master
URLs and cached-list status remain attached to rows. Fresh results replace the
discovered catalog (including removals); failed masters can use an exact-source
last-good cache for at most 24 hours. Counts come from current compatible
public endpoints, never master counts substituted as live zero/green data.

Bounds: 1 MiB and three seconds per master, 500 parsed rows, at most 50
discovered plus 50 saved rows, 15-second shared read cache, four concurrent
server reads (status and players per server), three-second endpoint timeouts,
64-KiB status / 256-KiB player bodies, and a ten-second overall read deadline.
Large/unresponsive catalogs rotate the refresh starting point; unavailable
details remain unknown and are retried, rather than delaying matching.
Public player observations remain per-server, not deduplicated by name.

Automatic public reads require HTTPS. A plain-HTTP discovered row stays
visible but is not polled or saved from discovery. Add it manually to configure
plain HTTP through the normal explicit policy. Manually configured local/LAN
servers remain supported separately.
Discovery rejects private/loopback/link-local/metadata URLs and checks every DNS
answer at socket connection time, connecting only to checked public IPs.
No proxy, cookies, redirects or credential forwarding are used. Existing TLS,
MM signature, pinned identity and trust-list checks apply; public discovery
cannot enroll or rotate a pin. Discovery does not fetch private profiles,
research data or registration endpoints.

## What stays put

Player stats live on the operator's card server, in the database this process owns:

- Cards and identity fields (ChipId and AccessCode)
- Profiles
- Unlocks
- Play counts
- Win/loss
- Class/rank
- Match history (each row records which matchmaking server was in use, described below)
- Leaderboard submission state

Changing the matchmaking URL, or picking a different saved server in the launcher, **never** rewrites those records and **never** copies the card database to the matchmaker. A player who plays on the operator's Server A server, switches to the operator's EU server, then to a third-party test server, and switches back to Server A still has the same card, the same totals, and the same history they had before the first switch, plus any matches they played in between.

Card data is not sent to a matchmaker except insofar as the game's own match protocol, as recorded in the behavior spec, already requires a value in a given message. This server must not add profiles, unlocks, play counts, ChipId, AccessCode, tag secrets, or other card-server records to that traffic.

## Each saved server is a MatchUrl and tag secret pair

Each saved matchmaking server has its own MatchUrl and its own tag secret. The secret is given by **that** server's operator. It is stored only on this machine (in this server's config, or a restricted file, or an environment variable — never in the public repo, never in the shared launcher server list if that list is synced or exported, and never in logs).

- The launcher already keeps a saved list of matchmaking servers. When the operator picks one, the launcher must write **both** the URL and that server's tag secret into this server's config (or the equivalent settings the admin API exposes).
- It must not leave a previous server's secret paired with a new URL, or the other way around.
- A secret is never sent to a different matchmaker, and is never reused as an example or default for another saved server.
- This server hands cabinets the configured URL and uses the configured secret, as the existing licensed matchmaker already expects.
- Private host addresses and real secrets are never examples in this repository. Labels such as "Server A", "EU", or "third-party test" are fine in docs and in stored metadata.

## Public player names and beamMag live presence

The existing authenticated **POST `/tag/presence`** is reused; there is no second
presence protocol and no use of research rows as a public directory. A Client
reports only to the matchmaker selected for that card/cab, never to every region
or master-list entry. Ordinary server-derived matchmaking mode/state is not
invented by the Client. Coarse `wired`/`wifi`/`unknown` and quality words are
Client-reported context, not independently verified connection quality or P2P
latency.

**Public names are visible by default**, independently of netcode research
sharing. On **My card > Profile > Public display name**, only the signed-in owner
can change "Show my display name on public player lists and live pages".
The owner API is GET/POST `/api/card/public-name`; POST requires a same-origin
request and a boolean `visible`. It cannot choose another card through its body.
Profile extras and research retain their separate preferences.

`data/playerlist-visibility.json` privately stores explicit owner choices. An
existing `playerlist-hidden.json`, or the latest preserved `.bak-web-*` file left
by an older Client that retired the switch, is imported before new defaults.
Hidden owners stay hidden; explicit show/hide survives restart. Invalid or
unreadable visibility data fails closed instead of re-enabling public names.
No card data or old result ledger is rewritten.

Hiding saves the preference first, serializes behind any in-flight presence,
sends the existing authenticated `{pilotId,leave:true}` request, then sends blank
`name`, `hidden:true` and no profile extras on any remaining active heartbeat.
Local public player rows also omit the hidden card. The local operator/owner
can still inspect private cab diagnostics. The game/card-out `SaveCharge`
signal removes the active presence; cab exit, stale-card cleanup and per-origin
switch leaves use the same endpoint. An unreachable/old server may retain a
stale row until its normal expiry; a successful preference save is not claimed
as a confirmed remote update unless the presence request was acknowledged.
Public caches may add their documented short refresh delay.

The pilot contract retains a **32-KiB request bound**, 30-second heartbeat,
90-second server TTL, signed matchmaker replies, scoped per-origin
`X-Tag-Secret` Client keys and normal `X-Pilot-Proof` card signatures.
Presence and leave share the exact same POST route. Hidden names are blanked
inside the serializer as well as at the Client call site. Raw IP/adapter
identifiers, card/access/serial data, credentials and arbitrary profile keys
must not enter the website's allowlisted public projection.

Normal onboarding follows each server's advertised policy: open servers issue
an untrusted zero-ID Client key automatically when a connection needs it;
invite-only or privately provisioned servers retain their existing restrictions.
Master publisher credentials are never Client/tag keys. Generic `/tag/*`,
admin/card and research-export permissions are not granted by discovery.
When manual provisioning is required, import only the raw own-key string through the supported saved-server secret
API; it seals the key using `SecretFiles` in
`data/server-secrets/{saved-server-id}.secret`. Do not copy raw keys over sealed
files or paste credentials into source, logs, screenshots or public docs.
Old servers without public details keep ordinary matching/room/research
behavior; an unsupported presence route fails only that optional presence
request, with no tight retry or registration storm.
In particular, an optional presence 401/403 is not promoted into the Client's
required matchmaking-access gate. Existing explicit invite/key, integrity and
netcode gates remain in force for the operations that require them.

## Leaderboards

There are two kinds of board, and they are not mixed.

### The operator's own global leaderboard

Community leaderboards this operator already runs (the existing public page or Discord, not a site on this card server) identify a card once.

- The identity used to submit or update an entry is the preserved card identity, the same one [MIGRATION.md](MIGRATION.md) keeps unchanged. Public pages still must not display ChipId, AccessCode, or other secrets.
- Which matchmaking server was last used is **metadata on a submission**, not part of the identity key. A player who moves from Server A to EU, or from either of those to a third-party matchmaker, does not get a second row, and their existing totals are not reset.
- Resubmission is **idempotent**: a submit or resubmit with the same card identity updates the existing entry. It does not append a duplicate and does not zero the row.
- After a server switch, this server may resubmit the card's current cumulative stats with updated matchmaker metadata, so the board reflects the move without creating a new identity.

The recommended display rule, to be confirmed or replaced before M4 leaderboard work is considered done (see [PLAN.md](PLAN.md)):

- A card's optional **last matchmaker** label is the saved-server label (or host name, never a private address in public material) of its most recent accepted submission to this operator's board.
- Cumulative stats remain a single entry for that card. They are not split, reset, or copied when the last-matchmaker label changes.
- A filtered view may show entries whose current label matches, or matches whose history label matches, without inventing a second identity.
- Switching back to a previous server, followed by the idle-time resubmit below, can set that label back. Totals do not rewind.

### Third-party matchmaker leaderboards (opt-in)

A third-party matchmaker may run its own board. Submitting to it is **opt-in per saved server, default off**. Turning on submission for one server does not turn it on for others.

- These submissions are separate from the operator's own global leaderboard. They must not replace, split, or reset the single per-card entry on this operator's board.
- Never send ChipId, AccessCode, tag secrets, admin tokens, or raw card records.
- If the protocol or that board's API allows a stable identifier at all, send only a **derived pseudonymous id** computed locally on this card server. A reasonable design is a keyed hash of the preserved card identity with a secret that never leaves this card server. The third party must not be able to recover ChipId or AccessCode from it.
- Prefer a distinct derived id **per third-party server**, so two communities cannot correlate the same player across boards unless the operator explicitly opts into a shared identity.
- If the protocol has no safe way to submit without sending secrets or raw identifiers, do not submit. Opt-in stays off.

## Match history records which server was used

Each match history row stored on this card server records the matchmaking server that was in use at the time of the match (the saved-server label and/or host name, never a private host address in public material or logs that leave the machine).

- History is append-only with respect to completed matches. Switching servers does not delete, rewrite, or move old rows.
- A player who played on Server A, then EU, then a third-party server, then Server A again keeps all of those matches, each tagged with the server they were played on.
- Views in the launcher and the CLI can show that label next to each match.

## Trust model

A matchmaker, especially one run by someone else, is **untrusted**.

- This card server must validate anything it receives from a matchmaker: expected fields, types, sizes, and ranges. Unexpected fields are ignored. Malformed or contradictory payloads are dropped and logged without secrets.
- A matchmaker must **never** be allowed to write card stats, profiles, unlocks, play counts, win/loss, class/rank, or match history directly.
- If a match result arrives via the matchmaker, it can be used only after validation, and only as the behavior spec allows. It is not an authoritative overwrite of cumulative totals.
- Rate-limit traffic to and from matchmakers, including `/status` probes, result or leaderboard submissions, and any other matchmaker-facing calls.
- The operator's own remote matchmaker (for example a VPS) is still a separate trust domain for card data: stats stay on this card server.

## Compatibility

A matchmaking server should advertise a protocol version on `GET /status` (the licensed matchmaker already includes a version field in that response).

- The launcher and this server record the protocol version range they support.
- If `/status` is missing, unreachable, or reports a version outside that range, the launcher **warns** before the switch is applied. A known-incompatible version should not be applied silently.
- Until `/status` exists on a given server, the launcher may still save the entry and show a ping by other means, but it must not claim the server is a compatible matchmaker.

## When a switch is allowed

A switch is allowed only when cabinets are **idle**:

- No cabinet is in a matchmaking queue.
- No cabinet is in a match.
- No card login or save is in progress.

An in-progress queue or match cannot be moved to another matchmaker. The launcher, and the admin settings-set path, must refuse a MatchUrl or tag-secret change until those conditions are met. If a cab is busy, the operator waits or stops the queue first.

## Switching back

Switching back to a previous saved server restores prior matchmaking configuration with no data loss:

- Card data was never moved, so it does not need to be restored.
- The launcher writes that server's URL and that server's tag secret as a pair. Secrets for other servers stay local and are not sent.
- An idle-time idempotent resubmit may update the last-matchmaker label on the operator's own board. It does not reset totals or create a duplicate.
- Match history still contains the matches played on the other servers, tagged as such.
- Opt-in third-party board settings stay as the operator left them; switching back does not silently start or stop those submissions.

After the round trip, the card's stats screen matches what the operator would expect from "the same card, plus any matches played while away."

## Suggested operator procedure

1. Confirm every cab is idle.
2. In the launcher, pick the destination saved matchmaking server (any operator). The launcher sets MatchUrl and that server's tag secret together, and warns if `/status` reports an incompatible protocol version.
3. Confirm this server is using the new pair (CLI or launcher status), and that the previous server's secret is not still configured.
4. Optionally resubmit current cumulative stats so the operator's own board's last-matchmaker label updates. Leave third-party board submission off unless the operator has chosen it for that server.
5. Start play on the new server.
6. To go back, or to move to any other saved server, repeat from step 1.

No database copy and no freeze of the card server itself is required for a matchmaking-server switch, because the card database is not the thing that is changing.

## Compatibility tests

The official check is the matchmaking-server-switch row in the [ROADMAP.md](ROADMAP.md) parity matrix. It must be run on real cabinets before 1.0. The required round trip is:

**own Server A → own EU → a third-party test server → back to own Server A.**

1. Record stats and the operator's global leaderboard entry for a test card the operator controls, while the cab is configured for the operator's own Server A server.
2. With cabs idle, switch to the operator's own EU server (URL and that server's tag secret as a pair). Confirm the in-game stats screen is unchanged.
3. Complete a test match on EU if possible. Confirm match history gained a row tagged with that EU server, totals went up by that match only, and the operator's community entry was updated rather than duplicated or reset.
4. With cabs idle, switch to a **third-party test** matchmaking server (URL and the secret that operator provided; the Server A and EU secrets must not be sent). Confirm the stats screen is still unchanged, and that ChipId, AccessCode, and tag secrets are not present in traffic to that matchmaker beyond what the match protocol requires. If a test match is possible, history records that server's label or host, and the operator's global entry is still the same identity. Third-party board submission stays off unless this step is explicitly testing opt-in, in which case only a derived pseudonymous id is sent.
5. With cabs idle, switch back to the operator's own Server A server. Confirm stats still include the matches played while away, history still tags those matches with the servers they were played on, the operator's community entry is still the same identity, and nothing was lost.
6. Confirm that a switch attempted during a queue or match is refused, and that an incompatible `/status` protocol version produces a launcher warning.

Reports of this test must not include private host addresses, tag secrets, or card identifiers.

## What stays out of this repository

- Private matchmaking host addresses, including any VPS addresses.
- Real tag secrets, admin tokens, and card identifiers.
- Raw leaderboard dumps that include those values.

Clean-room rules are unchanged: see [CLEAN-ROOM.md](CLEAN-ROOM.md).

## Card proof on /tag calls (2026-11-24 security audit H1)

Every /tag request this Client sends for one of its own cards carries `X-Pilot-Proof`: the card signs the method,
path, time, a nonce and the body hash with its sign-in key (the same P-256 key as hub card sign-in, derived from the
card's owner key; nothing new is stored). A matchmaker with `OnlineTag.PilotProof` = `bind` (its default from this
release) ties the player to the card the first time a proof arrives, so another key can't act for that player and
the player keeps working when the card moves to another Client or server. Older matchmakers ignore the header.

- Signed: the players a request acts for (`pilotId`, `fromPilotId`, `ownerPilotId`, `amId` in the JSON body, or the
  player id in GET routes such as `/tag/room/{pilotId}`), only when that card is on this Client. Up to 4 per request.
- Clock: the proof time must be within 5 minutes of the matchmaker's. When the PC's clock is far off, the Client learns
  the matchmaker's clock from its reply and retries once.
- A `403` with `X-Tag-Key: proof-required` / `proof-invalid` is about one player, not this Client's key: it doesn't
  mark the key as rejected. `pilot-proof-mismatch` (`X-Tag-Key: pilot-claimed`) means another card owns that player id.
- Code: `src/Exvs2.CardServer.Core/Matchmaking/PilotProofSigner.cs` (used by the room/friends/invites client, the player
  list, current room and result claims).

## Netcode settings fingerprint

The hook's delay netcode (SmartDelay, AgreedStartDelay, ping profiles, FramePacer, TimeSync, input redundancy and the
rest of `HookDllSettings.NetcodeProfile`) only works when every cab in a match runs the same values. The hook protocol
window (`netProto`/`netProtoMin`/`netProtoMax`) can't show that: an operator can unlock netcode under Advanced, and an
ini can be edited by hand. So the Client also reports what its cabs actually run:

- `netcodeProfile` in the `/tag/presence` body: one fingerprint, that of the game folder (cab) the card is in, when that
  folder has a trusted hook. A card not seen at a cab gets the Client's value when all its cabs agree, otherwise nothing.
  The `X-Exvs2-Netcode-Profile` header on signed matchmaker requests carries the Client's single value when all its
  cabs agree and is omitted otherwise. Omitted when no folder has a trusted hook. Older matchmakers ignore both.
- A fingerprint is `n1-` plus 16 hex digits: the start of a SHA-256 over sorted `key=value` lines for `Enabled` and
  every netcode profile key, read from `xinput-hook.ini` or the DLL's built-in default when missing. On/off values are
  written as 1/0 and numbers in plain form, so `on`/`1` or `1.0`/`1` give the same fingerprint. Overlay and other
  non-netcode keys are not included. Every cab with netcode locked (the default) reports the same value.
- A matchmaker can pair only players whose fingerprints are equal, or warn, the same way it treats the protocol window.
  The value says nothing about the player beyond which netcode settings their cabs run.
- When two game folders on one Client report different fingerprints, Home shows a one-line notice ("Your cabs use different
  delay settings. ..."), because those cabs would stall against each other.
- Code: `src/Exvs2.CardServer.Local/GameFiles/NetcodeFingerprint.cs`, `HookPolicy.NetcodeReport`.
