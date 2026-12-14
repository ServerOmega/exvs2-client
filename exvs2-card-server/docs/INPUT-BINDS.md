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
  0-3 via `xinput1_4.dll`, DirectInput joysticks 0-15 via `winmm.dll`; Linux: the kernel's evdev nodes, see below) and shows them live: pressed buttons as the
  game's numbers, D-pad / POV, sticks and triggers. Because the program reads them, this works from any browser,
  including a phone. "Bind" listens to these pads first (`POST /api/op/pads/capture`, 8 s). Device paths, vendor ids
  and serials are never sent to the page.
- **Linux pads (evdev):** the pad list comes from `/sys/class/input` (no permission needed) and live buttons from
  `/dev/input/event*` (needs read permission, which the signed-in user normally has for pads; a pad Linux refuses is left out and the
  page says so, then the browser test is used). Only game pads and sticks are listed: nodes with a mouse, keyboard, touchpad, pen or motion
  sensor shape are skipped. Buttons are numbered like Windows and Wine / Proton number a DirectInput pad: every button key code
  (0x100-0x13f, then 0x2c0-0x2ff) lowest first, counted from 1, because the kernel gives HID button N the code BTN_SOUTH + N - 1. A
  Razer Panthera (keys 0x130-0x13d) is Square 1, Cross 2, Circle 3, Triangle 4, L1 5, R1 6 ... Touchpad 14. Two exceptions, because the kernel
  renames their buttons: an Xbox-style pad is listed as XInput (1 A ... 10 RS, slot by order) and a PlayStation pad on the kernel's own
  driver (Sony vendor id, no BTN_C / BTN_Z) uses the PS4 order. Pads are `d0`, `d1` ... by event number, Xbox-style pads `x0` ...
  The numbers Wine / Proton gives the game can still differ for a pad this program has never seen; check them in the game's test menu.
- **Linux fight sticks and the raw device (PROTON_ENABLE_HIDRAW):** Proton-GE only gives the game a pad's raw HID device (the
  DirectInput numbers above) for DualShock 4, DualSense and Switch Pro pads. Every other pad, a Razer Panthera (1532:0401) and
  most fight sticks included, goes through Wine's SDL layer (`bus_sdl`, `winexinput`), which renumbers the buttons in Xbox order:
  Cross 1, Circle 2, Square 3, Triangle 4, L1 5, R1 6, Share 7, Options 8, L3 9, R3 10. L2 and R2 turn into one analog axis and PS and
  Touchpad are dropped, so binds like Start 9, Coin / Card 10 and Test 13 land on the wrong buttons. Proton-GE's `winebus.sys` takes
  `PROTON_ENABLE_HIDRAW=0xVVVV/0xPPPP[,0xVVVV/0xPPPP]` and gives those pads the raw device with every button. So when the Client
  starts a Proton or umu cab (and in the Linux launch preview) it adds `PROTON_ENABLE_HIDRAW=0x1532/0x0401` (the plugged-in sticks'
  ids, comma separated) for every connected pad that is a game pad or stick, is not Xbox-style, is not a PlayStation pad on the kernel's
  driver, and whose `/dev/hidrawN` node this user can read **and** write (checked like `open()` would, ACLs included). It adds
  nothing when you already set `PROTON_ENABLE_HIDRAW`, `PROTON_DISABLE_HIDRAW` or `PROTON_PREFER_SDL` (in the cab's or the global Linux
  variables, or in the environment the Client was started from; even set to 0), when the cab runs plain Wine, or when no such pad is
  plugged in. Several models are listed once each. A model with any node you can't open is left out.
  **Without hidraw access** the game gets the Xbox numbers above, so Controls numbers a PS4-shaped stick (keys 0x130-0x13b all there:
  a Panthera and PS4-mode sticks) the same way: Cross 1, Circle 2, Square 3, Triangle 4, L1 5, R1 6, Share 7, Options 8, L3 9, R3 10,
  nothing for L2, R2, PS and Touchpad, and shows one line under the pad list ("Linux won't let the game open this controller directly …
  Allow access to its /dev/hidraw device to get the normal numbers."). The same line, worded for your settings, shows when
  `PROTON_PREFER_SDL` or `PROTON_DISABLE_HIDRAW` (value other than 0) is set in the global Linux variables or the environment. Other sticks
  keep their raw numbers (nothing is known to renumber them). To get the normal numbers: give your user read and write access to the
  stick's hidraw node, for example a udev rule `SUBSYSTEM=="hidraw", ATTRS{idVendor}=="1532", ATTRS{idProduct}=="0401", TAG+="uaccess"`
  in `/etc/udev/rules.d/70-fightstick.rules`, then `sudo udevadm control --reload && sudo udevadm trigger` and replug the stick. Controls
  uses the global settings and the environment only; a variable set only in one cab's own Linux variables changes what the game gets
  for that cab but not the numbers Controls shows. In a Flatpak the host's `/dev` permissions can't be seen, so every stick is treated
  as openable.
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
  Firefox on Linux builds a pad's button list from the kernel's key codes instead (17 standard slots by code, then every other code
  appended): a Razer Panthera shows 19 buttons, where index 0 is Square, 17 is Circle and 18 is R1, so a standard-mapped pad with 19 or more buttons
  and a Firefox-style id (`vvvv-pppp-name`) uses its own table. Bind takes the first newly pressed button that has a game number, so one
  that has none never blocks another pressed with it.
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
  test menu. (This program's own Linux reader numbers buttons the way Wine / Proton does for DirectInput pads, including the
  Xbox order a stick gets when the raw device isn't available; see "Linux fight sticks" above.)
- `KillBool` / `TestBool` / `ServiceBool` in SnowLauncher.ini are left alone (their meaning isn't confirmed).
