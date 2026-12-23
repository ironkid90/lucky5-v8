#!/usr/bin/env node
/**
 * Lucky5 agent orchestration registry client (Milestone 6).
 *
 * Uses an existing admin bearer token from the environment; never prints tokens.
 *   LUCKY5_API_URL         default http://127.0.0.1:5051
 *   LUCKY5_ADMIN_TOKEN     required admin JWT
 *
 * Usage:
 *   node tools/agents/agent-client.mjs register --agent-id a1 --name "Builder" --owner owner1 \
 *        --capabilities build,test --branch m6-admin-agents --commit d0f6604 \
 *        --task-id m6 --task-title "Milestone 6"
 *   node tools/agents/agent-client.mjs heartbeat --agent-id a1 --blocker "none" --lease 300
 *   node tools/agents/agent-client.mjs pause|resume|stop --agent-id a1 --reason "operator pause"
 *   node tools/agents/agent-client.mjs list
 */
import process from 'node:process';

function parseArgs(argv) {
    const [command, ...rest] = argv;
    const options = {};
    for (let i = 0; i < rest.length; i++) {
        const token = rest[i];
        if (!token.startsWith('--')) continue;
        const key = token.slice(2);
        const next = rest[i + 1];
        if (next === undefined || next.startsWith('--')) {
            options[key] = true;
        } else {
            options[key] = next;
            i++;
        }
    }
    return { command, options };
}

const { command, options } = parseArgs(process.argv.slice(2));
const baseUrl = (process.env.LUCKY5_API_URL || 'http://127.0.0.1:5051').replace(/\/+$/, '');
const token = process.env.LUCKY5_ADMIN_TOKEN || '';

if (!command || !['register', 'heartbeat', 'pause', 'resume', 'stop', 'list'].includes(command)) {
    console.error('Usage: agent-client.mjs <register|heartbeat|pause|resume|stop|list> [--options]');
    process.exit(2);
}
if (!token) {
    console.error('LUCKY5_ADMIN_TOKEN is required (never pass tokens on the command line).');
    process.exit(2);
}

async function call(method, path, body) {
    const response = await fetch(`${baseUrl}${path}`, {
        method,
        headers: {
            'Content-Type': 'application/json',
            Authorization: `Bearer ${token}`
        },
        body: body ? JSON.stringify(body) : undefined
    });
    const text = await response.text();
    let payload;
    try { payload = text ? JSON.parse(text) : {}; } catch { payload = { message: text }; }
    if (!response.ok) {
        const message = payload?.errors?.[0] || payload?.message || `HTTP ${response.status}`;
        throw new Error(message);
    }
    return payload?.data ?? payload;
}

try {
    if (command === 'list') {
        const view = await call('GET', '/api/Admin/agent-tools/registry');
        console.log(JSON.stringify({
            activeLeases: view.activeLeases,
            duplicateWorkCount: view.duplicateWorkCount,
            agents: view.agents.map(a => ({
                agentId: a.agentId, owner: a.owner, status: a.status, branch: a.branch,
                commitSha: a.commitSha, taskId: a.taskId, blockerState: a.blockerState,
                duplicateWorkDetected: a.duplicateWorkDetected
            }))
        }, null, 2));
    } else if (command === 'register') {
        const body = {
            agentId: options['agent-id'],
            name: options['name'],
            owner: options['owner'],
            capabilities: typeof options['capabilities'] === 'string' ? options['capabilities'].split(',').map(s => s.trim()).filter(Boolean) : [],
            branch: options['branch'],
            commitSha: options['commit'],
            taskId: options['task-id'],
            taskTitle: options['task-title'],
            evidencePath: options['evidence'] || null,
            blockerState: options['blocker'] || null,
            leaseSeconds: options['lease'] ? Number(options['lease']) : null
        };
        const view = await call('POST', '/api/Admin/agent-tools/registry/register', body);
        console.log(JSON.stringify({ activeLeases: view.activeLeases, agent: view.agents.find(a => a.agentId === body.agentId) }, null, 2));
    } else if (command === 'heartbeat') {
        const body = {
            branch: options['branch'] || null,
            commitSha: options['commit'] || null,
            evidencePath: options['evidence'] || null,
            blockerState: options['blocker'] || null,
            leaseSeconds: options['lease'] ? Number(options['lease']) : null
        };
        const view = await call('POST', `/api/Admin/agent-tools/registry/${encodeURIComponent(options['agent-id'])}/heartbeat`, body);
        console.log(JSON.stringify({ activeLeases: view.activeLeases, agent: view.agents.find(a => a.agentId === options['agent-id']) }, null, 2));
    } else {
        const view = await call('POST', `/api/Admin/agent-tools/registry/${encodeURIComponent(options['agent-id'])}/${command}`, { reason: options['reason'] || '' });
        console.log(JSON.stringify({ activeLeases: view.activeLeases, agent: view.agents.find(a => a.agentId === options['agent-id']) }, null, 2));
    }
} catch (error) {
    console.error(`Agent registry error: ${error.message}`);
    process.exit(1);
}
