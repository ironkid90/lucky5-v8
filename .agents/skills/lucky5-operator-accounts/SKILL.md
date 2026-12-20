---
name: lucky5-operator-accounts
description: Change admin or agent accounts, credit transfers, player assignments, authorization, statements or audit.
---

# Operator Accounts

Follow [agent routes](../../../server/src/Lucky5.Api/Controllers/AgentController.cs), [agent storage](../../../server/src/Lucky5.Infrastructure/Services/AgentService.cs), [admin mutations](../../../server/src/Lucky5.Infrastructure/Services/AdminService.cs), [credit transfers](../../../server/src/Lucky5.Infrastructure/Services/OperatorCreditService.cs) and [audit writing](../../../server/src/Lucky5.Infrastructure/Services/AdminAuditService.cs). Inventory other writers in AuthService, rewards, game settlement and force-end-session. Trace actor lookup and account ownership separately.

1. Resolve the agent from the authenticated user and check the player assignment on each read, export and write. Reassignment changes future authority and retains transaction history. Use two agents in the test fixture.
2. For admin funding of 10,000 followed by an agent transfer of 3,000 and collection of 500, expect 7,500 in the pool and 2,500 in the player's available wallet. A machine reservation or pending win is outside that available wallet.
3. Record paired postings, receipt, actor, reason, resulting balances and audit record in the same transaction. A repeated transfer returns its original receipt. Concurrent debits cannot spend the same funds. Corrections use linked compensating entries.
4. Check both standalone admin UI calls and server-side scope. A role check followed by an unrestricted route-supplied agent ID is a scope defect. Agent creation, login identity and profile assignment must use one durable representation.
5. Inspect the machine credit reconciliation in the admin user detail. Compare cash-in minus cash-out, DEAL and DRAW charges plus settled awards against available credits plus reservations. Keep pending awards outside that total. A difference calls for checking opening balances and the history of the affected player. [Machine reconciliation verification](../../../docs/ONLINE_GAME_VERIFICATION.md#machine-credit-reconciliation)

Run `dotnet test server/Lucky5.sln` and `dotnet run --project server/tests/Lucky5.Tests/Lucky5.Tests.csproj`. Run the [PostgreSQL and browser cluster checks](../../../docs/ONLINE_GAME_VERIFICATION.md) for receipt filtering, scoped export and assignment history. Handoff evidence includes the two opening and closing balances and the redacted receipt chain.
