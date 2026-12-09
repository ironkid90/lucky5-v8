# Lucky5 service RTP measurement

The sampler runs the existing game service against a new in-memory store for each cabinet, policy, and seed. All credits are simulated. The legacy `--compare-service` output remains available with its original CSV schema. The new mode estimates realized RTP for this protocol. Live calibration and policy selection require separate evidence.

## History protocol

- Use seeded Hamra, Beirut, and VIP cabinets at their existing 2,500, 5,000, and 10,000 minimums and 11M, 22M, and 44M close thresholds. Each history begins with the repository's seeded pools and ledger state. The synthetic wallet starts at one billion credits so it does not constrain ordinary visits.
- Fund 200,000 through the normal cash-in service on the first visit. Refill only once funds are exhausted or a close has been cashed out. Start a new visit through the service's empty-session reset and cash-in. This resets session fields such as the counterplay score at visit boundaries while retaining cabinet capital and pools. It also respects the service's per-session funding limit. A bankroll below the minimum uses the allowed last wager. DRAW pays the affordable ante, including zero.
- Finish each dealt hand before starting the next. Collect after the policy stops or let the service settle a true double-up terminal. Cash out closed machines promptly. After the fixed hand count, settle the final hand and record any spendable machine balance as such. Skip any refill at that boundary. A run fails if it leaves unpaid awards or encounters a posting that it cannot reconcile.
- For each action check the service receipt and the next actual ledger posting. Accounts reconcile from the synthetic opening wallet through all transfers and game postings to their closing balances. Wagering capital, awards, and progressive pool resets reconcile independently with the service state. Original win and jackpot face amounts are diagnostics. Only realized game awards enter the RTP numerator. The denominator consists of charged DEAL and DRAW debits. Transfers, remaining balances, and pending liabilities are recorded outside that ratio.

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

For double-up, `visible` counts Big and Small wins in a standard deck after excluding visible board cards and dealers already seen. It treats an Ace dealer, Ace challenger, or 5♠ challenger as automatic wins. It guesses in the better direction, with ties choosing Big. At an unprotected step below 57% it uses at most one eligible SWITCH, then reevaluates from the new visible dealer. It collects below 55% if still unprotected. While protected it will guess in the better direction. Before a guess it splits when eligible and the modeled success is below 72% or the award is at least eight stakes. It stops after four guesses. This is a more selective policy candidate under a simple visible model. It ignores the true adaptive deck, the value of future boards and most payout effects, and can perform worse than another tested policy.

## Seeds, output and inference

- The two predeclared seed roots are `DeterministicSeed.FromString("Lucky5 service RTP v1 pilot")` and `DeterministicSeed.FromString("Lucky5 service RTP v1 holdout")`. Histories are numbered from 1. For each cabinet and history derive `service:<cabinet>` and `policy:<cabinet>` streams. The service consumes one seed per DEAL. The policy stream derives separate per-hand purposes for coin flips and hypothetical draws. Strategies share the same initial seeds within a cabinet and never share a mutable store. Different strategies can change the service's future state and therefore its responses even with matched seeds.
- `histories.csv` has one row per independent history plus explicit debit, transfer, award, pool, event, and closing liability columns. `intervals.csv` reports the mean of history-level ratios and a Student-t interval for each cabinet and strategy. The pooled ratio is a separate diagnostic. Paired contrasts use differences within the same cabinet and seed. The predeclared contrasts are mixed versus collect, Ace split versus Ace, aggressive split versus aggressive, and visible versus collect. Each contrast has a family of three cabinet intervals with Bonferroni 95% simultaneous coverage under the approximate t model. Coverage is per contrast.
- A pilot uses exactly five histories per case. The declared pilot is 250 hands per history and the declared first holdout is 50 new histories of 500 hands per case. Use `--histories` to select a larger holdout and `--hands` to plan longer histories. These options select a fixed sample before execution. Restarting with a greater count reuses the prefix and should not be presented as independent confirmation. `manifest.json` records the exact phase, counts, seeds and elapsed time.
- The precision threshold is a half-width of three percentage points. Larger intervals, or paired intervals spanning zero, leave the corresponding conclusion unresolved. Fewer than ten independent histories with an event leave closes or jackpots inconclusive even when a central estimate looks stable. All pilot estimates are exploratory. The intervals are approximate for skewed, rare-event rewards and do not establish an 80% RTP policy.

## Reproduction

```sh
dotnet build server/src/Lucky5.Simulation -c Release
dotnet run --no-build -c Release --project server/src/Lucky5.Simulation -- --measure-service-rtp --fixtures
dotnet run --no-build -c Release --project server/src/Lucky5.Simulation -- --measure-service-rtp --phase pilot --hands 250 --out artifacts/rtp-pilot
dotnet run --no-build -c Release --project server/src/Lucky5.Simulation -- --measure-service-rtp --phase holdout --histories 50 --hands 500 --out artifacts/rtp-holdout
```

Use a fresh output directory. The deterministic fixture cases run separately from both seed sets and never enter their event counts or estimates. The normal Release, Chromium and PostgreSQL/Redis gates verify the playable and durable service paths separately from sampler throughput.
