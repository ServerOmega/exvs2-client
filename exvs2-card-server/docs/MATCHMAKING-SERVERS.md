# Switching matchmaking servers

This document is the plan for pointing a cabinet at **any** matchmaking server — one the operator runs themselves (for example Server A or EU) or one run by another person or community — **without breaking card data, match history, or the operator's global leaderboard identity**.

"Region" is not the unit of switching. A saved **matchmaking server** is: a label, a MatchUrl, and the tag secret that operator gave you. Server A and EU are only examples of servers this operator already runs. The same rules apply to a third-party matchmaker.

This is not a database migration. Player stats live on the **player's own card server**. Changing which matchmaker a cabinet uses must not rewrite that data, move it off this server, or expose it beyond what the match protocol already needs. Moving from the previous card server software to this one is covered in [MIGRATION.md](MIGRATION.md).

Related documents: [PLAN.md](PLAN.md), [ARCHITECTURE.md](ARCHITECTURE.md), [ROADMAP.md](ROADMAP.md).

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

## Servers listed by a master server

If the operator adds a master server (Players and Servers, Master list tab), the servers it lists appear on the Server tab by themselves and follow the list as it refreshes. Nothing is built in: with no master added, nothing is listed and nothing changes.

- Listing only. It never switches the active server, never asks a server for a key and never sends card data. A server asks for an invite code when the operator picks it (Use this server), like any other row.
- One row per server. A server is matched by its master id and by its address, and the plain-HTTP and HTTPS addresses of one server are the same row. HTTPS is preferred when the master advertises it or the server answers on it.
- The operator's own rows (added by hand, used, favorited, edited, keyed, or used by a cab) are never changed, renamed or removed.
- A row that only a master listed follows that master (its name, region and address). When every master answers and none lists it any more for ten minutes, the row is hidden, not deleted: it comes back, with the same id and favorite star, if a master lists it again. A master that doesn't answer never hides anything.
- Removing an auto-listed row keeps it off the list until the operator adds it again.

## Player status and counts

The Players page calls a server-reported room assignment **Matched**, including
the total above the list. The matchmaker's `/players` state `inMatch` and
`/status` count `inMatch` mean that it recently assigned a room, not that it
observed a battle start. Players can still be connecting, in waiting practice,
playing, or viewing results. The server keeps this estimate until a new search,
room cleanup, or its status expiry. The Client does not change those counts or
the matchmaking state.

Yellow player rows mean they may be connecting to your current room; they do
not prove that everyone joined. A **Lost connection** note describes a reported
setup failure, not an active battle.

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

## Player-to-player ping follows Minimum connection

There is no separate **Max player ping (P2P)** control. The **Minimum connection**
choice (Any, 3+, 4+, 5 only) in Match preferences also sets the limit on the ping
between players, and it widens together with the bars (and stays with **Never
widen my search**). The Client still restates `maxP2pPingMs` in each card's
presence for servers from the earlier proposal that have a separate limit:
5 only = 80, 4+ = 160, 3+ = 200 ms, Any = 0. Servers that follow bars ignore it.
The earlier Client-wide `MaxP2PPingMs` setting is no longer sent.

With `peerRtt` true and either `p2pPing.enabled` or `avoidLag.enabled` true, the Client retains a small,
memory-only set of battle RTT snapshots from the hook's `lh.lv=1` block and sends
one best-effort summary after the battle ends. Each peer needs a unique strict
roster serial match to a human room seat; seat order, endpoint hashes and guessed
identities are never used. The observer must also match its own card and cab
seat, and any hook grant-session token must match the current grant. Old hooks
or servers simply produce no new report.

The authenticated POST to `/tag/room/peer-rtt` goes only to the reporting card's
original home server, not a foreign room host or a newly selected server. Its
whitelisted body contains version, room id, the reporter's per-room pilot key,
and per-peer serial key, battle p50 RTT in ms, sample count and sample age in
seconds. It contains no IPs, raw serials, endpoint hashes or card credentials.
These room keys are pseudonymous, not a claim of anonymity to the matchmaker.
A recent `rtt3` sample proves a conservative age bound of snapshot age plus
three seconds; `rtt3` itself is never sent as the p50. Missing recency evidence,
low sample counts and measurements older than the server's advertised bound
are omitted.

Pending summaries expire and are bounded; room/card deduplication prevents
repeat uploads. There is no disk outbox, background research archive, retry or
alternate-server fallback. Upload failures are logged without peer identifiers.
The supporting server uses its existing bounded, expiring in-memory pair-RTT
cache for matchmaking; these measurements are not card statistics or leaderboard
submissions. This does not change LM/cabinet protocol behavior, the hook,
netcode fingerprints, or the user's local installation.

## Avoid laggy players

The separate per-card **Avoid laggy players** preference defaults to **On** and
appears only when `p2pPing.avoidLag` is advertised. The card owner can choose Off,
On, or Always where the server permits it. The saved `avoidLagPairs` string is
restated in every presence; older servers ignore it. Changing other connection
preferences does not reset this choice.

The server advertises its metric, threshold, hold and cooldown. Defaults:
remember a pair whose battle p50 exceeds 290 ms for 60 minutes. If either player
opts in, On tries other rooms first and can match the pair after 30 seconds if
needed. Always keeps them apart during the cooldown and may time out. This
policy is independent of the Minimum connection choice. If a new server disallows Always, the
saved choice remains Always on the wire, but the server treats it as On and the
UI explicitly explains that downgrade; it never silently becomes Off.

The current documented hook `lh.lv=1` contract supplies p50 but no p95. The
optional `p95Ms` report field is therefore omitted, not synthesized from p50,
the recent average, an endpoint hash, or an unverified log/seat mapping.

## Netcode verification across a result and re-search

After a cab's hook was positively verified active during this boot, a missing or
stale hook live file is **unknown**, not evidence that netcode is off. A cab that
was never verified active during this boot, or whose hook reported its netcode
off during this boot, still reports **off** while its live file is missing or
stale, as before. At boot, a hook that reports its netcode off is held back even
when its failure details are incomplete. To bridge short result/card-out/card-in
transitions on strict servers, the
Client carries a cab's positively verified active status for at most two minutes
from its last good reading. This is per cab, not per card or partner: a different
cab cannot borrow it. Closing the cab, a new RegisterPcb boot, a modified exe or a
confirmed inactive report invalidates that carry. A never-verified hook remains
unknown. Boot verification still withholds online matchmaking if the live file
never appears; it does not invent a `netActive:false`.

The hook's `hs` block is a boot-time verdict, not a per-battle activity meter.
Fresh concrete failure/config-off evidence must persist across advancing
snapshots for at least five seconds before the running cab reports off. Missing
evidence resets that confirmation; patch counts alone do not prove failure
(already-patched sites can legitimately have zero newly written sites).
Runtime status transitions name the cab, without paths, addresses or raw card IDs.

Card routing and cab identity are established before first-presence notification.
Card-out leaves and presence uploads share ordering; a delayed leave cannot
delete a newer card-in report. Strict matchmakers need true status in every fresh
presence, so changing a false to null alone would not fix a short re-entry gap.
After the two-minute carry expires without fresh evidence, status is unknown
again and a strict server may refuse it until a new valid reading arrives.

## Completed rooms are not current search rooms

A saved result alone keeps its transport through the result screen. Once the
same pilot then reports a fresh empty communication check (`foundPlayer=false`,
`canceled-self`, no peers), the Client retires that completed room, releases its
normal or queued relay authorization and clears old overlay metadata. It shows
**Searching** above the **Earlier room / Finished** view rather than presenting
the old opponents as current players. This uses the game's existing request;
it does not parse diagnostic logs or alter the LM protocol.

Stale replies for that exact card/room/server cannot reactivate it. A different
newly assigned room is accepted normally, including genuine pending/active pair
rooms and their authorized queued transport renewals. A return match is played in
the same room, so once this pilot's newest communication check after the result
shows peers or a found player, that room is current again and is no longer
suppressed. A missing result, a check
from before the result, unknown flags or a timeout do not infer a leave. This is
a local safeguard even if a server continues returning the old room after a
refused search; it does not claim that a match was queued or alter pairing.

## IPv6 availability tags

The Players list's standing **No IPv6** note comes from an explicit negative
`ipv6` presence value, not from the LM adapter or from another player's port
mapping. The Client checks all up, non-loopback interfaces for a global
`2000::/3` address, including configured 6in4 tunnel interfaces. Ethernet/Wi-Fi
ULA (`fc00::/7`) and link-local addresses do not count. The existing Teredo and
6to4 address exclusions remain.

The adapter scan is cached for one minute. Settings diagnostics uses the same
classification and does not require the interface to expose a gateway object
or to be classified as a physical rather than tunnel/VPN interface. A positive
adapter observation supersedes an older negative diagnostics result, even if a
network-change notification was missed. Router-port tags remain independent.
This reports address availability, not proof that every remote peer can reach
the game's IPv6 UDP socket.

## Saved match delay summaries

### Debug input-delay lock

Before a cab launches and at Client startup, a stopped game folder's
`29/testmode_pcb.json` has `.TestModeParam.debugParam.debugParams.[3]` set to 0.
This is the game's **入力遅延固定化** option (zero-based index 3), not a packed
bitmask. The existing editor backs up the file, preserves the other values and
trailing bytes, and recalculates its svd1 SHA-1. Missing files/entries are left
alone; unreadable or invalid files are reported, not overwritten.

The flag forces the starting delay to `keyDelay` and disables the stock
stall-based delay increase. Hook delay controllers can still write their own
delay, so the lock is not a reliable way to make hooked play static. No direct
intro-timing consumer was identified; reported intro slowdown is not a proven
causal effect of this option.

The reset does not change `keyDelay` itself; the existing separate 4-frame
startup policy remains. A running game is never rewritten. A failed reset is
reported and an enabled saved flag is a local netcode-settings mismatch. The
flag is not added to the matchmaking fingerprint or protocol. Players can still
re-enable it in-game until the next start; preventing that would require a
separate, more invasive hook change. This Client change does not patch game code.

A finished match can retain its hook delay range in the existing shared-report
cache even after a later game or practice session overwrites the live hook file.
If the current cab-to-seat lookup no longer supplies a range, the summary reuses
only saved delay minimum/maximum/average, source and label for the exact same
room, player, cab, rematch number and nonzero game start time. It does not substitute
the shared copy's game input delay, start delay, stall counters, battle stats or
RTT links for the authoritative local result.

This recovers already captured observations; it does not enable logging or add
background sampling. The saved copy must come from the same cab (the same player
and cab keys). Without a matching sampled range, the summary shows the game's
reported input delay (for example **9f**) or **Not reported** if unavailable.
A saved value is not a measured min/max or proof that the delay stayed fixed.
The game's delay-source flag 0 and absent trace/live samples do not establish
whether the hook ran. Legacy shared reports labelled "Hook off" are displayed
using their reported delay instead; old false labels are not propagated.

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

## Friends across matchmaking servers

Friends use the signed-in card's pilot ID and the active matchmaker's `/tag` registry, not the master directory.
Operators can configure participating matchmakers to use one shared friends authority; this Client does not enable
it, merge identities, migrate lists, or change server credentials. See [server support](https://github.com/ServerOmega/exvs2-server/pull/3).

The optional `/tag/friends/capabilities` response reports `sharedAuthority`, `autoCreateTagTeam`, `deleteTagTeams`
and `cardProofRequired`. Missing, incomplete or unreachable capabilities remain unknown. The Friends page only
claims shared service scope or automatic team creation when the corresponding complete capability response confirms it.
Shared friends do not imply shared tag teams. Older servers continue to work without this endpoint.

Identity, migration, proof and authority-connection failures are shown explicitly. An authority timeout can leave
the outcome unknown: refresh the list before choosing another action. The Client does not automatically retry those mutations.

An operator can opt into a short, bounded list-read cache on the gateway. During an authority outage, only a
`502`/`504` response with explicit read-only/stale metadata, a UTC save time, an age within the advertised maximum
(at most 300 seconds), and matching card/pilot and request parameters can expose its cached page. The Client keeps
the outage status and displays that one page as a saved, read-only snapshot with its timestamp. It does not merge
an outgoing-request snapshot with fresh incoming requests, and it offers no friend or team actions in the saved view.
A refresh returning a fresh list restores the normal view.

The Client does not cache contact lists locally, replay mutations, use cached blocked IDs, synchronize the card's NG
list, report names, or enrich profiles from a cached response. Missing or invalid cache metadata remains an ordinary
outage error. The gateway must authenticate the current card, isolate cached entries by verified identity and authority,
and invalidate old entries and in-flight fills on mutation attempts; this UI does not replace those server protections.

Legacy servers and servers with shared friends off keep the original order: local names are reported before the friends
list is fetched. Only a complete capability response explicitly confirming shared friends enables the read-first path;
it reports names after a fresh read and performs no such writes on a saved view. If capabilities are missing or unavailable,
the legacy order remains and a cached page is not displayed.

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
- Before every cab start the Client compares the cab's netcode keys with the shipped defaults and resets any that differ (the same reset as on
  every Client start); when it can't (a program from the game folder is running, or the file is locked) the Start result says so in one plain line.
- While a card is searching (or waiting for a partner) in a cab whose netcode keys aren't the defaults, the Client shows one plain line saying so
  (`/api/op/teamup` state `own_netcode_differs`, or `own_netcode_unlocked` when an operator unlocked netcode). The Client works this out from its
  own files, so it needs nothing from the matchmaker. ExactMath is left out of that comparison, like a matchmaker does.
- OPTIONAL, ASSUMED name (no matchmaker sends it yet): a top-level word in the `POST /tag/presence` reply, `"keptApart": { "reason": "netcode_settings" }`,
  sent while the card is searching and the matchmaker is keeping it apart from some players because their fingerprints differ. The Client then shows
  "Some players can't be matched with you because their netcode settings differ from yours..." (never server text; no ids or fingerprints). Any other reason is ignored.

## Which servers cross-match (Servers tab)

- A master list row may carry `crossMatch`: `{ "group": "<id>", "with": ["<id>", ...] }`. `with` lists the other listed servers
  this one cross-matches with, and `group` is the same for every server in one connected group (`""` when linked to nothing).
  The master only counts a link when both servers confirm it. A row without `crossMatch` (an older master or server) means
  "unknown": the Client shows nothing for it, never "Own players only".
- The Servers tab shows a colored "Cross-match" chip (one color per group), "Matches with <names>" and "Own players only".
  Names are the player's own saved names first, the master's names otherwise. Ids are only valid inside one master's list, so
  the Client turns them into match addresses right after each fetch; merged lists from several masters then line up.
- Link info is read from the last good list and is not shown once it is older than ten minutes.
- `GET /api/op/crossmatch` says, for each saved server, whether it is `active` (the one in use), `linked` to it, `not-linked`
  or `unknown`. Code: `Web/CrossMatchView.cs`.

## Team Up status and "please update" (presence reply)

Two optional, additive words at the top level of the `POST /tag/presence` reply (next to `search`). A matchmaker that doesn't send
them shows nothing in the Client; the Client reads them even when the server uses no connection filters.

- `teamUp`: `{ "state": "<word>" }` while this card waits for its tag-team partner. Words: `partner_not_searching`,
  `partner_in_team_up` (this card searches a match alone while the partner waits in Team Up), `partner_other_mode` (the partner
  searches, but in a search this card can't pair with) and `paired`. Unknown words are ignored.
- `updateNeeded`: `{ "reason": "relay_unsupported" }` when this cab can't take part in rooms that need the relay. Any other reason,
  or plain `true`, asks for an update too. The Client always writes its own words; it never shows server text for either field.

The Client shows one plain line per waiting card on every page (`GET /api/op/teamup`, polled every few seconds) and, for
`updateNeeded`, one line with an Update button. While a card is searching or waiting for a partner, its presence goes out every
8 seconds instead of every 30. Code: `Local/Parity/TeamUpStatus.cs`, `Web/ClientParity.cs` (`TeamUpView`), `wwwroot/app.js`.
