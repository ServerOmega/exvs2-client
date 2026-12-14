# Linux packaging (EXVS2 Client)

AppImage, an Arch / CachyOS AUR package, and a Flatpak for the clean-room Client
(`.NET 8`, self-contained `linux-x64`). These packages contain the Client, the
optional operator card-server binary, the official compiled hook DLL, the web UI
and the offline M PLUS 1p font (OFL). They never include hook source, the game
executable, AMD fix DLLs, arcade security key files, secrets, or hardcoded
server names or addresses.

Build on the machine that will run the package.
The program folder is read-only (`/opt`, the AppImage squashfs, or Flatpak `/app`).
Config and data go to XDG:

- config: `~/.config/exvs2-client/cardserver.json`
- data: `~/.local/share/exvs2-client/data`

If an older `~/.config/EXVS2 Client` folder is present, the Client copies it into
the new locations (it never deletes the old folder). A writable portable folder
(the existing tarball unpacked somewhere you can write) still keeps
`cardserver.json` next to the binary.

Updates:

| Install     | How to update                                      | In-app updater |
|-------------|----------------------------------------------------|----------------|
| Portable / tarball | The Client's own signed updater (when a feed exists) | Yes            |
| AppImage    | Download a new AppImage (zsync is not enabled yet) | No             |
| AUR         | `pacman -Syu exvs2-client` (or `yay -Syu exvs2-client`) | No        |
| Flatpak     | `flatpak update org.serveromega.Exvs2Client`       | No             |

The Updates page detects `FLATPAK_ID`, `APPIMAGE` / `EXVS2_PACKAGE=appimage`, and
the AUR `package-kind` marker / `EXVS2_PACKAGE=aur`, and tells you which command
to run.


## Official hook DLL (required)

Online play and matchmaking need the EXVS2 hook in every game folder (netcode,
unlimited free play, team pairing, and the other hook QoL switches). Packages
and Windows release zips therefore include the **compiled** hook only:
`hook/XINPUT9_1_0.dll` next to the Client. The hook **source** stays private and
is never copied into this repository or a package.

At build time the scripts call `packaging/bundle-hook.sh`. They fail if the DLL
or its expected SHA-256 is missing, or if the hash does not match.

```bash
# Option A — files (gitignored; see packaging/hook-input/README.md)
#   packaging/hook-input/XINPUT9_1_0.dll
#   packaging/hook-input/SHA256          # 64 hex characters
#   packaging/hook-input/VERSION.txt     # optional label

# Option B — environment
export HOOK_DLL=/path/to/XINPUT9_1_0.dll
export HOOK_DLL_SHA256=the_sha256_of_that_file
packaging/appimage/build-appimage.sh
```

The same `HOOK_DLL` / `hook-input` applies to `packaging/aur/makepkg-local.sh`,
`packaging/flatpak/build-flatpak.sh`, and `tools/release/make-release.sh`.

When the Client starts a cab, or before it goes online, it installs or updates
that bundled DLL into each game folder as `XINPUT9_1_0.dll` next to the cab exe.
A different file already there is **renamed** (never deleted). Missing
`xinput-hook.ini` keys are added at their built-in defaults (CRLF, with a
one-line comment); existing values are left alone. Online play and matchmaking
are blocked until every folder with a cab exe has an official hook (a known
hook SHA-256, or the bundled hook this Client shipped). Offline and local play
can continue with a warning.

Do not commit a development hook or a hash until the official hook build to
ship has been chosen.

## Prerequisites (CachyOS)

```bash
# AppImage and AUR (from-source) builds
sudo pacman -S dotnet-sdk-8.0 gcc git curl
# AUR package of the Client itself
sudo pacman -S --needed base-devel
# Flatpak
sudo pacman -S flatpak flatpak-builder
```

`sudo` is only for installing distro packages (and `makepkg -i` / `makepkg -si`).
The AppImage script and `flatpak-builder --user` do not need sudo.

## AppImage (no sudo)

From the repo root, as your normal user:

```bash
packaging/appimage/build-appimage.sh
# output: artifacts/appimage/EXVS2_Client-<version>-x86_64.AppImage
```

Optional: `VERSION=1.2.3 OUT=$HOME/Downloads packaging/appimage/build-appimage.sh`

The script publishes a self-contained single-file Client, lays out an AppDir,
downloads a pinned `appimagetool` 1.9.1 and type2-runtime `20251108` (SHA-256
checked), bundles the official compiled hook (see below), and packs the AppImage.
It will not pack hook source, a game, or a secret file.

Run it:

```bash
chmod +x artifacts/appimage/EXVS2_Client-*.AppImage
./artifacts/appimage/EXVS2_Client-*.AppImage
```

If FUSE is unavailable, the build still uses `--appimage-extract-and-run` for
appimagetool. To run the Client the same way: `./EXVS2_Client-*.AppImage --appimage-extract-and-run`.

zsync / AppImageUpdate information is left off until a public AppImage feed exists
(see the comment in `packaging/appimage/build-appimage.sh`).

### The Client window inside the AppImage (Electron)

[2026-12-12] The AppImage's own window is a small Electron shell (`packaging/linux/electron`, see its README),
started by the Client with the exact web UI address. It replaces the bundled WebKitGTK window, which drew a black or
slow window on NVIDIA + Wayland. Windows keeps WebView2; the AUR package and Flatpak keep the system web view / browser
window as before.

- **What is bundled**: Electron 45.7.0 from the official GitHub release (SHA-256 pinned in `bundle-electron.sh`),
  renamed `exvs2-client-window`, in `usr/lib/exvs2-electron`, plus `main.js` / `package.json` (no npm packages).
  Electron's demo app and the setuid sandbox helper are left out.
- **Lifetime**: the Client stays the main program (tray, single instance, pickers, updates). The window quits when the
  Client closes its standard-input pipe or its process is gone, so it never outlives the Client. A second launch brings the
  window forward (`show` over the pipe). If the window dies right after starting, the Client uses the next window kind.
- **Sandbox**: Chromium's user-namespace sandbox stays on; `--no-sandbox` is passed only when the distro turned
  unprivileged user namespaces off (for example Ubuntu 24.04's AppArmor rule).
- `EXVS2_ELECTRON=off` skips it; `BUNDLE_ELECTRON=0` builds without it.

### WebKitGTK inside the AppImage (optional, off by default)

[2026-12-12] No longer bundled by default (`BUNDLE_WEBKIT=1` adds it back). With it, the AppImage carries WebKitGTK
(about 95 MB more) for a PC without `webkit2gtk-4.1`, used only when the Electron window is off or can't start.

- **What is bundled**: unmodified Debian 12 (bookworm) packages named, with SHA-256, in
  `packaging/appimage/webkit/webkit-bundle.lock` (WebKitGTK 2.50.x from bookworm-security, JavaScriptCore, GTK 3, GLib
  and their libraries, the WebKit helper programs, the GIO modules). Debian 12 is the glibc 2.36 baseline, so the
  bundled libraries run on any distro with glibc 2.36 or newer. **Never bundled**: glibc, libstdc++, GPU drivers, Mesa,
  libGL / libEGL / libgbm / libdrm / Vulkan, X11 and Wayland libraries, fontconfig, FreeType (the PC provides them).
- **Which one is used**: the PC's own WebKitGTK 4.1 if it has one (it matches that PC's graphics stack and gets its own
  security updates), the bundled copy only when it has none. `EXVS2_WEBKIT=bundled` forces the bundled copy (to test it on a
  PC that has its own), `EXVS2_WEBKIT=system` never uses it. If the bundled copy cannot start, the Client falls back to
  a browser window as before (Firefox-family first, then Chromium).
- **How it stays out of the way**: nothing goes on `LD_LIBRARY_PATH`. Every bundled library and helper has an RPATH to
  its own folder (`patchelf`), the Client loads the GTK and WebKit libraries by path before its window code runs, and
  the few variables GLib and WebKit read are set in the Client process only (not passed to Proton, gamescope,
  Steam or the browser it starts). WebKitGTK looks for its helper programs only at a path compiled into the library
  (`/usr/lib/x86_64-linux-gnu/webkit2gtk-4.1`), so after loading it the Client rewrites those two strings in memory to a short link
  (`$XDG_RUNTIME_DIR/.exwk<pid>`, else `/tmp`) that points at the bundle's helper folder; the link is removed on exit
  and stale ones from a killed Client are swept at the next start. The library file is never modified, and the bytes are
  checked before anything is written.
- **Build**: `build-appimage.sh` runs `webkit/bundle-webkit.py` (python3 and network access to snapshot.debian.org on the
  first build; downloads are cached in `~/.cache/exvs2-client-build/webkit-debs`; `patchelf` from `PATH` or installed with
  pip into the cache). It runs only with `BUNDLE_WEBKIT=1`.
  To move to newer Debian security updates run `python3 packaging/appimage/webkit/resolve-webkit-lock.py [SNAPSHOT]`
  and commit the new lock.
- **Licenses**: WebKitGTK, GTK and GLib are LGPL and dynamically linked. Their license texts and the pointer to the
  corresponding Debian sources are in `usr/share/licenses/exvs2-client/webkit/` inside the AppImage.
- **Known limits**: the PC's graphics libraries (libEGL, libGLESv2, libgbm, libX11) must be present (every desktop
  has them); the DMA-BUF renderer is switched off in the bundled mode (`WEBKIT_DISABLE_DMABUF_RENDERER=1`, the player can
  override it) because it talks to the PC's GPU stack through libraries other than the ones this WebKit was built
  with; no GStreamer plug-ins are bundled (the web UI plays no media); no TLS-capable GIO module is needed for the
  local pages (outside links open in the browser).

### Test the AppImage

0. Client window: the log says "Built-in web UI window open (the Client window (Electron))" and
   `pgrep -af exvs2-client-window` shows it. Quit from the tray: no `exvs2-client-window` process is left. A second
   launch brings the window forward. Close the window: the Client stays in the tray (or quits, per Settings).
   Optional, only with `BUNDLE_WEBKIT=1`: on a PC without `webkit2gtk-4.1` the Client log says "This PC has no WebKitGTK, so the Client uses the
   copy that comes with the AppImage" and the window opens. On a PC that has it, run once with `EXVS2_WEBKIT=bundled`
   (the line then says so, and `pgrep -af WebKit` shows `.../.exwk<pid>/WebKitWebProcess`); a normal start must say
   "This PC has WebKitGTK, so the Client uses it". Games started from the Client must not see any bundled library
   (`LD_LIBRARY_PATH` unchanged).
1. Start it, confirm the window and web UI open.
2. Check config landed in `~/.config/exvs2-client` and data in
   `~/.local/share/exvs2-client/data`, not inside the `.AppImage`.
3. On Cabs, Proton / gamescope / gamemode still appear (they are found in `$HOME`
   and `PATH`).
4. Open Updates: it should say this copy is an AppImage and must not install over
   itself.
5. After a previous tarball or `~/.config/EXVS2 Client` install, confirm cards
   and settings were copied (the old folder is still there).

## AUR package (from source)

`packaging/aur/PKGBUILD` installs to `/opt/exvs2-client` with `/usr/bin/exvs2-client`,
a desktop entry, icon, and licenses.

From the repo root, as your normal user (no sudo to *build*):

```bash
packaging/aur/makepkg-local.sh          # builds packaging/aur/exvs2-client-*.pkg.tar.zst
```

Install (this step needs sudo):

```bash
packaging/aur/makepkg-local.sh -si      # or: sudo pacman -U packaging/aur/exvs2-client-*.pkg.tar.zst
```

Regenerate `.SRCINFO` before any later AUR upload (do not push or upload from
this bot; tags/releases also post to Discord):

```bash
cd packaging/aur && makepkg --printsrcinfo > .SRCINFO
```

A binary-package draft that installs a pre-built tarball or AppImage is
`packaging/aur/PKGBUILD-bin`.

### Test the AUR package

```bash
exvs2-client
# or the desktop entry "EXVS2 Client"
```

Same path, Proton, and Updates checks as the AppImage. Updates should tell you
to run `pacman -Syu exvs2-client`. The program must not write under `/opt`.

## Flatpak (user install, no sudo)

The sandbox can reach game folders under `$HOME`, `/mnt` and `/run/media`, and
the network. Starting Proton, gamescope or gamemoderun uses `flatpak-spawn --host`,
which needs `--talk-name=org.freedesktop.Flatpak`. That is a deliberate sandbox
escape: the Flatpak can start host processes. The AppImage and AUR packages do
not need this. If you remove that permission, cab launch from the Flatpak will
not see host Steam / Proton / gamescope.

### Build and install for this user

```bash
packaging/flatpak/build-flatpak.sh --install
flatpak run org.serveromega.Exvs2Client
```

The first run may install `org.freedesktop.Platform//24.08`, the matching SDK,
and `org.freedesktop.Sdk.Extension.dotnet8` for your user (from Flathub).

### Updates: self-hosted signed repo (primary)

Flathub can come later. The intended update path is a signed ostree repo you host,
plus a `.flatpakref`:

```bash
# Create a local repo signed with your GPG key (KEYID is the key fingerprint).
packaging/flatpak/build-flatpak.sh --repo "$HOME/exvs2-flatpak-repo" --gpg KEYID
# The script writes artifacts/flatpak/org.serveromega.Exvs2Client.flatpakref
# For other machines, serve the repo over https and change Url= in the .flatpakref.

flatpak --user install --from artifacts/flatpak/org.serveromega.Exvs2Client.flatpakref
flatpak update org.serveromega.Exvs2Client
```

Without `--gpg`, the repo is unsigned and only suitable for a local test
(`--no-gpg-verify`). Do not ship that.

The Client does not self-update a Flatpak. The Updates page tells you to run
`flatpak update org.serveromega.Exvs2Client`.

### Offline NuGet (optional)

The manifest currently allows network during the `dotnet publish` step. For a
reproducible offline build, generate `packaging/flatpak/nuget-sources.json` with
[flatpak-dotnet-generator](https://github.com/flatpak/flatpak-builder-tools/tree/master/dotnet)
and add it to the module's `sources`, then remove the module `build-args: --share=network`.

### Test the Flatpak

1. `flatpak run org.serveromega.Exvs2Client`
2. Config/data should be under `~/.var/app/org.serveromega.Exvs2Client/` (Flatpak
   remaps XDG).
3. Cabs should still list host Proton (from `~/.local/share/Steam`) and, if
   installed on the host, gamescope / gamemoderun.
4. Launch a cab; it should start via `flatpak-spawn --host`.
5. Updates should tell you to run `flatpak update org.serveromega.Exvs2Client`.
6. A game folder outside `$HOME`, `/mnt` and `/run/media` needs
   `flatpak override --user --filesystem=/path org.serveromega.Exvs2Client`.

## What is not bundled

The build scripts refuse (or never copy) these:

- hook **source** and any development hook that is not the official build-input DLL
- the game executable and game data
- AMD/DirectX fix DLLs
- arcade security key files
- `tag.secret`, `*.pem`, `*.key`, live `cardserver.json` / databases
- a stray `XINPUT9_1_0.dll` next to the Client (the official hook goes in `hook/`)

The official compiled hook is copied in only by `packaging/bundle-hook.sh` after
its SHA-256 is checked. The Client then installs it into each game folder.
