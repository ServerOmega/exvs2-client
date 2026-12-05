# Arrange cabs (cab window tiler)

Cabs › **Arrange windows** tiles the game windows of up to four cabs (cabs 1–4, in Game folders order) on one monitor.
Added 2026-11-27. Ideas only from Furshow's EXVS Launcher split screen (MIT); no code was copied.

## What it touches

- Only processes whose `vsac29_Release.exe` runs from **exactly** one of this Client's game folders (the same exact-path
  rule as the Cabs page). A process whose path can't be read, the game LM, or a look-alike folder is never touched.
- Only that process's top-level game window (visible, not owned, not a tool window, the biggest one).
- One `SetWindowPos` per window per arrange: no z-order change, never activated, asynchronous. No injection, no input,
  no closing, nothing inside the game.
- **Hide window frames** (borderless, **on by default for new installs** since 2026-11-27; a saved `cab-arrange.json`
  keeps its value): clears the title bar / sizing-border style bits so only the game picture shows, and remembers the
  old style; turning it off puts the frame back at the next arrange (also from Home). Window style only.

## Layouts

- **Auto**: 1 cab = whole work area, 2 = side by side, 3–4 = 2×2 (a third cab is centred on the bottom row).
- **1×4** (one row) and **4×1** (one column).
- **Spread across monitors**: one cab per monitor, each fitted to that monitor's work area with its own DPI-scaled gap.
  Default order: primary first, then left to right (top to bottom on a tie). Each cab can be pinned to a monitor
  (Cab 1–4 monitor; Auto = next free monitor). With more cabs than monitors, the extras share the fallback monitor
  ("Last screen" = the last one in the order, or a chosen monitor) with the Auto grid. A pinned monitor that isn't
  connected is treated as Auto and the page says so. The preview draws every monitor.
- The monitor's **work area** is used, so the taskbar stays visible. Per-monitor DPI aware (physical pixels).
- **Keep 16:9** (on by default): the game picture inside the window frame is 16:9; leftover space becomes even margins.
- **Gap** 0–64 logical pixels, scaled by the monitor's DPI.
- Settings are per PC: `data/cab-arrange.json`.

## Graphics-driver safety

This PC's driver has crashed when cab windows open, close or resize, so: one move per window, a window already in place
is skipped, presses closer than 3 s are refused, minimized / maximized / full-screen windows are skipped, and the tiler
never loops or fights the game if it later resizes itself.

**Auto-arrange when cabs start** (off by default): after the Client starts cabs (one at a time, with its usual delay),
the tiler waits until starting has finished, then polls read-only until every cab window has stopped changing for 3 s
(or the wait, 10–300 s, runs out), then arranges once. Several starts close together give one arrange.

## Home button

[2026-12-01] The Client no longer has a desktop window of its own. Home (`/home`, the page the Client opens at start)
has the **Arrange cabs** button next to the LM button. It runs the same single pass as Arrange now with the saved
settings (same cooldown and one-move rule) and shows the result under the buttons (each cab's line in the tooltip).
Results from the Cabs page or auto-arrange show there too. On Linux the button is disabled and its tooltip explains why.

## Linux

Behind `ICabWindowSystem`. Windows has the real implementation (`WindowsCabWindows`). On Linux (cabs under Wine /
Proton) `UnsupportedCabWindows` moves nothing and the page says why; the preview still works. A Windows Client run under
Wine uses the Win32 path through Wine, with a note on the page.

## API (operator only)

- `GET /api/op/cabs/arrange`: read-only plan (monitors, tiles, settings, last arrange).
- `POST /api/op/cabs/arrange/settings`: change any of layout (auto, row, column, spread), monitor, spreadMap (up to 4
  monitor ids or "auto"), spreadFallback ("last" or a monitor id), gap, keepAspect, autoArrange, borderless, waitSeconds.
- `POST /api/op/cabs/arrange/now`: one arrange pass.

## Linux (2026-11-28)

The tiler picks a window placer from the desktop session (`LinuxDesktop.Detect`):

| Session | How windows are placed |
|---|---|
| KDE Plasma (Wayland or X11) | A short generated KWin script, loaded over D-Bus (`org.kde.KWin /Scripting loadScript`, `run`, `unloadScript`). It prints one line with a fresh nonce, read back from the user journal. Reads list `workspace.screens` (work area from `clientArea`) and normal windows; a move sets `frameGeometry` (and `noBorder` when borderless). |
| Hyprland (`HYPRLAND_INSTANCE_SIGNATURE`) | `hyprctl -j monitors/clients`, then one `hyprctl --batch`: `setfloating`, `setprop noborder`, `resizewindowpixel exact`, `movewindowpixel exact`. |
| Sway (`SWAYSOCK`) | `swaymsg -t get_outputs/get_workspaces/get_tree`, then `[con_id=N] floating enable, border none, resize set …, move absolute position …`. |
| Other X11 sessions (or XWayland on another Wayland desktop) | Xlib: RandR monitors cut to `_NET_WORKAREA`, `_NET_CLIENT_LIST` + `_NET_WM_PID`, one `_NET_MOVERESIZE_WINDOW` per window, `_MOTIF_WM_HINTS` for borderless. |
| GNOME on Wayland | Nothing can be moved (the page says so); gamescope cabs still open at their tile's size. |

`EXVS2_ARRANGE_BACKEND=kwin|hyprland|sway|x11|none` forces one (the test assembly forces `none`, so tests never touch a
real desktop). A cab's window is the cab process's own window or the window of a gamescope above it in the process tree
(never the Client's own window). Coordinates are the compositor's logical pixels.

**Gamescope tile size** (`gamescopeTileSize`, on by default): a cab started through gamescope gets `-W/-H` = its tile in
the current layout (counting the cabs already running plus the ones being started) and `-b` (borderless), so Arrange only
moves it. Sizes set in the cab's gamescope settings, and full screen, are kept; `-w/-h` (the game's own resolution) are
left alone. A changed layout or monitor applies from the next cab start. Auto-arrange stays off by default.
