# Linked cab folders (one game install, several cabs)

Status: prototype service + tests (`LinkedCabFolders`), no web page yet.

## What gets shared and what stays per cab

Measured on the 4-cab PC (2026-11-21):

| Item | Size | How |
|---|---|---|
| `data\` | 28.7 GB | **junction** to the main folder (read-only during play; only the mod manager / asset tools write `data\x64\dplcache_release`) |
| `mods\` | 64 MB | **junction** (mod manager state) |
| `vsac29_Release.exe`, `vsac29_Release_LM.exe` | 2 x 39 MB | **real copy** (exe patches stay per cab; the patcher writes a temp file and swaps it in) |
| dlls (`bngrw`, `lmgrw`, `XINPUT9_1_0`, openssl, ...), `AMCUS\`, `amactivator\` | ~30 MB | real copy (small; hook DLL updates stay per cab) |
| `config.ini`, `lmnfig.ini`, `xinput-hook.ini` | KB | real copy, then edited per cab (IP, ports). `card.ini` is never copied or created; the Client stores a new card for the cab in its own data directory. |
| `29\` save folder (`testmode_pcb.json` = seat/dev menu, `bookkeeping_*.json`, `charge_data.bin`, `http\`, `route_battle\`) | <1 MB | real copy; the game writes these at runtime |
| `29\replay_*` | varies | empty folders; replays stay with the cab that recorded them |
| `_re`, `backup_*`, `server`, `extracted`, mod manager, SnowLauncher, `*.bak*` | 33+ GB | never copied |

A new linked cab is about 115 MB instead of ~29 GB.

## Link type

* Directory **junctions** (`mklink /J`): no admin, no Developer Mode, local NTFS only. Used for `data` and `mods`.
* File symlinks need admin or Developer Mode, so they're not used.
* Hardlinks would work for identical files, but an in-place write would change every cab, so the exe and
  config files are real copies.

## Safety

* Preview first; nothing is written until Apply, which re-checks everything.
* Refuses: a running cab in either folder, nested folders, a main folder whose `data` is itself a link, a non-empty
  target that isn't a cab, non-NTFS or network drives, cmd-unsafe characters in paths.
* New folders are built in `<cab>.creating` and renamed at the end; on failure links are removed first and nothing
  behind a link is ever deleted. Destination copies have ReadOnly / Hidden / System cleared so a later overwrite,
  retry or cleanup isn't denied. Cleanup also clears those attributes before deleting.
* On start, leftover `<name>.creating` folders next to your game folders are listed with **Clean up** (confirm first)
  or **Resume** (remove the leftover, then create that cab). The next free `_P<n>` name ignores those leftovers, so a
  failed P5 try is retried as P5, not skipped to P6. Running cabs are never touched.
* Windows junctions are made with `cmd /c mklink /J "link" "target"` (the path quotes are not passed through
  ArgumentList, which would make Windows reject the path).
* Converting an existing full copy only happens when its `data`/`mods` match the main folder file-for-file
  (path + size). Its own copies are moved aside to `data.before-link-<time>`, not deleted.
* Undo removes only the links and puts the moved-aside copy back if there is one.

## Things to know

* Running the mod manager (or the asset manager) on the main folder changes every linked cab. Close all cabs first.
* A game update applied to the main folder's `data` reaches every cab; an exe update must be copied to each cab
  (the exe patcher already works per folder).
* Backup tools that follow junctions will see `data` once per cab; the Client's own walks skip reparse points.

## In the Client (feature/multi-cab)

### Game folders or Cabs → Game folders → Create cab folders from main folder
* Pick the main folder (only folders that are an own copy are offered) and how many cabs (1–8), then **Preview**. Nothing is written by Preview.
* Each new cab gets: the next free `<main>_P<n>` folder, a real copy of the small per-cab files, `data` and `mods` links to the main folder, the next free IP on the main cab's /24, the next free seat, and a **new Client-owned card** in Client storage (see below).
* Refusals are shown in plain words per cab (folder not empty, game running from it, not enough disk, …). **Create** only runs cabs that are Ready, and rechecks the folder names from the preview.
* Badges on the Linked folders table: `linked`, `partly linked`, `own copy`, `broken`.
* **Undo links** removes only the links in that cab. It never deletes the main folder, game data, or any card on the card server.
* Reminders shown on the page: add each new cab's `exvs2.exe` to TinyWall; close **all** cabs before running the mod manager (they share `mods`).

### New cab cards
* `card.ini` is never copied from the main cab and is never created in the new folder. When the folder is added to the Client, a new Client-owned card is minted (20-digit access code, 32-hex chip ID — same format as existing cards), stored only in the Client data directory, and checked to be unique against other Client cards, folder files, the saved list, and the card server. Up to 50 tries, else a clear error.
* Only a masked ID (`•••• 1234`) is shown in the UI, API responses and logs. Access codes and chip IDs are never shown.

### Cabs → Cards in cabs (card swapper)
* Saved cards list (`data/saved-cards.json`): add a cab's current Client card (or its folder card if the Client card is switched off), add a new random card (named by the player, and registered on this Client's card server at once so the game doesn't ask to set it up; a Client card with no typed name is registered as PILOT), rename (this is the card's in-game name; see spec/IDENTITY.md "Player name"), remove from the list (never deletes server data; cannot remove a card that is in a cab).
* Swap a saved card into a cab: refused while that cab's game is running, refused if the card is already the Client card of another cab. The assignment is stored in the Client; the folder's `card.ini` is not written. The previous Client card is kept for **Undo** and added to the list if it is not there yet.

### Cabs → Multi-cab IPs
* Shows each cab's folder, IP and seat (plus LM IPs) and whether the IP is on the PC, added by the Client, or missing.
* **On** (one UAC prompt): for each missing IP, ping first (refuses if another device answers), then `New-NetIPAddress -SkipAsSource $true -PolicyStore ActiveStore`, then checks Windows did not mark it Duplicate. The adapter snapshot is saved first (`data/multicab-ips.json`). Addresses vanish on restart, and the switch reads Off after one.
* **Off** removes only addresses the Client added (and only if they are not permanent), never ones you made.
* Turning **On** or **Off** needs administrator rights. Windows shows one admin (UAC) prompt each time. If you cancel the prompt, nothing changes (the switch stays as it was) and the Client shows "Admin permission was declined; no IPs were changed." The rest of the Client does not need admin — folder links, the card swapper and the web UI all work without elevation — so don't run the Client as administrator.
* Optional "SkipAsSource on the other cab IPs" (off by default) keeps one address for normal internet traffic.
* DHCP PCs: refused with an explanation unless the **Experimental** "convert to static" box is ticked; that registers a startup task that turns DHCP back on, then sets the current address as static. Not tested on a real DHCP PC.
