# Class promotion and demotion (2026-11-25, EXV-44)

Always on since 2026-12-17 (before that it was off by default, with a Settings switch). `cards.classProgression` in
`cardserver.json` and the old Client setting are kept so older files still load, but their values are ignored. Code: `src/Exvs2.CardServer.Core/Cards/ClassProgression.cs`,
tests: `tests/Exvs2.CardServer.Tests/ClassProgressionTests.cs`.

## Why
The cabs compute the rate after each class match and report the class they loaded, but on this network they never
change class themselves (every real class result so far reported its starting class and grade 0). Without a server
rule every card stays in its first class.

## Before 2026-12-17, when it was off
The class result was stored as before (rate, class 1–4 and grade 1–10 as the cab sent them). No progress state was
written.

## Rules
* **Board** = `shuffle_flag` (solo when true, team when false), never the team id. Solo and team classes, rates and
  counters are separate. Floors: solo Pilot (1), team Valiant (2, Pilot is solo-only). Top: Extreme (4).
* **Server owns the class.** A class the cab reports is only taken when the card has none yet. The rate is the cab's
  `after_rate`; when the cab started from a stale class/rate (reported a different class than the card holds), only
  its gain (`after - before`) is added to the card's rate.
* **Promotion** (after a win, below Extreme): rate ≥ start of grade 1 + one grade band (usual 100-point bands: 2000).
* **Express promotion** (after a win, below Extreme): 20+ class matches on that board this week (Monday 00:00, server
  time zone) since the last class change, with a 70%+ win rate.
* **Demotion** (after a loss, above the floor): rate < top of grade 10 + 1 − one band (usual bands: below 1000), not
  within 5 class matches of the last class change or season reset.
* **New rate after a change:** `class_change_initial_rate` of the new class from the LoadClassMatch tables the cabs get
  (`up_default_rate` on promotion, `down_default_rate` on demotion), else `initial_rate`.
* **Extreme season reset:** seasons are 2-month blocks (Jan–Feb, Mar–Apr, …). The first Extreme class match of a new
  season sets the rate to the middle of grade 10.
* The grade is not written by the server (the cab derives it from the rate); after a class change the stored grade is
  cleared so the board shows the grade for the new rate.
* Only results the cab saves move a class. A resent result is a duplicate and changes nothing. One leaderboard row per
  card and board, as before.
* State per card (week counters, season, matches since change, promotion/demotion counts) is kept in the `meta` table
  under `class-progress:<card id>`. No schema change, so older builds still open the database.
* Nothing is recounted from earlier results: counters start with the first class match played after it is on.
  Experience from before the 2026-11-24 exp fix is not credited.

## Assumptions (not published by the arcade)
| Rule | Chosen default | Why |
|---|---|---|
| Promotion line | one band above grade 1's start | grade 1 is open-ended in the tables; "finished grade 1" |
| Demotion line | one band below grade 10's top | grade 10 starts at 0 in the tables; "fell out of grade 10" |
| Demotion grace | 5 class matches after a change or reset | conservative, stops promote/demote bouncing |
| Express window | calendar week from Monday 00:00 (server zone), since the last change | "20+ matches in a week" |
| Entry rate row | the new class's row | all rows hold the same value in known tables |
| Season blocks | Jan–Feb, Mar–Apr, … | official site says 2-month seasons, not their edges |
| Grade ∞ | not modelled | display only |

## Cab side (not patched)
The cab reads `class_id`, `grade` and `rate` per board from `PreLoadCard.LoadPlayer` into its card object and uses
them for the class match entry (class = the matchmaker's hard key for worlds 13/14) and for the next result's
`before_rate`. So a promoted card plays and reports in its new class after the next card login. Whether the
versus/result screens show a promotion banner (`vsm_after_class_change_*`, left at 0 as every earlier server sent) is
not verified. Note: the matchmaker keeps classes apart in ranked worlds, so a promoted card only meets cards of the same
class (or CPUs) there.
