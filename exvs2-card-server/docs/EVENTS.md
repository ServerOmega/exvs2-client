# Structured match events (schema v1)

The card server and the matchmaker write one JSON object per line for each step a cabinet goes through in an online match. The launchers read these lines for the Health tab, presence ("In queue", "In match"), drop detection, and the match timeline. Plain-text logs stay as they are; the events are an extra file, not a replacement.

This document is the **interface contract** this server must write so the launchers keep working when operators switch to it. The format was designed for the launcher project ([exvs2-launcher](https://github.com/ServerOmega/exvs2-launcher), GPL-3.0, `Core/Health/StructuredEvent.cs` and `MatchTimeline.cs`) and is described here in our own words. It is a logging format, not game protocol. Nothing in it changes what the cabinet sends or receives. Provenance: written from the launcher's reader and from observed cabinet behaviour (the order and timing of requests during a match), not from any upstream server source. See [CLEAN-ROOM.md](CLEAN-ROOM.md).

## File layout

- Folder: `Logs/events/` next to the server (configurable).
- One file per local day: `events-YYYYMMDD.jsonl`. When a day's file gets large (a quarter of the size cap), continue in `events-YYYYMMDD-002.jsonl`, `-003`, and so on.
- UTF-8, `\n` line endings, one complete JSON object per line, no pretty-printing. Readers skip lines that do not parse (for example a partial last line).
- Write through a bounded background queue. A request handler must never wait on the disk. When the queue is full, drop the event, count it, and write one `log_dropped` event with the count once there is room again.
- Housekeeping, at start-up and at least hourly: delete files older than `RetentionDays` (default 14), then delete the oldest files until the folder is under `MaxTotalMegabytes` (default 200).
- Config (all optional; these are the defaults):

```json
"StructuredLog": {
  "Enabled": true, "Directory": "./Logs/events", "RetentionDays": 14, "MaxTotalMegabytes": 200,
  "QueueCapacity": 20000, "FetchMatchmakerBootId": true,
  "Gaps": { "RoomFetchSeconds": 10, "ConnectSeconds": 40, "LoadingSeconds": 20, "BattleSeconds": 480, "ResultsSeconds": 60 }
}
```

`Enabled: false` means no events file and no per-request work. The text logs are unchanged either way.

## Common fields

| Field | Meaning |
|---|---|
| `v` | Schema version, `1`. |
| `ts` | Local time with offset, millisecond precision: `2026-11-17T02:00:24.000-08:00`. |
| `src` | `card` (card server), `mm` (matchmaker) or `log` (the writer itself). |
| `ev` | Event name (below). |
| `match` | Match id `m-<boot>-<room>` when known. |
| `room` | Matchmaker room number. The cabinet reports it again with its battle result. |
| `cab` | Cabinet key: `"c"` + the first 8 hex digits of SHA-256(`"exvs2-ev1|cab|"` + the cabinet serial, trimmed and upper-cased). The same value is computed by every server and by the launcher, so events can be joined without logging the serial. Example: a serial `289511281383` gives `c261918a1`. |
| `apply` | The cabinet's search id for one matchmaking attempt. It ties the card server's events to the matchmaker's. |
| `node` | Matchmaker node id (a short-lived number, not a secret). |
| `ip` | `"i"` + 8 hex digits of HMAC-SHA256(per-install random salt, IP). The salt is kept in `Logs/events/.salt` and never logged. Raw IPs never appear. |

Fields with no value are left out rather than written as `null` or `""`.

### Match id

The matchmaker makes a boot id when it starts (base 36 of its start time in seconds, e.g. `t3k9qa`) and numbers rooms from 1. The match id is `m-<boot>-<room>`.

The card server cannot be told the match id through the game protocol, because every matchmaking response is read by the cabinet and must not change. Instead:

- The matchmaker's public `GET /status` reply carries an optional `"boot"` field. The card server reads it once a minute in the background (never on a request path) and builds `m-<boot>-<room>` from the room number the cabinet reports with its result.
- When the matchmaker runs in the same process, the card server reads the boot id directly.
- With an older matchmaker that has no `boot` field, card events carry `room` only, and the timeline joins on `room` + `cab` + time window, or `cab` + `apply`.

## Events

| `ev` | `src` | When | Extra fields |
|---|---|---|---|
| `card_insert` | card | A card is read and its player data is loaded. | `ok` |
| `queue_start` | mm | A cabinet enters the matchmaking queue. | `world`, `slots`, `team` (cab keys of a human pair), `ip` |
| `queue_stop` | mm | The cabinet leaves the queue without a room (cancel, its own timeout, vanished). | `reason`, `waited_s` |
| `room_created` | mm | The matchmaker forms a room. One line per room. | `humans`, `seats`, `cpu`, `cabs` (array), `groups`, `nodes` |
| `match_found` | mm | A cabinet receives its room. | `wait_s`, `fetch_s` |
| `load_start` | mm | Same moment as `match_found`; the cabinet starts connecting and loading. | |
| `peer_connect` | card | The cabinet reports the outcome of the peer-to-peer connection test. | `ok`, `udp`, `found`, `try`, `line`, `peers`, `rtt_max`, `nat`, `search_s` |
| `load_end` | card | The cabinet uploads the start-of-battle log (loading is over). | `load_s` |
| `battle_start` | card | Same moment as `load_end`. | `mode`, `humans`, `seats` |
| `result_saved` | card | An online battle result is stored. | `ok`, `method`, `mode`, `win`, `battle_s`, `rtt_max`, `loss_max` |
| `disconnect` | card or mm | Peer connection failed, the cabinet reported a failed battle, or a room ended because a cabinet vanished after the match. | `reason`, `stage`, `code` (reserved: only when a source reports it, e.g. `21-01`), `my_fault` |
| `room_ended` | mm | The matchmaker stops tracking a room. | `reason`, `since_s`, `fetched` |
| `gap_warning` | card or mm | A stage took longer than its threshold. Written once per stage per cabinet. | `stage`, `waited_s`, `limit_s`, `after` |
| `log_dropped` | log | Events were dropped because the queue was full. | `count` (since the last report), `total` |

Stages and their default limits: `fetch` (room formed → room delivered to the cabinet, 10 s), `connect` (room → `peer_connect`, 40 s), `loading` (`peer_connect` → `battle_start`, 20 s), `battle` (`battle_start` → `result_saved`, 480 s), `results` (`result_saved` → next request, 60 s). On real cabinets, room → connection report was 19–23 s and connection report → battle log was 14–19 s with two humans (30 s once with four).

The `21-01` error screen is shown on the cabinet and is not sent to any server. `code` is filled only if a future source reports it; the launcher also flags "Error 21-xx" text in plain-text logs.

## Privacy rules (tests must enforce them)

Never in an event, in any field or free text: card ids, chip ids, access codes, session ids, pilot or player ids, cabinet serials, tag secrets, admin tokens, IP addresses, invite or tag codes, or private host names. Writers must:

- refuse the keys `accessCode`, `chipId`, `cardId`, `card`, `sessionId`, `token`, `tagSecret`, `secret`, `password`, `amId`, `pilotId`, `pcbSerial`, `serial`, `ip*` (other than the hashed `ip`), `inviteCode`, `tagCode`;
- run free-text values through the same redaction as the text logs, replace any IPv4 address with its hash, and cut values at 300 characters.

A test should feed known fake secrets through every event and assert that none appears in the output, that every line is valid JSON, and that no IPv4 address is present.

## Example

One 1v1 match as written by the card server and matchmaker (fake values):

```json
{"v":1,"ts":"2026-11-17T02:00:00.000-08:00","src":"mm","ev":"queue_start","cab":"c261918a1","node":1310,"apply":6,"world":"fes-1on1","slots":1,"ip":"i1a2b3c4d"}
{"v":1,"ts":"2026-11-17T02:00:01.000-08:00","src":"mm","ev":"room_created","match":"m-t3k9qa-17","room":17,"world":"fes-1on1","humans":2,"seats":2,"cpu":0,"cabs":["c261918a1","c9fbd99da"],"groups":[0,1],"nodes":[1310,1314]}
{"v":1,"ts":"2026-11-17T02:00:02.000-08:00","src":"mm","ev":"match_found","match":"m-t3k9qa-17","room":17,"cab":"c261918a1","node":1310,"apply":6,"world":"fes-1on1","wait_s":1,"fetch_s":1}
{"v":1,"ts":"2026-11-17T02:00:24.000-08:00","src":"card","ev":"peer_connect","cab":"c261918a1","apply":6,"ok":true,"udp":"success","found":true,"try":1,"line":"solo","peers":1,"rtt_max":16,"nat":"0/3","search_s":24}
{"v":1,"ts":"2026-11-17T02:00:40.000-08:00","src":"card","ev":"battle_start","cab":"c261918a1","apply":6,"mode":"fes","humans":2,"seats":2}
{"v":1,"ts":"2026-11-17T02:03:30.000-08:00","src":"card","ev":"result_saved","cab":"c261918a1","match":"m-t3k9qa-17","room":17,"apply":6,"ok":true,"method":"vsm_on","mode":"fes","win":true,"battle_s":150}
{"v":1,"ts":"2026-11-17T02:04:05.000-08:00","src":"mm","ev":"room_ended","match":"m-t3k9qa-17","room":17,"cab":"c261918a1","node":1310,"reason":"reentry","since_s":244,"fetched":true}
```

## Size and cost

Reference numbers from the current matchmaker and card server (a 100-cabinet load test on a Linux box and a card-side micro benchmark), to keep this server in the same range:

- Average line: 160–185 bytes. Card side: 5 events, about 0.8 KB, per cabinet per match. Matchmaker side: about 2.4 KB per room, queue churn included.
- A request pays about 0.6 µs (stamp the time, build a small record, enqueue). Masking and JSON take about 4 µs per event on the background writer thread.
- With the defaults the folder never passes 200 MB or 14 days, whatever the traffic.

## Milestone

Implement with the logging work in M1 or later, and add a parity test that runs the launcher's parser over this server's output.
