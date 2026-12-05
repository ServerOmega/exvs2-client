# Releases, update channels and auto-update

The EXVS2 Client updates itself from GitHub Releases of `ServerOmega/exvs2-client`.

## Channels

| Channel | Gets | GitHub release type | Version |
|---|---|---|---|
| **Pre-release** (default; only choice in the UI for now) | `-pre.N` builds and later Stable, whichever is newer | pre-release | `0.1.0-pre.2` |
| **Stable** | normal releases only | release | `0.2.0` |
| **Beta** | pre-releases **and** Stable releases, whichever is newer | pre-release | `0.2.0-beta.1` |

Versions are SemVer: `0.1.0-pre.1 < 0.1.0-pre.2 < 0.1.0` and `0.2.0-beta.1 < 0.2.0-beta.2 < 0.2.0 < 0.2.1-beta.1`.
A Pre-release or Beta user on `0.1.0-pre.2` or `0.2.0-beta.3` moves to the matching stable (`0.1.0` / `0.2.0`) when it ships.
Players choose the channel in **Settings → Updates**. For now the dropdown lists only Pre-release; Stable and Beta stay in the Client for later.

## Update modes

* **Ask** (default): check at startup (20 s after) and every 6 h, download and verify in the background, then show
  "Update available" with the release notes. The operator clicks **Install update and restart**.
* **Auto**: as above, then install by itself when nothing is busy (tries every 5 minutes).
* **Off**: never contacts the feed.

Install (and rollback) is refused while a cab is busy: a game process is running, a cab started from the Cabs page
is running, cabs are being started, cabs are connected to the built-in LM, an exe is being patched, a game folder
is being saved, or cards are being imported. Only the operator (this PC, or signed in with the operator password)
can install, roll back or change update settings. The installer only swaps program files in the app folder (and
keeps a previous/ copy there). It never writes the private patches folder, card databases, or settings. Download
staging stays under data/updates/ only.

## What the app checks

1. The feed (`https://api.github.com/repos/ServerOmega/exvs2-client/releases`; configurable, must be https
   except to 127.0.0.1/localhost) lists releases. Drafts and tags that aren't versions are ignored.
2. A release is used only if it has the archive for this system (`exvs2-client-win-x64.zip`,
   `exvs2-client-linux-x64.tar.gz`, `exvs2-client-linux-arm64.tar.gz`) **and** `SHA256SUMS` **and** `SHA256SUMS.sig`.
3. `SHA256SUMS.sig` must be a valid signature of the exact `SHA256SUMS` bytes by a key in
   `UpdateSignature.TrustedKeys` (compiled into the app). Then the archive's SHA-256 must match its line in SHA256SUMS.
   Either failure: nothing is staged and the message says why.
4. Only the program files inside `exvs2-client-<rid>/` are unpacked (`exvs2-client(.exe)`, `exvs2-card-server(.exe)`,
   `exvs2-card-server.runtimeconfig.json`, `cardserver.example.json`, `README-CLIENT.md`). Links, sub-folders and
   `..` paths are skipped. Staging is in `data/updates/<version>/staged`.

## Install, restart, rollback

Install renames the current program files into `previous/` next to the program (renaming a running exe is allowed on
Windows and Linux), moves the new ones in and restarts: the old process stops its servers, frees the data-folder
lock, starts the new exe with the same arguments plus `--wait-pid <old pid>`, and exits. If any file can't be moved,
every file is put back and nothing changes. `cardserver.json`, `data/` (settings, cards, databases, logs) are never
moved or written.

**Roll back** (Settings → Updates or the Updates window) swaps `previous/` back and restarts. The rolled-back version
is remembered in `data/updates/skip.txt`, so Auto mode won't reinstall it; the next newer release is offered as usual.

Self-update only runs for the published single-file programs. A developer build (`dotnet run`, a folder with
`exvs2-client.dll`) shows "This copy can't update itself".

## Signing key

Signatures are **ECDSA P-256 with SHA-256** (IEEE P1363 r‖s), file format `exvs2-sig-v1 <base64>`. .NET 8 has
P-256 built in and no Ed25519, so this avoids an extra crypto package. (minisign/Ed25519 would be equally fine; it
would only need a library.)

### Create the real key (once, on your own PC, offline if you can)

```sh
exvs2-card-server release keygen --out ~/exvs2-release-key.pem
# prints: public key: MFkw...   (the private key file is created with owner-only permissions)
```

* [2026-12-04] Put the printed public key into `config/release/release-public-keys.txt` (one line, no quotes) and the
  update feed into `config/release/update-feed.txt`; the build reads both (step by step: docs/RELEASE-KEY-WALKTHROUGH.md).
  `make-release.sh` refuses to build while there is no key, or no feed unless `--no-update-feed`. Commit those files.
* Make the key on **your own PC**, not on a build box or any shared machine: only the public half goes into the repo.
* [2026-11-24 security audit M4] The TEST key (`UpdateSignature.TestKey`, made on the build box on 2026-11-18) is
  trusted only by dev builds: Debug builds, or any build with `-p:UpdateTestKey=true` (what
  `make-release.sh --allow-test-key` passes for a local test feed). A Release build without a release key shows
  "This build has no release signing key" on the Updates page and never contacts the feed.
* Store the private key file **outside the repository**: a password manager attachment (1Password/Bitwarden) plus
  an offline copy (USB stick in a drawer). Never commit it, never paste it in chat/Discord, never upload it to Drive,
  and don't add it as a GitHub secret unless you later move signing into CI on purpose.
* If the key is lost you can't sign updates that existing installs will accept; players would need to download a
  new build by hand. That's why there are two copies.

### Rotation

`TrustedKeys` can hold several keys. To rotate: create key 2, ship a release (signed with key 1) that trusts **both**
keys, wait until players have it, then sign with key 2 and later drop key 1. If a key leaks, ship a release signed
with it that trusts only the new key, and announce a manual download for anyone who skips it.

## Making a release

```sh
tools/release/make-release.sh 0.2.0-beta.1 --key ~/exvs2-release-key.pem     # Beta (pre-release)
tools/release/make-release.sh 0.2.0        --key ~/exvs2-release-key.pem     # Stable
```

It publishes win-x64, linux-x64 and linux-arm64 (self-contained, single file, `-p:Version=`), packs the archives,
writes `SHA256SUMS`, signs it and verifies the signature against the built-in key. It **does not** touch GitHub; it
prints the `git tag` / `gh release create [--prerelease]` commands to run yourself. Upload all five files. Put the
changelog in the release notes: that text is what players see under "What's new".

Flow we suggest: fixes go out as `x.y.z-beta.N` pre-releases; after a few days without problems, publish the same
code as `x.y.z` (Stable).

## Discord webhooks and pre-releases

The repo's GitHub → Discord webhook posts every release, including Beta pre-releases. Options:

1. **Recommended:** turn off "Releases" in the raw repo webhook and post from a small GitHub Action on
   `release: published` that checks `github.event.release.prerelease` and sends Stable releases to the
   announcements channel and pre-releases to a `#beta-updates` channel (two webhook URLs stored as repo secrets).
2. Simpler: keep the existing webhook and add a second webhook for a beta channel, accepting that both channels see
   both kinds; or mark Beta posts clearly by always titling pre-releases "Beta x.y.z-beta.N".
3. Or keep Beta builds in a separate repo (e.g. `exvs2-client-beta`) and point the Beta feed URL at it. More moving
   parts; only worth it if pre-releases must never show on the main repo.

## Local end-to-end test (what was run 2026-11-18)

1. `make-release.sh 0.1.0 --allow-test-key` and `0.1.1` with the test key (kept outside the repo).
2. Unpacked 0.1.0 linux-x64 into a temp folder; served a fake `releases.json` (0.1.1 Stable + a 0.1.2-beta.1 whose
   archive was tampered) with `python3 -m http.server` on 127.0.0.1; feed URL pointed at it.
3. Headless 0.1.0 found 0.1.1 (Stable ignored the beta), downloaded and verified it; operator install restarted into
   0.1.1 with `previous/` = 0.1.0; settings, `cardserver.json` and `data/` unchanged. Rollback restarted into 0.1.0
   and 0.1.1 was then not offered again. Beta channel picked 0.1.2-beta.1 and rejected it ("doesn't match its
   checksum"). Auto mode on Stable installed 0.1.1 by itself within seconds.

## Signed manifest (2026-11-19, client side only)

All four programs (Client, relay, seat hub, matchmaker) check one file, `manifest.json`, and its detached
signature `manifest.json.sig` next to it. Code: `src/Exvs2.CardServer.Local/Update/ReleaseManifest.cs`
(`ReleaseManifest`, `ManifestChecker`); the Client's `Updater` uses it when the feed URL ends in `.json`.

```json
{ "schema": 1, "published": "2026-12-01T00:00:00Z",
  "components": {
    "client":     [ { "version": "0.2.0", "prerelease": false, "notes": "…", "minPeer": "0.2.0",
                      "assets": [ { "rid": "win-x64", "name": "exvs2-client-win-x64.zip", "url": "https://…", "sha256": "<64 hex>", "size": 123 } ] } ],
    "relay":      [ … ], "hub": [ … ], "matchmaker": [ … ] } }
```

- `manifest.json.sig` is one line: `exvs2-sig-v1 ` + base64 ECDSA P-256 (IEEE P1363) over the exact manifest bytes,
  the same format as `SHA256SUMS.sig`. Only keys compiled into `UpdateSignature.TrustedKeys` are accepted.
- The signing key is never in the repo or on the VPS. Keep it offline; sign on the release owner's machine.
- Each asset's SHA-256 comes from the signed manifest, so no separate SHA256SUMS is needed for manifest releases.
- `minPeer` lets a program see that its peer (e.g. matchmaker vs Client) needs a newer version.
- Until the channel exists, `ReleaseManifest.ChannelLive` is `false`: the built-in feed is never contacted and every
  program reports **"No releases yet."** A feed set by hand (a mirror, tests) still works.
- Going live needs: the real public key and the feed address in `config/release/` (then `ChannelLive` is true by
  itself), and the relay / hub / matchmaker services calling `ManifestChecker` on a timer (they report;
  installing on the VPS stays a deliberate deploy).

## Release-key plan and release checks (2026-11-27, plan §9.5-9.6)

* **TEST key retired.** The TEST private key that lived on the build box was deleted on 2026-11-27. Debug and
  `-p:UpdateTestKey=true` builds still trust the TEST *public* key so old local test feeds verify, but nothing can sign
  for it any more. A new local test feed needs a fresh throwaway key (`release keygen`) passed to `UpdateTestKey` builds.
* **Before the first public update:** the owner makes the real key on their own PC (`release keygen`), keeps two offline
  copies (password manager attachment + offline USB), and only the public half goes into `config/release/release-public-keys.txt`.
  `make-release.sh` refuses while that file has no key (unless `--allow-test-key`).
* **A second key, ready for rotation.** Make key 2 at the same time, store it the same way, and trust both from the first
  release on. If key 1 leaks or is lost, sign with key 2 and ship a release that drops key 1 (see "Rotating" above).
* **Every release** now runs `tools/security/nuget-audit.sh` first (refuses on any known vulnerable NuGet package,
  direct or transitive; `--skip-vuln-scan` only for local test builds) and writes `FILES.sha256` inside each package
  (every file's SHA-256), so an unpacked install can be checked (`sha256sum -c FILES.sha256`; `install-user.sh` does it on Linux).
* **Optional Windows code signing.** With `EXVS2_CODESIGN_PFX` and `EXVS2_CODESIGN_PASS_FILE` set (both outside the
  repository) and `osslsigncode` installed, the `.exe` files are Authenticode-signed before packing. Without them the
  release is unsigned as before; update integrity never depends on it (SHA256SUMS.sig is what the Client checks).
* **Linux packages** carry `install-user.sh` (installs for the current user under `~/.local/share/exvs2-client`, 0700,
  never as root) and `exvs2-client.service` (a systemd *user* unit with `UMask=0077` and `NoNewPrivileges`).

## Hook component, allowed-hooks list, notification and safeguards (2026-12-02)
The manifest may also carry a `hook` component (hook-only update: zip with `XINPUT9_1_0.dll`, `VERSION.txt`, `xinput-hook.ini`, optional `HOOK.json`;
`dllSha256`, `proto`, `minProto`, `maxProto`, `minClient`) and an `allowedHooks` section (signed list of hook versions + SHA-256 + protocol window, with a
`serial` that only goes up and a `revoked` flag). A manifest with only a `hook` component is "up to date" for the Client. The Client now also stores each
staged file's SHA-256 and re-checks it just before install, shows an update banner, and refuses to replace anything while another Client, a cab or the LM
runs (with a "wait until closed" option). Details: `UPDATE-FLOW.md`.
