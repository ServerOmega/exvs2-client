# EXVS2 Client window for Linux (Electron)

The Linux AppImage shows the Client's web UI in this small Electron shell instead of a
WebKitGTK window. Chromium draws with the GPU on every driver (NVIDIA + Wayland
included) and looks the same on every distro. Windows keeps WebView2.

- `main.js` / `package.json`: the whole app. No npm dependencies, no preload, no Node.js
  in the page. It shows only this Client's own loopback pages; every other address opens
  in the default browser.
- `bundle-electron.sh DEST`: puts a pinned, SHA-256 checked Electron build plus the app into
  DEST (`AppDir/usr/lib/exvs2-electron` in the AppImage).

How it runs: `exvs2-client` stays the main program (card server, tray icon, single-instance
lock, native Browse… pickers, updates). It starts `exvs2-client-window` as its window with
the exact web UI address (no fixed port), its own profile folder (`data/electron`) and its
process id. Commands go over the window's standard input (`show PATH`, `quit`); when that
pipe closes or the Client's process is gone, the window quits by itself. Closing the window
keeps the Client in the tray or quits it, as set in Settings › This PC. If the window can't
start, the Client falls back to the system web view, then a browser window, then a tab.

- `EXVS2_ELECTRON=off` never uses it; `EXVS2_ELECTRON=/path/to/exvs2-client-window` uses that copy.
- `EXVS2_ELECTRON_DEVTOOLS=1` allows Ctrl+Shift+I (off by default).
