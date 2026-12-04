---
name: lucky5-browser-qa
description: Validate the cabinet in desktop Chromium, touch emulation or Android Chrome and investigate browser input, preload or animation faults.
---

# Browser Qa

Run `node tools/agents/lucky5.mjs setup` and `node tools/agents/lucky5.mjs start`. Wait for both health checks. Use `npx playwright test --config tools/agents/playwright.config.cjs --list` for discovery. Remove `--list` for execution. Capture traces with `npx playwright show-trace <trace.zip>`. Use disposable test accounts on a local API.

1. Sign in via the visible auth controls, wait for the active lobby, choose an open machine card, and check that the game screen and DEAL control become visible. Use web-first locators. Sign-in and cabinet entry were observed on desktop and Pixel 7 browser emulation at the baseline.
2. The [legacy verifier](../../../verify-cabinet-e2e.js) waits for a removed lobby selector and catches failures internally. The preloader in [game.js](../../../server/src/Lucky5.Api/wwwroot/js/game.js) references a missing timer after assets complete. Record page exceptions even if the next screen appears.
3. For the funded-hand milestone, attach command responses and server balances to UI assertions. Exercise tap and keyboard activation, background/resume during BET, and a notification arriving during a double-up reveal. Gate actions on confirmed state while preserving visual timing.
4. On Android Chrome record device, viewport, orientation, touch controls, audio unlock and tab resume. Use `adb devices -l` and `adb reverse tcp:5051 tcp:5051` for a physical device. Emulation covers layout and input. Device-specific sign-off requires a real device or supported Android emulator.

Store local test artifacts under `artifacts/`. Report whether the evidence covers discovery, sign-in, a funded hand or a device run. [Playwright best practices](https://playwright.dev/docs/best-practices) · [Device emulation](https://playwright.dev/docs/emulation)
