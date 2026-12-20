---
name: lucky5-round-settlement
description: Trace a deal, hold, draw, Kent jackpot or double-up award and verify the credited and outstanding portions.
---

# Round Settlement

Start with [CleanRoom draw](../../../server/src/Lucky5.Domain/Game/CleanRoom/FiveCardDrawEngine.cs), [double-up resolution](../../../server/src/Lucky5.Domain/Game/CleanRoom/Lucky5DoubleUpEngine.cs) and the [hand orchestration](../../../server/src/Lucky5.Infrastructure/Services/GameService.Hands.cs). Follow `StartDoubleUpCoreAsync`, `TakeHalfCoreAsync` and `FinalizeDoubleUpAsync` in the [double-up service](../../../server/src/Lucky5.Infrastructure/Services/GameService.DoubleUp.cs). Inspect original award, settled amount, current board, outstanding amount and machine balance after each action.

1. Use a deterministic deal through the test host's entropy seam. Check all held cards survive DRAW and compare the final rank with the configured paytable. A positive award should auto-open the dealer board after the win presentation. Each guess needs a player action.
2. Split an odd 101-credit win before starting double-up. Book 50, keep 51 outstanding and confirm that collecting after a reload credits only 51. Repeat in an active double-up, then race collection against a retry.
3. Cover the dealer's two switches, Ace handling, 5♠ switch protection, ordinary ties, a board bonus on the fifth slot, continued boards and a terminal machine close. Verify the base Ace multiplier is applied exactly once.
4. Classify Kent on the initial, non-flush positional straight. The third qualifying deal pays after any intervening misses. A qualifying draw alone leaves the counter unchanged. Compare pool movement and ledger movement.

Run `node --test tests/frontend/doubleup.test.mjs` and the .NET regression executable. Use the [documented gameplay](../../../docs/LUCKY5_AUTHORITATIVE_GAMEPLAY_REFERENCE.md) and [roadmap](../../../docs/ONLINE_GAME_IMPLEMENTATION_PLAN.md) when code and historical worklogs disagree. Supply the phase sequence and final postings with a settlement fix.
