# Player profiles

Click (or Enter on) any player name to open a read-only profile panel: Players, Leaderboards, Current room, Match
history / match summary, Friends and Replays. Nobody can edit a profile from it; the card's owner gets an "Edit my
card" link to Player settings instead.

## What a profile shows

Every profile is always shared (since 2026-12-08).

| Field | Local card | Remote player |
|---|---|---|
| Name, region | yes | from the player list |
| Class solo / team (class + grade) | yes, with rate | what the matchmaker has |
| Level / prestige | yes (if level display is open) | if the matchmaker has a summary |
| Favorite suits (pictures) | all (≤5) | if the matchmaker has a summary |
| Most-used suits, win rate by mode, recent matches | yes | if the matchmaker has a summary (recent: no dates) |
| Title, gauge, badge | yes | if the matchmaker has a summary |
| Friend ID (pilot id) | yes | no |

The game's own "Show player level" card setting still hides the level from other players.

Never in a profile reply or in presence: card id, access code, chip id / serial, or IP address. A profile of a card
on this Client includes that card's Friend ID (its pilot id), so the profile viewer can show it and send a friend
request. A remote profile does not: the matchmaker's shared profile (`GET /tag/profile/{key}`) and the public player
list do not include a pilot id. A Friends, Teams or Match history row that already carries the pilot id still shows
that id when the profile itself has none.

## Share switch (retired)

The old Player settings → Profile → **Share my profile with other players** switch is gone. The Profile page now
only has the **View my profile** button. A leftover `data/profile-share.json` (cards that had turned sharing off) is
backed up as `profile-share.json.bak-web-…` and removed on first load, so those cards are shared. Presence always
sends `shareProfile: true` with the summary.

## Wire format

Presence (`POST /tag/presence`) gains two optional fields; older matchmakers ignore them:

- `shareProfile`: always `true` from this Client.
- `profile`: the summary, `{ key, level, prestige, classSolo, classTeam, favorites, topSuits,
  modes, title, gaugeId, badgeId, recent }` (capped: 5 favorites, 5 top suits, 10 modes, 10 recent, title ≤40 chars).

`key` is an opaque profile key: HMAC of the card key with the label `exvs2-profile-v1`, first 16 bytes as 32 lowercase
hex. It is not the leaderboard key and cannot be turned back into a card. The matchmaker adds `profileKey` to player
list rows and current-room seats of players who share, and serves `GET /tag/profile/{key}` (shared secret header,
federated to peers; 404 when not shared).

Client endpoints: `GET /api/profile?key=&name=` (card session or operator), `GET /api/card/profile-share` (card
owner only; returns `share: true` and the owner's profile key for the "View my profile" button; there is no POST).

## Deploy

Deploy the matchmaker (branch `feature/mm-player-profiles`) and the Client. Either side alone is safe: an older
matchmaker ignores the new presence fields (remote profiles then show list basics only), and older Clients simply
don't send a summary.
