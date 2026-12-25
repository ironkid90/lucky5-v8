# Lucky5 engineering instructions

From the repository root, run `node tools/agents/lucky5.mjs doctor` to inspect your setup. Follow the [quick start](README.md) and select a workflow from the [agent guide](docs/agent-guide/README.md). The [online engineering plan](docs/ONLINE_GAME_IMPLEMENTATION_PLAN.md) records product decisions, known failures, and milestone acceptance cases.

## Shared skills for every agent

For every coding, debugging, review or handoff task, read [.agents/skills/lucky5-engineering-workflow/SKILL.md](.agents/skills/lucky5-engineering-workflow/SKILL.md). Then load only the task-specific skill or skills linked from the agent guide. For CI, release, Docker, deployment or health checks, use [.agents/skills/lucky5-release-evidence/SKILL.md](.agents/skills/lucky5-release-evidence/SKILL.md). `CLAUDE.md`, `GEMINI.md` and `.github/copilot-instructions.md` route their agents through this shared file.

- Trace a change from the actual cabinet or operator entry point to its server handler, storage write and returned snapshot. Preserve existing edits and compatibility contracts. Report the revision, command, result and remaining uncertainty.
- Keep authoritative card, payout and special-card rules in the CleanRoom domain. The server owns credits, sessions, jackpots and realtime state. Build the whole solution after domain changes.
- Preserve the portrait 9:16 cabinet, DOM cards, red DEAL, green BET, yellow HOLD, and mechanical pacing. Clamp the viewport with dynamic viewport height. Keep modal overlays at body level, close menus before opening prompts, and register new sound events in the audio module.
- Read [current tuning notes](mem.md), [gameplay rules](docs/LUCKY5_AUTHORITATIVE_GAMEPLAY_REFERENCE.md) and [machine behavior](docs/MACHINE_BEHAVIOR_REFERENCE.md) before changing engine behavior. Preserve the switch allowance, Ace rules and switched 5♠ protection. Machine limits and final balance policy are open decisions.
- Use the command receipts, signed credit movements and recovery invariants in the plan to verify financial changes. Keep credentials, unrevealed deck data and player personal information out of artifacts.

## Optional workstation integrations

Use repository files, Git, and local text search on a fresh checkout. When supplied by the host, ContextStream can provide indexed project context and vexp can provide impact analysis. Existing Windows installations may manage their MCP configuration through their local MCP hub. The [multi-agent workstation guide](MULTI_AGENT_README.md) describes the optional orchestration scripts.
