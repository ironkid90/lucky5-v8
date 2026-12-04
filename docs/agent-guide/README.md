# Working on a Lucky5 task

Start with the symptom, choose a row below, and follow the links into the implementation. Run commands from the repository root. The [engineering plan](../ONLINE_GAME_IMPLEMENTATION_PLAN.md) identifies confirmed defects, agreed behavior and unfinished milestones.

| Task | Skill |
|---|---|
| Login works but BET, DEAL or DRAW stalls | [Cabinet wagers](../../.agents/skills/lucky5-cabinet-wagers/SKILL.md) |
| A hand pays incorrectly or fails to enter double-up | [Round settlement](../../.agents/skills/lucky5-round-settlement/SKILL.md) |
| A seat, input or displayed balance changes after reconnect | [Realtime recovery](../../.agents/skills/lucky5-realtime-recovery/SKILL.md) |
| Player transfer, pool adjustment, assignment or audit | [Operator accounts](../../.agents/skills/lucky5-operator-accounts/SKILL.md) |
| Desktop or Android Chrome journey, input or animation | [Browser QA](../../.agents/skills/lucky5-browser-qa/SKILL.md) |
| State durability, diagnostic traces or balance reports | [Persistence and policy](../../.agents/skills/lucky5-persistence-policy/SKILL.md) |
| ASP.NET Core controller contracts and HTTP semantics | [.NET Foundation Web API guide](../../.agents/skills/dotnet-webapi/SKILL.md) |

## Follow a player action

1. ASP.NET serves the cabinet [markup](../../server/src/Lucky5.Api/wwwroot/index.html). Authenticated players select an open machine in the lobby. The [hub](../../server/src/Lucky5.Realtime/CarrePokerGameHub.cs) tracks occupancy, groups, heartbeat and reconnect. The browser can reach the cabinet screen before it has successfully reserved a stake.
2. In [game.js](../../server/src/Lucky5.Api/wwwroot/js/game.js), trace `doBet` → `submitCabinetCommand` → `POST /api/Game/cabinet/command`. The [controller](../../server/src/Lucky5.Api/Controllers/GameController.cs) obtains the actor identity. In [GameService](../../server/src/Lucky5.Infrastructure/Services/GameService.cs), follow `SubmitCabinetCommandAsync` → `ExecuteCabinetCommandAsync` → `ReserveStakeAsync`. Compare selected machine limits, available credits, reserved amount, reservation ID and returned state version.
3. DEAL consumes the reservation, starts a round and returns a hand snapshot. HOLD currently has browser state. DRAW uses direct REST and asks the [CleanRoom engine](../../server/src/Lucky5.Domain/Game/CleanRoom/FiveCardDrawEngine.cs) to replace unheld cards. A positive result becomes a pending award. `StartDoubleUpAsync` and the [double-up engine](../../server/src/Lucky5.Domain/Game/CleanRoom/Lucky5DoubleUpEngine.cs) advance the dealer board.
4. The browser applies a command response or a realtime snapshot and refreshes controls. Separate the last confirmed round and credits from animation variables such as `betRampRunning` and `_actionLock`. Unified command dispatch, persistent holds and atomic settlement are milestones 3–5.

## Follow an operator action

**Today.** The standalone [admin client](../../server/src/Lucky5.Api/wwwroot/admin/js/admin-api.js) calls agent creation, pool load, assignment and roster routes. Follow [AgentController](../../server/src/Lucky5.Api/Controllers/AgentController.cs) → [AgentService](../../server/src/Lucky5.Infrastructure/Services/AgentService.cs) → `IDataStore` and the process-local caches. Admin wallet adjustment runs through [AdminController](../../server/src/Lucky5.Api/Controllers/AdminController.cs) → [AdminService](../../server/src/Lucky5.Infrastructure/Services/AdminService.cs) with separate audit writing. Creation, assignment and lookup can consult different representations of the agent or player.

**Target transaction.** For a funded player, resolve the agent from the authenticated principal, check the assignment, debit that agent's pool, credit the player's available wallet, write a receipt and audit record, then publish after commit. Collection uses the reverse pair. The receipt and resulting balances must survive retries. The [operator workflow](../../.agents/skills/lucky5-operator-accounts/SKILL.md) specifies the verification amounts.

## Development profiles

- **Web cabinet.** Install Git, Node 24 with npm, and the SDK selected by [global.json](../../global.json). Run `node tools/agents/lucky5.mjs doctor`, then `setup`, `verify`, and `start` using the same command prefix. Chromium is installed per user during setup. On a minimal Linux image missing browser libraries, install the distribution prerequisites using `npx playwright install-deps chromium` after setup. Default host port is 5051. Set `PORT` in the shell for a second instance. The [PowerShell launcher](../../dev.ps1) also starts the cabinet.
- **Database work.** Use an isolated PostgreSQL database. Set `ConnectionStrings__Database` locally, for example `Host=localhost;Database=lucky5_dev;Username=lucky5` with authentication supplied locally. Inspect [store registration](../../server/src/Lucky5.Infrastructure/Services/ServiceCollectionExtensions.cs), the [EF model](../../server/src/Lucky5.Infrastructure/Data/Lucky5DbContext.cs) and [initial SQL](../../server/sql/001_initial_schema.sql) before exercising migrations. Changing the connection string currently changes only part of the stack.
- **Cache and recovery.** `ConnectionStrings__Redis` configures the existing Redis-backed persistence option. `Persistence__FileStore__RootPath` selects a local snapshot directory. A multi-instance SignalR backplane and a durable seat lease are roadmap work. Use separate profiles for restart and in-memory tests.
- **Android web.** Playwright's touch profile runs on the development host. Physical Android Chrome QA needs an attached device and ADB, or a booted emulator with supported acceleration. For a USB device, `adb reverse tcp:5051 tcp:5051` exposes the running cabinet to Chrome on the device. Record browser, viewport, device and host profile.

## Read a test result

`verify` builds the solution, runs all frontend test files, runs discovered .NET tests, runs the regression executable (including its approximate simulation), and lists the checked-in browser specs. Run `npx playwright test --config tools/agents/playwright.config.cjs` against a running API to execute those specs. The existing selectors and preload issue are documented baseline failures. A funded, deterministic, browser-to-ledger journey is the first implementation milestone. The separate [simulation CLI](../../server/src/Lucky5.Simulation/Program.cs) has its own project and strategies.

For a handoff, record the revision, active variant and machine tier, test command, expected and observed result, and a redacted trace or receipt identifier. Record which parts you verified on a browser, on an actual device, or on PostgreSQL. See [upstream sources and provenance](sources.md).
