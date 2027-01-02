# Out-of-sync warning on the Current room page

**Status: the Client side is done. Hook builds with DesyncGuard (dsg1, 2026-12-13) write the field below: 1 at the start of each online battle, 3 once two checks in a row disagreed with another cab.**

## What the player sees

While a match is running, if a cab at this Client says its match no longer agrees with the other players, the
Current room page shows one red line at the top of that room:

> Your game fell out of sync with the other players. Finish or leave this match.

The line is never shown for a finished room, and it goes away by itself when the match ends or the next match starts.
The line and a disconnected player's row share a soft red outline that pulses about every 1.8 seconds
(class `room-sync-alert`). When motion is reduced, the outline stays still. A disconnected seat already has a
`dropped` flag from the matchmaker or a failed-match report; the row shows a "Disconnected" label.

## The contract (what the hook has to write)

`xinput-hook-live.json` already has a `"net"` block (`"nv":1`). The hook adds one optional integer to it:

| Field | Values | Meaning |
|---|---|---|
| `sync` | `1` | this match agrees with the other players (ok) |
| | `2` | something looks off, not sure yet (check) |
| | `3` | out of sync (desync) |
| | absent or any other value | the hook does not say; the Client shows nothing |

Rules for the hook:

- Write `3` only when it is sure. A wrong warning is worse than none. `2` never shows a warning.
- Keep `3` for the rest of that battle, and start the next battle at `1` (or leave the field out).
- Only the battle phases (2 to 4) count, and the file must be fresh (written in the last 3 seconds), as for every other live number.
- How the hook decides is up to the hook. The Client only reads the verdict.

## Where the Client reads it

- `HookLiveStats.ParseNet` reads `sync` into `HookLiveNet.Sync` (anything outside 1 to 3 is ignored).
- `HookLiveStats.Desynced` is true while any cab at this Client reports `3` in a fresh in-battle file.
- `GET /api/room/current` adds `desync` (true or false) to each room. It is only ever true for a live room.
- `room.js` draws the line when `live && r.desync`.

The page already polls about once a second while a room is live, and `/api/status` has its own 1 second cache, so
the line appears within about 1 to 2 seconds of the hook writing `3`.

## Directional live peer-link health

Current room shows **Your links to players (live)** outside the collapsible
network-statistics section. Each row is one local observer cab -> one remote
player, not a worst-value merge across local cabs. Fresh gameplay RTT, jitter
and loss are shown where available. A setup RTT is not relabelled as a live
gameplay RTT.

The companion [hook diagnostics PR](https://github.com/ServerOmega/exvs2-hook-private/pull/18)
adds `lh.lv=1` to the existing version-1 live
file. Its `pid` + `lh.bat` + `lh.bst` identify one process/battle.
`lh.room` is the current relay grant's **session** hex token, not a game room
ID. The Client requires an exact session match to a current grant for this
room/observer before accepting relay-seat identities. Without a grant only
strict serial identities are eligible. Samples must be fresh, phase 4, and
the battle start must be inside this room's observation interval.

Endpoint identity is accepted only from `idq=serial` plus a unique room serial,
or `idq=seat` plus a unique `RelaySlot` in that authorized session. Unknown,
duplicate, conflicting or guessed identities are not named. Endpoint hashes,
pad IDs, serials, grant tokens and addresses are never sent to the page.

Optional pad wait data includes this battle's waited frames (`w`), rescued
(`wr`), unrescued (`wu`) and lateness buckets (`l1`, `l2`, `l3`, the latter
meaning three or more frames). The Client checks
`w = wr + wu = l1 + l2 + l3`, `w <= fr`, numeric bounds and the hook's
`pm=exact|corr` mapping. Correlation is labelled **Correlated**, not presented
as certain physical blame. Missing/malformed waits show **Not reported**, not
zero. Waits are charged per pad; never sum peers to obtain whole-cab stalls.

The warning **Your link to X is lagging (inputs late) — the match may abort**
is a Client heuristic: at least **30 additional unrescued wait frames** in a
measured **3–5 second** window. It needs two actual samples; opening the page
late does not immediately treat 900 historical waits as a current spike.
Rescued-only growth does not warn. Process/battle/endpoint/pad/mapping changes,
counter decreases and long polling gaps reset the baseline. History is local,
bounded to 256 identities with at most 16 samples each, and not persisted.
The heuristic is not an abort prediction, a timeout change or a peer penalty.

Older hooks retain the strictly serial-matched RTT/jitter/loss view and show
**Per-player late inputs: needs a newer hook**. Their whole-cab stall totals
are never assigned to a peer. Unsupported future `lh` versions are ignored.
No live data means unknown, not zero or proof the peer is healthy.

The page updates this panel about every second while visible, patches it
without recreating suit portraits, and removes warnings when stale, when the
room ends or when battle phase ends. A background tab uses the existing
slower polling and therefore does not promise a timely warning. The
diagnostics are local to this Client; no new server upload is added.

## Not covered yet

- Cabs at other Clients: their verdicts are not shared. Each player sees the warning from their own cab.
- A desync shown after the match from the results is not part of this change.

## Named setup failures

When a match never starts, Current room names players supported by the
server's per-seat issue reports and marks their scoreboard rows, even when
Network stats is hidden. A reported pair gets a neutral **Pair connection
failed** label on both rows, not an accusation against either player.
Both seats must uniquely identify each other. A saved battle result suppresses
setup-failure observations even if the server has not supplied an end reason.

A mapped failure from this PC's hook says **Your game couldn't connect to
NAME** and uses an amber **Not reached by your game** label. This is a local
observation, not proof that the other player caused the failure. Relay slots
are retained with the remembered room so a later hook report can still be
matched to its player. Duplicate or missing slot identities are not guessed;
reports outside the room's observation interval are excluded, allowing five
seconds after its last view for the final failure report.

If the server names nobody and the hook has no usable player-specific
failure, the banner says that the server did not identify the failed
connection. The detail below it distinguishes a missing hook report from a
hook peer that could not be matched to the server roster. Signal bars, RTT,
or a missing report alone never become a named connection-failure verdict.
Hidden players remain **Hidden player**. No addresses, card IDs or serials
are sent to the page.
