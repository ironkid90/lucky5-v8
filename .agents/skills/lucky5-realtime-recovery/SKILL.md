---
name: lucky5-realtime-recovery
description: Investigate lost commands, reconnects, occupied machines, stale projections or abandoned funded sessions.
---

# Realtime Recovery

Trace [hub ownership](../../../server/src/Lucky5.Realtime/CarrePokerGameHub.cs), [HTTP commands](../../../server/src/Lucky5.Api/Controllers/GameController.cs) and the `cabinet.v1` receiver in [game.js](../../../server/src/Lucky5.Api/wwwroot/js/game.js). Separate a command receipt from a SignalR notification. A healthy connection alone does not restore a round.

1. Capture the machine, session, command ID, idempotency key, client sequence and expected state version. A timed-out client must retry its original identity. Reject conflicting content; reconcile a stale version against an authoritative snapshot.
2. Compare `receiveCabinetSnapshot` and pending commands in browser storage with `GetCabinetReplayAsync`. A contiguous replay can advance state; a gap requires a full snapshot. A jackpot-only message must preserve the hand. Verify a delayed animation cannot reapply an older balance.
3. Trace [durable seat leases](../../../server/src/Lucky5.Realtime/Services/DurableMachineSeats.cs) in PostgreSQL mode and the grace timer in the in-memory profile. Test two tabs, two users competing for one seat, and a reconnect just before expiry. Release only the correct lease generation. The expiry worker finishes the last acknowledged holds, collects the outstanding award, and returns funds.
4. Explicitly identify which path used direct REST or a hub mutation. The roadmap consolidates them under one transactional command owner.

Run `dotnet run --project server/tests/Lucky5.Tests/Lucky5.Tests.csproj` for replay and hub regression scenarios. For hosting changes, run the [published process crash fixture](../../../docs/ONLINE_GAME_VERIFICATION.md) against PostgreSQL and Redis. Verify the original receipt, the restored hand and the spectator projection.
