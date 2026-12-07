# Controls page: keyboard and controller binds

Operator page (`/binds`, "Controls" in the menu): this PC, or signed in with the operator password. One tab per input
section of the selected cab folder (Cab controller is the default tab). Same save rules as Game folders: preview,
confirm exactly that preview (refused if the files changed since), save only while that cab is closed, backup first,
undo. Setup step 9 (Controller) reuses this same page, including the live Test input box. A Razer Panthera (and other
DirectInput fight sticks) only works when that cab's controller section is set to DirectInput, not XInput.

## Where Infinite Boost keeps binds

All in the cab's own folder, read by the game's input hook DLLs at start:

| File | Section | What |
|---|---|---|
| `config.ini` | `[keyboard]` | Cab keyboard. `Enabled`, `Up` `Down` `Left` `Right`, `A` `B` `C` `D`, `Start`, `Coin`, `Card`, `Test`, `Service`, `Kill`. Values are Windows virtual-key names (`J`, `Return`, `UpArr`, `F3`, `1 (NumPad)`), comma-separated when several keys do one thing. |
| `config.ini` | `[controller]`, `[controller-1]` | First and second pad or stick. Same action keys except the directions, values are 1-based button numbers (Windows "Set up USB game controllers" numbering). Also `Name` (device name), `DeviceId` (0-15, 16 = all devices) and `Mode` (blank, `directinput`, `xinput-native`). |
| `config.ini` | `[xinput]` | `EmulatedXInputEnabled`. |
| `lmnfig.ini` | `[keyboard]` | LM keyboard, same keys as the cab keyboard. |
| `SnowLauncher.ini` | `[Game_Client_Keyboard]`, `[Game_LM_Keyboard]`, `[Game_Controller]`, `[Game_Controller_1]` | SnowLauncher's own copy (only in folders that use SnowLauncher). It stores face buttons and combos separately (`ButtonA`, `ButtonAB` …) and writes them back into `config.ini` / `lmnfig.ini` when SnowLauncher starts the game. |

Combo buttons have no key of their own in the hook's sections: a key listed under both `A` and `B` presses A+B
(observed `A=J,U,Y,T`, `B=I,U,O,T`, `C=K,O,Y,T`: U = A+B, O = B+C, Y = A+C, T = A+B+C). The page shows them as
separate rows and folds them back when saving. A list whose keys didn't change is left as it is, even if we'd order
it differently.

The same key can also be listed under several independent actions (for example `Start=3`, `Coin=3`, `Card=3`): the
hook then fires all of those actions when that key is pressed. This is already how some cabs are set up. The INI
cannot store a key as both a face button and a combo that includes that button as two different binds: "U on A and
A+B" is written the same as A+B, so after save it shows only under A+B. The Controls page has a per-cab option,
**Allow one key for several buttons** (off by default, stored in this program's `inputbinds-options.json`, not in the
game files). Off keeps the current warnings ("U is bound to A and A+B"). On shows the same cases as info ("U triggers
A and A+B") and still saves the lines the hook can actually store. If the expanded lines already match the files, the
preview says "Nothing to change" and Confirm stays disabled, because there is nothing to write.

`29\testmode_pcb.json` holds the test menu's Gamepad play setting (`useGamePad`); other keys in the bind sections
(`ArcadeButton1` …) are listed on the page and left alone. Leftover `ButtonA`/`ButtonR1` lines on a disabled controller section are commented out by the keyboard-fix flow (they can stop the keyboard working, the same as a leftover Mode line).
Nothing outside the sections above is read for this page; serials, tokens, card codes and addresses are never shown.

## What the page supports

- **Keyboard:** "Bind" waits up to 8 seconds for the next key, "Add" adds another key to the same action, or type
  names. Only names in the hook's key table are accepted: letters, digits, arrows, F1-F24, Enter (written `Return`),
  Esc, Space, Tab, Backspace, Insert, Delete, Home, End, PgUp, PgDown, Pause and NumPad keys. Shift, Ctrl, Alt, Windows
  and punctuation keys aren't in that table, so the page refuses them. A blank required key (everything except
  Service and the combos) is refused, since a blank line can stop the hook from reading the section. **Allow one key
  for several buttons** (per cab) lets one key be listed under several actions; when it's off, the preview still
  allows that but warns.
- **Pads on the server PC:** this program lists the pads plugged into the PC the cabs run on (Windows: XInput slots
  0-3 via `xinput1_4.dll`, DirectInput joysticks 0-15 via `winmm.dll`) and shows them live: pressed buttons as the
  game's numbers, D-pad / POV, sticks and triggers. Because the program reads them, this works from any browser,
  including a phone. "Bind" listens to these pads first (`POST /api/op/pads/capture`, 8 s). Device paths, vendor ids
  and serials are never sent to the page.
- **Use this pad (per cab, per player):** each `[controller]` / `[controller-1]` section has a picker that fills
  Name, DeviceId and Mode: XInput pads get `Mode=xinput-native`, `DeviceId` = slot (buttons 1 A, 2 B, 3 X, 4 Y,
  5 LB, 6 RB, 7 Back, 8 Start, 9 LS, 10 RS); DirectInput sticks get `Mode` blank and `DeviceId` = joystick number
  (buttons as Windows numbers them). Still previewed and confirmed like every other change.
- **Identical pads (two of the same model):** the game's input hook picks a pad for a controller section when the section's
  `Path` equals the pad's device path, **or** its `Name` equals the pad's product name, **or** the pad sits at the hook's own
  number `DeviceId` (the order the hook saw pads arrive, 0-15). `DeviceId` 16 only matches by `Path` or `Name`. Two identical
  pads share a `Name`, so a `Name` line makes both of them move the cab and no number can undo it. When two pads of one model
  are plugged in, Controls lists them as "Name (1)" and "Name (2)" (Windows' own order), and "Use this pad" writes `Path` (the pad's
  Raw Input device name, read by this program and never shown on the page or in a log), `DeviceId=16` and **no** `Name` line.
  Any other pad pick removes an old `Path` line, and turning a section off comments it out. The same pad can't be given to two cabs.
  A device path includes the USB port, so after moving an identical pad to another port, pick it again. SnowLauncher.ini has no
  place for a path.
- **Keyboard only:** picking "Keyboard only (no pad)" turns that controller section off (`Enabled=False`). A
  disabled section never gets an active `Mode` or `Name` line: those keys are commented out as
  `# Mode=…  (off yyyyMMdd-HHmmss)`, the same form used on 11/20. The page never writes a controller named
  `Keyboard only`. The cab is shown as **Keyboard only** when every cab controller section is off. A leftover `Mode` line or leftover `ButtonA`–`ButtonR3` lines on a disabled section can stop the keyboard
  working; Controls warns ("This can stop the keyboard working") and offers a one-click fix through the usual
  preview / backup / confirm flow.
- **Gamepad play:** the test menu's Gamepad setting (`29\testmode_pcb.json` `useGamePad`: 1 on, 0 off). When it
  is off, the game ignores every pad, whatever the binds say. The switch is on Controls and on Cabs (and in each
  cab's folder settings). Changing it is previewed, saved only while that cab is closed, backed up first, and can
  be undone from Cabs or Game folders.
- **Shared pads:** the page lists enabled sections, on any cab, that would read the same pad (same mode and number,
  or a blank / 16 "all devices" number), and per section notes such as "device 3 isn't plugged in" or "Windows
  renumbered the pad".
- **Controllers in the browser (fallback):** the browser Gamepad API, only when the page is opened on the server PC (where the pads are). The
  browser's button index is turned into the game's number: XInput / Xbox order for Xbox-style pads, PS4 order for
  PS4 pads and PS4-mode sticks (Square 1, Cross 2, Circle 3, Triangle 4, L1 5, R1 6, L2 7, R2 8, Share 9, Options 10,
  L3 11, R3 12, PS 13, Touchpad 14), raw order for pads the browser doesn't remap. The numbering can be picked by hand.
  From another device, type the numbers.
- **Test input:** live, using the binds as edited (saved or not): the key's hook name and the actions it hits, and
  per pad the pressed buttons as game numbers, the actions they hit, and the stick axes.
- **SnowLauncher.ini:** when the folder has one, its matching sections are updated too (on by default, can be turned
  off), so SnowLauncher doesn't put the old binds back.

## Not supported (and the page says so)

- Directions on a controller: the game reads the stick and D-pad itself; there are no direction keys to bind.
- Sticks, D-pad and analog triggers as binds: the files only take button numbers. For Xbox-style pads we don't know
  which number (if any) the game would use for a trigger, so the page won't guess.
- Gamepad capture from another device, or from a page that isn't a secure context (use `http://127.0.0.1:…` on the
  server PC).
- On Linux (Wine / Proton) the numbers the game gets can differ from what the browser sees; check them in the game's
  test menu.
- `KillBool` / `TestBool` / `ServiceBool` in SnowLauncher.ini are left alone (their meaning isn't confirmed).
