---
name: lucky5-cabinet-wagers
description: Diagnose incorrect machine limits, a stuck BET ramp, a rejected reservation or an unfinished last hand.
---

# Cabinet Wagers

Follow `doBet`, `setButtonStates` and `doDeal` in [game.js](../../../server/src/Lucky5.Api/wwwroot/js/game.js). Compare the authenticated machine listing and command snapshot. Check [machine wager rules](../../../server/src/Lucky5.Domain/Game/CleanRoom/MachineWagerRules.cs) and `ReserveStakeAsync` in the [session service](../../../server/src/Lucky5.Infrastructure/Services/GameService.Sessions.cs).

1. Record machine ID, tier, available credits, stake increment, reservation ID, expiry and accepted state version before BET.
2. On a normally funded Hamra cabinet, first BET should reserve 2,500. Next BET advances one configured increment. A cosmetic tick only changes presentation. DEAL consumes the confirmed amount once. After settlement `last_played_stake` is the display amount and `repeat_stake` is the currently permitted exact repeat. An idle DEAL with no reservation sends `repeat_deal` once. Retry the same command identity if its reply is lost. BET starts a new reservation at the minimum. Check cancellation, reservation priority, an unaffordable last stake and a duplicate repeat receipt. [Command dispatch](../../../server/src/Lucky5.Infrastructure/Services/GameService.CabinetCommands.cs)
3. Exercise 2,650 funded credits. Reserve 2,500 leaving 150, deal, then draw for 150. Repeat with exactly 2,500 (zero draw ante) and with 650 (a below-minimum final hand). Inspect both persisted ledger entries and displayed balances.
4. Compare the browser guard with `DrawCoreAsync`. A hold screen plus “NOT ENOUGH MACHINE CREDITS FOR DRAW” can mean the browser stopped the action before the server saw it.

Run `node --test tests/frontend/stake-reservation.test.mjs` for the client contract and `dotnet run --project server/tests/Lucky5.Tests/Lucky5.Tests.csproj` for included service scenarios. The regression executable includes the backend stake suite. Finish with a funded browser trace on every affected tier.
