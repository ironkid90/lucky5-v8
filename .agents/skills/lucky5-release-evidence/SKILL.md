---
name: lucky5-release-evidence
description: Run and interpret Lucky5 release checks, CI failures, Docker builds, deployment health probes and exact-SHA evidence.
---

# Lucky5 Release Evidence

Use for CI, runner, container, release or deployment work. Follow [the verification guide](../../../docs/ONLINE_GAME_VERIFICATION.md) and [the release workflow](../../../.github/workflows/release-gate.yml).

- Select one full expected SHA. A release pass requires a clean checkout at that same SHA. Treat dirty-checkout results as diagnostics.
- The writable PC/IBM workflow installs npm dependencies and Playwright Chromium plus ffmpeg, then runs `tools/agents/evidence.mjs`. For direct runs use `node tools/agents/evidence.mjs --mode release --expected-sha <sha> --out artifacts/evidence/<sha> --render-url <url> --require-deployment`.
- Require executed `npm test`, .NET build/tests, regression suite and Playwright fixtures. Spec listing is discovery only. The gate also builds both .NET 10 Dockerfiles. Report skipped optional database tests and unavailable Docker explicitly.
- Read `evidence.json` for expected/actual SHA, gate booleans, test counts, command exit codes, artifact hashes and health responses. Keep its `summary.md` with it.
- If a hosted job log returns `404 BlobNotFound`, record the log as unavailable. Keep the observed job conclusion separate from PC/IBM evidence.
- Require 200 responses from `/health/live` and `/health/ready`, plus JSON `/health/version` whose `commit_sha` equals the tested SHA. Deploy only a tested SHA, and use the manual deployment workflow only when deployment is requested.
- Keep credentials, player data, local user paths and unrevealed cards out of artifacts. RTP simulation output is diagnostic and does not approve payout or RNG changes.
