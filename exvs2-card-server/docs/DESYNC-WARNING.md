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

## Not covered yet

- Cabs at other Clients: their verdicts are not shared. Each player sees the warning from their own cab.
- A desync shown after the match from the results is not part of this change.
