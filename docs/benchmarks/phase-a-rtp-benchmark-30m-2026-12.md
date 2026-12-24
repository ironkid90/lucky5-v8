# Lucky5 Phase A — Signed 30M-Hands-Per-Cabinet RTP Benchmark and Bounded Live-Service Validation (2026-12)

> **Status.** Fixed-RNG benchmark: 30,000,000 hands per cabinet (90,000,000 total) across 8 seeds per cabinet, all 32 hold masks, exact remaining-deck probability/tie accounting, settlement separation and liability statistics. Live `GameService` validation: 825,000 reconciled hands (50 histories × 500 hands × 11 strategies × 3 cabinets), exploratory only. **This report makes no 80% RTP claim and does not calibrate against the 208% three-round figure.** No paytable, `MachinePolicy`, live double-up rule, admin API or deployment was changed by this work.

## Provenance and reproduction

- **Base revision:** `d161cbf` (Phase A changes in the working tree; build `1.0.0+d161cbfccd8e377468b60393a2a9a1de1c67468b`).
- **Profile:** `lucky5-lebanese-cabinet` / `2026.12-v1` (`profile_sha256: 04e150a9b120fbc5ecd291e1ee29cab16f1f492e7f418041013706c3e38e0108`)
- **RNG:** `rng-splitmix64-sha256-v1` — SplitMix64 + unbiased rejection-sampling NextInt; `PlayerHistoryTuningAllowed = False`, `SyntheticNearMissAllowed = False`
- **Paytable:** `paytable-lebanese-v1` (Lebanese); paytable multipliers: `{"Flush":14,"FourOfAKind":120,"FullHouse":20,"RoyalFlush":1000,"Straight":10,"StraightFlush":300,"ThreeOfAKind":6,"TwoPair":4}`
- **Bonus rules:** `bonus-lebanese-v1`
- **Benchmark protocol:** `Lucky5-Milestone4-FixedRng-Benchmark-v1`, schema `lucky5.rtp-benchmark.v1`, analysis version `2`
- **Benchmark signature (SHA-256 over canonical unsigned JSON):** `f39641b1aed3390a9463030e813e0347e78dd5e57de5cfd47a86f04593f506c1`
- **Benchmark sample:** `30,000,000` hands/cabinet × `3` cabinets = `90,000,000` hands; `8` independent seeds per cabinet; elapsed `489.064s`.
- **Benchmark artifact:** `artifacts/rtp-benchmark-30m-v3/rtp-benchmark-report.json`
- **Service validation artifact:** `artifacts/rtp-service-validation-30m/extended-report.json` (+ `liability.csv`, `histories.csv`, `intervals.csv`, `manifest.json`)
- **Service sampling plan:** `exploratory` (phase `holdout`, 50 histories/case × 500 hands/history, 1650 histories, 825,000 hands, 8 workers, elapsed 151.568s).

Commands actually executed (Release build):

```powershell
$dotnet = 'C:\Users\user\.dotnet\dotnet.exe'
& $dotnet build server/src/Lucky5.Simulation/Lucky5.Simulation.csproj -c Release --nologo -v minimal
& $dotnet server/src/Lucky5.Simulation/bin/Release/net10.0/Lucky5.Simulation.dll --benchmark-10m --hands-per-cabinet 30000000 --seeds 8 --out artifacts/rtp-benchmark-30m-v3
& $dotnet server/src/Lucky5.Simulation/bin/Release/net10.0/Lucky5.Simulation.dll --measure-service-rtp --phase holdout --histories 50 --hands 500 --extended --parallel 8 --strategies collect,mixed,ace,ace-split,aggressive,aggressive-split,visible,auto-hold,manual-override,ordinary-double-up,take-half --out artifacts/rtp-service-validation-30m
& $dotnet server/src/Lucky5.Simulation/bin/Release/net10.0/Lucky5.Simulation.dll --measure-service-rtp --fixtures
& $dotnet build server/tests/Lucky5.Tests/Lucky5.Tests.csproj -c Release --nologo -v minimal
& $dotnet run --no-build -c Release --project server/tests/Lucky5.Tests
```

Exit outcomes: benchmark `0`; live-service validation `0`; fixture checks `0`; test-project build `0`; regression suite `0` (`Lucky5 regression suite passed.`).

## Scope, accounting and exact probability definitions

- **Fixed-RNG benchmark scope.** The signed benchmark uses SplitMix64, a uniform 52-card Fisher–Yates shuffle, the fixed Lebanese paytable, advised holds for seven strategy arms and deterministic manual override for one, per-strategy isolated progressive pools (Deal + Draw accrual, alternating 4K A/B, Kent 3-streak) and all 32 hold masks. Double-up applies the live CleanRoom win predicate (Ace and challenger 5♠ auto-win, 5♠ switch protection and 4×/2× multipliers) with step caps, a fresh uniform 8-card shuffle, and a simplified threshold ceiling. **It does not model** `GameService` payout scaling, `MachinePolicy` deck pressure, double-up board bonuses, or a wallet/ledger. It is large-sample coverage, not full-service coverage.
- **Service validation scope.** The extended sampler drives the actual production `GameService` in a fresh in-memory store per history, through `DealAsync`, `DrawAsync`, `StartDoubleUpAsync`, `GuessDoubleUpAsync`, `TakeHalfAsync`, `SwitchDealerAsync`, `CashoutDoubleUpAsync`, `CashInAsync`/`CashOutAsync`, `ResetMachineAsync` and every actual `WalletLedger` posting. It is bounded (825,000 hands total) and exploratory; it is not a 30M/cabinet service run.
- **Award separation (benchmark).** `base_paid_no_bonus + jackpot_bonus_paid` are the opening paytable and progressive-pool premium (including Kent). `take_half_paid` is TAKE HALF credited during a chain. `double_up_at_risk_net` is terminal cashouts minus opening awards, excluding banked TAKE HALF. `total_paid = base + jackpot + take_half + double_up_at_risk_net`; the same identity holds with `double_up_net = take_half_paid + double_up_at_risk_net` and all 24 strategy rows satisfy it.
- **Award separation (live service).** `base_draw_awards + jackpot_draw_awards = opening DRAW awards`, where `jackpot_draw_awards` are DRAW awards whose receipt reported `JackpotWon > 0` (the DTO does not split a replaced jackpot award into nominal base and premium). `take_half_awards` is TAKE HALF; `double_up_net = take_half_awards + terminal double-up cashouts - opening DRAW awards on hands that opened a board`. Every case asserts `base + jackpot + double_up_net == total_paid == take_half + direct cashouts + double-up cashouts`.
- **Peak exposure (per hand).** Largest unsettled award (credits owed before terminal settlement) from the DRAW win through every double-up, SWITCH and TAKE HALF step; 0 for a hand with no win. P95/P99 are exact nearest-rank percentiles over all sampled hands (zeros included) — not estimates and not only over chains.
- **Chain length.** Number of double-up guesses resolved in one opened chain. Mean = total guesses / opened chains; max is over all histories (service) or seeds (benchmark).
- **Worst machine drawdown.** Largest peak-to-trough decline of cumulative cabinet net (debits minus realized awards): across the strategy's hand sequence with seeds concatenated in seed order for the benchmark, and the worst single independent history for the service validation. It is measured from reconciled postings, not from a balance snapshot.
- **Pending awards.** End-of-history outstanding `ActiveRounds.OutstandingAward` sum. Every history and benchmark hand settles atomically; all values are `0` and the service sampler throws if a history ends with any pending award.
- **Exact remaining-deck probability and ties.** `Lucky5DoubleUpEngine.MeasureGuessProbabilities(dealer, visibleCards, options)` removes the dealer and every visible/revealed card from the standard 52-card deck and returns exact `RemainingCards`, `BigWinCards`, `SmallWinCards`, `TieCards`. Auto-win cards (5♠, or Aces under the Ace-safety rule) count in both win branches and never as ties. `MeasureRemainingDeckProbabilities(dealer, remainingCards, options)` applies the same predicate to an explicit multiset and preserves duplicates. `ClassifyGuess` returns `Win`, `Tie` or `Lose`: equal ranks with no automatic win are ties and remain **losses** in live `ResolveGuess`. `LossCards(branch) = RemainingCards - WinCards(branch) - TieCards`. The sampler records the standard-deck model at each guess using only cards visible at that moment (`seen`: current dealer, earlier challengers and switched dealers); it never reads unrevealed deck cards. In the live service it also records `session_deck_*`: exact counts from the remaining multiset of the actual engine session deck after removing one copy of each revealed card (order never read). Production `MachinePolicy` pressure/recovery decks can remove Aces or 5♠ and duplicate middle ranks, so the actual remaining multiset can differ from standard 52 minus visible cards; `modified_session_deck_guesses` counts those guesses. `modeled_*` pools standard-deck counts, `session_deck_*` pools actual-remaining-deck counts, and `observed_*` rates are actual guess outcomes.

## 1. Signed fixed-RNG benchmark — 30,000,000 hands per cabinet

### 1.1 Cabinet-wide settlement separation (all 8 strategy arms and all 30M hands per cabinet)

| Cabinet | Hands | Debits | Base paid | Jackpot paid | TAKE HALF paid | Double-up at-risk net | Total paid | Pending | Identity |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 1 — Hamra 2.5K | 30,000,000 | 150,000,000,000 | 125,169,380,000 | 72,027,483,309 | 30,235,786,451 | 144,189,826,497 | 371,622,476,257 | 0 | ok |
| 2 — Beirut 5K | 30,000,000 | 300,000,000,000 | 250,513,420,000 | 59,662,595,057 | 49,454,053,651 | 245,738,895,842 | 605,368,964,550 | 0 | ok |
| 3 — VIP 10K | 30,000,000 | 600,000,000,000 | 500,270,600,000 | 46,175,694,232 | 87,182,590,782 | 447,567,536,049 | 1,081,196,421,063 | 0 | ok |

Wallet settlement is **not** modelled by this fast benchmark; see §2 for actual `WalletLedger` reconciliation on the production `GameService` path.

### 1.2 Strategy RTP and settlement split (3,750,000 hands per strategy per cabinet)

#### Cabinet 1 — Hamra 2.5K (`min_bet=2,500`, `close_threshold=10,000,000`)

| Strategy | Hands | Base RTP | Total RTP | 95% CI (total) | TAKE HALF | DU at-risk net | Total paid | Pending |
| --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: |
| collect-only | 3,750,000 | 89.56% | 141.01% | [139.07%, 142.95%] | 0 | 0 | 26,439,480,836 | 0 |
| normal-mixed | 3,750,000 | 89.25% | 177.07% | [174.41%, 179.73%] | 0 | 6,982,825,097 | 33,201,193,351 | 0 |
| strongest-legal | 3,750,000 | 89.70% | 369.40% | [364.28%, 374.53%] | 523,944,436 | 42,318,346,407 | 69,262,633,532 | 0 |
| ordinary-double-up | 3,750,000 | 89.32% | 214.60% | [211.23%, 217.96%] | 0 | 13,910,022,945 | 40,236,787,622 | 0 |
| aggressive-double-up | 3,750,000 | 89.43% | 648.94% | [640.35%, 657.53%] | 0 | 95,366,423,694 | 121,676,727,332 | 0 |
| take-half-every-eligible | 3,750,000 | 89.13% | 223.52% | [220.47%, 226.57%] | 29,711,842,015 | -14,387,791,646 | 41,909,976,931 | 0 |
| auto-hold | 3,750,000 | 89.47% | 140.76% | [138.84%, 142.69%] | 0 | 0 | 26,393,303,309 | 0 |
| manual-override | 3,750,000 | 41.72% | 66.68% | [65.23%, 68.13%] | 0 | 0 | 12,502,373,344 | 0 |

#### Cabinet 2 — Beirut 5K (`min_bet=5,000`, `close_threshold=20,000,000`)

| Strategy | Hands | Base RTP | Total RTP | 95% CI (total) | TAKE HALF | DU at-risk net | Total paid | Pending |
| --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: |
| collect-only | 3,750,000 | 89.68% | 111.25% | [110.22%, 112.28%] | 0 | 0 | 41,718,901,743 | 0 |
| normal-mixed | 3,750,000 | 89.49% | 140.66% | [139.24%, 142.08%] | 0 | 11,283,272,708 | 52,745,675,575 | 0 |
| strongest-legal | 3,750,000 | 89.25% | 294.84% | [291.65%, 298.03%] | 870,857,240 | 68,365,788,365 | 110,564,196,768 | 0 |
| ordinary-double-up | 3,750,000 | 89.48% | 170.08% | [168.34%, 171.82%] | 0 | 22,368,489,330 | 63,779,459,076 | 0 |
| aggressive-double-up | 3,750,000 | 89.34% | 556.97% | [550.93%, 563.01%] | 0 | 167,251,514,665 | 208,863,049,404 | 0 |
| take-half-every-eligible | 3,750,000 | 89.37% | 177.29% | [175.55%, 179.02%] | 48,583,196,411 | -23,530,169,226 | 66,482,861,435 | 0 |
| auto-hold | 3,750,000 | 89.66% | 111.11% | [110.10%, 112.11%] | 0 | 0 | 41,664,438,660 | 0 |
| manual-override | 3,750,000 | 41.76% | 52.13% | [51.42%, 52.85%] | 0 | 0 | 19,550,381,889 | 0 |

#### Cabinet 3 — VIP 10K (`min_bet=10,000`, `close_threshold=40,000,000`)

| Strategy | Hands | Base RTP | Total RTP | 95% CI (total) | TAKE HALF | DU at-risk net | Total paid | Pending |
| --- | ---: | ---: | ---: | --- | ---: | ---: | ---: | ---: |
| collect-only | 3,750,000 | 89.05% | 97.03% | [96.46%, 97.59%] | 0 | 0 | 72,770,787,004 | 0 |
| normal-mixed | 3,750,000 | 89.66% | 124.52% | [123.66%, 125.38%] | 0 | 19,840,335,719 | 93,389,665,526 | 0 |
| strongest-legal | 3,750,000 | 89.51% | 264.33% | [262.26%, 266.41%] | 1,765,965,944 | 123,332,121,342 | 198,251,002,544 | 0 |
| ordinary-double-up | 3,750,000 | 89.29% | 149.75% | [148.72%, 150.79%] | 0 | 39,089,210,725 | 112,316,259,226 | 0 |
| aggressive-double-up | 3,750,000 | 89.21% | 506.02% | [501.56%, 510.48%] | 0 | 306,343,281,173 | 379,517,002,920 | 0 |
| take-half-every-eligible | 3,750,000 | 89.14% | 156.36% | [155.32%, 157.39%] | 85,416,624,838 | -41,037,412,910 | 117,266,746,014 | 0 |
| auto-hold | 3,750,000 | 89.30% | 97.50% | [96.92%, 98.09%] | 0 | 0 | 73,127,495,418 | 0 |
| manual-override | 3,750,000 | 41.86% | 46.08% | [45.67%, 46.49%] | 0 | 0 | 34,557,462,411 | 0 |

### 1.3 Strategy double-up, liability and chain statistics

#### Cabinet 1 — Hamra 2.5K

| Strategy | Chains | Guesses | Step wins | Step ties | Step losses | Max chain | Mean chain | Mean peak exposure | P95 exposure | P99 exposure | Max exposure | Worst drawdown | Pending |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect-only | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 7,051 | 15,000 | 50,000 | 9,999,999 | 7,690,744,836 | 0 |
| normal-mixed | 446,399 | 446,399 | 343,416 | 23,607 | 79,376 | 1 | 1.000000 | 9,679 | 30,000 | 70,000 | 19,999,998 | 14,451,933,351 | 0 |
| strongest-legal | 895,963 | 1,623,585 | 1,311,770 | 83,818 | 227,997 | 2 | 1.812112 | 21,828 | 60,000 | 200,000 | 79,999,992 | 50,512,703,532 | 0 |
| ordinary-double-up | 893,792 | 893,792 | 687,275 | 47,330 | 159,187 | 1 | 1.000000 | 12,385 | 30,000 | 100,000 | 19,999,998 | 21,486,877,622 | 0 |
| aggressive-double-up | 893,974 | 2,489,381 | 1,889,679 | 131,423 | 468,279 | 4 | 2.784623 | 44,613 | 160,000 | 464,000 | 19,999,998 | 102,926,822,332 | 0 |
| take-half-every-eligible | 892,807 | 2,095,973 | 1,592,736 | 111,616 | 391,621 | 3 | 2.347622 | 7,090 | 15,000 | 50,000 | 10,000,000 | 23,160,341,931 | 0 |
| auto-hold | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 7,038 | 15,000 | 50,000 | 9,999,999 | 7,645,369,309 | 0 |
| manual-override | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 3,334 | 15,000 | 25,000 | 9,999,999 | 17,122,998 | 0 |

#### Cabinet 2 — Beirut 5K

| Strategy | Chains | Guesses | Step wins | Step ties | Step losses | Max chain | Mean chain | Mean peak exposure | P95 exposure | P99 exposure | Max exposure | Worst drawdown | Pending |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect-only | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 11,125 | 30,000 | 100,000 | 9,999,999 | 4,231,898,125 | 0 |
| normal-mixed | 447,695 | 447,695 | 344,396 | 23,993 | 79,306 | 1 | 1.000000 | 15,316 | 60,000 | 140,000 | 19,999,998 | 15,245,975,575 | 0 |
| strongest-legal | 893,887 | 1,620,221 | 1,309,308 | 83,810 | 227,103 | 2 | 1.812557 | 35,069 | 120,000 | 400,000 | 57,788,800 | 73,064,216,768 | 0 |
| ordinary-double-up | 893,037 | 893,037 | 686,167 | 47,187 | 159,683 | 1 | 1.000000 | 19,547 | 60,000 | 200,000 | 19,999,998 | 26,279,739,076 | 0 |
| aggressive-double-up | 893,240 | 2,490,428 | 1,891,769 | 131,078 | 467,581 | 4 | 2.788084 | 77,418 | 320,000 | 800,000 | 39,999,996 | 171,363,119,404 | 0 |
| take-half-every-eligible | 893,541 | 2,098,152 | 1,594,529 | 110,430 | 393,193 | 3 | 2.348132 | 11,048 | 30,000 | 100,000 | 10,000,000 | 28,983,211,435 | 0 |
| auto-hold | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 11,111 | 30,000 | 100,000 | 9,999,999 | 4,166,788,660 | 0 |
| manual-override | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 5,213 | 30,000 | 50,000 | 9,999,999 | 15,673,999 | 0 |

#### Cabinet 3 — VIP 10K

| Strategy | Chains | Guesses | Step wins | Step ties | Step losses | Max chain | Mean chain | Mean peak exposure | P95 exposure | P99 exposure | Max exposure | Worst drawdown | Pending |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect-only | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 19,406 | 60,000 | 200,000 | 10,000,000 | 49,703,569 | 0 |
| normal-mixed | 447,024 | 447,024 | 343,725 | 23,816 | 79,483 | 1 | 1.000000 | 27,153 | 120,000 | 280,000 | 20,000,000 | 18,391,323,326 | 0 |
| strongest-legal | 896,211 | 1,624,054 | 1,312,211 | 84,013 | 227,830 | 2 | 1.812134 | 62,601 | 240,000 | 800,000 | 159,999,984 | 123,251,062,544 | 0 |
| ordinary-double-up | 891,385 | 891,385 | 684,956 | 47,503 | 158,926 | 1 | 1.000000 | 34,503 | 120,000 | 400,000 | 20,000,000 | 37,316,859,226 | 0 |
| aggressive-double-up | 893,116 | 2,485,409 | 1,885,121 | 131,675 | 468,613 | 4 | 2.782851 | 140,596 | 640,000 | 1,600,000 | 79,999,992 | 304,517,922,920 | 0 |
| take-half-every-eligible | 892,636 | 2,095,486 | 1,592,742 | 110,725 | 392,019 | 3 | 2.347526 | 19,437 | 60,000 | 200,000 | 10,000,000 | 42,266,986,014 | 0 |
| auto-hold | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 19,501 | 60,000 | 200,000 | 10,000,000 | 55,041,823 | 0 |
| manual-override | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 9,215 | 60,000 | 100,000 | 10,000,000 | 13,540,999 | 0 |

### 1.4 Exact remaining-deck probability and tie accounting (benchmark)

Modeled rates pool the exact per-guess remaining-deck counts for the selected Big/Small branch; observed rates are actual resolved guesses (ties are losses in live play). `Avg Big wins` / `Avg Small wins` are exact remaining-card win counts per guess for each branch; auto-win cards appear in both.

#### Cabinet 1 — Hamra 2.5K

| Strategy | Modeled guesses | Chosen Big | Chosen Small | Modeled win | Modeled tie | Modeled loss | Observed win | Observed tie | Observed loss | Avg remaining | Avg Big wins | Avg Small wins | Avg tie cards |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect-only | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| normal-mixed | 446,399 | 239,804 | 206,595 | 76.93% | 5.32% | 17.75% | 76.93% | 5.29% | 17.78% | 51.000 | 28.574 | 28.247 | 2.711 |
| strongest-legal | 1,623,585 | 955,207 | 668,378 | 80.83% | 5.16% | 14.01% | 80.79% | 5.16% | 14.04% | 50.202 | 29.069 | 28.208 | 2.589 |
| ordinary-double-up | 893,792 | 481,578 | 412,214 | 76.90% | 5.32% | 17.79% | 76.89% | 5.30% | 17.81% | 51.000 | 28.612 | 28.198 | 2.711 |
| aggressive-double-up | 2,489,381 | 1,362,625 | 1,126,756 | 75.92% | 5.29% | 18.79% | 75.91% | 5.28% | 18.81% | 49.838 | 28.295 | 27.838 | 2.639 |
| take-half-every-eligible | 2,095,973 | 1,144,949 | 951,024 | 76.02% | 5.29% | 18.69% | 75.99% | 5.33% | 18.68% | 50.180 | 28.457 | 28.022 | 2.657 |
| auto-hold | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| manual-override | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |

#### Cabinet 2 — Beirut 5K

| Strategy | Modeled guesses | Chosen Big | Chosen Small | Modeled win | Modeled tie | Modeled loss | Observed win | Observed tie | Observed loss | Avg remaining | Avg Big wins | Avg Small wins | Avg tie cards |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect-only | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| normal-mixed | 447,695 | 241,008 | 206,687 | 76.90% | 5.31% | 17.79% | 76.93% | 5.36% | 17.71% | 51.000 | 28.614 | 28.216 | 2.710 |
| strongest-legal | 1,620,221 | 952,240 | 667,981 | 80.83% | 5.16% | 14.01% | 80.81% | 5.17% | 14.02% | 50.201 | 29.043 | 28.210 | 2.590 |
| ordinary-double-up | 893,037 | 481,282 | 411,755 | 76.88% | 5.32% | 17.80% | 76.84% | 5.28% | 17.88% | 51.000 | 28.604 | 28.179 | 2.713 |
| aggressive-double-up | 2,490,428 | 1,364,085 | 1,126,343 | 75.92% | 5.29% | 18.78% | 75.96% | 5.26% | 18.78% | 49.837 | 28.308 | 27.838 | 2.638 |
| take-half-every-eligible | 2,098,152 | 1,146,065 | 952,087 | 76.02% | 5.30% | 18.69% | 76.00% | 5.26% | 18.74% | 50.179 | 28.444 | 28.027 | 2.657 |
| auto-hold | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| manual-override | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |

#### Cabinet 3 — VIP 10K

| Strategy | Modeled guesses | Chosen Big | Chosen Small | Modeled win | Modeled tie | Modeled loss | Observed win | Observed tie | Observed loss | Avg remaining | Avg Big wins | Avg Small wins | Avg tie cards |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect-only | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| normal-mixed | 447,024 | 240,154 | 206,870 | 76.86% | 5.32% | 17.82% | 76.89% | 5.33% | 17.78% | 51.000 | 28.555 | 28.236 | 2.713 |
| strongest-legal | 1,624,054 | 953,968 | 670,086 | 80.83% | 5.16% | 14.01% | 80.80% | 5.17% | 14.03% | 50.202 | 29.042 | 28.219 | 2.590 |
| ordinary-double-up | 891,385 | 480,820 | 410,565 | 76.90% | 5.32% | 17.79% | 76.84% | 5.33% | 17.83% | 51.000 | 28.616 | 28.195 | 2.711 |
| aggressive-double-up | 2,485,409 | 1,361,073 | 1,124,336 | 75.92% | 5.29% | 18.79% | 75.85% | 5.30% | 18.85% | 49.838 | 28.305 | 27.845 | 2.638 |
| take-half-every-eligible | 2,095,486 | 1,144,976 | 950,510 | 76.02% | 5.30% | 18.69% | 76.01% | 5.28% | 18.71% | 50.179 | 28.457 | 28.018 | 2.657 |
| auto-hold | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| manual-override | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |

### 1.5 All 32 hold masks (benchmark, no-bonus base RTP)

| Mask | Bits | Held | Cab 1 hands | Cab 1 RTP | Cab 2 hands | Cab 2 RTP | Cab 3 hands | Cab 3 RTP |
| ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 0 | `00000` | 0 | 937,504 | 22.32% | 937,504 | 22.54% | 937,504 | 22.31% |
| 1 | `00001` | 1 | 937,504 | 22.50% | 937,504 | 22.36% | 937,504 | 22.14% |
| 2 | `00010` | 1 | 937,504 | 22.48% | 937,504 | 22.49% | 937,504 | 22.30% |
| 3 | `00011` | 2 | 937,504 | 22.17% | 937,504 | 22.23% | 937,504 | 22.08% |
| 4 | `00100` | 1 | 937,504 | 22.32% | 937,504 | 22.24% | 937,504 | 22.43% |
| 5 | `00101` | 2 | 937,504 | 22.31% | 937,504 | 22.20% | 937,504 | 22.22% |
| 6 | `00110` | 2 | 937,504 | 22.46% | 937,504 | 22.71% | 937,504 | 22.24% |
| 7 | `00111` | 3 | 937,504 | 22.62% | 937,504 | 22.43% | 937,504 | 22.08% |
| 8 | `01000` | 1 | 937,504 | 22.33% | 937,504 | 22.39% | 937,504 | 22.44% |
| 9 | `01001` | 2 | 937,504 | 22.27% | 937,504 | 22.28% | 937,504 | 22.33% |
| 10 | `01010` | 2 | 937,504 | 22.25% | 937,504 | 22.28% | 937,504 | 22.38% |
| 11 | `01011` | 3 | 937,504 | 22.55% | 937,504 | 22.28% | 937,504 | 22.38% |
| 12 | `01100` | 2 | 937,504 | 22.31% | 937,504 | 22.63% | 937,504 | 22.37% |
| 13 | `01101` | 3 | 937,504 | 22.08% | 937,504 | 22.19% | 937,504 | 22.26% |
| 14 | `01110` | 3 | 937,504 | 22.44% | 937,504 | 22.55% | 937,504 | 22.24% |
| 15 | `01111` | 4 | 937,504 | 22.27% | 937,504 | 22.10% | 937,504 | 22.22% |
| 16 | `10000` | 1 | 937,496 | 22.42% | 937,496 | 22.33% | 937,496 | 22.53% |
| 17 | `10001` | 2 | 937,496 | 22.26% | 937,496 | 22.36% | 937,496 | 22.56% |
| 18 | `10010` | 2 | 937,496 | 22.43% | 937,496 | 22.46% | 937,496 | 22.03% |
| 19 | `10011` | 3 | 937,496 | 22.55% | 937,496 | 22.42% | 937,496 | 22.62% |
| 20 | `10100` | 2 | 937,496 | 22.54% | 937,496 | 22.23% | 937,496 | 22.38% |
| 21 | `10101` | 3 | 937,496 | 22.40% | 937,496 | 22.44% | 937,496 | 22.10% |
| 22 | `10110` | 3 | 937,496 | 22.29% | 937,496 | 22.39% | 937,496 | 22.22% |
| 23 | `10111` | 4 | 937,496 | 22.54% | 937,496 | 22.38% | 937,496 | 22.05% |
| 24 | `11000` | 2 | 937,496 | 22.21% | 937,496 | 22.18% | 937,496 | 22.41% |
| 25 | `11001` | 3 | 937,496 | 22.41% | 937,496 | 22.46% | 937,496 | 22.61% |
| 26 | `11010` | 3 | 937,496 | 22.47% | 937,496 | 22.44% | 937,496 | 22.49% |
| 27 | `11011` | 4 | 937,496 | 22.39% | 937,496 | 22.28% | 937,496 | 22.26% |
| 28 | `11100` | 3 | 937,496 | 22.40% | 937,496 | 22.57% | 937,496 | 22.57% |
| 29 | `11101` | 4 | 937,496 | 22.21% | 937,496 | 22.72% | 937,496 | 22.56% |
| 30 | `11110` | 4 | 937,496 | 22.49% | 937,496 | 22.15% | 937,496 | 22.30% |
| 31 | `11111` | 5 | 937,496 | 22.25% | 937,496 | 22.26% | 937,496 | 22.21% |

Mask counts differ by at most 8 hands from the 937,500 mean because each seed restarts its `h & 31` assignment over a non-multiple of 32 hands. Mask RTP spread per cabinet: cab 1 22.08%–22.62%; cab 2 22.10%–22.72%; cab 3 22.03%–22.62%.

### 1.6 Service-agreement checks inside the signed benchmark

Each cabinet ran 200 live `GameService` hands for `Collect` and for `Mixed` (with TAKE HALF when eligible) on deterministic agreement seeds; both must end with zero pending liability.

| Cabinet | Check | Debits | Paid | RTP | Pending | TAKE HALF | DU net | Max chain | P95 exposure | P99 exposure | Worst drawdown | Modeled guesses | Guess W/T/L | Ledger postings |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- | ---: |
| 1 | Collect | 996,337 | 356,727 | 35.80% | 0 | 0 | 0 | 0 | 10,535 | 18,011 | 44,917 | 0 | 0/0/0 | 456 |
| 1 | Mixed + TAKE HALF | 991,949 | 1,478,250 | 149.02% | 0 | 115,863 | 7,287 | 1 | 10,406 | 31,475 | 1,110,800 | 27 | 18/2/7 | 476 |
| 2 | Collect | 1,973,337 | 713,337 | 36.15% | 0 | 0 | 0 | 0 | 10,563 | 33,725 | 270,000 | 0 | 0/0/0 | 444 |
| 2 | Mixed + TAKE HALF | 1,967,724 | 1,661,974 | 84.46% | 0 | 148,262 | 80,048 | 1 | 12,968 | 27,814 | 1,066,800 | 31 | 23/4/4 | 490 |
| 3 | Collect | 3,867,076 | 1,125,716 | 29.11% | 0 | 0 | 0 | 0 | 35,520 | 60,174 | 159,392 | 0 | 0/0/0 | 458 |
| 3 | Mixed + TAKE HALF | 3,873,817 | 1,683,579 | 43.46% | 0 | 244,879 | 204,139 | 1 | 40,740 | 74,220 | 94,170 | 20 | 19/0/1 | 484 |

## 2. Bounded live `GameService` validation (825,000 reconciled hands)

- **Design:** 50 independent histories per cabinet × strategy, 500 hands per history, three seeded in-memory cabinets (Hamra/Beirut/VIP) and 11 strategies (`collect`, `mixed`, `ace`, `ace-split`, `aggressive`, `aggressive-split`, `visible`, `auto-hold`, `manual-override`, `ordinary-double-up`, `take-half`). Total `825,000` hands in `1,650` histories, elapsed `151.568s` with 8 workers (`5,443` reconciled hands/s aggregate; a single-worker pilot measured about 680 hands/s).
- **Throughput and why 30M/cabinet was not run through the service:** at the measured single-worker rate, 90M reconciled service hands would take roughly 37 hours; even at the 8-worker aggregate rate it is multiple hours, before adding the full Phase A strategy matrix. The signed 30M/cabinet fixed-RNG benchmark supplies the large-sample coverage; this service validation supplies production-path ledger/wallet, chain, exposure and exact-probability evidence.
- **Result:** every history reconciled (`wallet_ledger_reconciled = true` for all 33 cases), every case ends with `pending_awards = 0`, all award identities hold, and every wallet+ledger+machine identity holds. The output directory contains the full per-history `histories.csv` (frozen schema), `liability.csv` (extended columns), `intervals.csv`, `manifest.json` and `extended-report.json`.
- **Caution:** with only 25,000 hands per case and adaptive `MachinePolicy` scaling plus jackpots/double-up, these exploratory RTPs are highly variable (for example `collect` ranges across cabinets in this sample). They are not policy estimates and **no 80% RTP claim** is made from them.

### 2.1 Wallet/ledger reconciliation by cabinet

| Cabinet | Histories | Hands | Debits | Paid | Cash in | Cash out | Closing wallet | Closing machine | Ledger postings | Pending | Unreconciled cases |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1 | 550 | 275,000 | 1,367,197,353 | 1,286,083,853 | 622,200,000 | 152,120,892 | 549,529,920,892 | 388,965,608 | 659,355 | 0 | 0 |
| 2 | 550 | 275,000 | 2,715,780,708 | 1,870,599,331 | 1,267,200,000 | 47,776,512 | 548,780,576,512 | 374,242,111 | 662,169 | 0 | 0 |
| 3 | 550 | 275,000 | 5,373,403,161 | 3,402,992,430 | 2,481,400,000 | 44,052,832 | 547,562,652,832 | 466,936,437 | 666,749 | 0 | 0 |

### 2.2 Service RTP and settlement split (25,000 hands per cabinet/strategy unless noted)

#### Cabinet 1

| Strategy | Histories | Hands | Debits | Base draw | Jackpot draw | TAKE HALF | DU net | Total paid | RTP (exploratory) | Pending | Reconciled |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| collect | 50 | 25,000 | 124,152,171 | 35,060,909 | 39,910,000 | 0 | 0 | 74,970,909 | 60.39% | 0 | ok |
| mixed | 50 | 25,000 | 124,138,412 | 34,752,182 | 40,722,200 | 17,974,999 | 10,723,119 | 86,197,501 | 69.44% | 0 | ok |
| ace | 50 | 25,000 | 124,108,708 | 34,777,662 | 40,327,000 | 0 | 7,053,804 | 82,158,466 | 66.20% | 0 | ok |
| ace-split | 50 | 25,000 | 124,138,462 | 34,904,340 | 40,277,000 | 3,042,487 | 3,042,627 | 78,223,967 | 63.01% | 0 | ok |
| aggressive | 50 | 25,000 | 124,913,260 | 27,197,027 | 44,199,000 | 0 | 266,396,953 | 337,792,980 | 270.42% | 0 | ok |
| aggressive-split | 50 | 25,000 | 124,456,367 | 33,207,682 | 40,440,200 | 96,859,310 | 47,959,834 | 121,607,716 | 97.71% | 0 | ok |
| visible | 50 | 25,000 | 124,757,380 | 27,724,538 | 46,219,400 | 117,005,637 | 105,696,889 | 179,640,827 | 143.99% | 0 | ok |
| auto-hold | 50 | 25,000 | 124,152,171 | 35,060,909 | 39,910,000 | 0 | 0 | 74,970,909 | 60.39% | 0 | ok |
| manual-override | 50 | 25,000 | 123,694,027 | 19,775,630 | 9,179,400 | 0 | 0 | 28,955,030 | 23.41% | 0 | ok |
| ordinary-double-up | 50 | 25,000 | 124,338,074 | 33,738,354 | 39,753,200 | 0 | 34,086,056 | 107,577,610 | 86.52% | 0 | ok |
| take-half | 50 | 25,000 | 124,348,321 | 33,499,349 | 40,440,200 | 84,696,864 | 40,048,389 | 113,987,938 | 91.67% | 0 | ok |

#### Cabinet 2

| Strategy | Histories | Hands | Debits | Base draw | Jackpot draw | TAKE HALF | DU net | Total paid | RTP (exploratory) | Pending | Reconciled |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| collect | 50 | 25,000 | 245,761,406 | 77,143,524 | 39,583,600 | 0 | 0 | 116,727,124 | 47.50% | 0 | ok |
| mixed | 50 | 25,000 | 246,324,581 | 75,804,051 | 42,216,800 | 30,274,281 | 18,136,834 | 136,157,685 | 55.28% | 0 | ok |
| ace | 50 | 25,000 | 246,244,653 | 76,556,930 | 38,638,000 | 0 | 10,414,725 | 125,609,655 | 51.01% | 0 | ok |
| ace-split | 50 | 25,000 | 246,088,518 | 77,193,493 | 38,397,000 | 5,258,362 | 5,258,435 | 120,848,928 | 49.11% | 0 | ok |
| aggressive | 50 | 25,000 | 249,736,032 | 56,007,002 | 39,409,600 | 0 | 321,509,774 | 416,926,376 | 166.95% | 0 | ok |
| aggressive-split | 50 | 25,000 | 247,246,567 | 69,250,049 | 40,147,000 | 151,886,803 | 77,258,110 | 186,655,159 | 75.49% | 0 | ok |
| visible | 50 | 25,000 | 248,910,219 | 55,495,215 | 43,017,600 | 149,546,642 | 145,030,796 | 243,543,611 | 97.84% | 0 | ok |
| auto-hold | 50 | 25,000 | 245,761,406 | 77,143,524 | 39,583,600 | 0 | 0 | 116,727,124 | 47.50% | 0 | ok |
| manual-override | 50 | 25,000 | 245,046,881 | 39,508,761 | 8,212,800 | 0 | 0 | 47,721,561 | 19.47% | 0 | ok |
| ordinary-double-up | 50 | 25,000 | 247,421,254 | 70,561,260 | 43,452,200 | 0 | 63,580,150 | 177,593,610 | 71.78% | 0 | ok |
| take-half | 50 | 25,000 | 247,239,191 | 70,371,246 | 44,662,000 | 135,468,196 | 67,055,252 | 182,088,498 | 73.65% | 0 | ok |

#### Cabinet 3

| Strategy | Histories | Hands | Debits | Base draw | Jackpot draw | TAKE HALF | DU net | Total paid | RTP (exploratory) | Pending | Reconciled |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| collect | 50 | 25,000 | 483,783,559 | 178,509,585 | 27,169,800 | 0 | 0 | 205,679,385 | 42.51% | 0 | ok |
| mixed | 50 | 25,000 | 485,563,956 | 180,106,388 | 28,248,000 | 48,236,876 | 27,065,798 | 235,420,186 | 48.48% | 0 | ok |
| ace | 50 | 25,000 | 485,508,480 | 176,437,211 | 29,444,000 | 0 | 17,821,507 | 223,702,718 | 46.08% | 0 | ok |
| ace-split | 50 | 25,000 | 485,016,587 | 178,431,772 | 27,394,800 | 8,666,998 | 8,667,001 | 214,493,573 | 44.22% | 0 | ok |
| aggressive | 50 | 25,000 | 499,493,136 | 129,600,182 | 39,482,200 | 0 | 617,988,882 | 787,071,264 | 157.57% | 0 | ok |
| aggressive-split | 50 | 25,000 | 490,070,947 | 164,519,982 | 31,787,800 | 271,334,042 | 140,769,350 | 337,077,132 | 68.78% | 0 | ok |
| visible | 50 | 25,000 | 496,446,110 | 128,348,071 | 45,761,400 | 275,856,381 | 290,862,596 | 464,972,067 | 93.66% | 0 | ok |
| auto-hold | 50 | 25,000 | 483,783,559 | 178,509,585 | 27,169,800 | 0 | 0 | 205,679,385 | 42.51% | 0 | ok |
| manual-override | 50 | 25,000 | 484,108,682 | 87,523,574 | 6,639,000 | 0 | 0 | 94,162,574 | 19.45% | 0 | ok |
| ordinary-double-up | 50 | 25,000 | 490,186,780 | 170,737,665 | 31,401,400 | 0 | 110,316,271 | 312,455,336 | 63.74% | 0 | ok |
| take-half | 50 | 25,000 | 489,441,365 | 170,634,402 | 32,407,600 | 235,277,140 | 119,236,808 | 322,278,810 | 65.85% | 0 | ok |

### 2.3 Service double-up liability and chain statistics

#### Cabinet 1

| Strategy | Chains | Guesses | Step wins | Step ties | Step losses | Max chain | Mean chain | Mean exposure | P95 exposure | P99 exposure | Max exposure | Worst drawdown | Pending |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 2,998.84 | 6,660 | 17,605 | 1,758,400 | 1,889,300 | 0 |
| mixed | 3,009 | 3,009 | 2,298 | 162 | 549 | 1 | 1.000000 | 3,019.01 | 6,621 | 17,616 | 1,758,400 | 2,918,575 | 0 |
| ace | 6,018 | 395 | 395 | 0 | 0 | 1 | 0.065636 | 3,286.34 | 7,500 | 18,332 | 2,528,000 | 2,583,750 | 0 |
| ace-split | 6,018 | 404 | 404 | 0 | 0 | 1 | 0.067132 | 3,007.26 | 6,651 | 17,525 | 1,758,400 | 1,951,750 | 0 |
| aggressive | 5,936 | 15,705 | 11,397 | 1,168 | 3,140 | 4 | 2.645721 | 18,406.68 | 40,000 | 145,600 | 19,158,400 | 23,003,368 | 0 |
| aggressive-split | 6,049 | 16,361 | 12,115 | 1,063 | 3,183 | 4 | 2.704745 | 2,970.87 | 6,666 | 16,406 | 1,758,400 | 6,324,575 | 0 |
| visible | 6,017 | 16,800 | 12,911 | 1,120 | 2,769 | 4 | 2.792089 | 4,803.48 | 20,000 | 35,700 | 1,758,400 | 7,629,638 | 0 |
| auto-hold | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 2,998.84 | 6,660 | 17,605 | 1,758,400 | 1,889,300 | 0 |
| manual-override | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 1,158.20 | 4,926 | 11,205 | 1,206,400 | 1,201,400 | 0 |
| ordinary-double-up | 6,049 | 6,049 | 4,601 | 378 | 1,070 | 1 | 1.000000 | 5,091.21 | 12,564 | 31,234 | 3,136,000 | 4,198,400 | 0 |
| take-half | 6,054 | 14,001 | 10,395 | 864 | 2,742 | 3 | 2.312686 | 2,957.64 | 6,502 | 16,406 | 1,758,400 | 5,043,129 | 0 |

#### Cabinet 2

| Strategy | Chains | Guesses | Step wins | Step ties | Step losses | Max chain | Mean chain | Mean exposure | P95 exposure | P99 exposure | Max exposure | Worst drawdown | Pending |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 4,669.08 | 14,755 | 39,240 | 1,408,000 | 2,180,284 | 0 |
| mixed | 3,003 | 3,003 | 2,277 | 191 | 535 | 1 | 1.000000 | 4,720.85 | 14,466 | 38,540 | 1,707,200 | 4,076,449 | 0 |
| ace | 6,003 | 426 | 426 | 0 | 0 | 1 | 0.070965 | 5,024.39 | 17,547 | 43,890 | 2,816,000 | 2,806,000 | 0 |
| ace-split | 6,013 | 433 | 433 | 0 | 0 | 1 | 0.072011 | 4,623.62 | 14,710 | 39,180 | 1,408,000 | 2,195,240 | 0 |
| aggressive | 5,985 | 15,716 | 11,326 | 1,177 | 3,213 | 4 | 2.625898 | 24,358.03 | 80,000 | 291,200 | 20,531,200 | 24,639,200 | 0 |
| aggressive-split | 6,029 | 16,664 | 12,522 | 972 | 3,170 | 4 | 2.763974 | 4,425.28 | 13,668 | 36,286 | 1,408,000 | 4,789,250 | 0 |
| visible | 5,937 | 16,631 | 12,788 | 1,064 | 2,779 | 4 | 2.801246 | 7,765.95 | 40,000 | 72,800 | 1,516,000 | 4,609,150 | 0 |
| auto-hold | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 4,669.08 | 14,755 | 39,240 | 1,408,000 | 2,180,284 | 0 |
| manual-override | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 1,908.86 | 9,855 | 22,905 | 1,461,750 | 1,469,497 | 0 |
| ordinary-double-up | 5,987 | 5,987 | 4,549 | 360 | 1,078 | 1 | 1.000000 | 8,112.41 | 26,000 | 68,900 | 3,414,400 | 4,338,808 | 0 |
| take-half | 6,016 | 14,012 | 10,525 | 814 | 2,673 | 3 | 2.329122 | 4,601.36 | 13,522 | 36,150 | 1,707,200 | 4,633,200 | 0 |

#### Cabinet 3

| Strategy | Chains | Guesses | Step wins | Step ties | Step losses | Max chain | Mean chain | Mean exposure | P95 exposure | P99 exposure | Max exposure | Worst drawdown | Pending |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 8,227.18 | 27,606 | 78,960 | 3,127,000 | 3,107,000 | 0 |
| mixed | 2,921 | 2,921 | 2,251 | 170 | 500 | 1 | 1.000000 | 8,334.18 | 27,606 | 77,500 | 3,110,000 | 3,090,000 | 0 |
| ace | 5,893 | 406 | 406 | 0 | 0 | 1 | 0.068895 | 8,948.11 | 34,608 | 84,860 | 3,123,000 | 3,119,400 | 0 |
| ace-split | 5,886 | 407 | 407 | 0 | 0 | 1 | 0.069147 | 8,233.06 | 27,648 | 79,120 | 3,125,000 | 3,105,000 | 0 |
| aggressive | 5,926 | 15,478 | 11,127 | 1,318 | 3,033 | 4 | 2.611880 | 45,618.54 | 160,000 | 592,832 | 43,200,000 | 43,952,832 | 0 |
| aggressive-split | 5,885 | 16,190 | 12,193 | 1,002 | 2,995 | 4 | 2.751062 | 7,962.82 | 28,720 | 74,300 | 3,100,000 | 9,625,500 | 0 |
| visible | 5,891 | 16,523 | 12,716 | 1,070 | 2,737 | 4 | 2.804787 | 14,423.29 | 80,000 | 145,600 | 2,700,000 | 7,212,906 | 0 |
| auto-hold | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 8,227.18 | 27,606 | 78,960 | 3,127,000 | 3,107,000 | 0 |
| manual-override | 0 | 0 | 0 | 0 | 0 | 0 | 0.000000 | 3,766.50 | 19,902 | 47,012 | 1,261,000 | 1,241,000 | 0 |
| ordinary-double-up | 5,892 | 5,892 | 4,521 | 381 | 990 | 1 | 1.000000 | 14,334.67 | 52,000 | 140,694 | 6,188,000 | 6,496,000 | 0 |
| take-half | 5,906 | 13,833 | 10,464 | 834 | 2,535 | 3 | 2.342194 | 8,121.68 | 27,390 | 75,000 | 3,095,000 | 8,217,500 | 0 |

### 2.4 Service exact remaining-deck probability and tie accounting

Two exact models are reported side by side. The **standard-deck model** (`modeled_*`, also used by the fast benchmark) assumes the remaining deck is the standard 52 cards minus visible cards. The **actual session-deck model** (`session_deck_*`) counts the remaining multiset of the live engine session deck after removing one copy of every revealed card. Because production `MachinePolicy` can add/remove cards, `modified_session_deck_guesses` flags guesses whose actual remaining deck differs from the standard remaining deck; those guesses explain why observed live outcomes track `session_deck_*` rather than `modeled_*`.

#### Cabinet 1

| Strategy | Modeled guesses | Chosen Big | Chosen Small | Modeled win | Modeled tie | Modeled loss | Observed win | Observed tie | Observed loss | Avg remaining | Avg Big wins | Avg Small wins | Avg tie cards |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| mixed | 3,009 | 1,587 | 1,422 | 75.40% | 5.41% | 19.18% | 76.37% | 5.38% | 18.25% | 51.000 | 28.199 | 27.779 | 2.761 |
| ace | 395 | 395 | 0 | 100.00% | 0.00% | 0.00% | 100.00% | 0.00% | 0.00% | 51.000 | 51.000 | 51.000 | 0.000 |
| ace-split | 404 | 404 | 0 | 100.00% | 0.00% | 0.00% | 100.00% | 0.00% | 0.00% | 51.000 | 51.000 | 51.000 | 0.000 |
| aggressive | 15,705 | 8,134 | 7,571 | 71.31% | 5.57% | 23.12% | 72.57% | 7.44% | 19.99% | 49.892 | 27.135 | 26.593 | 2.781 |
| aggressive-split | 16,361 | 8,771 | 7,590 | 73.70% | 5.44% | 20.86% | 74.05% | 6.50% | 19.45% | 49.870 | 27.753 | 27.131 | 2.714 |
| visible | 16,800 | 9,081 | 7,719 | 75.54% | 5.44% | 19.02% | 76.85% | 6.67% | 16.48% | 49.467 | 27.167 | 26.892 | 2.693 |
| auto-hold | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| manual-override | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| ordinary-double-up | 6,049 | 3,187 | 2,862 | 74.85% | 5.41% | 19.74% | 76.06% | 6.25% | 17.69% | 51.000 | 28.100 | 27.767 | 2.761 |
| take-half | 14,001 | 7,490 | 6,511 | 73.93% | 5.44% | 20.62% | 74.24% | 6.17% | 19.58% | 50.193 | 27.877 | 27.346 | 2.732 |

Actual engine session-deck remaining multiset (exact; includes any MachinePolicy added/removed/duplicated cards):

| Strategy | Modeled guesses | Modified deck guesses | Modified share | Session win | Session tie | Session loss | Observed win | Observed tie | Observed loss | Session avg remaining | Session avg Big wins | Session avg Small wins | Session avg ties |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| mixed | 3,009 | 2,726 | 90.59% | 76.13% | 5.79% | 18.08% | 76.37% | 5.38% | 18.25% | 50.229 | 27.807 | 27.026 | 2.911 |
| ace | 395 | 334 | 84.56% | 100.00% | 0.00% | 0.00% | 100.00% | 0.00% | 0.00% | 52.557 | 52.557 | 52.557 | 0.000 |
| ace-split | 404 | 339 | 83.91% | 100.00% | 0.00% | 0.00% | 100.00% | 0.00% | 0.00% | 52.525 | 52.525 | 52.525 | 0.000 |
| aggressive | 15,705 | 13,466 | 85.74% | 73.10% | 7.06% | 19.85% | 72.57% | 7.44% | 19.99% | 43.566 | 22.873 | 22.005 | 3.074 |
| aggressive-split | 16,361 | 15,134 | 92.50% | 74.67% | 6.03% | 19.30% | 74.05% | 6.50% | 19.45% | 47.984 | 26.580 | 25.584 | 2.894 |
| visible | 16,800 | 13,257 | 78.91% | 77.18% | 6.37% | 16.46% | 76.85% | 6.67% | 16.48% | 45.196 | 24.153 | 23.645 | 2.878 |
| auto-hold | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| manual-override | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| ordinary-double-up | 6,049 | 5,628 | 93.04% | 76.20% | 6.04% | 17.76% | 76.06% | 6.25% | 17.69% | 48.704 | 26.749 | 26.059 | 2.939 |
| take-half | 14,001 | 12,962 | 92.58% | 74.84% | 6.01% | 19.14% | 74.24% | 6.17% | 19.58% | 48.441 | 26.791 | 25.871 | 2.914 |

#### Cabinet 2

| Strategy | Modeled guesses | Chosen Big | Chosen Small | Modeled win | Modeled tie | Modeled loss | Observed win | Observed tie | Observed loss | Avg remaining | Avg Big wins | Avg Small wins | Avg tie cards |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| mixed | 3,003 | 1,601 | 1,402 | 76.11% | 5.32% | 18.56% | 75.82% | 6.36% | 17.82% | 51.000 | 28.456 | 28.248 | 2.715 |
| ace | 426 | 426 | 0 | 100.00% | 0.00% | 0.00% | 100.00% | 0.00% | 0.00% | 51.000 | 51.000 | 51.000 | 0.000 |
| ace-split | 433 | 433 | 0 | 100.00% | 0.00% | 0.00% | 100.00% | 0.00% | 0.00% | 51.000 | 51.000 | 51.000 | 0.000 |
| aggressive | 15,716 | 8,065 | 7,651 | 70.52% | 5.62% | 23.86% | 72.07% | 7.49% | 20.44% | 49.902 | 26.901 | 26.443 | 2.805 |
| aggressive-split | 16,664 | 9,018 | 7,646 | 74.47% | 5.39% | 20.14% | 75.14% | 5.83% | 19.02% | 49.849 | 27.898 | 27.443 | 2.688 |
| visible | 16,631 | 9,000 | 7,631 | 76.21% | 5.45% | 18.34% | 76.89% | 6.40% | 16.71% | 49.485 | 27.227 | 26.953 | 2.695 |
| auto-hold | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| manual-override | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| ordinary-double-up | 5,987 | 3,173 | 2,814 | 75.29% | 5.41% | 19.30% | 75.98% | 6.01% | 18.01% | 51.000 | 28.213 | 27.782 | 2.760 |
| take-half | 14,012 | 7,458 | 6,554 | 74.55% | 5.38% | 20.07% | 75.11% | 5.81% | 19.08% | 50.186 | 27.943 | 27.779 | 2.700 |

Actual engine session-deck remaining multiset (exact; includes any MachinePolicy added/removed/duplicated cards):

| Strategy | Modeled guesses | Modified deck guesses | Modified share | Session win | Session tie | Session loss | Observed win | Observed tie | Observed loss | Session avg remaining | Session avg Big wins | Session avg Small wins | Session avg ties |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| mixed | 3,003 | 2,842 | 94.64% | 76.84% | 5.59% | 17.57% | 75.82% | 6.36% | 17.82% | 50.900 | 28.665 | 28.033 | 2.846 |
| ace | 426 | 393 | 92.25% | 100.00% | 0.00% | 0.00% | 100.00% | 0.00% | 0.00% | 52.784 | 52.784 | 52.784 | 0.000 |
| ace-split | 433 | 406 | 93.76% | 100.00% | 0.00% | 0.00% | 100.00% | 0.00% | 0.00% | 52.815 | 52.815 | 52.815 | 0.000 |
| aggressive | 15,716 | 13,832 | 88.01% | 72.53% | 7.33% | 20.15% | 72.07% | 7.49% | 20.44% | 42.634 | 22.033 | 21.244 | 3.123 |
| aggressive-split | 16,664 | 14,687 | 88.14% | 75.11% | 5.77% | 19.12% | 75.14% | 5.83% | 19.02% | 49.079 | 27.477 | 26.667 | 2.830 |
| visible | 16,631 | 12,392 | 74.51% | 77.11% | 6.13% | 16.75% | 76.89% | 6.40% | 16.71% | 46.486 | 24.868 | 24.400 | 2.851 |
| auto-hold | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| manual-override | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| ordinary-double-up | 5,987 | 5,465 | 91.28% | 76.09% | 5.84% | 18.07% | 75.98% | 6.01% | 18.01% | 49.926 | 27.590 | 26.800 | 2.918 |
| take-half | 14,012 | 12,593 | 89.87% | 75.28% | 5.79% | 18.93% | 75.11% | 5.81% | 19.08% | 49.269 | 27.437 | 26.923 | 2.852 |

#### Cabinet 3

| Strategy | Modeled guesses | Chosen Big | Chosen Small | Modeled win | Modeled tie | Modeled loss | Observed win | Observed tie | Observed loss | Avg remaining | Avg Big wins | Avg Small wins | Avg tie cards |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| mixed | 2,921 | 1,545 | 1,376 | 75.79% | 5.35% | 18.86% | 77.06% | 5.82% | 17.12% | 51.000 | 28.128 | 28.325 | 2.730 |
| ace | 406 | 406 | 0 | 100.00% | 0.00% | 0.00% | 100.00% | 0.00% | 0.00% | 51.000 | 51.000 | 51.000 | 0.000 |
| ace-split | 407 | 407 | 0 | 100.00% | 0.00% | 0.00% | 100.00% | 0.00% | 0.00% | 51.000 | 51.000 | 51.000 | 0.000 |
| aggressive | 15,478 | 7,927 | 7,551 | 70.29% | 5.63% | 24.08% | 71.89% | 8.52% | 19.60% | 49.908 | 26.821 | 26.458 | 2.811 |
| aggressive-split | 16,190 | 8,657 | 7,533 | 74.83% | 5.37% | 19.80% | 75.31% | 6.19% | 18.50% | 49.851 | 27.700 | 27.835 | 2.675 |
| visible | 16,523 | 8,846 | 7,677 | 75.72% | 5.48% | 18.81% | 76.96% | 6.48% | 16.56% | 49.455 | 27.026 | 26.799 | 2.708 |
| auto-hold | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| manual-override | 0 | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| ordinary-double-up | 5,892 | 3,062 | 2,830 | 75.76% | 5.40% | 18.84% | 76.73% | 6.47% | 16.80% | 51.000 | 27.854 | 28.223 | 2.754 |
| take-half | 13,833 | 7,362 | 6,471 | 74.85% | 5.37% | 19.77% | 75.65% | 6.03% | 18.33% | 50.182 | 27.872 | 27.940 | 2.696 |

Actual engine session-deck remaining multiset (exact; includes any MachinePolicy added/removed/duplicated cards):

| Strategy | Modeled guesses | Modified deck guesses | Modified share | Session win | Session tie | Session loss | Observed win | Observed tie | Observed loss | Session avg remaining | Session avg Big wins | Session avg Small wins | Session avg ties |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| collect | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| mixed | 2,921 | 2,742 | 93.87% | 76.62% | 5.64% | 17.74% | 77.06% | 5.82% | 17.12% | 50.782 | 28.300 | 28.080 | 2.865 |
| ace | 406 | 382 | 94.09% | 100.00% | 0.00% | 0.00% | 100.00% | 0.00% | 0.00% | 52.813 | 52.813 | 52.813 | 0.000 |
| ace-split | 407 | 385 | 94.59% | 100.00% | 0.00% | 0.00% | 100.00% | 0.00% | 0.00% | 52.848 | 52.848 | 52.848 | 0.000 |
| aggressive | 15,478 | 14,044 | 90.74% | 72.60% | 7.55% | 19.85% | 71.89% | 8.52% | 19.60% | 41.809 | 21.477 | 20.727 | 3.155 |
| aggressive-split | 16,190 | 14,611 | 90.25% | 75.51% | 5.71% | 18.78% | 75.31% | 6.19% | 18.50% | 49.288 | 27.467 | 27.229 | 2.814 |
| visible | 16,523 | 12,930 | 78.25% | 76.94% | 6.33% | 16.73% | 76.96% | 6.48% | 16.56% | 45.689 | 24.196 | 23.754 | 2.891 |
| auto-hold | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| manual-override | 0 | 0 | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.00% | 0.000 | 0.000 | 0.000 | 0.000 |
| ordinary-double-up | 5,892 | 5,430 | 92.16% | 76.53% | 5.76% | 17.70% | 76.73% | 6.47% | 16.80% | 50.272 | 27.500 | 27.513 | 2.897 |
| take-half | 13,833 | 12,743 | 92.12% | 75.57% | 5.72% | 18.70% | 75.65% | 6.03% | 18.33% | 49.636 | 27.671 | 27.357 | 2.840 |

## 3. Findings and limits

- **No live payout or policy changes were made.** `EngineConfig`, `MachinePolicy` live tuning, the paytable, and live double-up resolution semantics are unchanged. The only production-domain additions are pure observation helpers in `Lucky5DoubleUpEngine` (`ClassifyGuess`, `MeasureGuessProbabilities` and the `DoubleUpGuessOutcome`/`DoubleUpGuessProbability` types) that mirror the existing private predicate without changing `ResolveGuess`.
- **Fixed-RNG benchmark headline findings (30M/cabinet):** the fixed Lebanese base game without bonuses is about 89% RTP across strategies and cabinets (in line with the prior signed 10M/cabinet report). Progressive jackpot premiums and the super-fair double-up step (Ace auto-win both ways + challenger 5♠, plus 5♠ switch protection) drive strategy RTP far above 100% for double-up strategies. The spread between collect-only (~97–141% across cabinets in this sample), ordinary double-up, TAKE HALF, aggressive double-up and the other strategies is shown in §1.2–§1.3. This is a property of the fixed rules, not a calibration target.
- **All 32 hold masks** were sampled at ~937,500 hands per mask per cabinet; `00000` through `11111` all appear in §1.5 with no missing mask. Mask RTP without bonuses varies only by sampling noise around the base-game rate.
- **Exact probability accounting agrees with observed resolutions when the correct remaining deck is used.** In the fixed-RNG benchmark the double-up deck is a uniform standard 52-card shuffle, so the standard-deck model matches observed outcomes closely (§1.4). In the live service the standard-deck model understates ties for longer chains because `MachinePolicy.BuildDoubleUpPlayDeck` removes auto-win cards and duplicates middle ranks under pressure/recovery; the actual session-deck model, built from the remaining multiset of the engine session deck without reading order, matches observed win/tie/loss rates closely in §2.4. For example, cabinet 1 `aggressive` had observed tie rate near the session-deck model rather than the ~5.5% standard-deck tie rate; the exact per-case comparison is in the tables. Ties are treated as losses by `ResolveGuess`, which is why the observed loss rate includes the tie rate.
- **Liability statistics are exact empirical statistics over the sampled hands**, not parametric fits: max/mean chain length, P95/P99 per-hand peak exposure, max exposure, pending awards (0) and worst machine drawdown. The definition of exposure and drawdown is repeated in §Scope; larger exposure/drawdown for aggressive and TAKE HALF strategies reflects their longer chains and larger at-risk amounts.
- **Limitations of the fixed-RNG benchmark:** uniform shuffle (no `MachinePolicy` double-up deck pressure and no GameService payout scaling), no double-up five-card board bonuses, simplified threshold ceiling rather than full machine-credit/wallet state, and no wallet settlement. Its strategy spread is therefore not a full-service RTP estimate.
- **Limitations of the live-service validation:** 825,000 hands (25,000 per cabinet/strategy) is far below 30M/cabinet and is exploratory; adaptive payout scaling and rare jackpot/DU events make case RTPs volatile. It validates the production path's ledger, wallet settlement, awards separation, chain/exposure accounting and exact probability accounting, not a long-run RTP level.
- **No calibration against the 208% three-round figure was performed, and no 80% RTP claim is supported by this report.** Further work would require a separate preregistered sampling plan, frozen policies and a 30M/cabinet service run (or an accepted bounded service protocol).

## 4. Artifacts and checks

| Artifact | Contents |
| --- | --- |
| `artifacts/rtp-benchmark-30m-v3/rtp-benchmark-report.json` | Signed benchmark v1 schema with analysis version 2 additions: per-cabinet `settlement_separation`, per-strategy `StrategyReportRow` extended fields, all 32 hold masks, `service_agreement` extended fields, signature. |
| `artifacts/rtp-benchmark-30m-v3/rtp-benchmark-summary.md` | Runner summary (profile, sample size, signature, pending=0). |
| `artifacts/rtp-benchmark-30m-v3-console.log` | Benchmark console output and completion time. |
| `artifacts/rtp-service-validation-30m/extended-report.json` | 33 cases with settlement separation, wallet reconciliation, chain/exposure/drawdown statistics and exact modeled/observed probability counts. |
| `artifacts/rtp-service-validation-30m/liability.csv` | Per-history extended liability, award separation and probability/tie columns. |
| `artifacts/rtp-service-validation-30m/histories.csv`, `intervals.csv`, `manifest.json` | Frozen per-history schema, intervals and manifest in extended mode (`samplingPlan: exploratory`, `extended: true`). |
| `artifacts/rtp-service-validation-30m-console.log` | Live-service validation console output. |
| `artifacts/rtp-tests-run.log` | Full Lucky5 regression suite output (`Lucky5 regression suite passed.`, exit 0). |
| `docs/benchmarks/render_phase_a_report.py` | This report's renderer (reads the two JSON reports and the service manifest). |

Checks performed (all exit 0): `dotnet build server/src/Lucky5.Simulation/Lucky5.Simulation.csproj -c Release`; `--measure-service-rtp --fixtures`; `dotnet build server/tests/Lucky5.Tests/Lucky5.Tests.csproj -c Release`; `dotnet run --no-build -c Release --project server/tests/Lucky5.Tests` (`Lucky5 regression suite passed.`); the two measurement commands above. Focused new tests in `server/tests/Lucky5.Tests/CleanRoomEngineTests.cs` cover exact Big/Small win counts, tie counts, 5♠/Ace auto-win overlap, Ace-safety-off, seen-card exclusion, `ClassifyGuess`, and a brute-force comparison of all 51 remaining challengers through public `ResolveGuess` against the exact model.

