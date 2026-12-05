# Release signing key: step by step (Windows PC)

Auto-update only installs builds signed with your release key. You make the key yourself, on your own Windows PC.
Nobody else (no build box, no bot, no CI) ever sees the private half. Only the **public** half goes into the repository.

You make two keys at once: key 1 signs releases, key 2 is a spare for rotation. Both public keys go into the Client
from the first release, so if key 1 is ever lost or leaked you can switch to key 2 without players downloading by hand.

Everything below is PowerShell. A normal (not administrator) window is fine.

## 1. A private folder outside every repository

```powershell
$dir = "$env:USERPROFILE\exvs2-release-keys"
New-Item -ItemType Directory -Force $dir | Out-Null
# only your Windows account may open it (removes inherited access for other users)
icacls $dir /inheritance:r /grant:r "${env:USERNAME}:(OI)(CI)F"
```

Keep this folder out of OneDrive, Dropbox, Google Drive, Desktop and Documents (those are often synced), and never
inside a git checkout.

## 2. Make key 1 and key 2

Git for Windows comes with OpenSSL:

```powershell
$ossl = "C:\Program Files\Git\usr\bin\openssl.exe"
& $ossl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "$dir\exvs2-release-key-1.pem"
& $ossl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "$dir\exvs2-release-key-2.pem"
icacls "$dir\exvs2-release-key-1.pem" /inheritance:r /grant:r "${env:USERNAME}:(R,W)"
icacls "$dir\exvs2-release-key-2.pem" /inheritance:r /grant:r "${env:USERNAME}:(R,W)"
```

(Same result from a source checkout: `dotnet run --project src\Exvs2.CardServer -c Release -- release keygen --out "$dir\exvs2-release-key-1.pem"`.
It prints the public key directly.)

## 3. Print the two public keys

```powershell
foreach ($n in 1, 2) {
  & $ossl pkey -in "$dir\exvs2-release-key-$n.pem" -pubout -outform DER -out "$dir\exvs2-release-key-$n.pub.der"
  $pub = [Convert]::ToBase64String([IO.File]::ReadAllBytes("$dir\exvs2-release-key-$n.pub.der"))
  Set-Content -Encoding ascii "$dir\exvs2-release-key-$n.pub.txt" $pub
  "key ${n}: $pub"
}
```

Each public key is one line of about 124 characters that starts with `MFkw`. The `.pub.txt` and `.pub.der` files are
public; the `.pem` files are the secret ones.

## 4. Put the public keys into the Client

Open `config/release/release-public-keys.txt` in the repository and add the two `MFkw...` lines (key 1 first), then
commit that file. Nothing else in the code changes: the build reads this file and builds the keys into the Client.
`make-release.sh` refuses to build while the file has no key, and refuses if it ever contains a private key.

## 5. Point the Client at the update feed

Auto-update also needs to know where releases are published. Put one https address in
`config/release/update-feed.txt` and commit it. For GitHub releases that is

```
https://api.github.com/repos/OWNER/REPO/releases
```

with the public repository the release zips are uploaded to. A Client built without a feed never looks for updates.

## 6. Back up the private keys (do this before the first release)

Make two copies of **both** `.pem` files, in two different places:

1. A password manager attachment (Bitwarden, 1Password, KeePass database).
2. An offline USB stick kept in a drawer.

Check a copy works: run step 3 on the copy and compare the `MFkw...` line with the one in the repository.

Never: commit a `.pem`, paste it into chat or Discord, upload it to a cloud drive or Drive, email it, or copy it to a
VPS or build box. If key 1 is lost, players can still be moved to key 2; if both are lost, every player has to
download the next build by hand.

## 7. Signing a release (later, when you decide to build)

The release script signs with key 1 and checks the signature against the keys built into the Client:

```sh
tools/release/make-release.sh 0.1.0-pre.1 --key "$HOME/exvs2-release-keys/exvs2-release-key-1.pem"
```

It refuses a key that sits inside the repository. It never uploads anything; it prints the `gh release create`
command for you to run yourself. The key stays on this PC; if the packages are built elsewhere, copy only
`SHA256SUMS` here and sign it with
`dotnet run --project src\Exvs2.CardServer -c Release -- release sign --key "$dir\exvs2-release-key-1.pem" SHA256SUMS`.

## Rotation

To retire key 1: sign a release with key 1 (or key 2) whose `release-public-keys.txt` lists key 2 and a new key 3,
wait until players have it, then sign with key 2. If a key leaks, ship a release that drops it as soon as possible.
