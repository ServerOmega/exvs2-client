# EXVS2 Client

An all-in-one Client for running *EXVS2IB* cabs on your own PC: a local
card server, a web UI for setup and settings, and a built-in stand-in LM.

This project is **not affiliated with** Bandai Namco or Sunrise. It does not include the game, game files or
executables. You need your own legally obtained copy of the game.

Join the [EXVS2 matchmaking Discord](https://discord.gg/YENXAmjkYX) for help, guides and updates.

## Features

### Running the game
- **Guided setup**: add your game folder and you're ready to go. No manual IP entry.
- **Local card server**: your cards, saves and progress stay on your PC.
- **Built-in stand-in LM**: works with a single cab on your normal network setup.
- **Multiple cabs on one PC**: linked cab folders, one LM per cab, and automatic window arranging.
- **Game patches**: turn optional patches on or off from the UI.

### Online play
- **Improved netcode** (included hook, required for online play):
  - **Smart Delay** picks input delay automatically from ping and jitter, so you never have to set it.
  - Both players start each match on the same agreed delay.
  - Ping profiles tune settings for different connection qualities.
  - Catch-up for whoever falls behind, without visual glitches.
  - Even frame pacing keeps both cabs in step with smooth frame times.
- **Any matchmaking server**: connect to any server you add, with region support.
- **Cross-server matchmaking**: matchmakers that link up share their queues, so if no match turns up on your own server after a few seconds, you can match with players on linked servers.
  - Custom rooms can be joined from linked servers too.
  - In-store matches still work when cabs in the same shop use different servers.
  - Player profiles can be shared across linked servers. Friends require the same social registry or an operator-configured shared friends service; tag teams remain regional.
- **Rooms and lobbies**: browse rooms and see who's online.
- **Friends, player profiles and player lookup.**
- **In-game ping overlay**: new setups use the minimized two-line Simple profile
  (ping, then delay and stalls) with a fully transparent background (`PingOverlayOpacity=0`).
  Text keeps its shadow; existing saved overlay settings are preserved.

### Your card and progress
- **Card editor** with a familiar Customize and Player settings layout.
- **Arcade-style class progression.**
- **Stats, battle history and leaderboards**, with match labels and filters.
- **Replays.**
- **Import** from older servers and databases without losing stats or creating duplicate leaderboard entries.

### Extras
- **Event mode** for tournaments and local events.
- **Input binds** you can remap from the UI.
- **Signed automatic updates**: installs only releases signed with the Client's built-in release key.
- **Logs page** for troubleshooting.
- **Themes and translations.**

### For server operators
- **Admin API**, with card edits always limited to each card's owner.

### Platforms
- **Windows**: zip release.
- **Linux**: tarball and AppImage, plus AUR and Flatpak packaging.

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
