---
name: lucky5-engineering-workflow
description: Apply the Lucky5 project workflow to coding, debugging, reviews and handoffs while keeping repository investigation focused.
---

# Lucky5 Engineering Workflow

Use on every repository task. Root `AGENTS.md` is the shared agent entry point. Use the [agent guide](../../../docs/agent-guide/README.md) to load only the task skills that fit the work.

- Start at the repository root. Run `node tools/agents/lucky5.mjs doctor`, then inspect `git status --short --branch` and `git rev-parse HEAD`. Preserve pre-existing edits.
- Use `rg -n` to find the relevant symbols and tests. Read focused code and reference sections. For routine changes, avoid loading full history or roadmap documents. Historical notes can drift, so compare them with current source, tests and accepted plan decisions.
- For engine changes, read `mem.md`, `docs/LUCKY5_AUTHORITATIVE_GAMEPLAY_REFERENCE.md` and `docs/MACHINE_BEHAVIOR_REFERENCE.md` as required by `AGENTS.md`.
- Trace a real cabinet or operator action through its HTTP/SignalR contract, handler, authoritative logic, persistence write and returned snapshot/receipt. Follow command identity and state version. Separate confirmed state from optimistic UI and animation state.
- Keep CleanRoom authoritative for card and payout rules, and the server authoritative for credits, sessions, awards and realtime state. Preserve command receipts, idempotency and non-negative balance invariants. Do not change payout or RNG policy without an explicit product decision.
- Choose checks that cover the changed path. Build the whole solution after domain changes. Run browser fixtures when validating browser journeys. Report the revision, commands, results, skipped checks and remaining uncertainty without pasting full logs. Keep secrets, player data and unrevealed deck data out of artifacts.
