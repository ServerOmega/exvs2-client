# Optional delay-netcode research

Research sharing defaults **on for future matches**. A saved false always wins.
Damaged/null Client settings and unreadable owner preferences fail closed for
research, rather than resetting an opt-out to the default.
Card owners can turn it off on **My card > Profile > Netcode research**; the
operator can stop all research on **Settings > This PC > Netcode research**.
Neither switch changes gameplay, profile sharing, history or normal room reports.
Old Clients do not send this channel. No game, hook or LM update is required.

The visible disclosure lists numeric input/start delay, stall events/frames,
duration, game RTT/max RTT, incomplete outcomes, available software/configuration
cohorts and coarse player region/connection. Reports go only to the configured
HTTPS matchmaking origin, never all three regions. The pilot queues remain
independent; this feature does not enable federation.

Match/observer/peer research IDs are random, scoped pseudonyms, **not anonymous
data**. Names, card IDs, access codes, cab serials, ordinary seat hashes, IP fields
and raw game/hook payloads are not research report fields. The enrollment request
uses the local pilot ID transiently to resolve the current MMS seat; the server
also necessarily sees the connection IP. Server research rows do not retain
those authorization identifiers. The initial server policy is 30-day report
retention; exports made by an authorized operator cannot be recalled by opt-out.
New research controls/disclosures currently use the English fallback in the
language tables.

## Capture and compatibility

The game talks directly to MMS: the Client does not proxy matchmaking or require
public `/tag` access. A fresh, found-player `CheckCommunication` event freezes the
local cab's context and starts asynchronous enrollment. There is no history scan,
result backfill, or enrollment of an old outbox item.

The Client caches `GET /status` research v1 capability for ten minutes per
configured HTTPS origin, including absent/unsupported/failure answers. Enrollment
is `POST /research/v1/session` with `{version:1,sharingEnabled:true,pilotId}`.
The server checks the observed MMS source address; a source mismatch, disabled
collection, old server/peer or missing context skips research only, with bounded
status. There is no weaker tag/secret fallback. A separate HTTP proxy and
redirect following are disabled. The returned room ID and roster hashes are
transient mapping context; only random research seat IDs enter reports.

An exact committed `vsm-on` row supplies the report, not a later "latest result"
lookup. Its reporter retains each direction to up to three known human peers;
CPU/self/unknown mappings are omitted. Four seats imply six physical pairs and
up to twelve directional observations, not twelve independent physical links.

Only a session enrolled before the battle ends may produce a report. A
late response is discarded; enrollment that fails or times out is not repeated
for that battle. The new report uses a fixed random report ID and payload for all
retries. Failed battle logs become `outcome:unknown,
endSource:game-failed-battle`: that signal does not distinguish disconnects from
failed loads. A closed cab, replacement capture or one-hour capture timeout
produces an incomplete/unknown outcome where an enrolled identity exists.
Previously persisted open sessions recover as `client-restarted` unknown
outcomes, never as fabricated successful matches. Before enrollment or without
usable identity, an outcome cannot be safely correlated and is omitted.

## Metrics and cohort provenance

- Game input/start delay are frames. Game stall event and frame counts stay
  separate; duration is optional seconds. Downstream comparisons may divide
  stalled frames by 60 and normalize by **positive** reported duration.
- Game RTT/max RTT are game-reported milliseconds. The game producer's precise
  aggregation window is not established by the protocol. Invalid/out-of-range
  measurements are omitted, not clamped into apparently valid observations.
- Game loss is **not sent**: the existing room UI's <=1 fraction/otherwise-percent
  heuristic is not reliable research normalization. Hook packet loss, first-try
  input loss and rescued redundancy are different measures.
- This version intentionally does not sample hook delay/jitter/loss, report
  delay-change counts, or claim catch-up/desync/rollback measurements.
  `delayMeasurementSource:game-result` and `delayCoverage:result-snapshot` distinguish the existing final game delay
  from a full-match min/max/mean. Rollback is not deployed.
- Client version is the actual build's version/commit label. Settings come from
  the **specific mapped cab at match start**, not a Client-wide mixed value or
  upload-time config. End-of-capture changes mark `configurationChanged:true`
  and `configurationSource:mixed`; otherwise changed is unknown, not assumed
  false. Persisted cohort values remain frozen.
- `configured` settings are not proof of actual loaded settings. A fresh hook PID
  can verify a loaded DLL module path on Windows; only then are its known build
  hash/version/protocol reported as `hookIdentitySource:loaded-dll`. Where loaded
  identity cannot be established (including Linux/Wine in this version), these
  fields are omitted and marked unknown. A fresh hook boot status may supply
  `netActive`, but it is not an exact build/version attestation.

Small-community exports are observational evidence: compare versions/settings
alongside RTT/context, missing reporters and incomplete outcomes, showing sample
counts. Do not equate opt-out-biased, repeated-player small samples with causal
proof that netcode improved.

## Settings hash v1

`NetcodeFingerprint.ResearchHash` reuses the existing n1 canonicalizer but emits
the **full lowercase SHA-256**, not its 16-hex truncation. No new player/device
identity hash is introduced. V1 allows only `Enabled` and these netcode keys:

```text
DynamicInputDelay DelayBattleOnly StartDelayFromPing LivePing LivePingOrdinal
PingStartDelay MaxInputDelay MinInputDelay StallTrigger SmartDelay
SmartDelayMargin SmartDelayJitter SmartDelayConfirmMs SmartDelaySpacingMs
SmartDelayLower SmartDelayLowerMs AgreedStartDelay AgreedStartDelayMargin
AgreedStartDelayPct InputRedundancy InputRedundancyFill FillOverdueMs
JitterAwareDelay JitterDelayPct EarlyInputSend ExactMath FramePacer TimeSync
TimeSyncTarget TimeSyncMaxUs PingProfiles PingProfileLowMaxMs
PingProfileMidMaxMs PingProfilePct PingProfileSuggest
PingProfileLow.MaxInputDelay PingProfileLow.StallTrigger
PingProfileLow.InputRedundancy PingProfileLow.SmartDelayMargin
PingProfileLow.SmartDelayJitter PingProfileLow.SmartDelayLower
PingProfileLow.AgreedStartDelayMargin
PingProfileMid.MaxInputDelay PingProfileMid.StallTrigger
PingProfileMid.InputRedundancy PingProfileMid.SmartDelayMargin
PingProfileMid.SmartDelayJitter PingProfileMid.SmartDelayLower
PingProfileMid.AgreedStartDelayMargin
PingProfileHigh.MaxInputDelay PingProfileHigh.StallTrigger
PingProfileHigh.InputRedundancy PingProfileHigh.SmartDelayMargin
PingProfileHigh.SmartDelayJitter PingProfileHigh.SmartDelayLower
PingProfileHigh.AgreedStartDelayMargin
```

Sort distinct keys ordinally. Read `[hook]` values using the Client INI reader,
with the existing DLL-default resolver for absent keys and its known-old-hook
ExactMath override. Trim values; boolean keys use the hook's Truthy normalization
to `1`/`0`; finite numeric keys use invariant round-trip formatting; optional
inherited tuning values may be empty. Reject a hash if a numeric field contains
non-numeric/non-finite text. Concatenate `key=value\n` for every key (final LF
included), encode UTF-8 without BOM, then SHA-256 to lowercase hex.
The allowlist/default/normalization contract must be versioned if changed.
An unreadable/missing INI produces no research settings hash, not a claim that
the locked stock profile ran. Software/settings hashes are cohort metadata only.

## Local reliability, bounds and opt-out

`research-consent.json` stores explicit owner preferences/default epoch,
`research-sessions.json` stores at most 256 scoped, unexpired credentials and
frozen build/context values, and `research-outbox.json` stores at most 256
sanitized pending summaries plus bounded dedup receipts. Files are owner-only
and atomically replaced, without backups or inclusion in ordinary log exports.
Local card IDs are private routing/preferences metadata, not report fields.

The outbox expires reports after 24 hours or capability expiry, whichever is
earlier. Transient errors/429/5xx retry the same immutable report with exponential
backoff and jitter (15 seconds through 10 minutes); bounded `Retry-After` is
honored. A matching v1 `stored`/`duplicate` **200 committed acknowledgment** is
required. 202, schema/auth/conflict/expired refusals are not accepted as commits.
404/405 clears the origin's queued research and caches unsupported for ten
minutes. A full or unwritable queue is explicitly logged, never called a success.

Opt-out persists false, closes capture/enrollment, cancels in-flight upload work,
purges pending summaries, and prevents retries from starting more uploads. A
request already committed remotely cannot be unsent; a bounded ten-second
best-effort scoped `/research/v1/withdraw` attempt deletes/revokes available
sessions at the server. Failure is logged without tokens or payloads. Metrics
are removed locally regardless of withdrawal availability; server retention and
already-created exports remain relevant. Re-enabling applies to new battles,
not any historical/preference-disabled match.
