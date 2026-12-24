const { defineConfig } = require('@playwright/test');
const { existsSync } = require('node:fs');
const { homedir } = require('node:os');
const { join, resolve } = require('node:path');
const { chromium } = require('playwright');

const fixture = process.env.LUCKY5_BROWSER_FIXTURE === '1';
const url = fixture ? 'http://127.0.0.1:5070' : process.env.LUCKY5_URL || 'http://127.0.0.1:5051';
const exeName = process.platform === 'win32' ? 'dotnet.exe' : 'dotnet';
const homeDotnet = join(homedir(), '.dotnet', exeName);
const envRootDotnet = process.env.DOTNET_ROOT ? join(process.env.DOTNET_ROOT, exeName) : '';
function quoteExecutable(value) {
    if (/[\r\n"&|;<>`$()]/.test(value)) {
        throw new Error('Unsafe character in dotnet executable path');
    }
    return /\s/.test(value) ? `"${value}"` : value;
}
const rawDotnet = process.env.LUCKY5_DOTNET
    || (envRootDotnet && existsSync(envRootDotnet) ? envRootDotnet : '')
    || (existsSync(homeDotnet) ? homeDotnet : 'dotnet');
const dotnetCmd = quoteExecutable(rawDotnet);
const bundledChromiumExists = (() => {
    try { return existsSync(chromium.executablePath()); } catch (_) { return false; }
})();
const fallbackCandidates = process.platform === 'win32'
    ? ['C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe', 'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe']
    : process.platform === 'darwin'
        ? ['/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge']
        : ['/usr/bin/chromium', '/usr/bin/chromium-browser', '/usr/bin/google-chrome'];
const systemChromePath = (process.env.LUCKY5_CHROME_PATH && existsSync(process.env.LUCKY5_CHROME_PATH))
    ? process.env.LUCKY5_CHROME_PATH
    : fallbackCandidates.find((candidate) => existsSync(candidate));
const launchOptions = !bundledChromiumExists && systemChromePath
    ? { executablePath: systemChromePath }
    : undefined;

const prebuiltFixtureDll = resolve(__dirname, '../../server/tests/Lucky5.BrowserFixture/bin/Debug/net10.0/Lucky5.BrowserFixture.dll');
const fixtureHostScript = resolve(__dirname, 'playwright-fixture-host.mjs');
const nodeCmd = quoteExecutable(process.execPath);

function browserFixture(port) {
    const cmd = existsSync(prebuiltFixtureDll)
        ? `${nodeCmd} "${fixtureHostScript}" ${dotnetCmd} "${prebuiltFixtureDll}" server/src/Lucky5.Api ${port}`
        : `${nodeCmd} "${fixtureHostScript}" ${dotnetCmd} run --project server/tests/Lucky5.BrowserFixture -- server/src/Lucky5.Api ${port}`;
    return {
        command: cmd,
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
        { ...browserFixture(5080), env: { LUCKY5_BROWSER_TAKE_HALF_FIXTURE: '1' } },
        browserFixture(5081),
        browserFixture(5082),
        { ...browserFixture(5083), env: { LUCKY5_BROWSER_ADVICE_FIXTURE: '1' } },
        browserFixture(5084),
        browserFixture(5085),
        browserFixture(5086)
    ] : undefined,
    use: {
        baseURL: url,
        trace: 'retain-on-failure',
        screenshot: 'only-on-failure',
        video: 'retain-on-failure',
        ...(launchOptions ? { launchOptions } : {})
    }
});
