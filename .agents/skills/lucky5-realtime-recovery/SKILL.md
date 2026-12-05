---
name: lucky5-realtime-recovery
description: Investigate lost commands, reconnects, occupied machines, stale projections or abandoned funded sessions.
---

# Realtime Recovery

Trace [hub ownership](../../../server/src/Lucky5.Realtime/CarrePokerGameHub.cs), [HTTP commands](../../../server/src/Lucky5.Api/Controllers/GameController.cs) and the `cabinet.v1` receiver in [game.js](../../../server/src/Lucky5.Api/wwwroot/js/game.js). Separate a command receipt from a SignalR notification. A healthy connection alone does not restore a round.

1. Capture the machine, session, command ID, idempotency key, client sequence and expected state version. A timed-out client must retry its original identity. Reject conflicting content; reconcile a stale version against an authoritative snapshot.
2. Compare `receiveCabinetSnapshot` and pending commands in browser storage with `GetCabinetReplayAsync`. A contiguous replay can advance state; a gap requires a full snapshot. A jackpot-only message must preserve the hand. Verify a delayed animation cannot reapply an older balance.
3. Trace the five-minute grace timer and the current process-local occupancy dictionaries. Test two tabs, two users competing for one seat, and a reconnect just before expiry. Release only the correct lease generation. The target expiry worker finishes the last acknowledged holds, collects the outstanding award, and returns funds.
4. Explicitly identify which path used direct REST or a hub mutation. The roadmap consolidates them under one transactional command owner.

Run `dotnet run --project server/tests/Lucky5.Tests/Lucky5.Tests.csproj` for replay and hub regression scenarios. For a change affecting hosting, add a real two-process restart test against PostgreSQL and verify one receipt, one terminal posting and the restored private player view.
