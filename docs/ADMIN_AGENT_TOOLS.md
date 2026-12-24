# Lucky5 Admin Console & Agent Tools (Milestone 6)

## Role Separation
| Role | Admin Console | Capabilities |
|---|---|---|
| `admin` | Full control | Read all admin views, write users/roles/agents/machines, run confirmed QA actions, control agent registry, export audits |
| `auditor` | Read-only (default) | Dashboard, users (read), agents, machines overview, round inspector/replay, audit log, redacted audit export, agent registry (read) |
| `tester` | Read-only QA | Machines overview, round inspector/replay, agents summary, agent registry (read) — no user PII, credits, QA actions, or audit log |
| `player` / `agent` | No admin console | Existing gameplay/agent behavior unchanged |

Write endpoints require `admin`; auditor/tester attempts are rejected server-side (`401`) regardless of UI state.

## Endpoints
- `GET /api/Admin/roles/me` — current role, readOnly flag, capabilities.
- `GET /api/Admin/machines/overview` — per-machine configuration version, profile SHA-256, deployed SHA, current round/state, active connections, active rounds, pending liabilities, round count, door state.
- `GET /api/Admin/rounds?machineId=&take=` — recent recorded rounds.
- `GET /api/Admin/rounds/{roundId}/inspect` — debits, awards, postings, double-up chain, TAKE HALF postings, command sequence (expected/applied state versions, status, error code, retry flags), events, retry/reconnect counts, recorded-fact replay result.
- `GET /api/Admin/rounds/{roundId}/replay` — deterministic replay strictly from recorded `SeedToken`, `Deck`, `InitialCards`, and `Held` mask; never generates a new random result.
- `POST /api/Admin/qa/actions` — `temporary_reset`, `simulated_credit_seed`, `cabinet_disable`, `cabinet_enable`. Requires `confirmed: true` and non-empty audit `reason`.
- `GET /api/Admin/audit/export/redacted` — CSV export with secrets/tokens/emails/OS paths scrubbed (`Cache-Control: no-store`).
- `GET /api/Admin/agent-tools/registry` — registered agents, capabilities, owner, branch/SHA, task, lease/heartbeat, evidence path, blocker state, duplicate-work flags, registry audit trail.
- `POST /api/Admin/agent-tools/registry/register` — enforces one active owner per branch/task; same-commit collisions are flagged as duplicate work.
- `POST /api/Admin/agent-tools/registry/{agentId}/heartbeat` — renews lease (30–3600s, default 300s).
- `POST /api/Admin/agent-tools/registry/{agentId}/pause|resume|stop` — requires audit reason; stops release lease and block heartbeats.

## CLI
`tools/agents/agent-client.mjs` uses `LUCKY5_API_URL` (default `http://127.0.0.1:5051`) and `LUCKY5_ADMIN_TOKEN` (env only; never printed):

```powershell
node tools/agents/agent-client.mjs register --agent-id a1 --name "Builder" --owner owner1 `
  --capabilities build,test --branch m6-admin-agents --commit d0f6604 --task-id m6 --task-title "Milestone 6"
node tools/agents/agent-client.mjs heartbeat --agent-id a1 --blocker "waiting on review" --lease 300
node tools/agents/agent-client.mjs pause --agent-id a1 --reason "operator hold"
node tools/agents/agent-client.mjs list
```
