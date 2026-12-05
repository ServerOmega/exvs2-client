# Official hook DLL (build input)

Packages and releases include the **compiled** hook (`hook/XINPUT9_1_0.dll` next
to the Client). The hook **source** stays private and must never be copied into
this repository.

This folder is the staging place for the official compiled DLL at build time.
Nothing in here except this README is committed.

## What to put here

1. `XINPUT9_1_0.dll` — the official compiled hook to ship.
2. `SHA256` — one line, the 64-character hex SHA-256 of that exact file.
3. Optional: `VERSION.txt` — a short label written into the package as
   `hook/VERSION.txt`.

Or set environment variables instead of files:

```bash
export HOOK_DLL=/path/to/XINPUT9_1_0.dll
export HOOK_DLL_SHA256=the_sha256_of_that_file
export HOOK_VERSION=optional-label   # optional
packaging/appimage/build-appimage.sh
# or packaging/aur/makepkg-local.sh
# or packaging/flatpak/build-flatpak.sh
# or tools/release/make-release.sh …
```

The packaging scripts call `packaging/bundle-hook.sh`, which copies the DLL into
the package, checks the SHA-256, and **fails** if the file or the expected hash
is missing or does not match.

Do not commit a development hook or a hash until the official hook build to ship
has been chosen.
