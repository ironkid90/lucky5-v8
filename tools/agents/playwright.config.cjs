const { defineConfig } = require('@playwright/test');

module.exports = defineConfig({
    testDir: '../../tests/e2e',
    outputDir: '../../artifacts/playwright',
    use: {
        baseURL: process.env.LUCKY5_URL || 'http://127.0.0.1:5051',
        trace: 'retain-on-failure',
        screenshot: 'only-on-failure'
    }
});
