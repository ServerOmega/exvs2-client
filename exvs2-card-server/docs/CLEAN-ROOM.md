# Clean-room process

This project must be a clean-room reimplementation. The upstream card server that some operators build today has **no license**. We can study how the *game* behaves on the network. We cannot copy that upstream project.

If a contribution cannot show a clean provenance, it does not go in.

## The rule, in one paragraph

Specs are written in our own words from (1) traffic captured between the official game and a card server on cabinets the operator owns, and (2) public documentation. Implementers write new code from those specs and from this repository's documents. Implementers must not open the unlicensed upstream source, patches that include its context lines, decompiled or disassembled copies of it, or private trees derived from it. No code, file layout, class name, comment, or data from that upstream project may be copied into this repository.

## Roles

### Spec writers

Spec writers observe the game and write the behavior spec.

They may:

- Capture traffic from the operator's own cabinets while the official game talks to a card server the operator already runs.
- Watch the cabinet and any operator- or player-facing screens of the running system as a *user* (boot to attract mode, card login, save, menus, online settings, account or stats screens). Observation of a current browser UI is allowed only as a user, to learn what tasks exist. The replacement for those tasks in this project is the local admin API, the CLI, the launchers, and (since 2026-11-18) this project's own freshly written web UI, built only from [spec/WEBUI.md](spec/WEBUI.md). No upstream UI source, markup, styles, route tables or text may be copied.
- Read public documentation, including the licensed documents in [exvs2-matchmaking](https://github.com/ServerOmega/exvs2-matchmaking), [exvs2-launcher](https://github.com/ServerOmega/exvs2-launcher), and [exvs2-launcher-linux](https://github.com/ServerOmega/exvs2-launcher-linux).
- Write functional descriptions: message categories, when the cabinet sends them, what the cabinet needs in order to proceed, and what should be stored.

They must not:

- Paste source, comments, identifiers, file trees, or database typings from the unlicensed upstream project into a spec.
- Treat an upstream handler name, route table, or class model as the spec.
- Commit raw captures, card identifiers, secrets, or private host addresses.

A person who has recently read the upstream source should not be the sole implementer of the same area. If the same person must do both jobs in a small project, they should write the spec first, set it down, and implement only from the written spec, with a provenance note that says so. Prefer a second person to review the implementation against the spec only.

### Implementers

Implementers turn a written spec into code in this repository.

They may:

- Read this repository, its issues and pull requests, and the licensed public docs of the matchmaking and launcher projects.
- Ask spec writers for a clarification, which is then written back into the spec.
- Write tests from the spec, including fixtures built from *redacted* capture descriptions (expected request and response shapes with secrets removed).

They must not:

- Open the unlicensed upstream source tree, or any working copy of it.
- Open patches, pull requests, or diffs whose context is that upstream source.
- Open decompiled, disassembled, or reuploaded copies of that server.
- Port files, types, comments, or "just the idea of the layout" from memory of that codebase.
- Add game executables, assets, extracted keys, byte offsets, or hashes of official binaries.

If an implementer has already seen the upstream source, they must say so in the pull request and should avoid areas where that memory would do the design work. Reviewers may ask for a rewrite from the spec.

## Where the spec comes from

The behavior spec is a description of **what the game needs**, not a description of how any existing server is written.

Each section should be written as a *behavior spec to be verified by packet capture against the real game*. Early drafts may list message categories at a functional level, for example:

- Boot and network checks the cabinet runs before attract mode.
- Card registration, login, and save or load of player data.
- Online settings and event data the cabinet reads after it is up.
- Handoff to matchmaking (the configured matchmaking URL and the shared tag secret, compatible with the existing matchmaker).
- Submission of results or leaderboard data, if the cabinet sends them to the card server.
- Operator management tasks (status, card management with identifiers masked, backups, settings, logs, leaderboard and match history views) that the launchers and the CLI will perform through a local admin API. Since 2026-11-18 this server ships its own web UI, written fresh from [spec/WEBUI.md](spec/WEBUI.md). Public community stats stay on the existing global leaderboards, not on this process.

Exact routes, field layouts, content types, and error handling are filled in from captures. If a public document and a capture disagree, the capture of the game wins, and the spec is updated.

The first drafts of those categories may live in this repo as ordinary documents once they contain no secrets. Raw captures never do.

## Provenance notes

Every spec section, and every implementation pull request, needs a short provenance note.

For a spec section, record:

- The date it was written or last checked.
- What was observed (for example: "cabinet boot to attract mode, local card server, HTTP traffic, 2026-11-16").
- Which public documents, if any, were used, with links.
- Who wrote it, and whether they have ever read the unlicensed upstream source.
- That identifiers and secrets were redacted.

For an implementation pull request, record:

- Which spec sections it implements.
- A statement that the author did not consult unlicensed upstream source while writing it.
- Any prior exposure to that source, if it exists.
- The Developer Certificate of Origin sign-off described below.

Reviewers should reject a change that looks copied from upstream, that introduces upstream names without a capture-based reason, or that lacks a provenance note.

## Contribution rules

1. Read this file before you open a pull request.
2. Do not add game files, assets, executables, teardowns of official binaries, byte offsets, or hashes of those binaries.
3. Do not add card identifiers, access codes, boot tokens, webhook URLs, admin API tokens, private server addresses, or raw packet captures.
4. Do not add source, patches, or verbatim layouts from the unlicensed upstream card server.
5. Keep secrets out of logs, sample config, and tests. Use placeholders.
6. Prefer small pull requests that map clearly to a spec section.
7. Sign off every commit with the Developer Certificate of Origin.

Sample config in the repo may use loopback addresses and placeholder names only. Never publish the addresses of private matchmaking hosts.

## Developer Certificate of Origin

This project uses the [Developer Certificate of Origin](https://developercertificate.org/), version 1.1. By adding a `Signed-off-by` line to a commit, you certify:

```
Developer Certificate of Origin
Version 1.1

Copyright (C) 2004, 2006 The Linux Foundation and its contributors.

Everyone is permitted to copy and distribute verbatim copies of this
license document, but changing it is not allowed.

Developer's Certificate of Origin 1.1

By making a contribution to this project, I certify that:

(a) The contribution was created in whole or in part by me and I
    have the right to submit it under the open source license
    indicated in the file; or

(b) The contribution is based upon previous work that, to the best
    of my knowledge, is covered under an appropriate open source
    license and I have the right under that license to submit that
    work with modifications, whether created in whole or in part
    by me, under the same open source license (unless I am
    permitted to submit under a different license), as indicated
    in the file; or

(c) The contribution was provided directly to me by some other
    person who certified (a), (b) or (c) and I have not modified
    it.

(d) I understand and agree that this project and the contribution
    are public and that a record of the contribution (including all
    personal information I submit with it, including my sign-off) is
    maintained indefinitely and may be redistributed consistent with
    this project or the open source license(s) involved.
```

Add a line at the end of each commit message:

```
Signed-off-by: Your Name <your@email.example>
```

Use the name and email you intend to be known by. `git commit -s` adds the line for you.

If a tool helps write the change, also keep the project trailer when it applies:

```
Co-authored-by: Grok Bot <grok-bot@users.noreply.github.com>
```

A `Signed-off-by` on a commit that contains unlicensed upstream material does not make that material acceptable. The clean-room rules still apply.

## What stays out of git, always

| Material | Why |
|---|---|
| Unlicensed upstream source, patches with its context, decompiled binaries | No license to copy or redistribute |
| Game executables, assets, extracted keys, byte offsets, official hashes | Not ours to publish; not needed in a protocol spec |
| Raw packet captures | Can contain card identifiers and private addresses |
| Chip IDs, access codes, boot tokens, tag secrets, admin API tokens, webhook URLs | Secrets and personal player data |
| Private server host addresses | Do not publish operator infrastructure |

Local capture files and private spec notes should live outside this clone, or in ignored paths such as `captures/` and `spec-private/`. Those paths are listed in `.gitignore` on purpose.

## Reporting a problem

If you think a commit already in the repository copied unlicensed material, or leaked a secret, open a private report to the maintainers if you can, or an issue that does **not** repeat the leaked material. We will remove or rewrite the offending content and rotate any exposed secret.

### Web UI and all-in-one (2026-11-18)

- **Spec first.** [spec/WEBUI.md](spec/WEBUI.md) was written in our own words from: our behavior notes
  (`WEBUI-LAUNCHER-PARITY.md`, a description of tasks and rules, no source), the API-contract and seat-rule sections of
  our `LM-BROWSER.md` (its "implementation" section names files in the unlicensed server and was **not** used), the
  licensed matchmaker doc `ONLINE_MATCHMAKING.md`, and the GPL-3.0 code and docs of our own launcher
  (`exvs2-launcher`, same owner, same license) for game-folder file formats.
- **Implemented only from that spec.** The implementer had worked on the old server's web UI earlier (disclosed). The
  new pages, styles, scripts and routes were written fresh: no file was opened from the old server tree during this
  work, and no markup, CSS, identifier or text was copied. A second-person review against the spec is still owed.
- **Stand-in LM.** Embedded from `exvs2-lm-standin` (our own GPL-3.0 clean-room code) as a library.

### Exe patches (2026-11-18)

- **Spec.** [spec/WEBUI.md](spec/WEBUI.md) §10 and [EXE-PATCHES.md](EXE-PATCHES.md) describe a patcher engine
  with no official offsets, bytes or hashes. The format example uses synthetic dummy values only.
- **Implemented only from that spec.** No official game executable was opened, hashed, or copied for this work.
  No private patch file was read into the repository. Tests use generated dummy binaries and dummy patch files.
- **Still forbidden** in this repo and in public releases: game executables, official hashes, patch offsets and
  bytes, or a bundled patches folder.

### Launcher parity (2026-11-18)

- **Spec first:** [spec/PARITY.md](spec/PARITY.md), in our own words.
- **Sources used:** the licensed matchmaker doc `ONLINE_MATCHMAKING.md` ("Public player list": `/players`,
  `/tag/presence`, badges, hide switch). The field names of the presence request body were confirmed by reading the
  request DTO of the matchmaker repo's own 2026-11-18 player-list addition; no code was copied. Our GPL-3.0
  `exvs2-launcher` was consulted for the cab and game-LM exe names only. Wired/Wi-Fi and Stable/Unstable come from our
  own stand-in library (`ConnectionKind`, `LinkQuality`), used as a library. The replay container layout comes from
  our own analysis of replay files on the owner's PC (no code, and no replay data is in this repository: tests build
  synthetic files).
- **Not used:** no file of the old card server or any unlicensed upstream tree was opened for this work.

### Controls page: keyboard and controller binds (2026-11-18)

- **Spec first:** [INPUT-BINDS.md](INPUT-BINDS.md), in our own words.
- **Sources used:** the binding sections of the owner's own cab files (`config.ini`, `lmnfig.ini`, `SnowLauncher.ini`),
  read on the owner's PC with every non-binding value redacted, and our GPL-3.0 `exvs2-launcher` docs and input code
  (key-name table, combo folding, PS4 / XInput button numbering). The key-name list was already in `GameOptions`.
  New C# and JS were written fresh for this repo; nothing was copied from the launcher.
- **Not used:** no game binary, hook DLL or the old card server was opened. Tests use fixture folders with fake values.

### Event mode, mode-select tables and card starting values (2026-11-18)

- **Method:** black-box observation. The previous card server's own published linux build (from our local release
  folder) was started on a loopback port with an empty database, and our own Python client (protobuf classes generated
  from the game's schema) sent fake requests: RegisterPcb, LoadGameData, LoadClassMatch, LoadRankMatch, LoadBlackList,
  and PreLoadCard / RegisterCard / PreLoadCard / LoadCard for a fake card. The decoded replies were diffed with ours.
  The `fes_setting` rule numbers were read by changing the weekday setting in the shipped `server.json` and reading
  the reply each time. Starting card values were also checked against the rows that server writes at registration
  in a copy of its database (no card identifiers read or kept).
- **What was taken:** values only (numbers, id lists, table rows). Those tables live outside the repository as
  `data/gamedata-defaults.json` next to the program, never committed (see [EVENT-MODE.md](EVENT-MODE.md)). All code
  (`GameTables`, `EventSchedule`, `CardDefaults`, `EventWeb`, `CabWatch`) was written fresh.
- **Disclosed exposure:** while searching the box for earlier captures, a text search printed three matching lines
  from the old server's source tree (a LoadGameData command that sets `FesSetting` from a "fest strategy" class, and
  one that copies the event start/end dates into the playable dates). Nothing was opened beyond those search hits and
  nothing was copied; the same behavior was then confirmed from the wire replies.

### Import from the old card server: web setup step (2026-11-19)

- **Spec first:** [OLD-DB-IMPORT.md](OLD-DB-IMPORT.md) (web flow, backup, undo, conflicts) on top of the existing
  mapping in [LEGACY-IMPORT.md](LEGACY-IMPORT.md).
- **Sources used:** the schema (table names and column counts) of the operator's own database copies on the build box,
  read from a temp copy; a counts-only dry run against those copies. No row values were printed or kept.
- **Not used:** no source file of the old card server or any unlicensed upstream tree was opened. Tests use synthetic
  databases with fake identifiers.


### Missing mode-select tables: clean-install warning and file pick (2026-11-22)

- **Considered and dropped:** building `gamedata-defaults.json` in Setup from the operator's game data and
  Server-Infinite folder. Only the shipped `Configurations/server.json` and `wwwroot/data/*.json` of the published
  v1.2.0 release zip were read (config and name lists, no code). They hold the training time, weekday rule names and
  suit / navigator name lists, not the class, rank, free-match or blacklist tables, so the file can't be built from
  them. A throw-away experiment that ran a copy of an already-built server on a loopback port (the 2026-11-18 method)
  was deleted unused; the owner chose to keep "Import from an earlier Client" as the clean-install path instead.
- **What shipped:** a clearer warning card with the import list and a "choose a gamedata-defaults.json file" button
  (`POST /api/op/data/tables-file`, checked by `GameTables.Validate`). Code and texts written fresh; tests use synthetic
  tables only. No table values are in the repository.
- **Disclosed exposure:** while looking on the box for already-built server folders, a file-name search printed the
  paths (names only, no contents) of files in a local upstream source tree, such as
  `Commands/ClassMatch/SoloThreshold/SoloPilotThresholdFiller.cs` and `.../TeamThreshold/TeamAceThresholdFiller.cs`.
  None of those files was opened, read or copied, and nothing was derived from them.

### Built-in game tables (2026-11-22)

- **License check first** (license files, READMEs and release notes only; no source opened): neither
  [Chiang-17/EXVS2-IB-Server](https://github.com/Chiang-17/EXVS2-IB-Server) (Server-Infinite) nor the project it is
  partly forked from, [asesidaa/EXVS2-POC](https://github.com/asesidaa/EXVS2-POC), has a license (GitHub reports none,
  no LICENSE / COPYING / NOTICE file; the README and the v1.2.0 release zip say nothing about licensing). No license
  means no grant to redistribute.
- **Owner's decision:** told this, the owner chose to bundle the tables anyway ("Bundle the tables anyway, my
  decision", 2026-11-22). The values are the same black-box observations described under "Event mode, mode-select
  tables and card starting values" above: numbers and id lists only, no code.
- **How:** the values stay outside the repository and are embedded only into build output from an external file
  (docs/EVENT-MODE.md "Built-in copy"). `notices/GAME-TABLES-NOTICE.txt` ships with every build and states the
  provenance, the missing upstream license and that inclusion is the distributor's decision. Loader and tests were
  written fresh; tests use invented values.
- **Search hits noted:** the GitHub code search for files named LICENSE returned only game source file names about
  "license score" (e.g. `Server-Infinite/Commands/LoadCard/PilotData/LicenseScoreCommand.cs`). Names only; not opened.

### Player profiles (2026-11-22)

- **What:** a read-only profile panel for any player name, a "Share my profile with other players" switch, and an
  optional profile summary sent with matchmaker presence (docs/PLAYER-PROFILES.md).
- **How:** built only from this Client's own database (the card's saved favorites, title and gauge customize ids, our
  own match history in `CombatStats`, the legacy level table already read by the Client) and from our own fork of the
  matchmaker. No upstream source was opened, read or copied; the summary format, its limits, the profile key and the
  matchmaker endpoint were designed fresh for this feature. Tests use invented cards and values.
