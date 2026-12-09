import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { createServer } from 'node:http';
import { resolve } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';

export async function startPublishedCluster(roots, directory, secondDirectory = directory, beforeFirstReady) {
    assert(process.env.LUCKY5_DATABASE_CONNECTION, 'Set the disposable PostgreSQL connection');
    assert(process.env.ConnectionStrings__SignalR, 'Set the disposable Redis backplane');
    assert(process.env.JWT__SIGNING_KEY, 'Set a signing key for the test processes');
    assert(roots.every(url => url.origin === 'http://127.0.0.1:' + url.port) && roots[0].port !== roots[1].port,
        'Use two distinct HTTP ports on 127.0.0.1');
    const children = new Map();

    async function start(index, beforeReady) {
        let recentOutput = '';
        const release = index === 0 ? directory : secondDirectory;
        const child = spawn('dotnet', [resolve(release, 'Lucky5.Api.dll')], {
            cwd: release,
            env: {
                ...process.env,
                PORT: roots[index].port,
                Server__LoopbackOnly: 'true',
                ASPNETCORE_ENVIRONMENT: 'Production',
                ConnectionStrings__Database: process.env.LUCKY5_DATABASE_CONNECTION,
                ConnectionStrings__Redis: '127.0.0.1:1'
            }
        });
        children.set(index, child);
        child.stdout.on('data', data => { recentOutput = (recentOutput + data).slice(-8000); });
        child.stderr.on('data', data => { recentOutput = (recentOutput + data).slice(-8000); });
        const failedSpawn = once(child, 'error').then(([error]) => { throw error; });
        const health = new URL('/health/ready', roots[index]);
        async function waitForReadiness() {
            const limit = Date.now() + 20000;
            while (child.exitCode === null && Date.now() < limit) {
                const response = await fetch(health, { signal: AbortSignal.timeout(2000) }).catch(() => null);
                if (response?.ok && await response.text() === 'Healthy') return;
                await delay(200);
            }
            throw new Error('Published API did not become ready on ' + health + '\n' + recentOutput);
        }
        await Promise.race([(async () => {
            await beforeReady?.();
            await waitForReadiness();
        })(), failedSpawn]);
    }

    async function stop(index, signal = 'SIGTERM') {
        const child = children.get(index);
        if (!child || child.exitCode !== null || child.signalCode) return;
        const exited = once(child, 'exit');
        child.kill(signal);
        const [, actualSignal] = await exited;
        if (signal === 'SIGKILL') assert.equal(actualSignal, 'SIGKILL');
    }

    async function stopAll() {
        await Promise.all([stop(0), stop(1)]);
    }

    try {
        await Promise.all([start(0, beforeFirstReady), start(1)]);
    } catch (error) {
        await stopAll();
        throw error;
    }

    async function loseCommittedReply(token, command, waitForDisconnect) {
        let committed;
        const proxy = createServer(async (incoming, outgoing) => {
            try {
                const parts = [];
                for await (const chunk of incoming) parts.push(chunk);
                const upstream = await fetch(new URL('/api/Game/cabinet/command', roots[0]), {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json', Authorization: 'Bearer ' + token },
                    body: Buffer.concat(parts)
                });
                committed = (await upstream.json()).data;
                assert.equal(committed?.status, 'accepted');
                assert.equal(committed.command_id, command.command_id);
                await stop(0, 'SIGKILL');
                outgoing.destroy();
            } catch (error) {
                outgoing.writeHead(500);
                outgoing.end(error.message);
            }
        });
        proxy.listen(0, '127.0.0.1');
        await once(proxy, 'listening');
        try {
            await assert.rejects(() => fetch('http://127.0.0.1:' + proxy.address().port, {
                method: 'POST', body: JSON.stringify(command), signal: AbortSignal.timeout(10000)
            }), error => error.cause?.code === 'UND_ERR_SOCKET');
            await waitForDisconnect();
            const health = new URL('/health/live', roots[0]);
            await assert.rejects(() => fetch(health, { signal: AbortSignal.timeout(1000) }));
            return committed;
        } finally {
            proxy.closeAllConnections();
            await new Promise((done, reject) => proxy.close(error => error ? reject(error) : done()));
        }
    }
    return { loseCommittedReply, restartFirst: () => start(0), stopFirst: () => stop(0), stop: stopAll };
}
