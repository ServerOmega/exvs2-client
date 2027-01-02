# Automatic router port opening

Online matches are peer to peer: after the matchmaker pairs four cabs, each cab sends UDP straight to the others at the
address the matchmaker gave out. The address comes from the cab itself (a STUN lookup from its game socket). A router
that changes the port on the way out (a "remapping" NAT) makes that address wrong for everyone else, and the room
fails while loading.

The Client now asks the router to map each running cab's game port to the same number on the way in, so the address the
cab advertises works. It is on by default and needs no setup.

## What it does

- Watches the cabs in the Client's game folders. When a cab starts, its game UDP port is mapped on the router. When the
  cab stops, the setting is turned off or the Client quits, the mapping is removed.
- **The port.** The cab's game socket is UDP `48000 + TERMINAL No.` (seat 1 is 48001, seat 16 is 48016). The seat is the
  cab's `testmode_pcb.json` TERMINAL No., the same seat the Client already shows and edits. A cab with no seat yet is
  skipped; nothing is guessed. (The stand-in LM's own port, 48000, and the LAN discovery ports, 49000-49015, are LAN
  only and are never opened on the router.)
- **Protocols, in order:** UPnP IGD (SSDP discovery; WANIPConnection 2 and 1, WANPPPConnection 1; AddPortMapping for UDP),
  then PCP (RFC 6887), then NAT-PMP (RFC 6886) at the adapter's gateway. All three are small in-repo implementations
  (`src/Exvs2.CardServer.Local/Net/PortMap/`); there is no new package and no new license to carry.
- **The mapping:** UDP, external port = internal port, description `EXVS2 Client cab N`, one hour lease, renewed after
  a third of it. A router that only allows permanent mappings (UPnP 725) gets a permanent one, removed on stop.
- **Conflicts.** If the port is already mapped to this PC (an old mapping of ours) it is refreshed. If another PC on the
  network holds it, that mapping is left alone and the next external port is used (internal + 2000, 4000, 6000). If the
  router chooses another external port (NAT-PMP and PCP may), that port is what the Client reports.
- **Stale mappings.** On first success the Client looks for mappings from an earlier run (description starts with
  `EXVS2 Client cab`, internal address is one of this PC's) on seat ports it isn't using, and removes them. It never
  touches another PC's mapping.
- **Safety.** UPnP descriptions and control URLs are accepted only as plain IP addresses on a private range, with the
  control URL on the same device; XML with a DTD is refused. No administrator prompt, no firewall change, no extra IP
  addresses, no changes outside the router's own mapping table. Windows and Linux (the Client runs natively on Linux; the
  game under Proton is just the process it watches).

## What the player sees

Settings › This PC has "Open router ports for my cabs automatically" (on by default) and one status line:

| State | Line |
| --- | --- |
| Off | Automatic router port opening is off. |
| On, no cab running | Router ports open automatically when a cab starts. |
| Working | Opening router ports... |
| Done | Router ports opened automatically. |
| Some cabs, not all | Your router opened ports for some cabs but not all; online matches on the others may fail to connect. |
| Router said no, or no router help | Your router did not allow automatic port opening; online matches may fail to connect. |
| Router's public address is shared | Your internet provider shares one public address between customers, so online matches may fail to connect. |

The Client log (Home) has one line when a port opens or closes and one warning when it can't. No addresses are logged.

### After Ethernet or Wi-Fi changes

Automatic cab/LM setup uses the physical adapter selected by the OS's Internet route, not an address that merely still
exists on Hyper-V Default Switch, Tailscale or another VPN. When that route is a VPN or virtual adapter, a physical
adapter with a default gateway is used instead. A virtual adapter that is this PC's only working connection (a Hyper-V
external switch, a VM guest, or similar) is still used. A second active adapter with a gateway does not override a
physical Internet route. The Client checks again on network-change events and polls when an event is missed.

While a game is running, stale cab/LM settings are not rewritten underneath its sockets. Close the game so the Client can
update the addresses and rebind the stand-in LM, then press Play again; the new process gets a fresh router mapping.
On Windows the Client also reads the game's actual PID-owned UDP sockets. An unrouted game socket produces a warning
in the Client and is not advertised as a successful port mapping, even when UPnP would accept the wrong internal address.
This check still runs when automatic router mapping is off. A wildcard game socket uses the selected route's address
for mapping, not whichever gateway Windows enumerates first.

A stale bind can make Mix fall into CPU practice without reaching the matchmaking server. The warning describes that
risk; it does not invent a search ticket or change the server's searching state. Explicit cancel and other matching modes
are unchanged.

## What it is sent to the matchmaker

The presence report (the same message that carries the player list entry) gets an optional `portMap` object, only while
the setting is on and a cab is running. Older matchmakers ignore it.

```json
"portMap": { "state": "mapped", "via": "UPnP", "ports": [ { "port": 48014, "externalPort": 60093, "mapped": true } ] }
```

`state` is `mapped`, `partial`, `failed`, `shared` or `working`. `via` is `UPnP`, `PCP` or `NAT-PMP` (absent when none
worked). `port` is the cab's game port (48001-48016); `externalPort` is the router port it was opened on (0 = not open).
Words and port numbers only, never an address. The Client does not sort the ports by cab; a matchmaker matches them to a
cab by the STUN port it saw.

### What a matchmaker could do with it later (not done yet)

- Treat `mapped` with a STUN global port that differs from `externalPort` as a router that still remaps, and say so.
- When a cab reports `mapped`, prefer its `externalPort` over a remapped STUN port when it builds the room, once the
  report is trusted (it comes with the card's tag secret).
- Show a short warning on the player list for a player who reports `failed` or `shared`, or pair them last.

## What it cannot fix

- **Carrier-grade NAT, or a router behind another router (double NAT).** The first router opens the port; the one in
  front still remaps. The Client says so when the router reports a private or shared public address.
- **Routers with UPnP, PCP and NAT-PMP all off** (common default on some ISP gateways), and routers that ignore them.
- **Symmetric NATs that pick a new port per destination**, even with a mapping, and ISPs that filter the port.
- **A cab on a different PC than the Client**, or a PC whose cab uses a LAN address on another router than the default.
- **Firewalls on the PC.** The Client doesn't change them.

## Suggested next layers

1. Matchmaker: read `portMap`, log it next to the STUN result, and use it to explain failed rooms.
2. A reachability check: the matchmaker sends UDP to the reported external port and tells the Client whether it arrived.
3. A relay fallback for players that report `failed` or `shared`.
4. Optional: `portMap` badge on the player list ("direct connection likely").
