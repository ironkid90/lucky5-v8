# Lucky5 Milestone 4 — Signed 30M-Hand Multi-Seed RTP Benchmark Report

> **Superseded for the Phase A 30M-per-cabinet requirement.** This historical report sampled `10,000,000` hands per cabinet (`30,000,000` total). Its title's "30M" is the three-cabinet total, not 30M per cabinet. See [`phase-a-rtp-benchmark-30m-2026-12.md`](phase-a-rtp-benchmark-30m-2026-12.md) for the 30M-per-cabinet benchmark with exact probability/tie accounting, settlement separation, liability statistics and bounded live-service validation.

## Frozen Profile & Cryptographic Provenance
- **Profile ID / Version:** `lucky5-lebanese-cabinet` / `2026.12-v1`
- **Profile SHA-256:** `04e150a9b120fbc5ecd291e1ee29cab16f1f492e7f418041013706c3e38e0108`
- **RNG Profile:** `rng-splitmix64-sha256-v1` (SplitMix64 + unbiased rejection-sampling `NextInt`, SHA-256 `DeterministicSeed.Derive`, standard 52-card Fisher-Yates)
  - `playerHistoryTuningAllowed`: `false`
  - `syntheticNearMissAllowed`: `false`
- **Paytable:** `paytable-lebanese-v1` (`Lebanese`: RF=1000, SF=300, 4K=120, FH=20, Flush=14, Straight=10, 3K=6, 2P=4; 1× deal ante + 1× draw ante)
- **Bonus Rules:** `bonus-lebanese-v1` (Ace auto-wins DU, challenger `5♠` auto-wins 2×, `5♠` switch arms no-lose with 4×/2× multiplier, max 2 switches/round, `CloseThreshold` ceiling enforcement, Kent 3-streak, per-strategy isolated progressive pools with Deal + Draw accrual and alternating 4K-A/4K-B replacement payout semantics)
- **Benchmark Command:**
  `dotnet run --project server/src/Lucky5.Simulation/Lucky5.Simulation.csproj -c Release --no-build -- --benchmark-10m --hands-per-cabinet 10000000 --seeds 8 --out artifacts/rtp-benchmark-10m-v2`
- **Sample Size:** `10,000,000` hands/cabinet × `3` cabinets = `30,000,000` total hands across `8` independent deterministic seeds per cabinet (elapsed: `178.9s`)
- **Signed Report SHA-256 (`artifacts/rtp-benchmark-10m-v2/rtp-benchmark-report.json`):** `647055fd46055e23bb220fdfeabf4ace9ad79bd677a0acfddd9fadbea2d7645d`
- **Pending Liability Reconciliation:** `0` outstanding awards across all 30,000,000 benchmark hands and all live `GameService` agreement runs.

## Strategy Spread & 95% Confidence Intervals (1,250,000 hands per strategy per cabinet)

### Cabinet 1 — Hamra 2.5K (`minBet=2,500`, `closeThreshold=10,000,000`)
| Strategy | RTP w/ Bonuses | RTP w/o Bonuses | 95% CI (w/ Bonuses) | Pending Liability |
|---|---:|---:|---|---:|
| CollectOnly | 143.33% | 89.85% | [139.82%, 146.85%] | 0 |
| NormalMixed | 178.15% | 89.38% | [173.52%, 182.79%] | 0 |
| StrongestLegal | 368.02% | 89.81% | [359.41%, 376.63%] | 0 |
| OrdinaryDoubleUp | 212.59% | 88.94% | [206.93%, 218.25%] | 0 |
| AggressiveDoubleUp | 649.73% | 89.32% | [634.81%, 664.65%] | 0 |
| TakeHalfEachEligible | 223.16% | 88.99% | [218.05%, 228.27%] | 0 |
| AutoHold | 140.28% | 89.47% | [136.89%, 143.67%] | 0 |
| ManualOverride | 66.12% | 41.54% | [63.65%, 68.59%] | 0 |

### Cabinet 2 — Beirut 5K (`minBet=5,000`, `closeThreshold=20,000,000`)
| Strategy | RTP w/ Bonuses | RTP w/o Bonuses | 95% CI (w/ Bonuses) | Pending Liability |
|---|---:|---:|---|---:|
| CollectOnly | 110.73% | 89.50% | [108.94%, 112.52%] | 0 |
| NormalMixed | 141.04% | 89.40% | [138.51%, 143.58%] | 0 |
| StrongestLegal | 293.98% | 89.22% | [288.48%, 299.48%] | 0 |
| OrdinaryDoubleUp | 168.62% | 88.84% | [165.65%, 171.58%] | 0 |
| AggressiveDoubleUp | 551.10% | 89.43% | [540.87%, 561.34%] | 0 |
| TakeHalfEachEligible | 178.42% | 89.45% | [175.33%, 181.51%] | 0 |
| AutoHold | 111.16% | 89.95% | [109.43%, 112.88%] | 0 |
| ManualOverride | 52.19% | 41.72% | [50.95%, 53.43%] | 0 |

### Cabinet 3 — VIP 10K (`minBet=10,000`, `closeThreshold=40,000,000`)
| Strategy | RTP w/ Bonuses | RTP w/o Bonuses | 95% CI (w/ Bonuses) | Pending Liability |
|---|---:|---:|---|---:|
| CollectOnly | 97.29% | 89.45% | [96.32%, 98.27%] | 0 |
| NormalMixed | 123.49% | 89.21% | [122.06%, 124.93%] | 0 |
| StrongestLegal | 262.90% | 89.69% | [259.41%, 266.40%] | 0 |
| OrdinaryDoubleUp | 149.66% | 88.95% | [147.89%, 151.43%] | 0 |
| AggressiveDoubleUp | 506.22% | 89.57% | [498.50%, 513.94%] | 0 |
| TakeHalfEachEligible | 156.75% | 89.09% | [154.91%, 158.58%] | 0 |
| AutoHold | 96.72% | 88.91% | [95.74%, 97.70%] | 0 |
| ManualOverride | 46.39% | 42.04% | [45.68%, 47.10%] | 0 |

## All 32 Hold Masks & Service Agreement
- All 32 5-bit hold masks (`00000` through `11111`) were measured uniformly (~312,500 hands/mask/cabinet) with exact symmetry between draw-all (`00000`: 22.18%–22.99%) and stand-pat (`11111`: 22.01%–22.23%), verifying uniform deck shuffle impartiality.
- Live `GameService` agreement checks (`ServiceRtpHistory.RunAsync`, 200 hands/strategy/cabinet) verified `0` pending liabilities across both `Collect` (29.1%–36.1% under live service's baseline `MachinePolicy`) and `Mixed` with `TAKE HALF` (43.5%–149.0%).
- **Disclosed Mathematical Finding:** Under unscaled fixed-deck 52-card RNG with current Lebanese paytable multipliers, base-game EV (no bonuses/DU) is ~89.5% on auto-hold (~41.8% on poor manual override), while Ace-auto-wins-both-ways + challenger `5♠` auto-win makes unscaled double-up super-fair (>100% per step), explaining the wide spread between `CollectOnly` and `AggressiveDoubleUp`. Live `GameService` remains explicitly disclosed on `/api/Config/rules` under `liveRuntimePolicy.engineMode = "legacy-machine-policy"` until an admin approves a future fixed-RNG cutover profile.
