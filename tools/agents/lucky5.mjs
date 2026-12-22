#!/usr/bin/env node
import { spawn, spawnSync } from 'node:child_process';
import { existsSync, readFileSync } from 'node:fs';
import net from 'node:net';
import { fileURLToPath } from 'node:url';
import { setTimeout as delay } from 'node:timers/promises';
import { checkSkills } from './skills-check.mjs';
import { resolveChromeFallback, resolveDotnetBinary, resolveNpmCommand, runEvidencePipeline } from './evidence.mjs';

process.chdir(fileURLToPath(new URL('../../', import.meta.url)));
const solution = 'server/Lucky5.sln';
const tests = 'server/tests/Lucky5.Tests/Lucky5.Tests.csproj';
const api = 'server/src/Lucky5.Api/Lucky5.Api.csproj';
const pw = 'node_modules/@playwright/test/cli.js';
const dotnetBin = () => resolveDotnetBinary().binary;

function invoke(program, args, options = {}) {
    if (program === 'npm') {
        const npm = resolveNpmCommand();
        return spawnSync(npm.program, [...npm.prefixArgs, ...args], {
            shell: false, stdio: 'inherit', ...options,
        });
    }
    return spawnSync(program, args, {
        shell: false, stdio: 'inherit', ...options,
    });
}

function run(program, args, options) {
    console.log('>', program, ...args);
    const result = invoke(program, args, options);
    if (result.error) throw result.error;
    if (result.status !== 0) throw new Error(program + ' failed (' + (result.signal ?? result.status) + ')');
}

function version(program, args) {
    const result = invoke(program, args, { encoding: 'utf8', stdio: 'pipe', timeout: 10000 });
    return result.status === 0 ? result.stdout.trim().split(/\r?\n/)[0] : 'unavailable';
}

async function doctor() {
    const sdk = JSON.parse(readFileSync('global.json')).sdk;
    const dotnet = resolveDotnetBinary();
    console.log('Checkout', version('git', ['rev-parse', '--short=12', 'HEAD']));
    console.log('Node', process.version, '(tested major 24), npm', version('npm', ['--version']));
    console.log('.NET selected', dotnet.version, '(requested', sdk.version, sdk.rollForward + ')');
    let browser = 'run setup';
    if (existsSync('node_modules/playwright/package.json')) {
        const { chromium } = await import('playwright');
        const path = chromium.executablePath();
        const fallbackChrome = resolveChromeFallback();
        browser = existsSync(path) ? path : (fallbackChrome ? `fallback: ${fallbackChrome}` : 'missing at ' + path);
    }
    console.log('Playwright Chromium', browser);
    for (const program of ['psql', 'redis-cli', 'adb', 'emulator']) {
        console.log('Optional', program, version(program, program === 'adb' ? ['version'] : program === 'emulator' ? ['-version'] : ['--version']));
    }
}

function setup() {
    const dotnet = dotnetBin();
    run(dotnet, ['restore', solution]);
    if (existsSync('.config/dotnet-tools.json')) run(dotnet, ['tool', 'restore']);
    run('npm', ['ci', '--no-audit', '--no-fund'], {
        env: { ...process.env, PUPPETEER_SKIP_CHROMIUM_DOWNLOAD: '1' }
    });
    run(process.execPath, [pw, 'install', 'chromium']);
}

function verify() {
    const dotnet = dotnetBin();
    checkSkills();
    run(dotnet, ['build', solution]);
    run('npm', ['test']);
    run(dotnet, ['test', solution, '--no-build']);
    run(dotnet, ['run', '--project', tests, '--no-build']);
    console.log('Discover browser specs (execution is a separate gameplay check)');
    run(process.execPath, [pw, 'test', '--config', 'tools/agents/playwright.config.cjs', '--list']);
}

async function start() {
    const port = Number(process.env.PORT || 5051);
    if (!Number.isInteger(port) || port < 1 || port > 65535) throw new Error('PORT must be 1–65535');
    const probe = net.createServer();
    await new Promise((resolve, reject) => probe.once('error', reject).listen(port, () => probe.close(resolve)));
    const dotnet = dotnetBin();
    run(dotnet, ['build', api]);
    const child = spawn(dotnet, ['run', '--no-build', '--no-launch-profile', '--project', api], {
        stdio: 'inherit', env: { ...process.env, PORT: String(port), ASPNETCORE_ENVIRONMENT: 'Development' }
    });
    const finished = new Promise((resolve, reject) => {
        child.once('error', reject);
        child.once('exit', (code, signal) => resolve(code ?? (signal ? 1 : 0)));
    });
    const stop = () => child.kill();
    process.once('SIGINT', stop);
    process.once('SIGTERM', stop);
    const base = 'http://127.0.0.1:' + port;
    try {
        for (const path of ['/health/live', '/health/ready']) {
            const deadline = Date.now() + 60000;
            for (;;) {
                if (child.exitCode !== null || child.signalCode) throw new Error('API exited during startup');
                const response = await fetch(base + path, { signal: AbortSignal.timeout(1500) }).catch(() => null);
                if (response?.ok) break;
                if (Date.now() >= deadline) throw new Error(path + ' timed out on ' + base);
                await delay(250);
            }
            console.log(base + path, 'healthy');
        }
        console.log('Lucky5 cabinet', base);
        process.exitCode = await finished;
    } finally {
        process.removeListener('SIGINT', stop);
        process.removeListener('SIGTERM', stop);
        stop();
    }
}

try {
    switch (process.argv[2]) {
        case 'doctor': await doctor(); break;
        case 'setup': setup(); break;
        case 'start': await start(); break;
        case 'verify': verify(); break;
        case 'skills-check': checkSkills(); break;
        case 'preflight': await runEvidencePipeline(['--mode', 'preflight', ...process.argv.slice(3)]); break;
        case 'evidence': await runEvidencePipeline(['--mode', 'evidence', ...process.argv.slice(3)]); break;
        default: throw new Error('Use doctor, setup, start, verify, skills-check, preflight, or evidence');
    }
} catch (error) {
    console.error(error.code === 'EADDRINUSE' ? 'Port is in use. Choose another PORT or use the existing host.' : error.message);
    process.exitCode = 1;
}
