# Lucky5 v8 Project Memory — Single Source of Truth

## Architecture & PC Build Environment

- **Primary client**: vanilla HTML/CSS/JS cabinet in `server/src/Lucky5.Api/wwwroot/`
- **Backend authority**: .NET 10 under `server/src/Lucky5.Domain/Game/CleanRoom/` (deterministic RNG, payouts, jackpots, credits, recovery, double-up)
- **Launch**: `.\dev.ps1` → <http://localhost:5051>
- **Build API & Tests**: `dotnet build server/Lucky5.sln`
- **Full Regression Suite**: `dotnet run --project server/tests/Lucky5.Tests/Lucky5.Tests.csproj` (includes 100,000-round Monte Carlo RTP simulation)
- **Unit Tests**: `dotnet test server/Lucky5.sln`
- **Persistence**: in-memory by default (Redis/Postgres configured via appsettings)

### Windows PC Build Invariants (Crucial)
- **.NET SDK Pinning**: `global.json` is pinned to SDK `10.0.302`. (Do not remove: SDK 10.0.400 on this machine has corrupted null-byte files).
- **Workload Resolver**: `Directory.Build.props` explicitly sets `<MSBuildEnableWorkloadResolver>false</MSBuildEnableWorkloadResolver>` to bypass corrupted workload manifests (`10.0.111`).
- **NuGet Source**: `nuget.config` in repo root ensures `nuget.org` package feeds resolve properly.
- **Fast Local Dev Startup**: `appsettings.Development.json` sets `ConnectionStrings:Redis` and `REDIS:CONNECTION` to `""` so local startup is instantaneous (~2s) rather than timing out on Redis connection attempts.

## Visual Target

- Lucky5 uses a 9:16 portrait cabinet with a dark playfield, colored readouts and tactile keys.
- `cabinet-display.css` is the final display layer. It sets the local IBM Plex Mono font, display palette and live key labels. Read the load order in `index.html` for geometry and earlier layers. [Visual milestone](docs/CABINET_VISUAL_FIDELITY.md)

## Card Design Standards

- 2.5:3.5 aspect ratio, pure white background, 1px solid black border, border-radius: 0
- DOM-based card faces (`.card-front .card-corner .card-suit-large`) — no PNG card assets
- `.du-card-slot` sizing: `flex: 0 0 16%`, card frames use `aspect-ratio: 313/528`
- Font sizing: `clamp()` in DU mode, `cqh` units for main hand (game-screen container query context)
- `.active-win-row`: solid white bg (#ffffff) + black text, no cyan glow or text-shadow

## VSYNC-Locked Timing (60Hz Cabinet Clock)

- **One global stagger**: `staggerFrames: 11` (or `12` in wildwitch) drives ALL card reveals (deal, draw/redeal, DU). Deal and redeal (draw) timings are strictly equal and identical (`staggerFrames`, `dealBaseFrames: 5`, `dealDurationFrames: 11`).
- All card animation uses `CabinetClock.delayTicks()` — zero ms→frame conversion jitter
- Config: `game-config.js` → frame values (`staggerFrames: 11`, `dealBaseFrames: 5`, `dealDurationFrames: 11`, `drawStaggerFrames: 11`, `drawRevealStartFrames: 5`)
- Legacy ms aliases via computed getters for backward compat with game.js fallback paths
- Total deal / full redeal: ~900ms (5 cards), animation: cards appear in-place with scale-pop "thump" effect (`.card-deal-thump` / `v8-card-thump-in` keyframe: scale 0.65→1.08→0.94→1.02→1.0). No off-screen slide or drop-from-above. Draw replacement: `.card-draw-thump` / `v8-card-draw-thump` keyframe (scale 0.55→1.10→0.92→1.03→1.0), only non-held cards animate. Old `deal-in`/`slide-in` classes (translateY(-100%) drop) removed.

## Button System

- Live labels in `index.html` handle HOLD/FH and BET/SWITCH. The menu retains its icon asset.
- DEAL/DRAW is red, BET is green, HOLD is yellow, and SWITCH is copper.
- The display stylesheet dims unavailable keys and outlines keyboard focus.
- Menu panel: `position: fixed; z-index: 9999/10000`
- Admin modal (cash-in/cash-out): `position: fixed; z-index: 20000` — must be above menu

## Cabinet Stage (cabinet-stage-vnext.js)

- `dealCards()` / `drawCards()`: cards appear in-place with scale-pop "thump" (`.card-deal-thump` / `.card-draw-thump`)
- Pre-animation hidden states via CSS classes (`.card-pre-deal` / `.card-pre-draw`), not inline styles
- Deck-wide shadow burst on first card landing (`.card-area-thump`)
- `enterDoubleUp()` / `updateDoubleUpTrail()` / `exitDoubleUp()`: DU mode lifecycle
- All timing via `CabinetClock.delayTicks()` with frame counts from `_config`
- The double-up reel uses `shuffleCycleTicks: 12` and `shuffleFlipTicks: 2` from `game-config.js`. The 12-tick cadence matches deal and draw. BIG and SMALL stop the reel before the server returns the challenger.
- The final display layer shares the settle animation across deal, draw and challenger reveals. The stage passes the duration in cabinet ticks. Reduced motion keeps the waiting card stationary and hides the screen flash.
- `last_played_stake` is the played amount shown at idle. `repeat_stake` is the exact amount DEAL can charge now without a reservation. BET starts a new selection rather than repeating.
- The red Lucky5 status follows the confirmed protection flag. The screen flash and card outlines run independently on the cabinet clock.

## Key Files

| File | Role |
|------|------|
| `index.html?v=...` | Cabinet shell, CSS/JS load order, cache-bust versions |
| `game-config.js?v=9` | VSYNC timing, variant identity, paytable, rules, assets, audio |
| `game.js?v=32` | Core engine, state machine, DU logic, fallback render paths |
| `cabinet-stage-vnext.js?v=10` | Card choreography, hold lamps, DU viewport — all `delayTicks()` |
| `cabinet-clock.js?v=1` | 60Hz deterministic tick clock, `delayTicks()`, `CabinetInput` scanner |
| `cabinet-orchestrator-vnext.js?v=2` | State sync, button guards, input capture, deal verification |
| `cabinet-ai9-parity.css` | Legacy cabinet geometry, layers, asset mappings and modal styles |
| `cabinet-display.css` | Final typography, payout and meter colors, keycaps and protection status |
| `cabinet-v8-quality.css?v=9` | Card face CSS, button styles, DU card sizing, disabled states, thump keyframes |

## Cache Busting

- All CSS/JS have version query strings in index.html
- Bump on every change: `?v=N` → `?v=N+1`

## Known Pitfalls

- Stale browser CSS cache can blank paytables/buttons — versioned query strings fix this
- Admin modal was `position: absolute` (trapped in game-screen stacking context) → now `position: fixed; z-index: 20000`
- `.card-suit-large` overflows smaller DU frames without `overflow: hidden` + `clamp()` sizing
- `cqh` units require container query context on `#game-screen` (container-type: size)
- **Build OOM**: If `dotnet build` fails with `OutOfMemoryException` in `GenerateGlobalUsings`, kill the running `Lucky5.Api` process first (it locks the DLLs)

## RTP Engine — Current State (2026-07-28)

**Target:** 80% composite RTP, configurable via `EngineConfig.TargetRtp`.

**RTP Composition:**
- Base game: ~45-50% (controlled by payout scale, target ~42%)
- Double-up: ~35-40% (2 switches + ace auto-win + 5♠ no-lose, pressure-regulated)
- Jackpot: ~3.25% (progressive pools, accumulates slowly)
- **Total target:** 80% via controller auto-adjustment

**Key EngineConfig Values (CoreModels.cs):**
- `TargetRtp = 0.80` — overall RTP target
- `TargetDoubleUpRtp = 0.35` — accepts generous DU (2 switches + ace auto-win)
- `MinimumObservedBaseRtp = 1.50` — un-scaled Lebanese paytable EV (~1.48)
- `MinPayoutScale = 0.25` — floor for controller scaling
- `MaxCorrection = 0.28` — max controller adjustment per step
- `MaxDriftClamp = 0.20` — how much drift the controller can detect
- `DoubleUpRtpHardCap = 0.40` — DU leak clamp threshold
- `DoubleUpPressureMaxKeyRemovals = 35` — max cards removed under pressure
- `CloseThreshold = 40_000_000` — machine close threshold

**Double-Up Game Rules (preserved from original):**
- `MaxSwitchesPerRound = 2` — player sees 3 dealer cards (original + 2 switches)
- `AceCountsHiOrLo = true` — ace auto-wins on challenger position
- `LuckyFiveArmsNoLose = true` — 5♠ found via switch arms no-lose mode
- `FirstLuckyMultiplier = 4` — first 5♠ switch: 4× amount
- `RepeatLuckyMultiplier = 2` — subsequent 5♠ switches: 2× amount

**Deck Pressure System (MachinePolicy.cs) — "Lam3a Engine":**
- **Cold mode (machine running hot):** Removes aces, ADDS duplicate middle ranks (7,8,9,6,10) for close calls
- **Recovery mode (machine running cold):** Adds 5♠ (30% chance), high cards, trap cards
- **Anomaly:** 15% chance per DU session to invert pressure direction entirely
- **Effect:** DU feels tense (close calls, ties, "2 vs 3") not scripted. Every round feels like it could go either way.

**Controller Feedback Loop:**
1. Observed RTP drifts above target → Cold mode kicks in
2. Cold mode removes aces + adds middle ranks → DU win rate drops
3. Players get more close calls → take score earlier → DU contribution drops
4. Observed RTP converges toward target
5. 15% anomaly: sometimes the deck HELPS the player unexpectedly (surprise streaks), sometimes BURNS them

**Simulation Limitations:**
- The simulation uses approximate hand frequencies, not the real draw engine
- Jackpot RTP is inflated (~19% vs real game's ~3.25%) due to simplified progressive pool
- The real game's controller converges to 80% because its jackpot contribution is much lower
- Do NOT rely on simulation RTP numbers as ground truth — they verify the controller LOGIC works, not exact percentages
