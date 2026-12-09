const { defineConfig } = require('@playwright/test');
const { resolve } = require('node:path');

const fixture = process.env.LUCKY5_BROWSER_FIXTURE === '1';
const url = fixture ? 'http://127.0.0.1:5070' : process.env.LUCKY5_URL || 'http://127.0.0.1:5051';

function browserFixture(port) {
    return {
        command: `dotnet run --project server/tests/Lucky5.BrowserFixture -- server/src/Lucky5.Api ${port}`,
        cwd: resolve(__dirname, '../..'),
        url: `http://127.0.0.1:${port}/health/ready`,
        timeout: 120000
    };
}

module.exports = defineConfig({
    testDir: '../../tests/e2e',
    outputDir: '../../artifacts/playwright',
    // Give the funded test groups independent balance history and login windows.
    webServer: fixture ? [
        browserFixture(5070), browserFixture(5075), browserFixture(5076), browserFixture(5077),
        { ...browserFixture(5078), env: { LUCKY5_BROWSER_ADVICE_FIXTURE: '1' } },
        { ...browserFixture(5079), env: { LUCKY5_BROWSER_ADVICE_FIXTURE: '1' } },
        { ...browserFixture(5080), env: { LUCKY5_BROWSER_TAKE_HALF_FIXTURE: '1' } }
    ] : undefined,
    use: {
        baseURL: url,
        trace: 'retain-on-failure',
        screenshot: 'only-on-failure'
    }
});
