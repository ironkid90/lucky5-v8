# Lucky5 Auditing & Observability (Milestone 7)

## Ledger, Settlement and Identity Invariants
Verified by `server/tests/Lucky5.Tests/AuditObservabilityTests.cs` and the existing Milestone 1–3 Playwright/regression suites:
- **Immutable IDs:** `GameRound.RoundId` is a server-owned GUID preserved across hold/draw/replay; every `WalletLedgerEntry.Id` is a non-empty unique GUID with `ReferenceId` bound to the round (`roundId.ToString("N")`).
- **Exactly-once settlement:** Replaying an identical cabinet command (BET, DEAL, DRAW, TAKE SCORE) returns `status = "duplicate"` with the original `stateVersion`/`sequenceNumber`, appending zero duplicate ledger rows or credits.
- **Pending-award reconciliation:** After a completed hand settles, `AdminMachineCreditReconciliation.PendingAwards == 0` and `Difference == 0`; active recoverable rounds with outstanding awards are surfaced in admin overview and inspector.
- **Non-negative balances & accepted-bet/cash-out invariants:** Wallet balance, machine credits, reserved stake, and cash-out conservation are asserted across cash-in → reserve → deal → draw → settle; stale/rejected commands never mutate state.

## Versioned Reports
- `GET /health/version` returns `commit_sha`, `server_time_utc`, `config_version`, `profile_sha256`, `rng_version`, `paytable_version`, and `bonus_rule_version` (plus `Cache-Control: no-store`).
- Admin machine overview reports each cabinet's `configVersion`, `configSha256`, and `deployedSha`.
- Both operator audit CSV exports (`/api/Admin/audit.csv` and `/api/Admin/audit/export/redacted`) append `config_version`, `rng_version`, `paytable_version`, and `deployed_sha` columns to every row.
- The Milestone 4 signed RTP reports (`docs/benchmarks/milestone-4-rtp-benchmark-2026-12.md`, `rtp-benchmark-report.json`) embed exact profile, RNG, paytable, bonus-rule, and SHA-256 signatures.

## Product Analytics Guardrails (`wwwroot/js/product-analytics.js`)
- **No-op by default:** Only enabled when `LUCKY5_ANALYTICS_ENABLED === true/'true'` and not killed; otherwise `track`, `identify`, and error capture return `false` with zero network requests.
- **GUID-only identity:** `identify` accepts only canonical profile GUIDs and forwards only allowlisted traits (`role`, `agent_id`); group calls are scoped to the agent ID.
- **Allowlisted events & properties:** Only explicit event names in `ALLOWED_EVENTS` and properties in `ALLOWED_PROPERTY_NAMES` are accepted; reserved PII keys are dropped. String values are rejected if they contain emails, bearer/token/password markers, or OS user paths.
- **Payload limits & redaction:** Max 32 properties, 128-char strings, 4096-byte payload (compacted deterministically).
- **Sampling:** `LUCKY5_ANALYTICS_SAMPLE_RATE` (0..1, default 1) with optional deterministic `LUCKY5_ANALYTICS_RANDOM` for tests.
- **Rate limit:** Sliding 10-second window capped by `LUCKY5_ANALYTICS_MAX_EVENTS_PER_WINDOW` (default 30).
- **Kill switch:** `LUCKY5_ANALYTICS_KILL_SWITCH`, `LUCKY5_ANALYTICS_CONFIG.killSwitch`, `localStorage['lucky5_analytics_kill_switch']`, `?analytics=off`, or `setKillSwitch(true)` halts all outbound events/identify/errors immediately.
- **Error events:** `captureError(status, traceId, context)` and `captureException(context, { status, traceId })` emit only `status_code`, sanitized `trace_id`, and allowlisted `context` — never messages, stacks, usernames, emails, or tokens. `apiCall` reports failed API requests through this path.

## Structured Server Errors
- Program exception middleware and `ApiExceptionMiddleware` return JSON envelopes containing HTTP status and `TraceId`; 500 responses return only `"Unexpected server error"` with no exception details, file paths, PII, or secrets.
- `ApiClient` normalizes `TraceId` to `traceId` for error observability.

## Red-Team Coverage
- Duplicate command replay, idempotency conflict, stale state versions, stale HOLD/DRAW/BET/DEAL conflicts, two-tab conflicts: `CabinetCommandIntegrityTests`, `cabinet.smoke.spec.js` (Milestone 1/M3 blocks).
- Reconnect/reload/tab-sleep recovery: Milestone 1/M3 Playwright specs.
- Admin authorization & role separation (`player`/`agent` denied, `auditor`/`tester` read-only, admin writes audited): `AdminOperationsTests`, `cabinet.smoke.spec.js` (Milestone 6 block).
- Input validation, privacy redaction, analytics-disabled smoke test: `AuditObservabilityTests`, `product-analytics.test.mjs`, `cabinet.smoke.spec.js` (Milestone 7 block).
