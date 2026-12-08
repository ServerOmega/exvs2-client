# exvs2-card-server

A **clean-room** card server for *Mobile Suit Gundam: Extreme Vs. 2 Infinite Boost* (EXVS2 IB).

The goal is a server we can license and ship as **ready-to-run native builds for Windows and Linux**, so operators do not have to compile anything. The [Windows launcher](https://github.com/ServerOmega/exvs2-launcher) and the [Linux launcher](https://github.com/ServerOmega/exvs2-launcher-linux) will download a release, check its SHA-256, and start it.

This server is **headless**. It speaks the game-facing card protocol and a local admin API. Operators manage it from the launchers, or from a command-line tool on a machine with no desktop. It does not ship a web interface. Public community stats stay on the existing global leaderboards (a public page or Discord), not on this process.

This project is **not affiliated with**, endorsed by, or derived from Bandai Namco, Sunrise, or the unlicensed upstream card server that some people build today. It does not include game files, assets, executables, or any code from that upstream project. You must already have a legally obtained copy of the game.

Licensed under the **GNU General Public License v3.0** — see [LICENSE](LICENSE).

## Status

**Early server code, not yet tested on a real cab.** Branch `feature/m1-core` has the game-facing server (boot, card
register/load/save, results, custom rooms), SQLite storage, the admin API + CLI and the owner API. It is a drop-in
replacement for the previous card server: it listens on the same game port (28080) and `import-legacy` brings the old
cards over ([docs/LEGACY-IMPORT.md](docs/LEGACY-IMPORT.md)). Coverage per game
request is in [docs/spec/GAME-PROTOCOL.md](docs/spec/GAME-PROTOCOL.md).
The earlier admin/owner API prototype (in-memory) is still in `src/Exvs2.CardServer.AdminProto`.

```bash
dotnet test                                                     # all tests
dotnet run --project src/Exvs2.CardServer -- init               # writes cardserver.json
dotnet run --project src/Exvs2.CardServer -- serve              # game 28080 (same as the old server), admin 127.0.0.1:28105, owner 127.0.0.1:28106
dotnet run --project src/Exvs2.CardServer -- import-legacy COPY.db --server-id N   # one-time card import; dry run unless --apply
dotnet run --project src/Exvs2.CardServer -- admin status       # CLI, uses data/admin.token
dotnet publish src/Exvs2.CardServer -c Release -r win-x64 --self-contained    # or linux-x64
```

| Document | What it covers |
|---|---|
| [docs/PLAN.md](docs/PLAN.md) | Why this exists, how the work is staged, and open questions |
| [docs/CLEAN-ROOM.md](docs/CLEAN-ROOM.md) | Clean-room process, contribution rules, and DCO sign-off |
| [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) | Proposed stack, packaging, config, admin API, CLI, and services |
| [docs/ROADMAP.md](docs/ROADMAP.md) | Milestones M0–M7, parity tests, risks, and launcher downloads |
| [docs/MIGRATION.md](docs/MIGRATION.md) | Moving player data from an existing card server without losing stats |
| [docs/LEGACY-IMPORT.md](docs/LEGACY-IMPORT.md) | The `import-legacy` command: field-level mapping from the previous server's database, safety rules, dry run |
| [docs/OLD-DB-IMPORT.md](docs/OLD-DB-IMPORT.md) | Import from the old card server in the web UI (first-run setup and Settings): preview, backup, undo, conflicts |
| [docs/ADMIN-FEATURES.md](docs/ADMIN-FEATURES.md) | What the existing browser pages let people do with card settings, teams and friends (behavior inventory) |
| [docs/ADMIN-API.md](docs/ADMIN-API.md) | Admin and owner API design: card-owner proof, threat model, preview-then-apply, validation, audit log. The prototype implements it. |
| [docs/spec/CUSTOM-MATCH-ROOMS.md](docs/spec/CUSTOM-MATCH-ROOMS.md) | Draft behaviour spec for Custom Match rooms (LM LoadRoom / RegisterRoom, the cab's room tag, shared rooms across card servers) |
| [docs/FINDINGS-2026-11-17.md](docs/FINDINGS-2026-11-17.md) | 17 Nov 2026 findings: cross-server rooms working on real cabinets, Dual Select vs One rules, networking errors (21-01 / 21-11 / 21-32), the LM's 16-seat limit, LM resource use, the stand-in LM direction, problems and fixes |
| [docs/STATUS.md](docs/STATUS.md) | What is built, the gap list, what is left per milestone, and the first real-cab test |
| [docs/spec/GAME-PROTOCOL.md](docs/spec/GAME-PROTOCOL.md) | Game transport, request order, coverage table, unknowns to capture |
| [docs/spec/IDENTITY.md](docs/spec/IDENTITY.md) | Card key, pilot ids, idempotent results, export/import |
| [docs/CONFIG.md](docs/CONFIG.md) | cardserver.json, data directory, server.json import, running side by side |
| [docs/MATCHMAKING-SERVERS.md](docs/MATCHMAKING-SERVERS.md) | Switching any matchmaking server (including third-party ones) without touching card data or resetting the operator's leaderboard |
| [docs/RESEARCH-TELEMETRY.md](docs/RESEARCH-TELEMETRY.md) | Optional compact delay-netcode research: default-on opt-out controls, privacy, compatibility, metric provenance and bounded uploads |

People should keep using their current card server until this one can replace it. Each milestone has to pass against real cabinets before the next one starts in earnest. A 1.0 release cannot ship until migrated player stats have been verified against the previous server.

## Why this exists

Releases of the current matchmaking project cannot ship a compiled card server, because the upstream server it patches has **no license**. Operators have to build that server themselves.

A server written from scratch, under a license we control, can publish prebuilt Windows and Linux binaries. The rule is clean room: we may study how the *game* talks on the network, and we may use public documentation, but we must not copy code, file layouts, class names, comments, or data from the unlicensed upstream project. The process is in [docs/CLEAN-ROOM.md](docs/CLEAN-ROOM.md).

## Community

Join the [EXVS2 matchmaking Discord](https://discord.gg/YENXAmjkYX) for guides, troubleshooting, and updates.

## Related projects

- Matchmaking server: [ServerOmega/exvs2-matchmaking](https://github.com/ServerOmega/exvs2-matchmaking)
- Windows launcher: [ServerOmega/exvs2-launcher](https://github.com/ServerOmega/exvs2-launcher)
- Linux launcher: [ServerOmega/exvs2-launcher-linux](https://github.com/ServerOmega/exvs2-launcher-linux)

This card server is meant to work with the existing matchmaker (including the configured matchmaking URL and shared tag secret). It does not replace that matchmaker. It can point a cabinet at any matchmaking server, including ones other people run. Changing which matchmaker a cabinet uses must not alter player stats or expose card data beyond the match protocol; see [docs/MATCHMAKING-SERVERS.md](docs/MATCHMAKING-SERVERS.md).

## License

Copyright (C) 2026 ServerOmega.

The original work in this repository is licensed under the GNU General Public License v3.0. See [LICENSE](LICENSE).

**Not covered by this license, and not included in this repository:**

- The unlicensed upstream card server and any of its code, names, comments, or data. All rights remain with its author. Nothing from it is relicensed here.
- The game, its data, images, executables, and trademarks (Bandai Namco / Sunrise). You must supply your own legally obtained game installation.

## Third-party notices

The Client web UI bundles **M PLUS 1p** (designed by Coji Morishita / the M+ FONTS PROJECT) as its main typeface for Latin and Japanese. It is licensed under the SIL Open Font License 1.1. The font files were taken from the official [Google Fonts `ofl/mplus1p`](https://github.com/google/fonts/tree/main/ofl/mplus1p) package (same family as [github.com/coz-m/MPLUS_FONTS](https://github.com/coz-m/MPLUS_FONTS)), converted to woff2 without subsetting so kana and common kanji stay intact, and are served from this program at `/fonts/…`. The UI does not load fonts from Google or any other CDN at runtime. The license text is at [`src/Exvs2.CardServer/Web/wwwroot/fonts/OFL.txt`](src/Exvs2.CardServer/Web/wwwroot/fonts/OFL.txt).

**Suit names.** The Client ships a small list of suit names (id and English name only, about 7 KB) at [`src/Exvs2.CardServer/Web/wwwroot/suit-names.json`](src/Exvs2.CardServer/Web/wwwroot/suit-names.json), so every suit has a name even without the game's image folder. It was taken from the `MobileSuits.json` catalog of the community EXVS2 server project. It is the last fallback: the image folder's own catalog, your labels, and names learned from your matchmakers and other players all win over it. Suit pictures still need the image folder.

**Looks.** The web UI has six looks, picked from the theme menu in the top bar (per browser) or under Settings > Language & look (the Client's default): **Default** (id `vsm`, navy and teal; the only one that follows Light / Dark / System), **Federation** (light), **Zaku**, **Cockpit HUD**, **Frame Glow** and **Zeon** (dark). Saved picks keep the same look ids (`vsm`, `zeon`, `neo`). They share one layout: a tall header and a wide sidebar with big icons and a short line under each page name, which becomes a row of icon tiles on phones. All decoration is drawn with our own CSS and SVG, with no game art or official emblems. The Default look's top-left logo is the Client's own icon. Animations stop when the device asks for reduced motion. The looks' display fonts are Rajdhani, Saira Semi Condensed, Oxanium, JetBrains Mono, Exo 2 and Cinzel, all under the SIL Open Font License 1.1 and served from `/fonts/…`. All are Latin subsets except Saira (Reserved Font Name), which ships unmodified as WOFF2. Copyrights and license: [`fonts/OFL-skins.txt`](src/Exvs2.CardServer/Web/wwwroot/fonts/OFL-skins.txt).

The three bundled weights (Regular 400, Medium 500, and Bold 700) are about 2.1 MiB of woff2 in total (roughly 684 KiB, 686 KiB, and 728 KiB). They are embedded in the Client assembly, so a single-file build includes them; `PublishSingleFile` compression means the published binary grows by less than that raw size.
