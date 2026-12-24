# Lebanese cabinet verification

This records how to verify the online gameplay and operator implementation. The [engineering plan](ONLINE_GAME_IMPLEMENTATION_PLAN.md) retains the original baseline and release criteria.

## Run the checks

Run these commands from the repository root with the SDK from `global.json` and Node 24.

```sh
node tools/agents/lucky5.mjs setup
node tools/agents/lucky5.mjs verify
LUCKY5_BROWSER_FIXTURE=1 node verify-cabinet-e2e.js
python tools/agents/test_deploy_scope.py
dotnet publish server/src/Lucky5.Api -c Release
```

### Exact-SHA release gate

Hosted Actions jobs are diagnostic only when their log endpoint returns
`BlobNotFound`. The release gate runs on the writable PC/IBM self-hosted runner
(labels `self-hosted`, `Windows`, `X64`, `pc-ibm`) and uploads its evidence even
when a check fails. Register that runner before dispatching
`.github/workflows/release-gate.yml`.

The workflow installs Chromium and ffmpeg after `npm ci` so retained failure
videos work on a fresh runner.

```powershell
$sha = (git rev-parse origin/main)
node tools/agents/evidence.mjs --mode release --expected-sha $sha --out "artifacts/evidence/$sha"
```

The resulting `evidence.json` records the exact SHA, clean-tree result, tool
versions, every command and exit code, Node and .NET test counts, Playwright
media inventories, Docker status, local health responses, and optional deployed
health responses. A deployment probe must return successful `/health/live`,
`/health/ready`, and JSON `/health/version` whose `commit_sha` exactly equals
the tested SHA. The gate fails on a mismatch or a missing endpoint.

The browser fixture starts the real ASP.NET host on loopback with temporary in-memory accounts and fixed test entropy. It covers 2,650 → 2,500 reserved → 150 charged on DRAW, 650 → 650 reserved → zero charged on DRAW, and a winning hand through the automatic double-up board. The winning test starts at 10,100, doubles the award to 101,000 and collects it after intentionally losing the first response. It verifies that the retry uses the same command ID and the cabinet receives only one payout. It preserves 10,100 on the idle meter, then reserves the 10,000 minimum on the next BET. The test also waits for the reel to stop on the BIG or SMALL input before the API reveals the challenger. Browser failure traces and screenshots are written to the ignored `artifacts/playwright` directory.

The next 10,000 hand exercises a protected 5♠ through SWITCH. The browser checks the red label below the paytable, waits for the flash to finish, reloads the seat, then collects and verifies the label clears. It presses DEAL again without BET and drops the first repeat acknowledgment after commit. The retry returns the original round and the balance falls by exactly 10,000. The server regressions cover a repeat above the minimum, an unaffordable repeat and reservation priority. The desktop and Pixel 7 runs check the bundled font and meter colors. [Cabinet visual milestone](CABINET_VISUAL_FIDELITY.md)

### PostgreSQL and Redis

Set `LUCKY5_TEST_POSTGRES` to a disposable PostgreSQL database, then run `dotnet test server/Lucky5.sln`. The tests apply migrations and exercise concurrent session creation, command receipts, acknowledged holds on expiry, independent seat claims, scoped operator credits and pool reconciliation.

For a two-process check, start a clean database and Redis. Set `LUCKY5_DATABASE_CONNECTION` to that database and set `LUCKY5_BOOTSTRAP_ADMIN_PASSWORD` to a generated fixture password. Use the database tool to create the first administrator.

```sh
dotnet run --project server/tools/Lucky5.Database -- create-admin admin
```

Run two API processes with the same database, signing key and `ConnectionStrings__SignalR` pointing to Redis. Use distinct `PORT` values and set `Server__LoopbackOnly=true` for the local fixture. After both report healthy at `/health/ready`, pass their URLs as `LUCKY5_NODE_A` and `LUCKY5_NODE_B` and the fixture password as `LUCKY5_FIXTURE_ADMIN_PASSWORD`.

```sh
node tests/integration/lucky5-cluster.mjs
```

The check verifies duplicate deposits on both nodes, a claimed seat blocking a second player, reconnect with the original player on a different node, versioned notifications, spectator privacy, settlement on leave, and 10,000 → 3,000 funded → 500 collected. The final pool and wallet are 7,500 and 2,500. It also checks that a second agent cannot read the first pool or collect from its player.

To exercise process failure, set `LUCKY5_RELEASE_DIRECTORY` to a published API build and set a fixture `JWT__SIGNING_KEY`. Use two unused loopback HTTP ports. With these settings the runner starts and stops both processes itself. A local proxy waits for node A to commit DEAL, kills it, and drops the client connection. The client retries the same envelope on node B and receives the persisted receipt. After node A restarts, both nodes recover the same hand and balance. This mode also verifies PostgreSQL readiness with an unreachable legacy snapshot cache.

### TAKE HALF across API versions

Apply `TakeHalfStepFence` with `dotnet run --project server/tools/Lucky5.Database -- migrate` before starting the new API against PostgreSQL. The migration keeps the legacy split flag set on later steps, including when the old API advances the board. The new API uses the persisted step to determine eligibility. Existing spent allowances remain spent on the current step. During a mixed-version window, send later-step TAKE HALF requests to the new API. Older nodes reject those requests and can still replay receipts already committed under the original command identity.

Run `node tests/integration/lucky5-mixed-take-half.mjs` with the published cluster settings and `LUCKY5_LEGACY_RELEASE_DIRECTORY` pointing to the old published API. This exercises both directions of board advancement, late requests at the old REST aliases, and the new SignalR method against a shared disposable PostgreSQL database and Redis backplane. `TakeHalfDoubleUp(roundId)` remains the step-0 method. Later steps use `TakeHalfDoubleUpAtStep(roundId, expectedRoundIndex)`.

For the readiness rehearsal, prepare a fresh disposable database at `20261205090451_PinnedRoundRules` and run the mixed-version test with `LUCKY5_MIXED_TEST_UPGRADE=1`. The new binary reports readiness 503 until the forward migration, while the legacy binary stays ready. The test applies the migration, bootstraps the fixture administrator, waits for both nodes to become ready, and then runs the gameplay cases.

To roll back the API, retain the forward schema and route requests to the old binary. Later-step TAKE HALF stays unavailable on the old binary, and outstanding awards remain collectible through TAKE SCORE. Keep the migration installed while either release may serve the shared database.

Render QA uses ephemeral state, as described in the engineering plan. The checked-in Cloud Run and Azure deployment workflows configure one instance or replica with file snapshots. Keep those profiles to one writer and drain the old process before a new process opens its snapshot. The mixed-version guard applies to shared PostgreSQL. [QA and hosting plan](ONLINE_GAME_IMPLEMENTATION_PLAN.md)


### Migration and diagnostics

Use a disposable database for each rehearsal. Stop writes to the source during capture. Keep snapshot files in private storage because they contain user records and game state.

```sh
dotnet tool restore
dotnet ef migrations has-pending-model-changes --project server/src/Lucky5.Infrastructure
dotnet run --project server/tools/Lucky5.Database -- migrate
dotnet run --project server/tools/Lucky5.Database -- import-snapshot /private/lucky5-snapshot.json
```

The import accepts a version 2 application snapshot into an empty database. It compares individual wallet and credit balances, machine available and reserved credits, agent pools, and round obligations before committing. A synthetic rehearsal preserved two sessions with 230.50 available credits and a 2,500 reservation, one dealt hand, one audit entry, and three ledger entries. Databases produced directly by the historical SQL scripts still need a source-specific migration rehearsal.

Start an investigation with the command ID, state version, machine and round. With a configured OpenTelemetry metrics endpoint, the `Lucky5.Cabinet` meter exports command counts and duration. Admins can review completed hand replay at `GET /api/Admin/rounds/{roundId}/replay`, audit at `GET /api/Admin/audit` or `/api/Admin/audit.csv`, and agent period totals at `GET /api/Agent/{agentId}/credits/reconciliation`. Audit pagination uses `beforeSequence`. Reconciliation dates use an inclusive start and exclusive end in UTC. Operators can filter and export audit rows from the standalone overview screen. The agent page filters receipts by request or player, exports the scoped statement, and reconciles one pool through its immutable receipts. The user details show the actor and previous and new agent for each recorded assignment.

### Machine credit reconciliation

Open a player in the standalone admin Users page or request `GET /api/Admin/users/{userId}/detail` as an administrator. The all-history machine credit report totals recorded cash-ins, cash-outs, DEAL wagers, DRAW antes, and settled awards. It compares the expected credits against available machine credits plus reserved stake across the player's machines. Outstanding awards are shown separately until settlement. Take-half applies only the already credited amount to the expected balance.

A positive difference means live credits plus reservations exceed the recorded total. A negative difference means the live total is lower. Check imported opening balances, resets and ledger coverage before attributing a difference to a particular round. The projection reads existing records and is suitable for diagnosis. A later journal milestone still needs explicit opening postings, per-machine attribution, reservation transitions, progressive sources, and period statements. [Admin projection](../server/src/Lucky5.Infrastructure/Services/AdminService.cs) · [Two-process test](../tests/integration/lucky5-cluster.mjs)

## Balance comparison

The [CSV](lucky5-lebanese-balance-comparison.csv) records 135,000 hands across five seeds, three stakes, two close policies and three double-up strategies. Reproduce it with `dotnet run --project server/src/Lucky5.Simulation -- --compare-service 1500`. The comparison runs production deal, draw, double-up and settlement code. Measured RTP is the mean of the five seed-level paid-to-wagered ratios. The 95% half-width shows the observed uncertainty across seeds. Double-up delta includes net gains or losses after the original award. Every batch reconciled and ended with zero outstanding awards.

| Minimum stake | Tiered limit | Collect immediately | One guess | Up to three guesses |
|---|---:|---:|---:|---:|
| 2,500 | 11M | 66.20% | 111.05% | 147.03% tiered / 188.53% at 40M |
| 5,000 | 22M | 46.78% | 72.50% | 126.71% tiered / 126.66% at 40M |
| 10,000 | 44M | 42.24% | 59.04% | 103.97% |

The sample exercised two closes under the tiered limits and none under 40M. Progressive awards produce wide intervals, especially at the smallest stake. The results leave the production policy decision open.

## Open release gates

- Measure longer samples with dedicated close and jackpot fixtures, compare the operator results, and select the production rules. The current round pins the variant, rule version and close threshold.
- Sign off on physical Android Chrome or an accelerated emulator. The reported mobile run used a Pixel 7 touch profile in Chromium.
- Rehearse import and rollback with authorized deployment data and run a single-cabinet canary.
- Extend the admin's all-history machine balance check into a unified period journal. Capture attributable openings and movements across wallet, machine, reservations, progressive pools and game settlement.
- Keep Wild Witch behind its own validation and rollout gate.
