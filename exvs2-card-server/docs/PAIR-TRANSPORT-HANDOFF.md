# Keep the partner transport alive across queue handoff

## Reproduction and evidence

Two compatible pre.14 Clients with official hook 1.3.13 connect over IPv6 or
a verified IPv4 hole-punched path, finish
their two-human practice/pair room, and enter Mix matchmaking as an intact duo.
The practice connection then fails and the games re-enter separately, sometimes
with a CPU partner. No full online battle or FastRoomFail firing is needed.

In the Tokyo reproduction on 2026-12-15 (all times UTC):

| Event | First cab | Second cab |
|---|---|---|
| IPv6 peer check answered | 07:26:36.344 | 07:26:40.098 |
| Server queues the intact human duo | 07:26:56.206 | 07:26:56.206 |
| Client removes the old room's grant | 07:26:58.569 | 07:27:03.281 |
| Hook clears that room's routing | 07:26:58.993 | 07:27:03.619 |
| Game-owned session/member error callback | 07:27:04.445 | 07:27:08.628 |

The callback follows the local route-clear log by 5.452 and 5.009 seconds.
The server ignores an early cancel under its duo grace period, but a later
one-human/CPU entry replaces the intact duo. Its CPU timeout is downstream of
the split. An earlier reproduction also has a 5.011-second route-clear to
game-error gap (07:04:53.676 to 07:04:58.687).

**This is not IPv6-specific.** A later Tokyo test on the same date verified
game data in both directions over punched IPv4 at **09:00:21.125**. The server
queued the intact duo at **09:00:36.122**; the Client removed the grant at
**09:00:38.626**, the hook reset routing at **09:00:39.053**, and the game called
its session-error handler at **09:00:44.738**: **5.685 seconds after reset**.
No FastRoomFail firing was involved. An ignored early cancel kept the duo queued;
a later one-human/CPU entry replaced it.

The partner's VPN was not up in the newer snapshot. Both games passed
compatibility checks; the server recorded no ping-cap/netcode rejection.
Some packet observers still reported recent traffic, so this is not evidence
of a complete network blackout or proof that someone pressed Cancel.

## Lifecycle mismatch

The room view ends normally before the practice transport is finished:

- `Web/ClientCurrentRoom.cs`, `PollCardAsync` (pre.14 lines 299-300): a card leaving the live room loses
  its grant.
- `Local/GameFiles/HookRelayGrant.cs`, `HookRelayFeed.UpdateOne` and
  `HookRelayGrant.Remove` (line 84): that removes `xinput-hook-relay.txt`.
- Reviewed hook `relay_net.c:579-583`: disappearance calls
  `rl_set_grant(NULL)` and logs "room ended, every peer is direct".
- Reviewed hook `relay_core.c:137-144`: this resets grant/peer state.
  IPv6 send and receive require the grant (`:1045` and `:1088`), so "direct"
  after removal does not mean the existing IPv6 path is preserved.
- The reset also clears **IPv4 punch/translation state**, not just IPv6.
  At the current `release/hook-140` source base
  `869cb97ea59392f3e1cb93fa1c3acf7f7417e761`,
  `relay_core.c:39-48` clears per-peer state; `rl_on_send_t` requires an active
  grant (`:352-357`) before rewriting the game's original destination to the
  learned punched endpoint (`:382-394`, `xlat_ip` / `xlat_port`). Grant removal
  can therefore discard an already working IPv4 route as well. UPnP success
  does not guarantee that this learned game path is no longer needed.

The game callback is from its own practice-mediator session/member checks, not
the hook's FastRoomFail override. This makes grant withdrawal a strong transport
lifetime diagnosis. There was no packet capture, and the reviewed hook source
has not been reproducibly attested against the shipped 1.3.13 binary; this is
not a claim of packet-level proof or of a completed gameplay validation.

## Proposed fix and authorization boundary

This transport handoff is separate from **after-result pair recovery**.
`PairKeepAfterPracticeError=1` is now the Client's default for a stale practice
partner-error flag that survives a completed battle. Existing cab INIs are
switched from `0` to `1` once, with a backup and
`ClientPairKeepAfterPracticeErrorDefaultOn=1`; an explicit `0` saved afterwards
is preserved. A running cab is left for the next closed-cab check. This key is
not part of the every-launch netcode reset. The hook's recent-saved-result
guard remains unchanged: an interrupted attempt without a saved result is
not covered, nor are native process crashes.

Keep the **server-authorized partner transport**, not the old room UI, alive
while that same intact duo is queued. A battle grant supersedes it. Cancellation,
solo/CPU entry, partner change, server revocation, game exit and a fixed bounded
expiry must end it. Never rewrite a signed/authorized expiry locally or retain
old credentials indefinitely.

`NotInRoom` alone cannot distinguish a queued duo from a cancellation or a
revoked grant. The existing presence word `teamUp=paired` has no partner identity
and can be stale. Therefore a safe Client implementation needs an explicit
server handoff/lease signal; guessing from the last two-seat room is insufficient.

Keeping the same authorized session/key/slot/peer binding in the file avoids the
inspected hook's missing-file reset. Its same-session update preserves the peer
state while accepting an expiry supplied by the server.

## Client implementation status

This Client change is **inactive on existing servers**. It does not interpret
`NotInRoom` or an old presence response as permission to keep a grant.
It requires the server counterpart and hook-expiry verification described below.

<details>
<summary>Proposed server contract and lease boundaries</summary>

The proposed additive response to the existing authenticated
`GET /tag/room/{pilotId}` is:

```json
{
  "inRoom": false,
  "pairTransport": {
    "v": 1,
    "state": "queued",
    "leaseId": "opaque-pair-transition-id",
    "roomId": 42,
    "selfSk": "0123456789abcdef",
    "selfPk": "1111111111111111",
    "partnerPk": "2222222222222222",
    "expiresAtUnixMs": 1800000009000,
    "relay": {
      "roomId": 42,
      "sk": "0123456789abcdef",
      "grant": "<server-issued v1 grant text>"
    }
  }
}
```

Keys above are synthetic examples, not incident identifiers. `leaseId` is
16-64 ASCII letters/digits/`-`/`_`, stable for one queue handoff. The three
seat/pilot keys are the original room's existing 16-hex per-room keys.

The server counterpart must atomically verify the same original two-human
pair, card/cab/node epochs and queued entry. It must issue no lease after an
accepted cancellation, solo/CPU entry, partner change, card-out, registration
change or revocation. An ignored cancel under queue grace does not revoke a
pair that the server still keeps queued. This server behavior is **not part of
this PR and is not deployed**.

The Client requires a live grant it already held for exactly those two humans
on the same side. All original grant lines except `expires` must be unchanged.
Only the **server** may supply a narrowed `expires`, no later than its original
authorization, the metadata expiry and 30 seconds from receipt (plus a small
allowance for a PC clock running behind). The Client does not edit the text or
locally extend credentials. There is no fixed ceiling on repeated renewals: the
server ends the lease with the queued search, and no renewal can outlast the
original room's grant. When one short renewal runs out (a missed check or a
slow reply), the Client stops writing it but remembers the pair, so a later
reply that still authorizes the same lease ID for the same two humans puts it
back. A different lease ID is refused.
The integer-second grant expiry must be rounded down, not beyond the lease.

Missing/invalid authorization, an unsupported or refused response, identity or
issuer change, game exit and expiry clear the grant. A transient failed request
can keep only the already-issued short lease. A new live battle grant
supersedes it. Closed-cab epochs reject delayed responses, and leases are not
restored from disk or resurrected after revocation.

**Hook/security dependency:** the server can narrow the serialized expiry
without changing the original hub session, but this is cooperative expiry,
not cryptographic attenuation of the original key or server-side revocation.
The original hub authorization remains valid until its own expiry/revocation.
The shipped hook must preserve the same-session route across expiry updates,
honor the narrowed expiry on send **and receive**, and clear it safely if the
Client stops running. Reviewed source checks send expiry but its IPv6 receive
helper only checks grant validity; that counterpart must be verified/fixed
before enabling the proposed server feature. Client cleanup covers normal
shutdown, not arbitrary crash recovery or a hostile credential holder.

Neither unbounded Client retention nor enabling server data forwarding by
itself addresses this boundary safely. No local installation or gameplay
reproduction was performed as part of this PR.

</details>

This note intentionally omits player names, pilot/card/serial identifiers,
addresses, grant credentials and raw log payloads.
