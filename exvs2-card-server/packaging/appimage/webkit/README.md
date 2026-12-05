# WebKitGTK for the AppImage

- `webkit-bundle.lock`: the Debian 12 (bookworm) packages that are bundled, with version, size, SHA-256 and a
  snapshot.debian.org URL each. Generated; do not edit by hand.
- `resolve-webkit-lock.py`: maintainer tool that regenerates the lock (newest bookworm / bookworm-updates /
  bookworm-security versions at a snapshot timestamp, Depends closure, minus what the PC provides).
- `bundle-webkit.py`: used by `../build-appimage.sh`. Downloads and verifies the packages, copies what the window
  needs into `AppDir/usr/lib/exvs2-webkit`, sets RPATHs with patchelf, refuses to continue if a bundled file needs a
  library that is neither bundled nor on the "PC provides it" list, writes `bundle.json` and the license texts.

See "WebKitGTK inside the AppImage" in `../../README.md`, and `LinuxBundledWebKit` in the Client for the run-time side.
