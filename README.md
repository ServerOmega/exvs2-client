# EXVS2 Client

An all-in-one Client for running *EXVS2IB* cabs on your own PC: a local
card server, a web UI for setup and settings, and a built-in stand-in LM.

This project is **not affiliated with** Bandai Namco or Sunrise. It does not include the game, game files or
executables. You need your own legally obtained copy of the game.

Join the [EXVS2 matchmaking Discord](https://discord.gg/YENXAmjkYX) for help, guides and updates.

## Download and play

1. Open the [Releases](https://github.com/ServerOmega/exvs2-client/releases) page.
2. Download `exvs2-client-win-x64.zip` (Windows) or `exvs2-client-linux-x64.tar.gz` (Linux) from the newest release.
3. Unpack it to a new folder you can write to (for example `C:\Games\EXVS2 Client` on Windows). Don't unpack it into the game folder.
4. Run `exvs2-client.exe` (Windows) or `./exvs2-client` (Linux). Setup opens and walks you through adding your game folder.

Updates: the Client checks this page for new releases and only installs ones that are signed by the release key
built into it. You can change this under **Settings > Updates**.

Windows and Linux builds are on the same Releases page. A Linux AppImage is also available as a download-only option; it does not update itself.

## Checking a download

Each release lists `SHA256SUMS` and `SHA256SUMS.sig`. The Client checks both by itself before installing an update.

## Building from source

The source is in two folders: `exvs2-card-server` (Client, card server and web UI) and `exvs2-lm-standin`
(stand-in LM library). You need the .NET 8 SDK.

```
dotnet build exvs2-card-server/Exvs2CardServer.sln
dotnet test  exvs2-card-server/Exvs2CardServer.sln
```

A Release build also needs a game data tables file from outside this repository (`-p:Exvs2GameTables=PATH`, or
`-p:AllowNoGameTables=true` to build without it). See `exvs2-card-server/docs/EVENT-MODE.md`. Release signing is
described in `exvs2-card-server/docs/RELEASES.md`.

## License

GNU General Public License v3.0 or later. See [LICENSE](LICENSE).
