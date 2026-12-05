# Admin and owner APIs (card settings, teams, friends)

Status: **prototype design**, v2. The implementation is in `src/Exvs2.CardServer.AdminProto` and uses an in-memory fake store. The functional input is [ADMIN-FEATURES.md](ADMIN-FEATURES.md). These APIs replace the browser pages for these tasks. There is no web UI.

**Rule: only the person who owns a card may change it or read its private data.** That covers its settings, its teams, its friends and its invitation code. The server operator can't, even with the operator token.

The server has two separate APIs on two listeners:

| | Operator API | Owner API |
|---|---|---|
| Path | `/admin/v1` | `/owner/v1` |
| Listens on | Loopback only (`127.0.0.1:28085`) | Loopback by default (`127.0.0.1:28086`). Can be a network address, because a player's card may be on someone else's server. |
| Who | The person running the server (launcher on that PC, `exvs2-cardctl`) | The card's owner (their launcher) |
| Auth | Operator token from `admin.token` | Proof of holding the card's keys, then signed requests (§2) |
| Can do | Server operations only (§4.1) | Everything for **their own card only** (§4.2) |

Each API answers only on its own listener. Anything else returns 404.

## 1. Operator auth (unchanged from v1)

- **Token:** `Authorization: Bearer <token>`, where the token is 32 random bytes in `admin.token`, created with mode `0600` on Unix. The comparison is constant-time, and the token is never logged or echoed.
- **Request checks:** the remote address must be loopback, the `Host` header must be a loopback name, and any request carrying an `Origin` header (a browser) is refused.
- **Start checks:** the server refuses to start if the admin URL isn't loopback or the token file is empty.

## 2. Proving you own a card

### 2.1 Chosen method: challenge-response with a key derived from the card, then signed requests

The cab's `card.ini` holds two values the cab uses to identify the card: the access code and the chip ID. The card server already stores both for every card it hosts. The owner's launcher can read them from its own cab folders, and nobody else has them. So both sides can compute the same secret **card key** without either one sending it.

```text
K       = HMAC-SHA256(key = accessCode, msg = "exvs2-card-owner-key-v1|" + chipId)    // both trimmed and upper-cased
lookup  = base64url(first 16 bytes of HMAC(K, "exvs2-card-lookup-v1"))               // tells the server which card, reveals nothing
```

**Sign-in, two requests over the owner API:**

1. `POST /owner/v1/auth/challenge {lookup}` returns `{challengeId, nonce, serverId, serverTime, expiresAt}`.
   - The challenge is single use and lasts 60 seconds.
   - The server returns a challenge even for an unknown lookup, so this can't be used to probe which cards exist.
2. The launcher picks `clientNonce`, which is 16 or more random bytes, and computes:
   - `proof = HMAC(K, "exvs2-card-proof-v1|serverId|challengeId|nonce|clientNonce")`
   - `sessionKey = HMAC(K, "exvs2-card-session-v1|serverId|challengeId|nonce|clientNonce")`
3. `POST /owner/v1/auth/session {challengeId, clientNonce, proof}` returns `{sessionId, cardId, expiresAt}`.
   - The session lasts 30 minutes.
   - The response is **signed with the session key**, which proves to the launcher that the server also knows K. That gives mutual authentication.
   - A wrong key and an unknown card give the same `401 auth_failed`.
   - After 10 failures per remote address per minute, the server returns `429`.

**Every later request** carries:

```text
Authorization: EXVS2-Card session=<sessionId>, ts=<unix seconds>, nonce=<random>, sig=<sig>
sig = HMAC(sessionKey, "EXVS2-CARD-REQ-v1\n" + METHOD + "\n" + rawTarget + "\n" + ts + "\n" + nonce + "\n" + sha256hex(body))
```

The server checks, in this order:

1. The session exists (`session_unknown`).
2. The session hasn't expired (`session_expired`).
3. `ts` is within ±120 seconds of the server clock (`stale_request`). The launcher uses `serverTime` from the challenge to correct for its own clock.
4. The signature is right (`bad_signature`).
5. The nonce hasn't been seen in this session (`replayed`).

Every response is signed too, with header `X-EXVS2-Signature`:

```text
HMAC(sessionKey, "EXVS2-CARD-RES-v1\n" + status + "\n" + requestNonce + "\n" + sha256hex(body))
```

The launcher checks it and refuses any answer that fails.

**Why this method:**

- **No raw secret ever crosses the network.** The access code, chip ID, K and session key stay on the two machines. On the wire there are only random challenges, HMAC outputs and a session ID that's useless without the session key.
- **Nothing is replayable.**
  - Challenges are single use.
  - Proofs are bound to this server's `serverId` and both nonces.
  - Requests are bound to their method, path, body, time and a nonce.
  - Responses are bound to the request's nonce.
- **It works over the network,** including against a card server someone else runs, with no PKI to set up. The launcher already has what it needs, because the cards in its cab folders are the owner's cards.
- **It's simple.** It uses one primitive (HMAC-SHA256), adds no extra secret to store on the server, and needs no pairing step.
- **It needs no game support,** unlike option C below. It works before any game protocol code exists.

### 2.2 Threat model

| Threat | Covered? |
|---|---|
| Another player, on the same LAN or the internet, edits or reads my card | **Yes.** They don't have my card keys, so they can't sign in. A session can only touch its own `cardId`; any other card ID returns `403 not_your_card`. Previews are bound to the card that made them. |
| The server operator edits my card with the operator token | **Yes, through the API.** The operator API has no player-data routes and returns `403 operator_cannot_edit_cards`. The one card action it has, clearing a stuck session, goes into the audit log, and the owner sees it in their change log. |
| Someone on the network watches traffic | They can't get a key and can't replay or change requests. **Without TLS they can read the data,** such as settings, the friends list and the invitation code when it's fetched. Over the internet, put TLS in front of the owner API. The launcher warns when the owner URL is plain `http` and isn't loopback. |
| A captured request is replayed | **Refused** (`replayed`, or `stale_request` after 2 minutes). |
| A fake server pretends to be mine | It can't produce the signed session response without K, so the launcher stops. |
| Someone brute-forces K from a captured proof | Not feasible: K comes from a 20-character access code plus a 128-bit chip ID. |
| The server operator acts outside the API, for example by editing the database directly | **No.** The operator hosts the data and already holds every card's keys. The audit log shows API actions only. This is the same trust you place in any card server you use. |
| Someone sniffing the **game's own** traffic between a cab and its card server | That traffic may carry the card's keys in the clear, which is outside this API. Keep cab-to-card-server traffic on loopback or a trusted LAN, as today. M0 captures will show what the game actually sends. |
| Someone who has a copy of my `card.ini` | They **are** the owner as far as the server can tell, just as the cab sees it. Keep `card.ini` private. The launcher already treats it as secret. |

### 2.3 Alternatives considered

- **(A) Send the access code, or a hash of it, at login.** It's the simplest, but the code would travel the network, so anyone watching or a fake server could steal it. A static hash is just as replayable. Rejected.
- **(B) Owner token on first insert.** At a card's first insert the server would issue a random per-card token, which the launcher picks up and stores.
  - It's good when a card has no stable keys.
  - It needs game-protocol hooks, another long-lived secret on both sides and a recovery path.
  - It's still a bearer token unless requests are signed.
  - Kept as a fallback for cards without readable keys.
- **(C) Pair with a one-time code shown on the cab screen.** The player would enter a short code shown on the cab.
  - It's strong proof of physical presence.
  - The game has no screen for it, so it would need a patch or an overlay.
  - It adds UX friction, and the server would still need to issue a credential afterwards, which is (B).
- **(D) Client certificates or mutual TLS.** It's strong, but it needs PKI, certificate management on every PC, and a launcher UI for it. That's too heavy for this community. TLS on the server side is still recommended on top of §2.1.
- **(E) Bearer session token without per-request signatures.** It's simpler, but a captured token can be replayed until it expires, so it needs TLS everywhere. Rejected as the only protection.

## 3. Identifiers and secrets

- Cards are addressed by `cardId`, the server's own row number. In the owner API it must equal the session's card, or the reply is `403`.
- **The chip ID and access code are never sent, accepted or returned.** Operator lists return `chipHint`, the last 2 characters only.
- The `pilotId` (friends) and the team `userId` are public.
- The team invitation code and the friends lists are **owner-only reads**. The invitation code is never logged.
- Tokens, K, session keys and signatures never go in logs or the audit log.

## 4. Endpoints

### 4.1 Operator API (`/admin/v1`), server operations only

| Method and path | What it does |
|---|---|
| `GET /health` | No auth. `{status, version, api: 2}` |
| `GET /cards?search=&page=&pageSize=` | Masked list: `{cardId, name, chipHint, pilotId, inUse, lastPlayed}` |
| `GET /cards/{cardId}` | The same summary for one card. |
| `POST /cards/{cardId}/unlock` | Clears a card session left open (for example by a crashed cab). Changes no player data. Audited with actor `operator`, and visible to the owner. |
| `GET /audit?cardId=&limit=` | The full audit log. |
| `POST /backups` | `501` in the prototype, because the store is in memory. |
| anything else under `/cards/{id}/…` | `403 operator_cannot_edit_cards` |
| `POST /dev/cards/{id}/in-use/{bool}` | Demo mode only. Stands in for the game protocol's session open and close. |

### 4.2 Owner API (`/owner/v1`), the signed-in card only

| Method and path | What it does |
|---|---|
| `POST /auth/challenge`, `POST /auth/session` | Sign-in (§2.1). |
| `POST /auth/logout` | Ends the session. |
| `GET /cards/{cardId}` | The card's summary. |
| `GET /cards/{cardId}/settings` | `{revision, appliesAt: "nextInsert", settings}` |
| `POST /cards/{cardId}/settings/preview` | `{patch}` as a JSON Merge Patch (RFC 7386). See v1 for the groups and validation; those are unchanged. |
| `GET /cards/{cardId}/teams` | Self, teams, online count and limit. |
| `GET /cards/{cardId}/teams/invitation` | `{code}`. Private, owner only, `no-store`. |
| `POST /cards/{cardId}/teams/preview` | `create`, `update` or `delete` (unchanged from v1). |
| `POST /cards/{cardId}/teams/partner-code` | `501` in the prototype. |
| `GET /cards/{cardId}/friends?list=&direction=&search=&sort=&order=&page=&pageSize=` | The friends, requests or blocked list. |
| `POST /cards/{cardId}/friends/preview` | `{op, pilotIds, deleteTagTeams}` |
| `GET /cards/{cardId}/audit?limit=` | **My change log:** every applied or refused change involving my card, including operator actions and a partner's team or friend action that touched my card. |
| `POST /changes/{previewId}/apply`, `DELETE /changes/{previewId}` | Only the card that made the preview can apply or discard it. Any other card gets `403`. |

**Changes that involve two players.**

- A team belongs to both members, so either one can edit or delete it.
- Creating a team needs the partner's invitation code, which is their consent.
- Friend actions change the relationship between two pilots by design: you can block or remove someone without their consent.
- These changes still follow the in-use lock for both cards, and they show in both players' change logs.

### 4.3 The preview-then-apply rule (unchanged)

1. A preview validates and stores a pending change for 5 minutes without writing anything.
2. Apply writes exactly what was previewed.
   - It's used once.
   - It's refused with `409` if a card changed, `410` if the preview expired, and `423` if a "next insert" card is in a cab.
   - Each apply is audited.
3. The preview shape (`changes`, `outcomes`, `warnings`, `appliesAt`, `blockedReason`) and the error shape `{error, message, details[]}` are the same as in v1.

## 5. Audit log

Each line of `audit.jsonl` has:

- `id`
- `at`
- `actor`, either `owner` or `operator`
- `client`, from `X-Admin-Client`
- `action`
- `cardIds`
- `summary`
- `changes`
- `outcomes`
- `result`

Owners read their own entries through `GET /owner/v1/cards/{id}/audit`. The log never holds tokens, chip IDs, access codes, invitation codes, session IDs or keys.

## 6. Launcher behavior

- The launcher offers editing only for cards whose keys it holds, which are the cards in this PC's cab folders. It derives K from each `card.ini` and stores only K, never the raw codes. K is encrypted with Windows DPAPI for the current user.
- Other cards appear only in the operator's masked, read-only list. That list exists only when the operator API is on this PC.
- The launcher warns when the owner URL is plain `http` to a non-loopback address.

## 7. CLI mapping (later)

`exvs2-cardctl` covers the operator API only: status, a masked card list, unlock, audit and backups. Editing a card isn't an operator action, so the CLI has no edit commands. If an owner CLI is wanted later, it would read a `card.ini` and use §2.1.

## 8. Open questions

1. **When does the cab read each setting?** The assumption is at card insert, with a write-back at the end of the session, which is why the in-use lock exists. Captures need to confirm this.
2. **What counts as "in use"?** The real server will take it from the session open and close messages. Operators can already clear a stuck lock with `unlock`, which is audited.
3. **Game content catalogs,** the character set, and cross-server teams and friends (unchanged from v1).
4. **TLS for the owner API.** The prototype is `http` only. Built-in TLS, a reverse proxy, or both? It's recommended whenever the owner API isn't on loopback.
5. **Persistence.** `serverId` is random per process in the prototype. The real server should keep it in the data directory. Restarting the server ends every session, and launchers sign in again automatically.
