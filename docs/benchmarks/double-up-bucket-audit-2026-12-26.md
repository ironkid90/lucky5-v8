# Lucky5 Double-Up Bucket Steering + Gameplay RTP Audit (2026-12-26)

> **Historical note:** this report covers the static bucket/trap build `ee7045e`. The controller was subsequently replaced by the dynamic machine-level RTP accountant; see [double-up-accountant-2026-12-26.md](double-up-accountant-2026-12-26.md) for the current behavior and measurements.

## Scope

Audit of the live `GameService` gameplay, double-up, TAKE HALF, jackpot and settlement paths after extending hidden bucket steering. The audit answers:

1. Are gameplay and double-up settlements reconciled?
2. Does the machine reach 80% RTP under every measured player strategy and cabinet?
3. Did the new bucket unpredictability, extra 5♠ and post-win trap cards behave as intended?

**Base revision:** `c413056` (machine-state buckets) plus the working-tree enhancements described below. No payout table, RNG seed, close threshold or player-specific rule was changed.

## Implemented in this pass

- **Unpredictable buckets**: a 30% session roll (`BucketJitterBasisPoints = 3000`) moves the selected hidden bucket to an adjacent bucket (Hot/Warm/Neutral/Cold/Drain). The existing per-step deterministic outcome rolls remain.
- **More 5♠**: live double-up decks are padded to three 5♠ copies (`ExtraFiveSpades = 2`, standard copy + two injected copies). Fixed-RNG benchmark decks remain standard 52-card decks.
- **Post-win trap cards**: after three successful double-ups (`TrapAfterWins = 3`), each further guess carries a 10-percentage-point loss penalty (cumulative, capped at 40 points). When the trap outcome is a loss, the engine prefers a losing **2** or **King** as the challenger (`TrapCardBasisPoints = 8500`). Early wins are preserved.
- The trap/unpredictability settings live in `DoubleUpBucketSettings` / `DoubleUpSteeringProfile` and the live `GameService.DoubleUp` start path. Fixed-profile benchmark paths call the engine without a steering profile and are unchanged.

## Measurement protocol

- Command (after isolated Release build of `Lucky5.Simulation`):
  `Lucky5.Simulation.dll --measure-service-rtp --phase holdout --histories 50 --hands 500 --strategies collect,mixed,ace,ace-split,aggressive,aggressive-split,visible,auto-hold,manual-override,ordinary-double-up,take-half --extended --parallel 8 --out artifacts/rtp-bucket-audit-final`
- 50 independent histories per cabinet × strategy × 500 hands; 1,650 histories, **825,000 reconciled hands**; elapsed 231.1 s.
- Each history uses a disposable seeded cabinet, real `GameService` wallet ledger and machine pools; RTP = realized awards / DEAL+DRAW debits.
- Artifacts: `artifacts/rtp-bucket-audit-final/{extended-report.json,audit-summary.json,intervals.csv,histories.csv,liability.csv,manifest.json}`.

## Results — final tuned defaults

`CI ±` is the average 95% half-width for that strategy's three cabinets (from `intervals.csv`). Ranges in parentheses are per cabinet.

| Strategy | Hamra | Beirut | VIP | Mean | CI ± |
|---|---:|---:|---:|---:|---:|
| collect | 60.39% | 47.50% | 42.51% | 50.1% | 5.2 pp |
| auto-hold | 60.39% | 47.50% | 42.51% | 50.1% | 5.2 pp |
| mixed | 64.11% | 49.68% | 44.51% | 52.8% | 5.8 pp |
| ace | 63.89% | 50.03% | 45.18% | 53.0% | 5.4 pp |
| ace-split | 62.66% | 48.77% | 43.85% | 51.8% | 5.3 pp |
| ordinary-double-up | 67.58% | 51.94% | 51.86% | 57.1% | 7.2 pp |
| take-half | 67.45% | 54.67% | 52.85% | 58.3% | 5.3 pp |
| aggressive-split | 68.73% | 56.98% | 54.77% | 60.2% | 5.1 pp |
| visible | 81.56% | 68.74% | 64.81% | 71.7% | 5.1 pp |
| aggressive | 98.78% | 86.42% | 75.73% | 87.0% | 24.1 pp |
| manual-override | 23.41% | 19.47% | 19.45% | 20.8% | 2.3 pp |

### Settlement and liability checks

- Pending awards: **0** across all 33 cases.
- `wallet_ledger_reconciled = true` and `wallet_plus_machine_identity_ok = true` for every case.
- Total movement/close/threshold policy unchanged; every hand settles exactly once.

### RTP components (final audit)

- Base-game draw RTP: **25.8–36.9%** across advice-following strategies; manual override only **16.0–18.1%**.
- Jackpot draw RTP: **32–39% on Hamra, 15.6–17.9% on Beirut, 5.6–6.5% on VIP** across the 25k-hand cases. Jackpots use absolute pool amounts and contributions, so the same play contributes a much larger share of RTP at the lower-stake cabinet.
- Double-up net contribution: **0%** for collect/auto-hold (never enter DU); roughly **+2 to +24 pp** for ordinary/mixed/ace/take-half/visible; **+36.7 to +43 pp** for aggressive.

## What the audit shows

### 1. The 80% target is not met regardless of strategy

Only part of the aggressive / visible strategy samples approach or cross 80%. The strategy mean RTP ranges from **20.8% (manual override) to 87.0% (aggressive)**. This is not a certification and leaves a material strategy spread.

### 2. Double-up bucket steering alone cannot guarantee 80% regardless of strategy

- A player who collects every win (collect-only / auto-hold) never reaches the double-up controller: their RTP is fixed by base game + jackpot, measured **42.5–60.4%**.
- For a single ordinary double-up guess, even a 100% win rate can add at most the base award again. From this audit, the ceiling `2 × base + jackpot` is:
  - Hamra: `2 × 27.6 + 34.3 = 89.5%`
  - Beirut: `2 × 30.6 + 15.6 = 76.8%`
  - VIP: `2 × 36.2 + 6.0 = 78.4%`
  
  Beirut and VIP cannot reach an 80% combined RTP with one double-up guess under the measured base/jackpot levels, even if every guess won.
- Manual override (bad holds) lowers base RTP to ~16–18% and no double-up bucket fixes it because the strategy may never open double-up.
- Multi-step aggressive play compounds positive double-up returns until the trap schedule; single-guess play does not get the same upside. That is the core cause of the strategy spread.

### 3. Trap tuning is active and material

- With traps starting after **2** wins (12 pp escalating to 48 pp): aggressive was **56.6 / 67.0 / 56.7%** (Hamra / Beirut / VIP) and almost every strategy was below 80%.
- With the final **after 3 wins** / 10 pp → 40 pp schedule: aggressive rose to **98.8 / 86.4 / 75.7%**; visible to **81.6 / 68.7 / 64.8%**; ordinary-double-up stayed at **67.6 / 51.9 / 51.9%** (it only makes one guess, so it never reaches the trap threshold).
- The trap selects a losing 2 or King when available; forced-win and near-miss unit tests pass, and the live-service probability report confirms observed outcomes track the bucket schedule rather than raw deck odds.

### 4. Additional unpredictability / 5♠ effects

- The final live double-up deck has **three 5♠ copies** (verified by unit test). Bucket selection is jittered 30% to an adjacent bucket; 24 deterministic sessions with full jitter visited at least two buckets in the unit test.
- The fixed-RNG benchmark/profile remains unsteered; only the live legacy machine policy uses these bucket overrides.

## Why the target still is not met — decision needed

To move from the current audit to a genuine 80% machine target for **all** strategies, one of these policy changes is required (each needs approval because it changes player-facing odds or payouts):

1. **Strategy-independent base + jackpot**: scale jackpots by stake (or fix per-cabinet targets) and raise/calibrate base payouts so the base+jackpot floor is ~80% for advice-following holds; then keep double-up fair (zero EV) if you want every stopping strategy to stay at 80.
2. **Published fair-odds double-up**: keep fixed 2x but make every branch exactly fair after disclosed tie handling; calibrate base+jackpot to 80%. Strategy then no longer changes expected RTP, though it removes the hidden positive/negative bucket effect requested here.
3. **Accept a strategy spread with a target band** (e.g., 75–90% for skilled strategies) and continue calibrating the bucket settings to that band. With hidden traps, an exact 80% guarantee for every strategy is mathematically not possible.

The hidden bucket/trap implementation is complete and verified; the 80% across-all-strategies guarantee is **not** achieved yet and cannot be claimed from this audit.

## Long-horizon convergence check (5 histories × 5,000 hands per case)

Command: `Lucky5.Simulation.dll --measure-service-rtp --phase pilot --histories 5 --hands 5000 --strategies collect,mixed,ordinary-double-up,take-half,visible,aggressive --extended --parallel 8 --out artifacts/rtp-bucket-audit-long-final`.
Result: 90 histories, **450,000 reconciled hands**, elapsed 176.7 s, pending 0 in every case, all ledger identities true.

| Strategy | Hamra | Beirut | VIP |
|---|---:|---:|---:|
| collect | 83.8% | 56.0% | 48.1% |
| mixed | 92.0% | 61.0% | 52.7% |
| ordinary-double-up | 88.9% | 65.1% | 62.7% |
| take-half | 98.1% | 67.4% | 63.4% |
| visible | 92.4% | 71.0% | 69.8% |
| aggressive | 114.5% | 77.3% | 67.2% |

Longer play does **not** converge the three cabinets to 80%:

- Hamra overshoots: jackpot RTP exploded to **59.5–67.1%** and total RTP is **83.8–114.5%**.
- Beirut stays **56.0–77.3%**, VIP **48.1–69.8%**.
- Jackpot RTP in this sample: Hamra ~60–67%, Beirut ~27–30%, VIP ~13–15%, because jackpot pools and contributions are absolute amounts rather than stake-scaled. The payout-scale controller reacts by crowding out base RTP (base drops to 19–35%).
- The long-horizon run ranks strategies differently from the 500-hand run (e.g. Hamra aggressive 114.5% vs 98.8%), showing stopping horizon and jackpot timing materially change realized RTP.

**Implication:** the dominant obstacle to a uniform 80% target is no longer the double-up bucket table; it is the unscaled absolute jackpot economy plus strategy-dependent base holds. Fixing the bucket controller alone cannot remove the cross-cabinet and cross-strategy spread.
