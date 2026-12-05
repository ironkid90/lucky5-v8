const { spawnSync } = require('node:child_process');
const { join } = require('node:path');

const runner = require.resolve('@playwright/test/cli');
const result = spawnSync(process.execPath, [
    runner, 'test', '--config', join(__dirname, 'tools/agents/playwright.config.cjs'),
    ...process.argv.slice(2)
], { cwd: __dirname, stdio: 'inherit' });

if (result.error) console.error(result.error.message);
process.exitCode = result.status ?? 1;
