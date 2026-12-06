---
name: lucky5-browser-qa
description: Validate the cabinet in desktop Chromium, touch emulation or Android Chrome and investigate browser input, preload or animation faults.
---

# Browser Qa

Run `node tools/agents/lucky5.mjs setup`, then `LUCKY5_BROWSER_FIXTURE=1 node verify-cabinet-e2e.js` for a local funded run. Pass `--list` to discover cases. The [verification guide](../../../docs/ONLINE_GAME_VERIFICATION.md) also covers running against a separate server. Capture traces with `npx playwright show-trace <trace.zip>`. Use disposable test accounts on a local API.

1. Sign in via the visible auth controls, wait for the lobby and choose an open machine. Record page errors and check the configured minimum against the snapshot.
2. In the deterministic win, confirm that the last stake stays on the meter after collection. Exercise both paths. BET reserves the minimum and DEAL without BET charges the exact last stake. Use the [browser spec](../../../tests/e2e/cabinet.smoke.spec.js) to trace the lost repeat reply, original command identity, round and one debit.
3. Use `node --test tests/frontend/cabinet-clock.test.mjs` for cadence at 60 Hz and 120 Hz and after a dropped frame. Deal stagger, draw stagger and reel cycle use 12 ticks. The shared card settle duration comes from the stage timing configuration. Verify that BIG or SMALL stops the reel before the command and exercise reduced motion.
4. On Android Chrome record device, viewport, orientation, touch controls, audio unlock and tab resume. Use `adb devices -l` and `adb reverse tcp:5051 tcp:5051` for a physical device. Emulation covers layout and input. Device-specific sign-off requires a real device or supported Android emulator.
5. For display work, check paytable and credit geometry and the active red status below the paytable. The winning fixture exercises an eligible SWITCH, confirms the status survives the flash and reload, then verifies it clears on collection. [Cabinet visual fidelity](../../../docs/CABINET_VISUAL_FIDELITY.md)

For protected TAKE SCORE, stop the deterministic request before it reaches the fixture server and inspect the banner while the request is pending. Cover rejection before commit and a lost response after commit in separate runs. Compare the visible label with the last confirmed protection flag, then check the recovered round, receipt and single credit movement after settlement. The earlier lost-response case and the protected reload case exercise different hands. [First cabinet PR acceptance](../../../docs/ONLINE_GAME_IMPLEMENTATION_PLAN.md#first-cabinet-pr-after-the-baseline)

Store local test artifacts under `artifacts/`. Report whether the evidence covers discovery, sign-in, a funded hand or a device run. [Playwright best practices](https://playwright.dev/docs/best-practices) · [Device emulation](https://playwright.dev/docs/emulation)
