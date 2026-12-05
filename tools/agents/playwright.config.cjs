const { defineConfig } = require('@playwright/test');
const { resolve } = require('node:path');

const fixture = process.env.LUCKY5_BROWSER_FIXTURE === '1';
const url = fixture ? 'http://127.0.0.1:5070' : process.env.LUCKY5_URL || 'http://127.0.0.1:5051';

module.exports = defineConfig({
    testDir: '../../tests/e2e',
    outputDir: '../../artifacts/playwright',
    webServer: fixture ? {
        command: 'dotnet run --project server/tests/Lucky5.BrowserFixture -- server/src/Lucky5.Api 5070',
        cwd: resolve(__dirname, '../..'),
        url: url + '/health/ready',
        timeout: 120000
    } : undefined,
    use: {
        baseURL: url,
        trace: 'retain-on-failure',
        screenshot: 'only-on-failure'
    }
});
