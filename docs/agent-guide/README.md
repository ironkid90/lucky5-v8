# Working on a Lucky5 task

Start with the symptom, choose a row below, and follow the links into the implementation. Run commands from the repository root. The [parent roadmap](../ONLINE_GAME_IMPLEMENTATION_PLAN.md#simulated-credit-release-handoff) records the current refs, merged handoff, dependency order and next owner. Check the [first cabinet PR](../ONLINE_GAME_IMPLEMENTATION_PLAN.md#first-cabinet-pr-after-the-baseline) before claiming a gameplay change. The [verification guide](../ONLINE_GAME_VERIFICATION.md) lists current commands and open release gates.

| Task | Skill |
|---|---|
| Every coding, debugging, review or handoff task | [Engineering workflow](../../.agents/skills/lucky5-engineering-workflow/SKILL.md) (always applied through `AGENTS.md`) |
| CI failures, runner setup, release evidence, Docker or deployment health | [Release evidence](../../.agents/skills/lucky5-release-evidence/SKILL.md) |
| Login works but BET, DEAL or DRAW stalls | [Cabinet wagers](../../.agents/skills/lucky5-cabinet-wagers/SKILL.md) |
| A hand pays incorrectly or fails to enter double-up | [Round settlement](../../.agents/skills/lucky5-round-settlement/SKILL.md) |
| A seat, input or displayed balance changes after reconnect | [Realtime recovery](../../.agents/skills/lucky5-realtime-recovery/SKILL.md) |
| Player transfer, pool adjustment, assignment or audit | [Operator accounts](../../.agents/skills/lucky5-operator-accounts/SKILL.md) |
| Desktop or Android Chrome journey, input or animation | [Browser QA](../../.agents/skills/lucky5-browser-qa/SKILL.md) |
| Paytable, controls, typography or the protection status | [Cabinet visual fidelity](../CABINET_VISUAL_FIDELITY.md) |
| State durability, diagnostic traces or balance reports | [Persistence and policy](../../.agents/skills/lucky5-persistence-policy/SKILL.md) |
| ASP.NET Core controller contracts and HTTP semantics | [.NET Foundation Web API guide](../../.agents/skills/dotnet-webapi/SKILL.md) |

## Follow a player action

1. ASP.NET serves the cabinet [markup](../../server/src/Lucky5.Api/wwwroot/index.html). Authenticated players select an open machine in the lobby. The [hub](../../server/src/Lucky5.Realtime/CarrePokerGameHub.cs) tracks occupancy, groups, heartbeat and reconnect. The browser can reach the cabinet screen before it has successfully reserved a stake.
2. In [game.js](../../server/src/Lucky5.Api/wwwroot/js/game.js), trace `doBet` → `submitCabinetCommand` → `POST /api/Game/cabinet/command`. The [controller](../../server/src/Lucky5.Api/Controllers/GameController.cs) obtains the actor identity. Follow [cabinet command dispatch](../../server/src/Lucky5.Infrastructure/Services/GameService.CabinetCommands.cs) to [stake reservation](../../server/src/Lucky5.Infrastructure/Services/GameService.Sessions.cs). Compare selected machine limits, available credits, reserved amount, reservation ID and returned state version.
3. DEAL consumes the reservation, starts a round and returns a hand snapshot. HOLD persists the mask. DRAW uses the command endpoint and asks the [CleanRoom engine](../../server/src/Lucky5.Domain/Game/CleanRoom/FiveCardDrawEngine.cs) to replace unheld cards. A positive result becomes a pending award. `StartDoubleUpAsync` and the [double-up engine](../../server/src/Lucky5.Domain/Game/CleanRoom/Lucky5DoubleUpEngine.cs) advance the dealer board.
4. The browser applies a command response or a realtime snapshot and refreshes controls. Separate the last confirmed round and credits from animation variables such as `betRampRunning` and `_actionLock`.

## Follow an operator action

The standalone [admin client](../../server/src/Lucky5.Api/wwwroot/admin/js/admin-api.js) calls [AgentController](../../server/src/Lucky5.Api/Controllers/AgentController.cs) and [AdminController](../../server/src/Lucky5.Api/Controllers/AdminController.cs). For wallet funding, follow [OperatorCreditService](../../server/src/Lucky5.Infrastructure/Services/OperatorCreditService.cs) through actor and assignment checks, signed pool and wallet movements, the receipt, and the audit record. Collection uses the reverse movement. The [operator workflow](../../.agents/skills/lucky5-operator-accounts/SKILL.md) specifies the verification amounts.

## Development profiles

- **Web cabinet.** Install Git, Node 24 with npm, and the SDK selected by [global.json](../../global.json). Run `node tools/agents/lucky5.mjs doctor`, then `setup`, `verify`, and `start` using the same command prefix. Chromium is installed per user during setup. On a minimal Linux image missing browser libraries, install the distribution prerequisites using `npx playwright install-deps chromium` after setup. Default host port is 5051. Set `PORT` in the shell for a second instance. The [PowerShell launcher](../../dev.ps1) also starts the cabinet.
- **Database work.** Use an isolated PostgreSQL database. Set `ConnectionStrings__Database` locally, for example `Host=localhost;Database=lucky5_dev;Username=lucky5` with authentication supplied locally. Inspect [store registration](../../server/src/Lucky5.Infrastructure/Services/ServiceCollectionExtensions.cs), the [EF model](../../server/src/Lucky5.Infrastructure/Data/Lucky5DbContext.cs) and [initial SQL](../../server/sql/001_initial_schema.sql) before exercising migrations. Apply migrations with the database tool before starting the fixture.
- **Cache and recovery.** `ConnectionStrings__Redis` configures the existing Redis-backed persistence option. `LUCKY5_STATE_DIR` selects a local snapshot directory. With PostgreSQL configured, seats use durable leases, and `ConnectionStrings__SignalR` enables the Redis backplane. Use separate profiles for restart and in-memory tests.
- **Android web.** Playwright's touch profile runs on the development host. Physical Android Chrome QA needs an attached device and ADB, or a booted emulator with supported acceleration. For a USB device, `adb reverse tcp:5051 tcp:5051` exposes the running cabinet to Chrome on the device. Record browser, viewport, device and host profile.

## Read a test result

`verify` builds the solution, runs all frontend test files, runs discovered .NET tests, runs the regression executable (including its approximate simulation), and lists the checked-in browser specs. Run `LUCKY5_BROWSER_FIXTURE=1 node verify-cabinet-e2e.js` for the deterministic funded journey, or use `LUCKY5_URL` with a separate disposable API host for the two non-deterministic wager checks. The separate [simulation CLI](../../server/src/Lucky5.Simulation/Program.cs) has its own project and strategies.

For a handoff, record the revision, active variant and machine tier, test command, expected and observed result, and a redacted trace or receipt identifier. Record which parts you verified on a browser, on an actual device, or on PostgreSQL. See [upstream sources and provenance](sources.md).
