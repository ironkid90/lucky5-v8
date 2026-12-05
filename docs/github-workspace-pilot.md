# Lucky5 shared-workspace pilot

The shared record is GitHub, not an individual agent chat. Use the [existing agent toolkit](agent-guide/README.md) for setup and technical context, and the [engineering plan](ONLINE_GAME_IMPLEMENTATION_PLAN.md) to pick scoped work. This pilot does not create a board, install a service, alter existing reviewer settings, or migrate Beads.

## One queue, three roles

| Record | Purpose |
| --- | --- |
| GitHub issue | Public-safe scope, one owner, acceptance criteria, dependencies, and current blocker. |
| Draft PR | One implementation for that issue at a time; commits, current test evidence, and review decisions. |
| Existing Gas Town convoy / Bead | Optional execution record. Link its existing ID or public URL in the GitHub issue and link back from the tool when supported. Do not create a second live backlog for the same work. |

The coordinator (Gabriel or his designated assistant) maintains the queue, checks evidence, and flags decisions. One builder (Codex or a Kilo worker) owns a branch at a time. Reviewers assess the exact PR revision; GitHub Actions decides whether the proposed verification check passed. The maintainer decides whether to merge or deploy. No PR comment, review finding, or passing check is a dispatch or merge instruction.

## Claim → build → verify → hand off

1. **Queue.** For a multi-part outcome, use a parent issue as the convoy and small sub-issues as beads. Link real blockers using [GitHub issue dependencies](https://docs.github.com/en/issues/tracking-your-work-with-issues/using-issues/creating-issue-dependencies). For a single task, use one issue.
2. **Claim.** The coordinator confirms a single owner and records the branch or draft PR. Do not dispatch blocked items. If an item is already claimed in Gas Town/Beads, reuse that owner or arrange an explicit handoff instead of starting a competing Codex job. The GitHub pilot has no automated locking or dispatch.
3. **Verify and review.** The proposed default is Kilo for first-pass review and CodeAnt as a second opinion only for changes touching settlement, credits, or persistence. Ask Codex for a targeted second opinion only when it isn't the builder and there's an open question. Treat other bot output as advisory during the pilot; do not change their settings here. The human or coordinator groups duplicate findings and records one disposition per distinct issue: fixed at a SHA, follow-up issue, or declined with evidence.
4. **Hand off.** Leave a durable update in the issue or draft PR: branch + SHA, tests run and results, remaining blocker, and next owner/action. On a stalled run, state whether unpublished work exists before reassigning. Close the work item only when its acceptance criteria are met; a draft or passing check alone is not completion.

Example convoy: define cabinet startup criteria → verify the frontend against the local API → review evidence. The second issue is blocked by the first; review the tested SHA rather than a stale agent summary.

## Pilot boundaries

- Use the same new verification check on three PRs. It reports the existing Linux/Windows agent toolkit matrix under one stable check name. The toolkit covers the .NET build, xUnit, the standalone backend runner and Node frontend tests; the pilot adds a local Chromium startup smoke test in desktop and mobile profiles on Linux. It is not proof of signed-in gameplay or native Android coverage. Existing end-to-end specs are unchanged.
- Compare actionable findings versus duplicates, time to first usable review, and whether a new owner can resume from a handoff without chat history. After three runs, decide whether to make the check required, remove duplicate deployment-side PR checks, and reuse the templates in one second repo.
- If a private cross-repo GitHub Project is later created, use it as a view over issues, not a second queue. Public issues and PRs remain public regardless of board visibility. Post only public-safe summaries: no credentials, private transcripts, provider links, workstation state, or unpublished artifacts. Do not publish local Beads/Dolt state; resolve any existing tracked runtime artifacts privately before wiring live sync.
- Consider linking the current Gas Town or Gas City runtime only once the manual handoff works. First prove that one existing task ID, claim, blocker, and tested SHA can round-trip without a duplicate assignment. Keep auto-dispatch and deployment out of this pilot.

Pattern references: [Kilo Gas Town concepts](https://kilo.ai/docs/code-with-ai/gastown/concepts), [Gas City workflow formulas](https://github.com/gastownhall/gascity/blob/main/docs/tutorials/05-formulas.md), [Beads durable handoffs](https://gascity.com/guide/beads/).
