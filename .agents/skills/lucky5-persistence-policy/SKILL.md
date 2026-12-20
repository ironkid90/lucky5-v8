---
name: lucky5-persistence-policy
description: Diagnose credit durability, concurrent settlement, runtime traces or differences between simulation and effective machine policy.
---

# Persistence Policy

Start at [storage registration](../../../server/src/Lucky5.Infrastructure/Services/ServiceCollectionExtensions.cs), then inspect [EF operations](../../../server/src/Lucky5.Infrastructure/Data/Repositories/EfCoreDataStore.cs), [engine configuration](../../../server/src/Lucky5.Domain/Game/CleanRoom/CoreModels.cs), and [trace instrumentation](../../../server/src/Lucky5.Api/Observability/LangfuseObservabilityExtensions.cs).

1. Record store mode and effective profile. The PostgreSQL profile uses database seats and skips legacy snapshot recovery. Verify persistence by opening another process and reading the account, hand, seat and receipt.
2. Trace receipt and ledger reference through the command, settlement and notification. Verify account movements, round state, cursor, receipt and outbox commit in the same transaction. Test a crash after commit and before the reply, plus simultaneous commands on different instances.
3. Identify whether a balance report used the approximate regression simulation or the separate [simulation CLI](../../../server/src/Lucky5.Simulation/Program.cs). Use `dotnet run --project server/src/Lucky5.Simulation -- --compare-service 1500` for the production-engine comparison. Record the strategy, seed configuration, draw ante, actual debits, outstanding awards and payouts by channel.
4. Compare multiple independent seeds under the same rules and player strategies. Preserve pending awards when comparing totals at the run boundary. The observed 104.35% in one approximate 100k regression run is a diagnostic of that model. Production limits and the final RTP profile remain open.

For a release receipt, pin the full SHA and compare the service-mode CSV output with the [checked-in reference](../../../docs/lucky5-lebanese-balance-comparison.csv). Keep the seed set, hands per seed, profile, strategy, paid-to-wagered ratio, seed-level uncertainty and outstanding obligations with the comparison. Record any difference before changing policy. Obtain the product owner's explicit decision on the candidate profile and limits. [Release evidence and dependencies](../../../docs/ONLINE_GAME_IMPLEMENTATION_PLAN.md#milestones-in-dependency-order)

Run the regression executable for existing store, replay and policy cases. Use real PostgreSQL for atomicity evidence and attach a redacted command trace. Keep unrevealed decks and private player details out of ordinary logs.
