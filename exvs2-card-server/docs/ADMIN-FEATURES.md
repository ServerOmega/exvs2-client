# Card admin features (behavior inventory)

This is a list of **tasks an operator or player can do today** with the existing card server's browser pages, written in our own words. It is the functional input for [ADMIN-API.md](ADMIN-API.md). It is not a description of how that server is built.

**Provenance.** Written by observing the existing pages' visible text (headings, labels, help text, error messages) and their user-visible limits, as allowed by [CLEAN-ROOM.md](CLEAN-ROOM.md) ("observation of a current browser UI ... as a user, to learn what tasks exist"). No source, identifiers, routes, class names or schemas were copied. The same author wrote this spec and then the prototype from it; per CLEAN-ROOM.md a second reviewer should check the prototype against this document only.

Legend for **When it applies**:

- **Next insert**: stored on the card and read by the cab when the card is inserted. Changing it while that card is in a session is unsafe, because the cab writes the card back at the end of the session and can overwrite the edit. The admin API refuses these writes while the card is in use.
- **Server only**: the card server keeps it, and the cab doesn't need it at insert. It is safe to change at any time.

## 1. Card settings

| Group | What can be changed | Limits seen | When it applies |
|---|---|---|---|
| Profile | Player name | 1–12 characters from the glyph table of the game's "Normal" font (Latin, kana, kanji, symbols; no half-width katakana, emoji, invisible or control characters). It is also the card's name in the Client (see spec/IDENTITY.md "Player name") | Next insert |
| Profile | Whether the record (wins and losses) and the player level are shown to others | on or off | Next insert |
| Titles | Three title slots (main, sub 1, sub 2). Each has a text, background, effect and ornament picked from game lists, with a separate set for default, triad and class match titles, plus a custom title text | custom text up to 13 characters | Next insert |
| BGM | Play mode (none, in order, shuffle), playlist order, and a "game commentary" mode that turns BGM settings off | – | Next insert |
| Battle display | Fixed radar angle, quick start, gauge UI design, lock-on marker color, preferred stages for random stage select | – | Next insert |
| Navigator | Menu navigator, in-battle navigator, in-battle advice on or off, in-battle notifications on or off, alternative costume for each navigator that has one | only navigators that have costumes | Next insert |
| Favourite suits | Up to 12 favourite mobile suits, each with its own burst type, in-battle navigator, gauge, BGM mode and BGM playlist | max 12 | Next insert |
| Suit looks | Alternative pilot costume and alternative suit skin for each suit that has one | only suits that have them | Next insert |
| Communication messages | Message position (center or bottom left), whether to receive messages, and for solo, team and instant team: pre-battle, in-battle and post-battle sets. Each set has up, down, left, right, start and end slots, holding either a custom text or a stamp ID. There is also an auto command option that ignores the four directional texts | text up to 13 characters | Next insert |
| Stickers | Default sticker: background, sub background, effect and three trackers (type, text ID or custom text). Per suit: an extra pose on or off, the pilot image source (cut-in or costume) and the selected poses | – | Next insert |
| Gamepad | Operation style (default, Xbox, PlayStation or Switch), command display, and a mapping for 10 pad buttons | – | Next insert |
| Training | CPU suit, burst type, CPU level, EX burst level, damage display, CPU auto guard, command hints, armor, CPU auto heal, infinite EX gauge, fast reload | "revive" armor can only be picked in game | Next insert |
| Player level | "Advance to the next round" of player level | one-way | Next insert. **Out of scope:** this is progression, not a setting |
| Triad CPU partner | Hidden on our fork, because the current game build no longer has it | – | Out of scope |

## 2. Teams (online tag)

What it **shows**:

- Your own team-join details: a public user ID and a private invitation code that you give only to your partner. Your online tag ID is assigned automatically and is shown for reference.
- A list of your tag teams with: the team name (or "Team #n" if it has none), the partner's name and pilot ID, the partner's level, online or local only, and whether the partner's card is on this card server or another one.
- A count of your teams, plus an empty state and an "unavailable" state.

What it **does**:

- **Create a team with a partner on this server:** enter the partner's user ID and their invitation code. This is refused if the ID is blank or your own, if the code is blank, if you already have a team with that player, or if the player doesn't exist.
- **Create or join a team across card servers:** one side creates a short partner code and the other side enters it. Both servers must use the same matchmaker.
- **Edit a team:** name (up to 12 characters), whether it's an online team (at most 5 online teams), team BGM, name font color, background, effect and emblem.
- **Delete a team,** after a confirmation saying it can't be undone.
- New teams show up in the game at the next card insert.

## 3. Friends

What it **shows**:

- Your pilot ID with a copy button. It's public and safe to share.
- Three lists:
  - **Friends:** name, pilot ID, friends since, last played (from real match results) and whether you have a tag team together, with a link to it.
  - **Requests:** received and sent, with a filter, name, pilot ID, direction and date sent.
  - **Blocked:** name, pilot ID and date blocked.
- Search by name or pilot ID, sort by date added, name or last played (ascending or descending), and paging with a choice of page size.
- Empty and unavailable states, plus "name not known yet" for players the server hasn't seen.

What it **does**:

- **Send a request** by pilot ID (numbers only). This also works across card servers that share a matchmaker. In game, a request can also be sent from the results screen.
- **Accept, decline or cancel** a request. If the other player already asked you, sending a request makes you friends straight away.
- **Remove** friends, in bulk, with an optional "also delete our online tag teams".
- **Block** a player. This also removes any friendship or request with them.
- **Unblock** a player.
- **Bulk actions** on the selected rows, with a confirmation and a "done for n of m" summary.
- Each action gives one of these results: sent, already pending, became friends, already friends, accepted, removed, nothing to change, blocked, already blocked, unblocked, refused because they blocked you, refused because you blocked them, refused because it's your own ID, refused because the ID is invalid, refused because a list limit was reached, or friends are turned off on this server.
- When both players become friends, a tag team can be created for them automatically. The message says it appears on the next card insert.
- Friends and blocks are **server only**, so they can be changed at any time.

## 4. Who may change what

Only the card's owner may change a card or read its private data, including its settings, teams, friends and invitation code. The server operator can't. See [ADMIN-API.md](ADMIN-API.md) §2 for how owners prove it.

## 5. Things the admin API must never expose

- The card's chip ID and access code. Lists show a short masked hint only.
- Admin tokens and the matchmaker tag secret.
- A player's invitation code, which is only returned on an explicit request for that card and is never logged.
