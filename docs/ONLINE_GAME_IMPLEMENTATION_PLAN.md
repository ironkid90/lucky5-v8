# Lucky5 online video poker implementation plan

## Simulated-credit release handoff

The release candidate is the Lebanese web cabinet with operator-issued test credits. A player must be able to finish and recover a hand, and an operator must be able to explain its balance from receipts. Render is for test-only QA. Payments, real-money wagering and production rollout are outside this release. Any future commercial or legal sign-off requires a separate owner decision. Wild Witch has its own fixtures and rollout gate.

This is the parent roadmap. Start each handoff here, then use the [agent guide](agent-guide/README.md), [verification commands](ONLINE_GAME_VERIFICATION.md) and [GitHub/Beads workflow](github-workspace-pilot.md). Sections 1–8 below retain the original engineering contracts and findings from [the toolkit baseline](https://github.com/ironkid90/lucky5-v8/tree/71f2bc2b026ed124be83b44943ec40d11ebdadf2). Use the sequence below to claim remaining work.

### What has landed

On 2026-12-06 the remote refs were `main` = `b461ec439e9f31cee60b27bc3090a3bf3f7f2c6c` (requested base, merge of #133). `lucky5-render-qa` = `18d745578bfe6933b82608152b0893bc58ca73e4` (merge of #132), three commits behind. The running Render revision still needs a service-side check. The following receipts belong to their original revisions.

| Source | Evidence to carry forward |
|---|---|
| [#131, durable online cabinet](https://github.com/ironkid90/lucky5-v8/pull/131) | Independent checks covered two published API nodes sharing PostgreSQL/Redis, replay of the same DEAL after node A died after commit, seat recovery, spectator privacy and assigned-agent scope. The PR identifies the tested commits for [crash recovery](https://github.com/ironkid90/lucky5-v8/commit/ec5ea1f454ebf78a381c7117fc50ce6246907c97) and [scoped operator history](https://github.com/ironkid90/lucky5-v8/commit/db8d7f43264b241121ba7468478dd7b175cb6118). |
| [#132, cabinet and recovery](https://github.com/ironkid90/lucky5-v8/pull/132) | Desktop and Pixel 7 emulation checked viewport bounds, the five-card board, SWITCH protection and restoration on reload. Collection cleared the label after settlement. Android device sign-off and the pending-collection interval remain open. |
| [Repeat-wager and reveal handoff](https://github.com/ironkid90/lucky5-v8/commit/c621dab18205068ba42c7e852361fdc6fc09fd2c) | Idle DEAL reuses the exact last eligible stake. Retrying a lost reply returns the same round and charges once. BET starts at the tier minimum or the below-minimum final hand. DEAL, replacement DRAW and double-up share the reveal treatment, with a 200 ms reel step. The outgoing agent updated the existing skills and reported a local Release build, 49 frontend tests, 15 .NET tests, three browser journeys and two-node PostgreSQL/Redis checks. |
| [#133, admin reconciliation](https://github.com/ironkid90/lucky5-v8/pull/133) | Merged. The admin-only player detail compares available + reserved machine credits with recorded movements. Coverage includes partial antes, separately pending awards, missing history and agent denial. Attributable opening balances, progressive postings and period statements remain open. |

### Milestones in dependency order

Each row depends on the previous row's accepted receipt. Use one builder and branch per PR. Look up existing GitHub issues, PRs and Beads claims before assigning work. Reuse matching IDs and link them to this plan. At handoff, the GitHub open-issue lookup returned no entries and the checked-in Beads export recorded zero issues. The live Beads queue still needs an owner check. A red baseline can advance specifically to its corrective PR with the failure recorded. Keep all other blocked work queued.

| Order and next owner | Deliverable and acceptance |
|---|---|
| 1. Baseline — independent QA | Pin current main and QA refs. Run the Release, funded browser, PostgreSQL/Redis and role checks below on a clean checkout. Record each pass, failure or unavailable environment on the existing work item. Use the first cabinet PR for a failing protected-collection fixture. |
| 2. Protected collection — cabinet builder | Small client + browser-test PR specified below. Compare the failing base and corrected head. Preserve repeat DEAL, last-hand antes, animation and server settlement. |
| 3. Operational recovery — persistence builder | Rehearse migration, backup and restore against disposable PostgreSQL and Redis. Recover an in-flight hand and reservation on a second published node. Compare openings, outstanding awards, replayed receipt and closing balances. Include readiness under database loss and recovery. Record the commands and recovery time. |
| 4. Attributable journal — ledger builder | Add attributable opening and reservation entries for one machine and reconcile a test period across wallet, machine and settlement, including partial/zero ante and split collection. Follow with a separate PR for progressive funding, awards and closure. Show retry deduplication and report unknown historical openings explicitly. |
| 5. Operator audit — operator builder | Extend the existing admin detail with a period statement from the accepted journal. Trace opening + signed movements = closing through receipt, actor and round. Verify admin detail/export, assigned-agent statements, cross-agent denial, and spectator privacy in the two-node fixture. |
| 6. Mobile and accessibility — cabinet QA/builder | Use the existing portrait fixture, then Android Chrome on a physical device or accelerated emulator. Cover small viewport, text zoom, touch targets, keyboard focus/activation, non-color protection status, reduced motion, audio unlock, rotation and background/resume during a pending command. Record device, browser, viewport and outstanding gaps. |
| 7. Balance evidence — simulation owner, then product owner | The prior run matched the [135,000-hand CSV](ONLINE_GAME_VERIFICATION.md#balance-comparison) byte for byte. Reproduce it at the candidate SHA, then record a longer independent-seed comparison and rare jackpot/close fixtures. Record profile, strategies, wager and ante debits, payout channels, liabilities, closes and seed-level uncertainty. The separate approximate regression observed 104.35% against nominal 80%. The product owner must explicitly accept a measured profile, limits and tolerances, or request a separately reviewed policy PR. |
| 8. Release readiness — orchestrator | Assemble the accepted exact-SHA receipts, test-only QA smoke and rollback rehearsal. List remaining decisions and owners. Hold the candidate for missing required checks, unexplained credit differences or unaccepted balance policy. Record the simulated-credit technical decision separately from any future commercial review. |

### First cabinet PR after the baseline

The [#132 review comment](https://github.com/ironkid90/lucky5-v8/pull/132#discussion_r4813301938) describes protection disappearing during TAKE SCORE. At the pinned main, `mainTakeScore` calls `resetDoubleUpPanelState()` before awaiting `playCabinetAction('take_score', …)`. The reset sets `duIsNoLoseActive` to false and renders the empty banner. The protected SWITCH journey checks reload and eventual collection. Its lost-response assertion exercises an earlier hand. Source inspection supports the ordering concern. A timed observation on the current browser build is still due.

- **Files.** Extend the protected SWITCH path in [cabinet.smoke.spec.js](../tests/e2e/cabinet.smoke.spec.js). Limit the implementation to the TAKE SCORE presentation and authoritative snapshot handling in [game.js](../server/src/Lucky5.Api/wwwroot/js/game.js). The existing [settlement skill](../.agents/skills/lucky5-round-settlement/SKILL.md) defines the award contract.
- **Before the fix.** Use the deterministic fixture to enter a server-confirmed protected round. Gate the command before forwarding it, wait until TAKE SCORE is pending, then assert the banner remains visibly active and repeat input cannot issue a second collection. Record that observation on the base SHA.
- **Acceptance.** Release the request and verify the banner clears on confirmed settlement. Reject a collection before commit and verify the protected snapshot, unchanged balance, visible status and usable retry. Drop a response after commit, recover the original receipt or settled snapshot, and verify one award, zero outstanding and no stale banner after reload. Check unprotected collection still works. Run the funded browser fixture and cabinet clock tests.
- **Rollback.** Revert the client and fixture PR together through normal review if input locks, stale protection or duplicate collection appears. Restore the last verified QA client through the QA gate and re-read the authoritative snapshot. A UI rollback must never replay a payout. The owner decision on balance policy is independent of this fix.

### Evidence required to advance

1. An independent verifier checks out the full PR head SHA and runs the [repository checks](ONLINE_GAME_VERIFICATION.md#run-the-checks), including `dotnet publish server/src/Lucky5.Api -c Release`, the actual funded browser fixture and the [published two-process crash run](ONLINE_GAME_VERIFICATION.md#postgresql-and-redis) on disposable stores. Record the commands, versions, results, redacted receipt/trace and environment. The QA owner runs the same verification on the merged candidate before handing it to Render. Recheck the SHA after review changes.
2. The orchestrator records hosted CI separately. The last reported billing lock prevented job steps from starting. The [Agent toolkit run on main](https://github.com/ironkid90/lucky5-v8/actions/runs/47677982450) reports failure. Keep required checks and Render **After CI Checks Pass** in place. A blocked hosted gate holds promotion even when independent checks pass.
3. After an authorized QA promotion, compare the intended SHA, remote QA branch SHA and Render service's deployed SHA. Require all three to match. Check `/health/live` and `/health/ready`, then open the cabinet in a browser, check for page errors, and run login → test-credit funding → BET → DEAL → HOLD → DRAW → collect → lobby. Exercise admin, assigned agent, other agent, player and spectator boundaries with fixture identities. Use a winning test hand for collection and record balances before and after. Record results against that QA SHA before advancing.
4. Render QA state is ephemeral and has neither PostgreSQL nor Redis. Keep durable evidence on the separate two-node fixture. The [Azure](../.github/workflows/deploy-azure.yml) and [Cloud Run](../.github/workflows/deploy-cloud-run.yml) deployment jobs require manual dispatch. If QA fails, hold the next milestone and return QA to the last independently verified revision through the normal checks. Preserve receipts and accepted round obligations.
5. Leave the issue or draft PR with its Bead/issue ID if assigned, dependency, branch + full SHA, commands and actual results, open risks, rollback point and next owner/action. At a quota interruption also record unpublished changes, the last completed check and the first command to resume. On resumption, check the claim and remote refs before continuing.

## Gameplay contracts

| Product decision | Required behavior |
|---|---|
| Funding | Operator-managed credits. Admins fund pools. Agents fund and collect available wallets of assigned players. Admins handle corrections and reversals. |
| Last hand and repeat | BET starts at the tier minimum or the below-minimum last hand. DEAL consumes any reservation. With an idle funded seat and no reservation, DEAL can repeat the last played stake at its exact amount. DRAW charges up to one stake from available machine credits and can finish with a zero ante. |
| Double-up | After a positive award, show the win, then auto-open the dealer board. Allow eligible TAKE HALF and TAKE SCORE during the transition. Every guess is explicit. |
| Kent | An initial-deal non-flush positional straight increments the counter once. Keep progress across misses. The third hit pays and resets the Kent pool and counter according to the profile. |
| Abandonment | Preserve the seat for five minutes. On expiry use the last acknowledged holds, finish the hand, collect any pending award without a new guess, return available credits and release the seat. |
| Limits and balance | Tiered close limits and the documented 40M limit are candidate profiles. Final limits, RTP composition and the production policy are open product decisions. Pin policy to the round so an update cannot alter an accepted hand. |

Read the [gameplay reference](LUCKY5_AUTHORITATIVE_GAMEPLAY_REFERENCE.md), [machine guide](MACHINE_BEHAVIOR_REFERENCE.md), [module boundaries](MODULAR_ARCHITECTURE_AND_CONFIG_SCHEMA.md), [tuning notes](../mem.md) and [RTP handoff](RTP_CLEANROOM_IMPLEMENTATION_HANDOFF.md). Where documentation, tests and code disagree, record the observed path and use the decisions above as acceptance criteria.

The [verification guide](ONLINE_GAME_VERIFICATION.md) records implementation checks, the balance comparison and open release gates.

## Cabinet visual fidelity milestone

The [visual milestone](CABINET_VISUAL_FIDELITY.md) records the scalable labels, wager and payout colors, red SWITCH protection status, viewport checks and cabinet clock. Carry these forward in the pending-collection regression above. The [verification guide](ONLINE_GAME_VERIFICATION.md) records the subsequent repeat-wager and admin reconciliation coverage.

## Evidence at the baseline

| Finding | Evidence and engineering implication |
|---|---|
| Starting a session | Desktop Chromium and Pixel 7 emulation both reached the game screen via an open machine card. The preloader raised `timeoutTimer is not defined` and the bundled verifier timed out on its old lobby selector. A successful login does not exercise a funded hand. [Preloader](https://github.com/ironkid90/lucky5-v8/blob/71f2bc2b026e/server/src/Lucky5.Api/wwwroot/js/game.js#L331) · [Verifier](../verify-cabinet-e2e.js) |
| First wager | The running global rules endpoint advertised 100–50,000. The browser overwrites machine limits on startup and lobby updates. The seeded Hamra, Beirut and VIP tiers are 2,500–5,000, 5,000–10,000 and 10,000–20,000. This can send an invalid first reservation for a normally funded cabinet. [Browser override](https://github.com/ironkid90/lucky5-v8/blob/71f2bc2b026e/server/src/Lucky5.Api/wwwroot/js/game.js#L4906) · [Server rules](../server/src/Lucky5.Api/Controllers/ConfigController.cs) |
| Last-hand lockout | Reserve moves available machine credits into reserved credits. The server permits a below-minimum last hand and caps DRAW ante at available credits. The browser has a normal-minimum DEAL gate and a full-ante DRAW gate. The server's idle button projection can also disable DEAL after a full-balance reservation. [Reserve and DRAW](../server/src/Lucky5.Infrastructure/Services/GameService.cs) · [Action gates](https://github.com/ironkid90/lucky5-v8/blob/71f2bc2b026e/server/src/Lucky5.Api/wwwroot/js/game.js#L1947) |
| Pending award | TAKE HALF before a double-up session exists can leave the original award available to later start, snapshot or collection code. TAKE SCORE has a client fallback that adds the award locally on an error. Test both a rejected request and a committed request with a lost response. [TAKE HALF](https://github.com/ironkid90/lucky5-v8/blob/71f2bc2b026e/server/src/Lucky5.Infrastructure/Services/GameService.cs#L1381) · [Browser collection](https://github.com/ironkid90/lucky5-v8/blob/71f2bc2b026e/server/src/Lucky5.Api/wwwroot/js/game.js#L3391) |
| Recovery | The command envelope already carries identity and expected state version, and has receipt/replay support. DRAW, several DU actions and cash movements still have direct REST paths. HOLD and CLEAR_HOLDS command handlers only validate the machine. Cash-out may release a stake or progress a hand before eligibility checks, or return early on zero available credits while an award is outstanding. [Dispatch](https://github.com/ironkid90/lucky5-v8/blob/71f2bc2b026e/server/src/Lucky5.Infrastructure/Services/GameService.cs#L1825) |
| Variants and policy | Draw currently checks Kent on the initial or final board. Generic sequential rank detection omits the selected flush exclusion and ordered Ace-low case. Static UI/config defaults, machine tier limits and CleanRoom defaults differ. One approximate 100,000-round simulation passed with 104.35% observed versus an 80% target. This run cannot establish live RTP. [Machine](../server/src/Lucky5.Domain/Entities/Machine.cs) · [Simulation assertions](../server/tests/Lucky5.Tests/RtpSimulationTests.cs) |
| Durability and operators | EF saves individual writes. Hub seats and timers live in process memory. Auth, admin and audit use memory even with a configured database. Agent creation and ownership span more than one representation. Some roster and assignment routes check role without binding the requested scope to the actor. Legacy credit paths lack a corresponding funding source. [Registration](../server/src/Lucky5.Infrastructure/Services/ServiceCollectionExtensions.cs) · [Agent routes](../server/src/Lucky5.Api/Controllers/AgentController.cs) · [Auth balances](../server/src/Lucky5.Infrastructure/Services/AuthService.cs) |
| Verification | All 40 frontend cases passed by discovery; the original npm script selected 34. The .NET runner discovered 10 tests. The separate regression executable runs additional cases but omits the backend stake suite, which expects gross-credit accounting and older `bet_change` semantics. Browser discovery and the RTP smoke test measure different things from real funded play. [Backend entry point](../server/tests/Lucky5.Tests/Program.cs) · [Omitted suite](../server/tests/Lucky5.Tests/StakeReservationTests.cs) |

## 1. Establish the real player-path gate

**Owner:** cabinet QA with an API test fixture. **Dependency:** toolkit setup.

1. Fix the verifier to use visible auth controls and the current open machine cards. Fail the process on missed transitions, unexpected page exceptions or violated balance assertions. Store artifacts under a run-specific ignored directory. Cover both normal asset completion and preload fallback.
2. Use an isolated API store with a seeded player, funded wallet, and open Hamra machine. Use the server entropy seam and a controllable clock for deterministic losing, winning, continued DU and terminal hands. Keep test setup outside production routes.
3. Test login → enter → cash-in → BET → DEAL → HOLD → DRAW → collect → lobby. Assert actual server postings as well as displayed fields. Report the last state version and command receipt when a step fails.
4. Reconcile the historical backend reservation tests against available-plus-reserved accounting and current command names. Wire them into the regression executable. Retain their expiry, concurrent command and idempotency cases.

**Gate:** Execute Playwright on desktop and touch against the real API; retain red cases for subsequent milestones until each corresponding fix lands. The default build must distinguish a failed run from successful spec discovery.

## 2. Repair wagers and last-hand funding

**Owner:** cabinet and session handling. Use the player-path fixture first.

1. Project one effective machine profile through lobby listings, snapshots and validation. Include the actual minimum, maximum, increment, close threshold, paytable identity and rules version. Remove the global config overwrite in every client load and refresh path.
2. Keep wallet, machine available, reservation, pending award and theoretical paytable as distinct fields. First BET reserves the minimum or the remaining below-minimum balance. Further presses advance one configured increment and wrap at the tier maximum. Reject off-ladder normal wagers. If the next wager is unaffordable, retain the accepted stake and explain why.
3. Make the ramp visual. One accepted press sends one reservation command; animating each tick sends none. Preserve the reservation identity through lost acknowledgment, cancel, replacement, expiry and leave. Render the paytable against the confirmed stake after the ramp.
4. Enable DEAL from a valid reservation even with zero available credits. Charge DRAW on the server at `min(originalStake, remainingAvailable)`. Return the actual charged amount and remove the conflicting browser check.
5. Project `credits.repeat_stake` independently of the last played stake shown on the cabinet. When it is available, an idle DEAL sends one `repeat_deal` command for that exact amount. Revalidate it in the deal transaction. Require BET to select a lower stake when the last amount is unaffordable.

**Gate:** Cash in 2,650 on Hamra; reserve 2,500 with 150 available; DEAL once with 150 still available; DRAW for 150. With exactly 2,500, DRAW costs zero. With only 650, reserve and deal the 650 final hand. Retry each request and verify one round, one wager and the expected ledger entries. Repeat first wager, maximum/wrap, cancel, and unaffordable increment at all three tiers.

## 3. Give the funded hand a single transition owner

**Owner:** engine and settlement. Build on CleanRoom reducers while keeping presentation activities outside the persisted phase.

| Confirmed state | Permitted progression | Invariant |
|---|---|---|
| Seated and idle | Cash-in, reserve, eligible cash-out | Validate current seat owner, machine and session. |
| Reserved | Replace, cancel, expire, deal | Consume a reservation at most once. |
| Dealt | Set or clear holds, draw | Acknowledge holds on the server. One DRAW produces one hand and one ante. |
| Positive win pending | Collect, split once, open dealer board | Preserve original award, outstanding award and settled amount separately. |
| Double-up active | Permitted switch/swap, guess, split or collect | Persist dealer, trail, board, switches and special state. One guess reveals one challenger. |
| Settled or closed | Present result, return idle, eligible cash-out | Replaying an animation has zero financial effect. |

1. Introduce explicit outstanding-award semantics across start, snapshot, split, collection, expiry and migration. For 101, post 50 and preserve 51. A second start returns the current dealer. A concurrent collect and start cannot both consume the award.
2. Auto-open after win presentation. Early input can open the board. A guess requires an already visible dealer. Cover Ace behavior, two switches, switched 5♠ protection, ordinary ties, protected loss, board bonus, continued boards and crossing the configured close limit. Reject unknown guesses before mutation.
3. Classify Kent once from a non-flush initial board. Cover ascending/descending and the documented ordered Ace-low wheel, out-of-order ranks, straight flush exclusion, and a draw-only straight. Persist progress across misses and verify actual award, precedence, pool reset and counter after the third hit.
4. Validate voluntary cash-out before changing stakes or hands. Preserve threshold and minimum-out behavior as a versioned baseline. On expiry, finish the acknowledged hand and collect its outstanding award even with zero available credits. Persist and retry any unfinished settlement obligation.

**Gate:** Every row has tests for entry, legal and rejected input, reload, and terminal balance. The round history must explain each posted credit.

## 4. Consolidate command dispatch and browser state

**Owner:** application and realtime. Extend `POST /api/Game/cabinet/command`.

- Route DRAW, hold updates, DU actions, cash movements and settlement through the existing idempotent command owner. Preserve compatible REST and hub response shapes through adapters. Require stable identities for repeatable financial actions. Retain one-shot guards for legacy round and reservation operations.
- Derive enabled actions and rejection reasons from shared rules. Include actual jackpot award, half-used flag, held indexes, effective rules version and outstanding award explicitly in snapshots. Reject a mismatched actor, round, session or machine before executing.
- Same identity and same input return the recorded result. Conflicting content rejects. On a lost response resend the original identity. After stale state, reconcile and re-evaluate intent. Broadcast after commit; replay contiguous events or replace with a full snapshot. Give spectators a separate public projection.
- Move browser writes incrementally into one confirmed store. Pending command identity and presentation state have separate owners. Recover from the server on a timeout. Remove the error-path local payout.

**Gate:** Disconnect before and after acknowledgment for reserve, DEAL, DRAW, GUESS, TAKE HALF and TAKE SCORE. The uninterrupted client and the recovered client must end with the same board, balances and allowed actions.

## 5. Make accounts, seats and commands durable

**Owner:** persistence. Depend on the transition and command contracts.

1. Inventory EF mappings against checked-in SQL. Introduce versioned migrations for identities, assignments, accounts, seats, sessions, reservations, rounds, postings, receipts, audit and outbox. In-memory remains a selectable fast test mode.
2. Use a database transaction for state mutation, postings, resulting cursor, immutable receipt and outgoing event. Enforce uniqueness for command identity, consumed reservation and settlement. Serialize shared account, pool and machine updates across processes using database concurrency controls.
3. Persist seat ownership, expiry generation and holds. After five minutes an expiry worker claims the correct lease, completes the round and returns funds. Stale workers cannot release a reclaimed seat. Publish the outbox via a multi-instance SignalR backplane and tolerate redelivery.
4. Rehearse migration with legacy wallet, credit, pool, held stake, active hand, settled amount and historical precision. Reconcile opening and closing totals by account and machine. Preserve in-flight rules versions; flag ambiguous records with source evidence for review.

**Gate:** Race two API instances for a seat, a reservation, a payout and the same agent funds. Kill a process after commit and before the reply. Recover the receipt, matching balances and notification. Database unavailability cannot lead to an unrecorded financial success.

## 6. Extract modules and add operational diagnostics

Extract behind passing player journeys. Keep one deployment and transaction boundary. Reuse `ICabinetVariantEngine`, the factory, draw evaluator, DU engine and existing OpenTelemetry setup.

| Owner | Responsibility |
|---|---|
| Machine rules | Resolve and version effective limits, wager ladder, paytable and policy inputs. |
| Round engine | Own entropy consumption, holds, draw, hand evaluation and base award calculation. |
| Double-up and progressives | Own board transitions, switches, bonuses, Kent and jackpot movements. Return explicit outcomes to settlement. |
| Session and settlement | Own funded seat lifecycle, reservations, pending awards and posting instructions. Use the same settlement logic for players, workers and administrative closures. |
| Application and adapters | Authenticate, dispatch, transact, project snapshots and publish to authorized audiences. Visual timing belongs to the client. |

Trace a user action to its receipt, round, postings and notification. Record phase before/after, machine tier, rules version, rejection code, elapsed time and credit deltas. Keep secrets and unrevealed deck data outside ordinary traces. Provide restricted, read-only replay of completed rounds using the original engine/profile. Track first-bet rejections, time to first DEAL, hands stuck after DEAL, positive wins reaching DU, recovery gaps, overdue settlement and reconciliation discrepancies.

**Gate:** Given a disputed receipt or a report that BET is stuck, support can distinguish insufficient credit, rules mismatch, lost acknowledgment, stale projection and an animation lock.

## 7. Complete operator accounts, credit transfers and audit

**Owner:** operator team. Start read projections after contracts stabilize. Enable financial writes after durable posting passes.

| Actor | Scope |
|---|---|
| Player | Own wallet, funded session, pending award, transaction history and eligible machine cash movements. |
| Agent | Own pool and statement, assigned player creation and management, funding and collection between pool and assigned available wallet, scoped receipts. |
| Admin | Agent activation/deactivation, user and role management, assignments, pool funding, reasoned adjustments, linked reversals, machine/session management, reconciliation and audit. |

1. Atomically create a unique agent/login relationship. Use individual activation credentials. Normalize roles, enforce active status and derive agent scope from the authenticated identity. Preserve past ownership when reassigning a player.
2. Use balanced postings for funding source, agent pool, player wallet, machine available, stake reservation and settlement. Give bonuses and adjustments explicit source and type. Store immutable receipts with actor, reason, timestamp, account pair and resulting balances.
3. A transfer is atomic. Prevent negative balances, spending held credits, duplicate submissions and cross-agent collection. Admin reversals reference original postings; if credits have been spent, surface an outstanding correction for review.
4. Inventory auth balance operations, rewards, recharge, cash-in/out, resets and force-end-session. Route all authorized operations through the same posting and authorization rules. Replace unbacked adjustments.
5. Extend the standalone admin client with searchable agent/player directories, account detail, pool statements, funding and collection, assignment history, suspension/reactivation, machine/session detail and receipt lookup. Show the account pair, amount and reason before posting. Recover a timed-out receipt before another submission.
6. Write the success audit atomically. Record redacted denied/failed privileged attempts separately. Filter by time, actor, agent, player, operation, machine, round and outcome. Add cursor pagination, scoped CSV export and period reconciliation from opening balance through closing balance.

**Gate:** Fund an agent with 10,000, transfer 3,000 to their player, collect 500. Expect 7,500 in pool and 2,500 in wallet with paired postings. A different agent cannot read or act on this player's private records. Retrying, reversing or restarting must produce an explainable statement.

The first journal milestone adds an admin reconciliation baseline on the player detail screen. It uses recorded cash-ins, cash-outs, wagers, antes and settlements to explain the player's current available and reserved machine credits. The next journal step is to record explicit opening amounts and attributable account pairs for each movement, then build period statements from those postings. [Machine credit reconciliation](ONLINE_GAME_VERIFICATION.md#machine-credit-reconciliation)

## 8. Evaluate policy and release the Lebanese cabinet

1. Have the simulator use the production wager, last-hand ante, hand classification, DU settlement and pool accounting. Compare current tiered close limits with the historical 40M profile on the same seeds and strategies. Report amounts wagered and paid, base/DU/jackpot contributions, pending liabilities, close frequency, variance, session lengths and confidence intervals across independent runs. Reconcile simulator postings before proposing production values.
2. Gate by tier and phase. Pass the wager cases, deterministic loss/win/DU/jackpot cases, recovery and two-instance tests, then operator reconciliation. Include touch, background/resume, duplicate inputs, two tabs, occupied seats and spectator access. Run mobile sign-off on actual Android Chrome or a supported Android emulator.
3. Rehearse migration and restore, including in-flight rounds. Canary one Lebanese cabinet. Monitor first DEAL, failed collections, stuck hands, outbox lag and financial discrepancies. Roll back admissions/client rollout independently while continuing to settle accepted rounds on the pinned rules.

For each milestone deliver the failing scenario, code ownership boundary, change, test command, measured result and a redacted trace or receipt. Use the current simulated-credit milestone sequence above for sign-off and handoff.
