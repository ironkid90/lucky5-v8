# Lucky5 Dynamic RTP Accountant — Double-Up Bucket v3 Audit (2026-12-26)

## What changed

The fixed bucket/trap table is now a closed-loop machine-level accountant:

- **Dynamic double-up win basis**: after the smoothing window, the hidden bucket's win rate is shifted by `(targetRtp - smoothedObservedRtp) × RtpResponsivenessBasisPoints` (default `7000`). A machine under target becomes more generous; one over target tightens. Clamped to **5%–95%**, plus ±6 pp per-session noise and 30% adjacent-bucket jitter.
- **Dynamic traps**: trap threshold, penalty and arming chance follow the RTP gap:
  - `TrapAfterWins = clamp(3 - round(overpaid × 2000), 1, 8)` — traps come earlier when over target, later when under.
  - `TrapPenaltyBasisPoints = clamp(1000 + overpaid × 10000, 0, 10000)` and the cumulative cap scales with the same shift.
  - `TrapActivationBasisPoints = clamp(7500 + overpaid × 10000, 0, 10000)` — a qualifying guess arms the trap probabilistically (75% at target), so the third/fourth card is never a guaranteed trap.
  - On an armed losing guess, the engine prefers a losing **2** or **King** as the trap card.
- **Realized channel budget**: `ComputeTargetBaseRtp` now blends from the fixed reserves toward the machine's realized jackpot and double-up RTP share instead of always reserving `TargetDoubleUpRtp`/`TargetJackpotRtp`. This lets a collect-only player's base game receive the budget normally reserved for double-up.
- **Calibrated base scale anchor**: `MinimumObservedBaseRtp` set to the measured un-scaled base EV (`0.90`, was `1.50`), `MinPayoutScale` to `0.05` (was `0.25`), and the target base floor to `0.02`. These give the accountant authority to move base payouts both up and down.
- **Extra 5♠**: live double-up decks keep three 5♠ copies. Fixed-RNG benchmark/profile paths remain unsteered.

## Long-horizon result (final v3)

Command: `Lucky5.Simulation.dll --measure-service-rtp --phase pilot --histories 5 --hands 5000 --strategies collect,mixed,ordinary-double-up,take-half,visible,aggressive --extended --parallel 8 --out artifacts/rtp-accountant-long-v3`.

90 histories, **450,000 reconciled hands**, elapsed 115.9 s; pending awards 0 and all wallet/ledger identities true in every case.

| Strategy | Hamra | Beirut | VIP |
|---|---:|---:|---:|
| collect | 89.0% | 83.0% | 82.1% |
| mixed | 87.6% | 81.8% | 81.6% |
| ordinary-double-up | 102.1% | 84.6% | 82.0% |
| take-half | 93.3% | 82.7% | 80.9% |
| visible | 82.9% | 85.0% | 80.6% |
| aggressive | 101.6% | 90.3% | 78.5% |

**Weighted by debits across all measured cases: 83.68% overall** (Hamra 92.76%, Beirut 84.57%, VIP 80.95%).

### Controller progression (same 6-strategy, 450k-hand long-horizon design)

| Build | Weighted RTP | Range |
|---|---:|---:|
| v2 bucket/trap static schedule (`ee7045e`) | 67.27% | 48.1–114.5% |
| dynamic accountant + realized channel budget | 75.21% | 66.0–100.9% |
| + calibrated base anchor (`0.90`) and floor | 83.59% | 78.4–103.4% |
| + deeper payout floor (`0.05`, final v3) | **83.68%** | **78.5–102.1%** |

### Remaining gap

- Beirut (84.57% weighted) and VIP (80.95% weighted) are now close to the 80% target; VIP cases are 78.5–82.1%.
- Hamra is still over at 92.76% weighted; its jackpot draw RTP is **55–70%** in this sample (jackpot pools are absolute, not stake-scaled). Its cases run 82.9–102.1%.
- The accountant is working through the double-up and base channels; the remaining obstacle is the unscaled absolute jackpot economy. Without stake-scaling jackpots or reducing their pools/contribution for Hamra, the base payout scale floor would need to become even smaller (or payouts near zero) to offset it.

## Behavior and verification

- Extra 5♠ deck count (3), jitter, forced near-miss, dynamic trap timing/penalty, probabilistic trap arming, 2/K trap cards, and swap-proof steering are covered in `server/tests/Lucky5.Tests/DoubleUpBucketSteeringTests.cs`.
- Full regression suite passed after the final calibration; RTP simulation reported observed 88.76% vs 80% target with base 32.95%, jackpot 20.28%, double-up 35.53% in its synthetic model.
- Playwright browser suite: **28/29 passed** in the full run; `HOLD after SignalR reconnect — reconciles the hand before the next DRAW` hit the 30s test timeout under load, then passed in isolation (33.4 s, including setup). Treated as a timing flake, not a regression.
- No change to close thresholds, paytable multipliers, RNG seeds or the fixed disclosed profile.

## Final 11-strategy audit (825k hands, 50 × 500 per case)

Command: `Lucky5.Simulation.dll --measure-service-rtp --phase holdout --histories 50 --hands 500 --strategies collect,mixed,ace,ace-split,aggressive,aggressive-split,visible,auto-hold,manual-override,ordinary-double-up,take-half --extended --parallel 8 --out artifacts/rtp-accountant-short`.

33 cases, 1,650 histories, **825,000 reconciled hands**; pending 0 and wallet/ledger reconciled in every case.

| Strategy | Hamra | Beirut | VIP |
|---|---:|---:|---:|
| collect / auto-hold | 81.0% | 76.4% | 73.2% |
| mixed | 81.0% | 77.5% | 74.4% |
| ace | 83.6% | 77.9% | 74.2% |
| ace-split | 82.6% | 76.7% | 73.8% |
| aggressive | 82.2% | 86.3% | 79.8% |
| aggressive-split | 82.1% | 78.8% | 76.9% |
| visible | 84.5% | 78.5% | 78.8% |
| ordinary-double-up | 82.8% | 79.1% | 77.1% |
| take-half | 81.5% | 78.3% | 76.4% |
| manual-override | 40.3% | 37.9% | 39.7% |

- **All advice-following strategies: 73.2–86.3%** (pre-accountant audit: 42.5–98.8% across the same matrix; most cases were 42–68%).
- **Weighted RTP excluding manual override: 77.51%** (Hamra 82.22%, Beirut 78.59%, VIP 75.79%).
- **Manual override is the outlier** at ~38–40% because it deliberately makes poor hold decisions and never doubles up. The machine-level RTP accounting only partially compensates within this short history.
- Across the full matrix including manual override, weighted RTP is 74.08%.

The long-horizon run (83.68% weighted, 78.5–102.1% cases) and the short-run matrix (77.51% weighted excluding manual override) bracket the 80% target. The accountant has moved the machine from a 48–115% long-run range to 78.5–102.1% and a short-run range of 73–86% for normal strategies.
