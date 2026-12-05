import assert from 'node:assert/strict';
import { chromium, devices } from 'playwright';

const baseUrl = 'http://127.0.0.1:5051';
const browser = await chromium.launch();
const profiles = [
  ['desktop Chromium', { viewport: { width: 1440, height: 900 } }],
  ['mobile Chromium (Pixel 7)', devices['Pixel 7']],
];

try {
  for (const [name, profile] of profiles) {
    assert.ok(profile, `Missing Playwright profile: ${name}`);
    const context = await browser.newContext(profile);
    try {
      const page = await context.newPage();
      const css = page.waitForResponse((response) =>
        new URL(response.url()).pathname === '/css/game.css'
        && new URL(response.url()).origin === baseUrl, { timeout: 15_000 });
      const [response, stylesheet] = await Promise.all([
        page.goto(baseUrl, { waitUntil: 'domcontentloaded', timeout: 15_000 }),
        css,
      ]);
      assert.equal(response?.status(), 200, name);
      assert.ok(stylesheet.ok(), `${name}: cabinet stylesheet failed`);
      assert.match(await page.title(), /Lucky 5/i, name);
      await page.locator('#cabinet-viewport').waitFor({ state: 'visible', timeout: 10_000 });
      await page.locator('#auth-screen').waitFor({ state: 'visible', timeout: 10_000 });
      console.log(`PASS: ${name}`);
    } finally {
      await context.close();
    }
  }
} finally {
  await browser.close();
}
