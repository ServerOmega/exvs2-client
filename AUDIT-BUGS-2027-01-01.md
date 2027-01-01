# Bug audit — 2027-01-01

Report-only audit of `main` at `0824b768d22b0236b35d94de96a955a253cea7fb`. No code was changed.

Scope: Client (`exvs2-card-server` desktop/web/local runtime), card server (`Exvs2.CardServer.Core` and HTTP game endpoint), hook integration (ini reset, trust, updater, fingerprint). The compiled hook DLL source is private and is not in this repository; hook findings are about the Client’s handling of that DLL and `xinput-hook.ini`. The stand-in LM (`exvs2-lm-standin`) is included where it affects card sign-in, bans, and the hub.

This is a static review. The .NET SDK was not available in the audit environment, so tests were not re-run here.

## Areas checked with no new defect

- **Every-launch netcode reset and player toggles.** `ResetNetcodeOnLaunch` loads `Settings.MicroDupSend` / `Settings.SharedInputDelay` onto `HookDllSettings` before rewriting each closed cab’s ini. `ApplyNetcodeReset` writes `MicroDupSendMs=0` when the player turned micro duplicate sends off, and `SharedInputDelay=1` when the player turned shared input delay on; every other netcode key is still reset. Production mismatch checks use `FolderNetcodeMismatches`, which passes those same choices. The fingerprint hash leaves both keys out, so on/off cabs still match. Confidence: high.
- **Release signature path.** Empty trusted-key list refuses updates. `SHA256SUMS.sig` is verified with compiled-in P-256 keys. Archive SHA-256 must match the signed sums. Zip/tar extract only accepts `exvs2-client-<rid>/<allowlisted program file>`. Confidence: high.
- **Ban check on a total read failure.** HTTP errors, timeouts, and unreadable bodies do not put cabs offline, and a later failed check does not lift a ban that is already in effect. Confidence: high.
- **Unsafe deserialization.** Card backups and settings use `System.Text.Json` DTOs with size limits. No `BinaryFormatter` / type-name handling. Confidence: high.

## Findings

Ranked by severity, then by confidence.

---

### 1. High — Partial ban-check success clears ban offline mode

**Where:** `exvs2-card-server/src/Exvs2.CardServer/Web/ClientModeration.cs:126-131`  
**Confidence:** high

**What goes wrong:** After one poll, cab offline mode is decided as `hits.Count > 0 ? true : any ? false : null`. `any` becomes true on any Clear, Unsupported, or Blocked answer. If the PC check returns Clear and a later card check fails (timeout, 500, broken body), `hits` is empty and `any` is true, so `cabOffline` is set to `false`. A card that was already banned goes back online even though the card check never succeeded. The same happens if the PC check fails and a later card check returns Clear.

**How to trigger:** Ban a card. Wait until cabs are offline. On the next 15-second poll, let `POST /moderation/v1/check` for the PC succeed with `blocked=false` and make the card’s check fail.

**Suggested fix:** Treat a poll as incomplete when any call failed. Keep the previous cab-offline flag unless every required subject was answered and none were blocked. Only an explicit all-clear (or unsupported) round should lift the flag.

---

### 2. High — Missing Client card falls open to the folder card

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Core/Game/GameService.cs:599-618`, `exvs2-card-server/src/Exvs2.CardServer.Local/GameFiles/CabCardStore.cs:313-330`  
**Confidence:** high

**What goes wrong:** When “use Client card” is on but the sealed card file is missing or unreadable, `ClientCardForPcb` returns null. `ClientCardMissingForPcb` then logs a warning and the request continues with the access code and chip the cab sent (usually `card.ini`). Stats and sessions attach to that other identity while the UI still shows a Client card. If `ClientCardMissingForPcb` throws, the catch sets `missing = true` and still uses the cab card.

**How to trigger:** Turn on the Client card for a cab. Delete or corrupt `data/cab-cards/<folderId>.card`, or make the secret store unreadable. Start the cab and insert a card / let the hook send `card.ini`.

**Suggested fix:** Fail closed. If Client-card mode is on and the identity cannot be loaded, answer with a card error (`AcidNoUse`) and keep the warning. Do not remap to the folder card.

---

### 3. High — Integrity check treats unreadable files as a pass

**Where:** `exvs2-card-server/src/Exvs2.CardServer/Web/CabIntegrityGate.cs:60-64`  
**Confidence:** high

**What goes wrong:** `Fresh` catches `IOException` / `UnauthorizedAccessException` and returns `IntegrityVerdict.Clean`. `AllowBoot` then lets the cab online. A locked, unreadable, or briefly unavailable game exe, hook DLL, or `bngrw.dll` is treated as passing the integrity gate. The netcode gate does the opposite: an unreadable ini blocks online play.

**How to trigger:** Make one of those files unreadable (permissions, exclusive lock from another process) and start the cab, or send `RegisterPcb` while the read fails.

**Suggested fix:** Fail closed. An unreadable integrity file should block online play the same way a hash mismatch does, and the cab row should say the file could not be read.

---

### 4. High — Update apply skips the post-verify hash check when `ready.json` is missing

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Local/Update/UpdateApply.cs:90-98`, `135-143`  
**Confidence:** high

**What goes wrong:** Download verifies the signature and records per-file SHA-256 values in unsigned `data/updates/ready.json`. At install time, `StagedFilesChanged` returns null (“unchanged”) if `ready.json` is absent, or present without a `files` object. `Install` then swaps whatever is in `staged/`. The hook updater’s `StagedChanged` fails closed on a missing or unreadable `ready.json`; the Client updater does not.

**How to trigger:** After an update is Ready, delete or truncate `data/updates/ready.json` (or remove `files`), replace files under `data/updates/<version>/staged/`, then let the update helper run.

**Suggested fix:** Treat a missing or malformed `ready.json` as a failed recheck and refuse to install. Keep the signed sums and signature (or the signed manifest digest) and re-verify at apply time.

---

### 5. High — Hub card-signin rate limiter can admit extra attempts under concurrency

**Where:** `exvs2-lm-standin/src/Exvs2LmStandin/Relay/CardSignin.cs:248-259`  
**Confidence:** high

**What goes wrong:** `KeyedRateLimiter.Take` stores the allow/deny result in a local `ok` flag inside `ConcurrentDictionary.AddOrUpdate`. `AddOrUpdate` may run the factory more than once and discard a result. `Take` can then return true without the stored bucket having spent a token. The hub uses this limiter for card handshakes and per-address connects.

**How to trigger:** Send many parallel card handshakes or connects from one address, above the configured burst.

**Suggested fix:** Use a per-key lock, or retry until the update that produced `ok` is the one stored. Do not trust a local flag written inside the factory.

---

### 6. High — Hub pass-key fetch over plain HTTP can replace issuer trust

**Where:** `exvs2-lm-standin/src/Exvs2LmStandin.Host/CardSigninCli.cs:16-18`, `52-66`  
**Confidence:** high

**What goes wrong:** A non-loopback `http` issuer URL is only warned about. The hub fetches that URL at start and every 10 minutes and overwrites `keys[iss]` when the public key bytes change. A machine on the path can replace the matchmaker public key. The hub will then accept passes forged with the attacker’s key.

**How to trigger:** Run the hub with `--card-signin` pointing at `http://<matchmaker>/.../hub/pass-key` on a network the attacker can observe or intercept.

**Suggested fix:** Refuse non-loopback HTTP. Pin `publicKey` in the card-signin file. Do not replace a known issuer key with a different one unless the operator changes the file.

---

### 7. High — Control-token reuse check is skipped with `--relays-file`

**Where:** `exvs2-lm-standin/src/Exvs2LmStandin.Host/RelayCli.cs:280-284`  
**Confidence:** high

**What goes wrong:** Startup compares the control token to `tokens("seat-control-probe")`. With a shared `--token-file`, every id returns the same token, so reuse is caught. With `--relays-file`, an unknown id returns null and the check is skipped. If the control token equals any relay token, that relay credential can authenticate as seat control and change seats.

**How to trigger:** Start the hub with `--relays-file` and `--control-token-file` whose bytes match one relay token.

**Suggested fix:** Compare the control token to every token in the relays map (constant-time), and refuse to start on a match.

---

### 8. High — Vault import restores stats for cards that were left out as clashes

**Where:** `exvs2-card-server/src/Exvs2.CardServer/Web/ClientCardVault.cs:252-265`, `exvs2-card-server/src/Exvs2.CardServer.Local/GameFiles/CardVaultService.cs:97-111`, `exvs2-card-server/src/Exvs2.CardServer.Core/Migration/CardExchange.cs:164-173`  
**Confidence:** high

**What goes wrong:** Vault import skips a backup card that shares an access code or chip with a card already in Your cards. `CardExchange.Import` still loads every `ServerData` line whose uid is not already in the database. A clashing identity can get a server row, stats, and access-index data even though it was not added to Your cards. Preview uses the same unconditional stats import.

**How to trigger:** Import a `.exvs2cards` backup that includes stats, where one backup card shares an access code or chip with a card already on this Client but has a different uid.

**Suggested fix:** Import `ServerData` only for uids that were added or already owned. Drop stats for clash uids and say so in the preview.

---

### 9. Medium — Ban poll stops at 12 calls and can miss a banned card

**Where:** `exvs2-card-server/src/Exvs2.CardServer/Web/ClientModeration.cs:17-19`, `89-117`, `223-269`  
**Confidence:** high

**What goes wrong:** Each poll asks at most 4 matchmaker URLs, 8 cards, and 12 HTTP calls. One URL costs 1 PC check plus up to 8 card checks. With two saved matchmakers and several cabs, later cards on the second server are never asked. Combined with finding 1, a Clear answer from an earlier call can also clear offline mode while a banned card was never checked. Extra cards beyond 8 are dropped even on one server.

**How to trigger:** Use two matchmaker URLs and enough cab/saved cards that the 12-call cap is reached before the banned card’s check. Or put a banned card in the 9th subject slot.

**Suggested fix:** Raise or remove the 12-call cap so every selected URL and every current card is asked. If a cap remains, treat a truncated poll as incomplete and keep the previous ban state.

---

### 10. Medium — Ban can boot a cab online before the first poll finishes

**Where:** `exvs2-card-server/src/Exvs2.CardServer/Web/ClientRuntime.cs:901`, `exvs2-card-server/src/Exvs2.CardServer/Web/ClientParity.cs:510-522`  
**Confidence:** high

**What goes wrong:** The moderation loop starts in the background. `CabsOffline` stays false until the first successful blocked reply. A cab started in that window boots online. Later requests are cut by `CabLiveOffline` only after the poll returns. Matchmaking, STUN, or a room join can happen in the gap.

**How to trigger:** Start the Client and immediately Play a cab while the first `POST /moderation/v1/check` is still in flight, on a PC or card that the matchmaker will mark blocked.

**Suggested fix:** Hold cab boot (or keep cabs offline) until the first moderation poll finishes, or persist the last explicit blocked verdict across Client restarts and apply it at boot.

---

### 11. Medium — Live ban cut is skipped when the cab is not in the boot map and PCB mapping fails

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Core/Game/GameService.cs:235-239`, `exvs2-card-server/src/Exvs2.CardServer/Web/ClientParity.cs:520-522`  
**Confidence:** medium

**What goes wrong:** `IsOfflineCab` applies `CabLiveOffline` only when the PCB is already in `_offlineCabs`. If the Client started after the cab, the PCB is absent and the code uses `CabIntegrityBlocked`. That callback applies the ban only when `Integrity.FolderOfPcb(pcb)` finds a folder. If the PCB tag cannot be matched, a banned PC’s already-running cab keeps online matchmaker, STUN, and room traffic.

**How to trigger:** Start the cab first, then start the Client, with a PCB tag that `FolderOfPcb` cannot map, while the ban check returns blocked.

**Suggested fix:** Consult `CabLiveOffline` for every cabinet request, including PCBs that are not in the boot map. Keep LM requests on their own path so local play still works.

---

### 12. Medium — Clearing the matchmaker list lifts ban offline mode

**Where:** `exvs2-card-server/src/Exvs2.CardServer/Web/ClientModeration.cs:84-87`  
**Confidence:** high

**What goes wrong:** If `Urls()` is empty, the poll publishes `cabOffline: false`. Removing every matchmaker URL clears ban offline mode. Adding a URL again leaves cabs online until the next successful blocked reply (finding 10).

**How to trigger:** While banned, clear the selected matchmaker and any per-cab match servers, then add a server back and start a cab before the next poll.

**Suggested fix:** When there is no URL to ask, leave the last explicit ban-offline flag unchanged. Clear it only after a later explicit clear answer.

---

### 13. Medium — Imported cards from another access-key database cannot sign in by access code

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Core/Migration/CardExchange.cs:20-22`, `127`, `248-250`; `exvs2-card-server/src/Exvs2.CardServer.Core/Cards/CardStore.cs:92-98`, `228-251`  
**Confidence:** high

**What goes wrong:** Access-code hashes are keyed per database. Import copies those hashes only when the bundle’s `AccessKeyId` matches this database. `Insert` does not write `card_access`. A card imported onto a new Client (new key file) exists in the database, but `FindByAccessCode` returns nothing until a cab later notes the code. Typing the correct access code on My card fails. This matches the open “imported cards stay locked behind an access code” report.

**How to trigger:** Export cards from one Client, import the bundle on a second Client with a fresh data directory, then sign in on My card with the access code, without inserting the card on a cab.

**Suggested fix:** After import, fill the access index from a source that still has the raw code (vault / cab `card.ini` / backup identity) using this database’s key. Until that is done, tell the player to use “Use the card in …” or insert the card once, instead of a generic sign-in failure.

---

### 14. Medium — Leaderboard keys are not unique across cards

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Core/Storage/Database.cs:134-142`, `exvs2-card-server/src/Exvs2.CardServer.Core/Cards/CardStore.cs:843-862`  
**Confidence:** high

**What goes wrong:** `card_board_keys.board_key` has no unique index. `SetBoardKey` only refuses to replace *this* card’s existing key. Two cards can keep the same board key and submit as one leaderboard row.

**How to trigger:** Import two bundles, or two copies of a moved card, that carry the same kept board key onto one Client database.

**Suggested fix:** Add a unique index on `board_key`. On conflict, keep the existing owner and record a problem on the import report.

---

### 15. Medium — Linux in-app update leaves the old `libexvs2reuse.so`

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Local/Update/Updater.cs:289-303`, `exvs2-card-server/src/Exvs2.CardServer.Local/GameFiles/ReuseShim.cs:21-36`  
**Confidence:** high that the file is not swapped; medium how often the shim changes

**What goes wrong:** Self-update replaces only the allowlisted program files in the app folder root. Release tarballs also ship `native/libexvs2reuse.so`. After an in-app update, `ReuseShim.Locate` still prefers the existing `program/native/libexvs2reuse.so` and does not rebuild. A shim fix in the new Client does not take effect on a portable Linux install. Without a working shim, a cab and the stand-in LM on one PC can fail with 21-01.

**How to trigger:** Install the Linux tarball, update in-app to a build whose shim changed, then start a cab.

**Suggested fix:** Include `native/libexvs2reuse.so` in extract and swap, or delete the stale `native/` copy on update so Locate rebuilds or recopies.

---

### 16. Medium — Check-only Clients never apply feed `allowedHooks`

**Where:** `exvs2-card-server/src/Exvs2.CardServer/Web/ClientRuntime.cs:280-286`, `304-308`, `880-886`  
**Confidence:** high

**What goes wrong:** AppImage, Flatpak, AUR, and other copies that cannot self-update create a check-only `Updater` and never call `UseUpdater`. `ManifestRead` is therefore never wired to `OnManifestRead`. Those installs still show the update banner, but they never take `allowedHooks` from the signed feed and never run `HookUpdater`. A hook revocation or new allowed hash published only on the feed does not reach them unless the matchmaker allowlist is fetched separately.

**How to trigger:** Run an AppImage/Flatpak/AUR Client, publish a feed manifest that revokes or adds a hook hash, and do not rely on the matchmaker `/match/hooks/allowed` list.

**Suggested fix:** Subscribe the check-only updater’s `ManifestRead` to the same allowlist path. Keep self-install disabled.

---

### 17. Medium — GitHub-format feed asset URLs are not limited to HTTPS

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Local/Update/ReleaseFeed.cs:102-108`, contrast `ReleaseManifest.cs:75-78` and `Updater.cs:100-101`  
**Confidence:** high

**What goes wrong:** Manifest assets must pass `FeedAllowed`. GitHub-format `browser_download_url` values are stored as-is. A custom feed in GitHub shape can point the archive, sums, or signature at `http://` or an unexpected host. Install still needs a valid signature, so this is not a signature bypass, but the Client will fetch those URLs. The updater `HttpClient` also follows redirects.

**How to trigger:** Point Settings → Updates at a custom GitHub-shaped JSON feed whose asset URLs are HTTP or another host, then check and download.

**Suggested fix:** Run every download URL through `FeedAllowed`. Prefer HTTPS-only redirects to the same host.

---

### 18. Medium — `pending.json` version is used as a path without validation

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Local/Update/UpdateApply.cs:91-93`  
**Confidence:** high

**What goes wrong:** `Install` builds `Path.Combine(work, plan.Version, "staged")` with no `AppVersion.TryParse` and no check that the result stays under `data/updates/`. A version string containing `..` can point `staged` outside the updates folder. Combined with finding 4, apply can install files that were never signature-checked.

**How to trigger:** Write `data/updates/pending.json` with `"kind":"install"` and a version such as `../../somewhere`, place program files in that staged folder, leave `ready.json` missing, and run the helper.

**Suggested fix:** Require a parsed app version. Resolve `staged` with `GetFullPath` and refuse it unless it stays under the updates directory.

---

### 19. Medium — Unsigned `ready.json` is the only install-time trust root

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Local/Update/Updater.cs:271-272`, `UpdateApply.cs:135-151`, `HookUpdater.cs:146`, `226-237`  
**Confidence:** high

**What goes wrong:** After the one signature check, install only compares staged bytes to hashes in `ready.json`. Rewriting both the staged files and those hashes defeats the “changed after verify” guard. Tests only tamper with staged bytes.

**How to trigger:** After Ready, replace staged program files and the matching hashes in `ready.json`, then install.

**Suggested fix:** Re-verify the retained signed sums/signature or signed manifest at apply time. Do not treat mutable `ready.json` as proof.

---

### 20. Medium — Corrupt `client.json` resets the player netcode toggles

**Where:** `exvs2-card-server/src/Exvs2.CardServer/Web/ClientSettings.cs:102-120`  
**Confidence:** high

**What goes wrong:** A JSON parse error returns `new ClientSettings()`, which sets `MicroDupSend = true` and `SharedInputDelay = false`. The next launch reset then writes those defaults into every closed cab’s ini. The player’s saved off/on choices are lost. The same load path also drops other Client settings.

**How to trigger:** Truncate or otherwise break `data/client.json`, then start the Client.

**Suggested fix:** Keep the last good `client.json.bak` if load fails, and refuse to rewrite cab inis from defaults until settings load succeeds. Log the failure.

---

### 21. Medium — Folder-card adopt is marked done when the folder card is in another cab

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Local/GameFiles/FolderCardAdopt.cs:45-56`  
**Confidence:** high

**What goes wrong:** If adopt cannot run because the folder card is active in another cab, the code still adds the folder id to `folder-card-adopt.json`. Later, when that card is free, adopt never retries. The cab keeps the unused minted Client card and the profile stays on the folder card.

**How to trigger:** Start the Client while cab A’s folder card is assigned to cab B. Later move that card off cab B and restart.

**Suggested fix:** Write the marker only after a successful adopt, or when adopt is unnecessary (Client card already has the profile, same card, and so on). Retry the “card is in another cab” case on the next start.

---

### 22. Medium — Concurrent card swaps can put one card in two cabs

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Local/GameFiles/CardSwapper.cs:267-297`  
**Confidence:** high

**What goes wrong:** “Already in another cab” is checked, then `Assign` runs, with no lock covering both. Two overlapping operator requests can both pass the check and assign the same saved card to two folders.

**How to trigger:** Send two parallel `POST /api/op/cards/swap` (or vault restore) requests that put the same card into two cab folders.

**Suggested fix:** Hold a process-wide swap lock across the taken-check and the assign, and re-check under that lock.

---

### 23. Medium — Previous-Client data import can follow directory symlinks

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Local/GameFiles/PreviousClientData.cs:108-134`  
**Confidence:** medium

**What goes wrong:** `CopyTree` walks the source with `SearchOption.AllDirectories` and copies to `Path.Combine(dest, relative)`. On Linux, a directory symlink that points outside the source tree can make `GetRelativePath` produce `..` segments, and the copy can write outside the data directory. File copies also follow file symlinks.

**How to trigger:** Import a previous Client data tree that contains an outward directory symlink, on Linux.

**Suggested fix:** Skip reparse points. Reject relative paths that contain `..`. Require `GetFullPath(destination)` to stay under the data directory.

---

### 24. Medium — Hub card admission limits are check-then-insert

**Where:** `exvs2-lm-standin/src/Exvs2LmStandin/Relay/HubServer.cs:129-137`  
**Confidence:** high

**What goes wrong:** `Admit` counts live card relays, then the session is inserted later. Concurrent successful handshakes can all pass `MaxCardRelays` / `MaxCardsPerIp` and then all join.

**How to trigger:** Complete many valid card sign-ins in parallel, above the configured limits.

**Suggested fix:** Reserve the seat under a hub-wide lock in `Admit`, or insert first and drop the session if the limit is exceeded.

---

### 25. Medium — Malformed hub `bannedCards` entries are dropped

**Where:** `exvs2-lm-standin/src/Exvs2LmStandin.Host/CardSigninCli.cs:44`  
**Confidence:** high

**What goes wrong:** Only values that pass `IsPassId` are kept. A typo, truncated id, or extra whitespace means that card is never banned, and startup does not warn.

**How to trigger:** Put a malformed pass id in the hub `card-signin.json` `bannedCards` list and connect with that card.

**Suggested fix:** Fail startup, or refuse to start card sign-in, when any ban entry is not a pass id. Log the count of rejected entries.

---

### 26. Medium — Card connect accepts a missing hub key pin

**Where:** `exvs2-lm-standin/src/Exvs2LmStandin/Relay/TunnelConnection.cs:136-137`  
**Confidence:** high

**What goes wrong:** If `HubKeyPin` is null or empty, the hub fingerprint check is skipped. Any hub that completes the ECDH/identity transcript is accepted. The comment in the sign-in options says an unpinned connect is logged; this path does not log.

**How to trigger:** Connect with card sign-in and no master-list hub fingerprint, to a hub the player did not intend.

**Suggested fix:** Require a pin whenever card sign-in is on and a master-list fingerprint exists. Always warn on an unpinned connect.

---

### 27. Medium — Incomplete LM session fragments are never expired

**Where:** `exvs2-lm-standin/src/Exvs2LmStandin/Relay/CabLink.cs:42`, `126-141`, `188-193`  
**Confidence:** high

**What goes wrong:** Partial fragment sets stay in memory until the session resets. A peer that can send UDP to the session port can keep adding unique sequence numbers and grow memory for the life of the link.

**How to trigger:** Send fragment headers with new sequence numbers and never complete them, while keeping the link alive.

**Suggested fix:** Cap pending fragment maps and drop entries by age, the same way replay receive already sweeps.

---

### 28. Medium — `CardInBlockedCab` fails open if folder listing throws

**Where:** `exvs2-card-server/src/Exvs2.CardServer/Web/ClientParity.cs:845-853`  
**Confidence:** high

**What goes wrong:** Presence and related matchmaker traffic ask `CardInBlockedCab`. The method returns false if `Games.List()` or a folder check throws. A banned or integrity-blocked card can still be reported to the matchmaker during that failure.

**How to trigger:** Make game-folder listing throw (I/O error on the folder index) while a cab is banned or otherwise blocked, then let presence send.

**Suggested fix:** Fail closed: if the blocked-cab check cannot run, treat the card as blocked for matchmaker traffic.

---

### 29. Medium — Manifest signature download has no size cap

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Local/Update/ReleaseManifest.cs:139-146`  
**Confidence:** high

**What goes wrong:** The checker buffers the whole manifest body, then rejects it if it is over 1 MiB. The `.sig` body has no size cap. A configured manifest URL can return a huge signature and exhaust memory. `Updater.Fetch` already caps sums at 1 MiB and signatures at 64 KiB.

**How to trigger:** Point a manifest checker at a URL that returns a very large `.sig` body.

**Suggested fix:** Use the same limited-read helpers as `Updater.Fetch` before verify.

---

### 30. Medium — Linux `pkexec sh -c` interpolates the interface name

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Local/Net/LmAddressSetup.cs:165-169`, `216-217`  
**Confidence:** medium (interface names are usually kernel-safe; the code pattern is real)

**What goes wrong:** Adding or removing more than one address builds `pkexec sh -c "ip addr add … dev {iface} …"`. `iface` is not checked for shell metacharacters. After the password prompt, a crafted name would run as the elevated shell command.

**How to trigger:** Reach multi-address add/remove with an interface name that contains shell syntax.

**Suggested fix:** Do not use `sh -c`. Run one `pkexec ip …` per address with an argument list, or allowlist `^[A-Za-z0-9._-]+$`.

---

### 31. Low — Non-Flatpak `xdg-open` uses a raw Arguments string

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Local/GameFiles/FolderBackups.cs:240-248`  
**Confidence:** high

**What goes wrong:** The Flatpak path uses `ArgumentList`. The normal Linux path sets `Arguments = dir`. A path with spaces or special characters can open the wrong folder. `FileName` is fixed, so this is a quoting bug rather than shell injection.

**How to trigger:** Open a backups or game folder whose path contains spaces, on native Linux, outside Flatpak.

**Suggested fix:** Always add the directory with `ArgumentList`.

---

### 32. Low — Timeout banner says “Banned”

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Core/Matchmaking/ModerationNotice.cs:288-298`  
**Confidence:** high

**What goes wrong:** `OfflineBanner` always starts with `Banned:`. A timeout still gets that word, even when an until-time is present. The main moderation banner already distinguishes timeouts.

**How to trigger:** Receive a `card_timeout` / `master_card_timeout` blocked reply.

**Suggested fix:** Use “Timed out:” when the hit is a timeout, and keep “Banned:” for bans.

---

### 33. Low — Hub issuer key refresh leaks `ECDsa` handles

**Where:** `exvs2-lm-standin/src/Exvs2LmStandin.Host/CardSigninCli.cs:61-65`  
**Confidence:** high

**What goes wrong:** When the fetched key matches the stored key, the method `continue`s without disposing `pub`. When the key rotates, the previous `ECDsa` is replaced and never disposed. A long-running hub accumulates native handles.

**How to trigger:** Run a hub with URL issuers for a long time, especially across a key rotation.

**Suggested fix:** Dispose `pub` on the equality path, and dispose the superseded key on rotation.

---

### 34. Low — Corrupt hub identity key crashes startup

**Where:** `exvs2-lm-standin/src/Exvs2LmStandin/Relay/CardSignin.cs:176-182`  
**Confidence:** high

**What goes wrong:** `LoadOrCreateKey` calls `Convert.FromBase64String` and `ImportPkcs8PrivateKey` with no catch. A truncated or edited `hub-identity.key` throws and aborts hub start.

**How to trigger:** Damage the hub identity key file and start the hub with card sign-in.

**Suggested fix:** Catch format and crypto errors and fail with a clear message. Do not overwrite the file unless the operator asks.

---

### 35. Low — Card-owner sessions survive a later sign-in

**Where:** `exvs2-card-server/src/Exvs2.CardServer/Web/WebSecurity.cs:243-247`  
**Confidence:** high

**What goes wrong:** `StartOwner` adds a new cookie token and leaves earlier tokens in `_owners` until they expire (about 30 minutes). A stolen owner cookie still works after the player signs in again.

**How to trigger:** Copy the `exvs2-owner` cookie, then sign in again as the same or another card. Reuse the old cookie.

**Suggested fix:** Drop other owner sessions for that card, or for that browser, when a new owner session starts.

---

### 36. Low — Windows junction quoting breaks on a trailing backslash

**Where:** `exvs2-card-server/src/Exvs2.CardServer.Local/GameFiles/LinkedCabFolders.cs:22-33`, `65-67`  
**Confidence:** medium

**What goes wrong:** Junction arguments wrap paths as `"path"`. A trailing `\` before the closing quote is the classic `cmd` escape, so the quoted string can continue into the next token. `CmdUnsafe` also omits newline.

**How to trigger:** Create a linked cab folder whose path still has a trailing backslash when it reaches `mklink`.

**Suggested fix:** Reject trailing separators and control characters. Prefer a Win32 junction API over `cmd.exe`.

---

## Notes on recent ban offline work

PR #98 added cab offline mode for an explicit blocked reply, a live cut for running cabs, and fail-open on a fully failed check. The remaining ban defects are the partial-success clear (finding 1), the call/card caps (finding 9), the boot race (finding 10), the unmapped-PCB live path (finding 11), and clearing offline mode when no matchmaker URL remains (finding 12). Clearing a ban still leaves a netcode-fingerprint offline verdict in place; that split was checked and holds.

## Hook note

Online play depends on the shipped `XINPUT9_1_0.dll`. This repository contains the Client’s installer, ini reset, trust list, and hook updater, and does not contain the hook implementation. Defects inside the DLL itself could not be reviewed here.
