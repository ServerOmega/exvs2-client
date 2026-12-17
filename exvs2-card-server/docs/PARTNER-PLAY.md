# Play together across homes (Route Battle)

Added 2026-12-16. Needs a matchmaker with `PartnerStore` on (exvs2-server docs/PARTNER-STORE.md) and card sign-in to the
LM hub (Settings → LM → Card sign-in).

Route Battle picks its partner in the store, so two friends at different homes could only team up when both cabs
were on the same LM. Friends → **Play together (Route Battle)**:

1. Type your friend's Friend ID and press **Play together** (or press **Find a Partner**). Your friend does the same
   within 30 seconds.
2. When both have pressed it, the Client moves this PC's LM onto a store made just for the two of you on the LM hub,
   gives the cab's hook what it needs to reach your partner directly, and (only if both cabs use the same seat)
   restarts your cab on another seat. Insert your card again if the cab restarted.
3. Pick Route Battle and choose your partner in the store.
4. **Stop** puts the LM settings back as they were.

Nothing is relayed: the game goes straight between the two homes (IPv6, or a hole punch the server sets up). When
that can't be made, the cause is one of the two connections (router, VPN, CGNAT); the Room page's advice applies.

Code: `Exvs2.CardServer.Local/Lm/PartnerStore.cs` (answer, LM settings while paired), `Web/PartnerPlay.cs` (the
flow), `Web/wwwroot/partner.js` (the Friends panel), `ClientCurrentRoom.SetPartnerGrant` (the hook grant).
