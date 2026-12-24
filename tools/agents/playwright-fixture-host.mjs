#!/usr/bin/env node
import { spawn, spawnSync } from 'node:child_process';

const [dotnet, ...dotnetArgs] = process.argv.slice(2);
if (!dotnet || dotnetArgs.length === 0) {
    console.error('Usage: playwright-fixture-host.mjs <dotnet> <dotnet arguments...>');
    process.exit(2);
}

const child = spawn(dotnet, dotnetArgs, {
    cwd: process.cwd(),
    stdio: 'inherit',
    env: process.env
});

let stopping = false;
function stop(code = 0) {
    if (stopping) return;
    stopping = true;
    if (process.platform === 'win32' && child.pid) {
        spawnSync('taskkill', ['/pid', String(child.pid), '/t', '/f'], { stdio: 'ignore' });
    } else {
        child.kill('SIGTERM');
    }
    process.exit(code);
}

child.once('error', (error) => {
    console.error(error.message);
    stop(1);
});
child.once('exit', (code, signal) => stop(code ?? (signal ? 1 : 0)));
process.once('SIGINT', () => stop(130));
process.once('SIGTERM', () => stop(143));
