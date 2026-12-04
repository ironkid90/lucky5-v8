---
name: lucky5-cabinet-wagers
description: Diagnose incorrect machine limits, a stuck BET ramp, a rejected reservation or an unfinished last hand.
---

# Cabinet Wagers

Follow `doBet`, `setButtonStates` and `doDeal` in [game.js](../../../server/src/Lucky5.Api/wwwroot/js/game.js). Compare the authenticated machine listing and command snapshot to public configuration. At the baseline, global `minStake` and `maxStake` can overwrite a selected machine's limits during initial load and lobby updates. Check [seeded machines](../../../server/src/Lucky5.Infrastructure/Services/InMemoryDataStore.cs) and `ReserveStakeAsync` in [GameService](../../../server/src/Lucky5.Infrastructure/Services/GameService.cs).

1. Record machine ID, tier, available credits, stake increment, reservation ID, expiry and accepted state version before BET.
2. On a normally funded Hamra cabinet, first BET should reserve 2,500. Next BET advances one configured increment. A cosmetic tick only changes presentation. DEAL consumes the confirmed amount once. Check a cancel, replacement, rejected increment and a response lost after commit.
3. Exercise 2,650 funded credits. Reserve 2,500 leaving 150, deal, then draw for 150. Repeat with exactly 2,500 (zero draw ante) and with 650 (a below-minimum final hand). Inspect both persisted ledger entries and displayed balances.
4. Compare the browser guard with `DrawCoreAsync`. A hold screen plus “NOT ENOUGH MACHINE CREDITS FOR DRAW” can mean the browser stopped the action before the server saw it.

Run `node --test tests/frontend/stake-reservation.test.mjs` for the client contract and `dotnet run --project server/tests/Lucky5.Tests/Lucky5.Tests.csproj` for included service scenarios. The standalone backend stake suite needs reconciliation with available-credit accounting in milestone 1. Finish with a funded browser trace on every affected tier.
