# Player profiles

Click (or Enter on) any player name to open a read-only profile panel: Players, Leaderboards, Current room, Match
history / match summary, Friends and Replays. Nobody can edit a profile from it; the card's owner gets an "Edit my
card" link to Player settings instead.

## What a profile shows

| Field | Local card, sharing on | Local card, sharing off (others see) | Remote player |
|---|---|---|---|
| Name, region (unless hidden from the player list) | yes | yes | from the player list |
| Class solo / team (class + grade) | yes, with rate | class + grade only | what the matchmaker shares |
| Level / prestige | yes (if level display is open) | no | if shared |
| Favorite suits (pictures) | all (≤5) | first one | if shared |
| Most-used suits, win rate by mode, recent matches | yes | no | if shared (recent: no dates) |
| Title, gauge, badge | yes | badge only | if shared |

The owner always sees their whole card, marked "Only you see the extras" when sharing is off.

Never in a profile reply or in presence: card id, access code, chip id / serial, pilot id, IP address.

## Share switch

Player settings → Profile → **Share my profile with other players**. **Default: ON** (opt-out). Stored per card in
`data/profile-share.json`, which lists only cards that turned sharing off; a damaged file means nothing is shared.
Hiding from the player list also stops sharing. Changing the switch re-sends presence right away.

## Wire format

Presence (`POST /tag/presence`) gains two optional fields; older matchmakers ignore them:

- `shareProfile`: `true` / `false` (`false` when hidden). `false` tells the matchmaker to drop any stored summary.
- `profile`: `null` unless sharing. Otherwise `{ key, level, prestige, classSolo, classTeam, favorites, topSuits,
  modes, title, gaugeId, badgeId, recent }` (capped: 5 favorites, 5 top suits, 10 modes, 10 recent, title ≤40 chars).

`key` is an opaque profile key: HMAC of the card key with the label `exvs2-profile-v1`, first 16 bytes as 32 lowercase
hex. It is not the leaderboard key and cannot be turned back into a card. The matchmaker adds `profileKey` to player
list rows and current-room seats of players who share, and serves `GET /tag/profile/{key}` (shared secret header,
federated to peers; 404 when not shared).

Client endpoints: `GET /api/profile?key=&name=` (card session or operator), `GET/POST /api/card/profile-share` (card
owner only).

## Deploy

Deploy the matchmaker (branch `feature/mm-player-profiles`) and the Client. Either side alone is safe: an older
matchmaker ignores the new presence fields (remote profiles then show list basics only), and older Clients simply
don't send a summary.
