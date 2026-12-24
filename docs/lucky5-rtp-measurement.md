# Lucky5 service RTP measurement

The sampler runs the existing game service against a new in-memory store for each cabinet, policy, and seed. All credits are simulated. The legacy `--compare-service` output remains available with its original CSV schema. The new mode estimates realized RTP for this protocol. Live calibration and policy selection require separate evidence.

## History protocol

- Use seeded Hamra, Beirut, and VIP cabinets at their existing 2,500, 5,000, and 10,000 minimums and 11M, 22M, and 44M close thresholds. Each history begins with the repository's seeded pools and ledger state. The synthetic wallet starts at one billion credits so it does not constrain ordinary visits.
- Fund 200,000 through the normal cash-in service on the first visit. Refill only once funds are exhausted or a close has been cashed out. Start a new visit through the service's empty-session reset and cash-in. This resets session fields such as the counterplay score at visit boundaries while retaining cabinet capital and pools. It also respects the service's per-session funding limit. A bankroll below the minimum uses the allowed last wager. DRAW pays the affordable ante, including zero.
- Finish each dealt hand before starting the next. Collect after the policy stops or let the service settle a true double-up terminal. Cash out closed machines promptly. After the fixed hand count, settle the final hand and record any spendable machine balance as such. Skip any refill at that boundary. A run fails if it leaves unpaid awards or encounters a posting that it cannot reconcile.
- For each action check the service receipt and the next actual ledger posting. Accounts reconcile from the synthetic opening wallet through all transfers and game postings to their closing balances. Wagering capital, awards, and progressive pool resets reconcile independently with the service state. Original win and jackpot face amounts are diagnostics. Only realized game awards enter the RTP numerator. The denominator consists of charged DEAL and DRAW debits. Transfers, remaining balances, and pending liabilities are recorded outside that ratio.
- The default `tiered` cabinet profile uses the seeded close thresholds. `--cabinet-profile historical-40m` overrides only the close threshold of each disposable cabinet with 40M, using the same stakes, policies, seeds, and accounting. Its output is exploratory and can be matched to the tiered rows by cabinet, policy, and seed for a threshold sensitivity comparison. The original `--compare-service` has its own historical comparison and CSV.

## Frozen strategies

Select any combination with `--strategies`, using the spellings below. The default runs all seven. The first six use the service's public advised holds. Each double-up decision uses the visible dealer and the acknowledged current board. The rank rule chooses Small at rank 8 or higher, except that it chooses Big against an Ace, and Big below 8. If a board cannot open, collect.

| CLI name | Fixed behavior after DRAW |
| --- | --- |
| `collect` | Collect immediately. |
| `mixed` | A separate per-hand fair coin on a win chooses collect or one opening guess. On the guess branch split once before guessing when eligible. |
| `ace` | Inspect the opening dealer. Guess once on an opening Ace, then collect. Collect on any other opener. |
| `ace-split` | Same opening Ace rule, with one eligible split before the guess. |
| `aggressive` | Follow the rank rule for at most four guesses, the full five-card opening board, and collect if the board is still live. |
| `aggressive-split` | Same cap and rank rule, with one split on every guessed step that offers it. |
| `visible` | Use the nominal payout and visible-card rules below. |

`visible` compares advice, hold all, clear all, and advice plus any Ace using 32 shared hypothetical five-card replacements drawn from a standard deck after excluding the five visible dealt cards. For each mask it scores the nominal Lebanese paytable on the replacement prefix it requires. Advice wins ties, followed by the listed mask order. Hypothetical cards use a separate policy RNG and never enter the service. The estimator omits adaptive scaling, deck changes, jackpots, Ace payout modifiers, and the effect of hold decisions on future rounds. It searches four masks with a small sample budget.

For double-up, `visible` counts Big and Small wins in a standard deck after excluding visible board cards and dealers already seen. It treats an Ace dealer, Ace challenger, or 5♠ challenger as automatic wins. It guesses in the better direction, with ties choosing Big. At an unprotected step below 57% it uses at most one eligible SWITCH, then reevaluates from the new visible dealer. It collects below 55% if still unprotected. While protected it will guess in the better direction. Before a guess it splits when eligible and the modeled success is below 72% or the award is at least eight stakes. It stops after four guesses.

The engine's card-only win helper is private. The measurable policy keeps its frozen predicate and validates all 5,304 ordered distinct-card and direction cases against the public CleanRoom resolver using synthetic two-card boards and the service's Ace setting. It already shares the public CleanRoom evaluator and nominal paytable for holds. Against an opening 8♥ with no other card seen, the model gives Big 25/51 and Small 28/51. In a synthetic board with that dealer and a fixed 9♥ challenger, the engine resolves Big as a win and Small as a loss. With a fixed 7♥ challenger those outcomes reverse. The policy uses the first calculation at decision time. The real service builds its own deck and can weight or rule out cards differently. The model also omits bonus and protection value, later boards, and the effects of choices on future rounds. The probability estimates are inputs to a fixed policy and have no calibration guarantee.

### Phase A exploratory strategies (additive)

The frozen default selection is still the seven strategies above, and `--strategies` accepts the old names unchanged. Four additional names are available for Phase A exploratory runs and never become part of the frozen default:

| CLI name | Fixed behavior |
| --- | --- |
| `auto-hold` | Use the service's advised holds and collect immediately after a win. |
| `manual-override` | Flip hold slot 0 against the advice (remove it when advised, add it otherwise) and collect immediately after a win. |
| `ordinary-double-up` | Use advised holds; after a win open double-up and make exactly one rank-rule guess (no switch, no split), then collect. |
| `take-half` | Use advised holds; after a win make at most three rank-rule guesses and TAKE HALF before every guessed step that offers it (the same three-step cap as `TakeHalfEachEligible` in the fixed-RNG benchmark). |

`aggressive` is the existing aggressive double-up strategy (up to four guesses, no split). Selecting any of the new names makes `samplingPlan` exploratory, which is intentional: the frozen pilot/holdout plans are unchanged.

## Exact remaining-deck double-up probability

`Lucky5DoubleUpEngine.MeasureGuessProbabilities(dealer, visibleCards, options)` returns exact integer counts for the remaining 52-card deck after removing the dealer and every visible/revealed card passed in: `RemainingCards`, `BigWinCards`, `SmallWinCards` and `TieCards`. A challenger that wins both ways (5♠, or an Ace under the Ace safety rule) contributes to both win counts and never to ties. Equal ranks without an automatic win are ties; the live `ResolveGuess` path treats them as losses, and `ClassifyGuess` classifies a guess as `Win`, `Tie` or `Lose` with that same distinction. Effective win counts for the selected Big or Small branch are `WinCards(guess)`; `LossCards(guess)` is `RemainingCards - WinCards(guess) - TieCards`.

`Lucky5DoubleUpEngine.MeasureRemainingDeckProbabilities(dealer, remainingCards, options)` applies the same predicate to an explicit multiset of remaining unseen cards and preserves duplicates. The sampler records standard-deck counts at every guess from the cards already visible at that point (dealer, previous challengers, switched dealers) and never inspects unrevealed deck cards. It also records, in the extended service report, exact counts for the actual engine session deck's remaining multiset: the production `MachinePolicy.BuildDoubleUpPlayDeck` pressure/recovery paths can remove Aces or 5♠ and duplicate middle ranks before shuffling, so the standard 52-card remaining deck is not always the actual conditional distribution. The session-deck count is taken from the remaining multiset of `round.DoubleUpSession.Deck` after removing one copy of each revealed card; deck order is never read. `CleanRoomEngineTests` checks both helpers against a brute-force enumeration of all remaining challengers through the public `ResolveGuess` API, including ties, 5♠, Ace auto-win, the Ace-safety-off option and a duplicated-rank pressure-deck multiset.

## Extended liability and settlement mode (additive)

`--extended` and `--parallel WORKERS` are optional flags for Phase A evidence. Without them the default sampler writes the same `histories.csv`, `intervals.csv` and `manifest.json` schema and row order as before. With them:

- `liability.csv` adds one row per history with exact exposure percentiles, chain lengths, pending awards, worst machine drawdown, award separation, wallet/ledger posting counts and per-guess probability/tie counts.
- `extended-report.json` aggregates rows per cabinet and strategy with the same definitions plus exact modeled/observed win, tie and loss rates.
- `manifest.json` gains the extended markers (`extended`, `liabilityProtocol`, `liabilityAnalysisVersion`, `liabilityCsvFile`, `liabilityReportFile`, `parallelWorkers`).
- `--parallel` runs independent histories (each with its own in-memory store and seeds) concurrently and writes rows in the original cabinet/strategy/history order. It never shares mutable state between histories.

Metric definitions:

- **Peak exposure (per hand).** The largest unsettled award (credits owed before terminal settlement) observed from the DRAW win through every double-up, SWITCH and TAKE HALF step. A hand with no win has peak 0. P95/P99 are exact nearest-rank percentiles over all sampled hands, including zeros. Pending awards at the end of every history must be zero.
- **Chain length.** Number of double-up guesses resolved in one opened double-up chain. Mean chain length is total guesses divided by opened chains (`BoardStarts`); the maximum is over all histories.
- **Worst machine drawdown.** The largest peak-to-trough decline of cumulative cabinet net (debits minus realized awards) inside one history, measured from reconciled postings. The case reports the largest value over its independent histories.
- **Award separation in the live service.** `base_draw_awards + jackpot_draw_awards = opening DRAW awards`. `jackpot_draw_awards` are DRAW awards whose `DrawResultDto.JackpotWon` was positive; the DTO does not split a replaced award into nominal base and premium, so the full flagged award is reported under jackpots. `take_half_awards` is the sum of TAKE HALF credits banked during chains. `double_up_net = take_half_awards + terminal double-up cashouts - opening DRAW awards on hands that opened a double-up board`. Therefore `total_paid = base_draw_awards + jackpot_draw_awards + double_up_net`, and also `total_paid = take_half_awards + direct cashouts + double-up cashouts`; every history asserts this identity.
- **Wallet/ledger settlement.** Every history starts with a 1,000,000,000 synthetic wallet, funds the cabinet only through `CashInAsync`, and requires each actual `WalletLedger` entry, round `SettledAmount`/`OutstandingAward`, session meter and closing balance to reconcile. The report verifies `closing_wallet + closing_machine = histories × opening_wallet - debits + paid` and `pending == 0`.
- **Exact probability accounting.** `modeled_*` counts/rates pool the per-guess standard-deck counts from `MeasureGuessProbabilities` for the selected branch; `session_deck_*` counts/rates pool the exact remaining multiset of the actual engine session deck (`MeasureRemainingDeckProbabilities`), and `modified_session_deck_guesses` counts guesses whose remaining session deck differs from the standard remaining deck. `observed_*` rates are actual guess outcomes classified with `ClassifyGuess`. Ties are both reported separately and included in the live loss rate. Because production deck pressure adds duplicate middle ranks and removes auto-win cards, observe `session_deck_*` (not only the standard-deck model) against live outcomes.

The live service sampler remains the authoritative reconciliation path, but it is orders of magnitude slower than the fixed-RNG benchmark (250 hands per history plus normal GameService state transitions and ledger writes). A 30M-hand-per-cabinet full-service run is therefore not practical; the Phase A report uses the signed 30M-hand-per-cabinet fixed-RNG benchmark for large-sample strategy/hold-mask coverage and a bounded multi-history live `GameService` validation for ledger/wallet settlement and production-path probability accounting. The service validation is exploratory and not a 30M/cabinet service measurement.

## Seeds, output and inference

- The two predeclared seed roots are `DeterministicSeed.FromString("Lucky5 service RTP v1 pilot")` and `DeterministicSeed.FromString("Lucky5 service RTP v1 holdout")`. Histories are numbered from 1. For each cabinet and history derive `service:<cabinet>` and `policy:<cabinet>` streams. The service consumes one seed per DEAL. The policy stream derives separate per-hand purposes for coin flips and hypothetical draws. Strategies share the same initial seeds within a cabinet and never share a mutable store. Different strategies can change the service's future state and therefore its responses even with matched seeds.
- `histories.csv` has one row per independent history plus explicit debit, transfer, award, pool, event, and closing liability columns. `intervals.csv` reports the mean of history-level ratios and a Student-t interval for each cabinet and strategy. The pooled ratio is a separate diagnostic. The predeclared contrasts are mixed versus collect, Ace split versus Ace, aggressive split versus aggressive, and visible versus collect. Each contrast keeps a family of three cabinet intervals with Bonferroni 95% simultaneous coverage under the approximate t model. Coverage is per contrast. [NIST Bonferroni method](https://www.itl.nist.gov/div898/handbook/prc/section4/prc473.htm)
- Analysis version 2 uses `n − 1` degrees of freedom from the actual history count or the number of pairs matching on cabinet, history index, service seed, and policy seed. Each interval records its expected and actual count, degrees of freedom, and critical value. Incomplete cases are labeled inconclusive. With zero observations the estimate is blank, and with fewer than two observations the bounds are blank. The critical values were checked against [SciPy's Student-t inverse CDF](https://docs.scipy.org/doc/scipy/reference/generated/scipy.stats.t.html).
- Analysis version 3 names the version-2 event gate counts `CloseHistoriesForGate` and `JackpotHistoriesForGate`. A standalone row counts histories with at least one event of the given type. A paired row uses the smaller of the strategy and control counts for each event type, computed from exact matched pairs. The gate requires at least ten histories per event type in each arm. The paired-only `Strategy`, `Control`, and `EitherArm` count columns show the observed evidence separately for closes and jackpots. An either-arm count includes a matched pair once when either or both arms saw the event. Standalone rows leave these six columns blank.
- A pilot uses exactly five histories per case and defaults to 250 hands per history. The holdout defaults to 50 histories of 500 hands per case. The `--histories` option allows a larger holdout and `--hands` allows a different fixed duration. Changes to those counts, a subset of policies, or a historical threshold profile produce `samplingPlan: exploratory` in the manifest and intervals. Both default runs use `samplingPlan: frozen-v1-reproduction`. The manifest also records the policy and analysis versions, cabinet profile, actual thresholds, phase, counts, seeds and elapsed time.
- The original pilot and holdout receipts used policy version 1 at `4cce8273dd9f8e86f56c019797292a687d714461`, with rounded critical values. The analysis version-2 receipts at `2d750181a7a381411ff68e408ad2e0bce15cc77c` remain archived. The present policy decisions and seed roots remain version 1. Reproduction and exploratory variants reuse those seeds, including when the history count is expanded. Future acceptance requires a separate sampling plan with fresh preregistered seed roots, frozen policies and sample sizes set before observing results.
- The precision threshold is a half-width of three percentage points. Larger intervals, or paired intervals spanning zero, leave the corresponding conclusion unresolved. Fewer than ten independent histories with an event leave closes or jackpots inconclusive even when a central estimate looks stable. All pilot estimates are exploratory. The intervals are approximate for skewed, rare-event rewards and do not establish an 80% RTP policy.

## Reproduction

```sh
dotnet build server/src/Lucky5.Simulation -c Release
dotnet run --no-build -c Release --project server/src/Lucky5.Simulation -- --measure-service-rtp --fixtures
dotnet run --no-build -c Release --project server/src/Lucky5.Simulation -- --measure-service-rtp --phase pilot --out artifacts/rtp-pilot
dotnet run --no-build -c Release --project server/src/Lucky5.Simulation -- --measure-service-rtp --phase holdout --histories 50 --hands 500 --out artifacts/rtp-holdout
dotnet run --no-build -c Release --project server/src/Lucky5.Simulation -- --measure-service-rtp --phase pilot --cabinet-profile historical-40m --out artifacts/rtp-historical-40m

# Phase A extended live-service validation (bounded; writes liability.csv and extended-report.json)
dotnet run --no-build -c Release --project server/src/Lucky5.Simulation -- --measure-service-rtp --phase holdout --histories 50 --hands 500 --extended --parallel 8 --strategies collect,mixed,ace,ace-split,aggressive,aggressive-split,visible,auto-hold,manual-override,ordinary-double-up,take-half --out artifacts/rtp-service-validation-30m

# Fixed-RNG signed benchmark, 30M hands per cabinet across 8 independent seeds
dotnet run --no-build -c Release --project server/src/Lucky5.Simulation -- --benchmark-10m --hands-per-cabinet 30000000 --seeds 8 --out artifacts/rtp-benchmark-30m-v3
```

Use a fresh output directory. The deterministic fixture cases run separately from both seed sets and never enter their event counts or estimates. The normal Release, Chromium and PostgreSQL/Redis gates verify the playable and durable service paths separately from sampler throughput.
