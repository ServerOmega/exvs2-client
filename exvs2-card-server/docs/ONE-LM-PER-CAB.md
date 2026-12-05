# One LM per cab (experimental, off by default)

Settings → Stand-in LM → **One LM per cab**. Each game folder (cab) gets its own built-in LM, so the cabs on this PC
act like separate stores: they no longer meet on one LM and only find each other through online matchmaking.

## How it works

- Cabs find their LM by **broadcast discovery** (UDP 49000-49015), not from `lmnfig.ini`, and connect to the address
  the LM puts in its reply on port 48000. Two LMs can't share an address (both need 48000 and 49000-49015).
- So each per-cab LM binds **its own IPv4 address** on this PC (Settings: one LM IP per game folder), answers only
  that folder's cab (the cab IP from its `config.ini`) and sends its periodic announce only to that cab. A cab never
  hears another LM (two LMs heard = error 21-11).
- Each LM has its own per-address lock, seat list and terminal table. They share this Client's card server, LM boot
  settings (free play, time rental, battle mode), replay folder (writes are serialised), traffic journal and logs.
- Relay mode: each LM signs in with its own relay id (`<relay id>-<folder>`) and must join a **different** hub LM
  (one shared hub LM would put the cabs back together). Local mode needs no hub.
- Nothing is written to the game folders. Turning the setting off stops every per-cab LM and starts the one shared
  LM again; the per-cab addresses stay in `client.json` (inert) so turning it on again is one click.
- Addresses: the LM IPs must be on the cabs' network, not a cab's own address, and on this PC. Network IPs on the
  Cabs page lists them (role "lm") and adds missing ones (UAC; gone after a restart), or add them yourself as
  permanent `SkipAsSource` aliases.

## What does not change

Card login, names, exp and class results, match history, leaderboards and online matchmaking go from each cab
straight to the card server and the matchmaker; the LM isn't in that path, and the cab's own serial and shop data
are what the matchmaker sees. In-store match (worlds 15/16) still groups cabs by shop code and public IP on the
matchmaker, so cabs on one PC remain one store there whatever the LM layout.
