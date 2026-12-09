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

## Seeds, output and inference

- The two predeclared seed roots are `DeterministicSeed.FromString("Lucky5 service RTP v1 pilot")` and `DeterministicSeed.FromString("Lucky5 service RTP v1 holdout")`. Histories are numbered from 1. For each cabinet and history derive `service:<cabinet>` and `policy:<cabinet>` streams. The service consumes one seed per DEAL. The policy stream derives separate per-hand purposes for coin flips and hypothetical draws. Strategies share the same initial seeds within a cabinet and never share a mutable store. Different strategies can change the service's future state and therefore its responses even with matched seeds.
- `histories.csv` has one row per independent history plus explicit debit, transfer, award, pool, event, and closing liability columns. `intervals.csv` reports the mean of history-level ratios and a Student-t interval for each cabinet and strategy. The pooled ratio is a separate diagnostic. The predeclared contrasts are mixed versus collect, Ace split versus Ace, aggressive split versus aggressive, and visible versus collect. Each contrast keeps a family of three cabinet intervals with Bonferroni 95% simultaneous coverage under the approximate t model. Coverage is per contrast. [NIST Bonferroni method](https://www.itl.nist.gov/div898/handbook/prc/section4/prc473.htm)
- Analysis version 2 uses `n − 1` degrees of freedom from the actual history count or the number of pairs matching on cabinet, history index, service seed, and policy seed. Each interval records its expected and actual count, degrees of freedom, and critical value. Incomplete cases are labeled inconclusive. With zero observations the estimate is blank, and with fewer than two observations the bounds are blank. The critical values were checked against [SciPy's Student-t inverse CDF](https://docs.scipy.org/doc/scipy/reference/generated/scipy.stats.t.html).
- A pilot uses exactly five histories per case and defaults to 250 hands per history. The holdout defaults to 50 histories of 500 hands per case. The `--histories` option allows a larger holdout and `--hands` allows a different fixed duration. Changes to those counts, a subset of policies, or a historical threshold profile produce `samplingPlan: exploratory` in the manifest and intervals. Both default runs use `samplingPlan: frozen-v1-reproduction`. The manifest also records the policy and analysis versions, cabinet profile, actual thresholds, phase, counts, seeds and elapsed time.
- The original pilot and holdout receipts used policy version 1 at `4cce8273dd9f8e86f56c019797292a687d714461`, with rounded critical values. The present policy decisions and seed roots remain version 1. Reproduction and exploratory variants reuse those seeds, including when the history count is expanded. Future acceptance requires a separate sampling plan with fresh preregistered seed roots, frozen policies and sample sizes set before observing results.
- The precision threshold is a half-width of three percentage points. Larger intervals, or paired intervals spanning zero, leave the corresponding conclusion unresolved. Fewer than ten independent histories with an event leave closes or jackpots inconclusive even when a central estimate looks stable. All pilot estimates are exploratory. The intervals are approximate for skewed, rare-event rewards and do not establish an 80% RTP policy.

## Reproduction

```sh
dotnet build server/src/Lucky5.Simulation -c Release
dotnet run --no-build -c Release --project server/src/Lucky5.Simulation -- --measure-service-rtp --fixtures
dotnet run --no-build -c Release --project server/src/Lucky5.Simulation -- --measure-service-rtp --phase pilot --out artifacts/rtp-pilot
dotnet run --no-build -c Release --project server/src/Lucky5.Simulation -- --measure-service-rtp --phase holdout --histories 50 --hands 500 --out artifacts/rtp-holdout
dotnet run --no-build -c Release --project server/src/Lucky5.Simulation -- --measure-service-rtp --phase pilot --cabinet-profile historical-40m --out artifacts/rtp-historical-40m
```

Use a fresh output directory. The deterministic fixture cases run separately from both seed sets and never enter their event counts or estimates. The normal Release, Chromium and PostgreSQL/Redis gates verify the playable and durable service paths separately from sampler throughput.
