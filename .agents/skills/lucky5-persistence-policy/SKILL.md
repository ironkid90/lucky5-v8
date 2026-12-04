---
name: lucky5-persistence-policy
description: Diagnose credit durability, concurrent settlement, runtime traces or differences between simulation and effective machine policy.
---

# Persistence Policy

Start at [storage registration](../../../server/src/Lucky5.Infrastructure/Services/ServiceCollectionExtensions.cs), then inspect [EF operations](../../../server/src/Lucky5.Infrastructure/Data/Repositories/EfCoreDataStore.cs), [engine configuration](../../../server/src/Lucky5.Domain/Game/CleanRoom/CoreModels.cs), and [trace instrumentation](../../../server/src/Lucky5.Api/Observability/LangfuseObservabilityExtensions.cs).

1. Record store mode and effective profile. In the current checkout, selecting PostgreSQL for `IDataStore` also leaves an in-memory service for some callers. Verify persistence by opening another process and reading the account, hand, seat and receipt.
2. Trace receipt and ledger reference through the command, settlement and notification. Plan a transaction that includes account movements, round state, cursor, receipt and outbox record. Test a crash after commit and before the reply, plus simultaneous commands on different instances.
3. Identify whether a balance report used the approximate regression simulation or the separate [simulation CLI](../../../server/src/Lucky5.Simulation/Program.cs). For a quick CLI diagnostic run `dotnet run --project server/src/Lucky5.Simulation -- --rounds 1000`. Record the strategy, seed configuration, draw ante, actual debits, outstanding awards and payouts by channel.
4. Compare multiple independent seeds under the same rules and player strategies. Preserve pending awards when comparing totals at the run boundary. The observed 104.35% in one approximate 100k regression run is a diagnostic of that model. Production limits and the final RTP profile remain open.

Run the regression executable for existing store, replay and policy cases. Use real PostgreSQL for atomicity evidence and attach a redacted command trace. Keep unrevealed decks and private player details out of ordinary logs.
