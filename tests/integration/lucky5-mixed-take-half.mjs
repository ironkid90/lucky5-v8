import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { setTimeout as delay } from 'node:timers/promises';
import { chromium } from 'playwright';
import { startPublishedCluster } from './lucky5-managed-api.mjs';

const roots = [process.env.LUCKY5_NODE_A, process.env.LUCKY5_NODE_B].map(value => new URL(value));
const candidate = process.env.LUCKY5_RELEASE_DIRECTORY;
const legacy = process.env.LUCKY5_LEGACY_RELEASE_DIRECTORY;
const adminPassword = process.env.LUCKY5_FIXTURE_ADMIN_PASSWORD;
assert(candidate && legacy && adminPassword, 'Supply two local published versions and a fixture password');

const rehearseUpgrade = process.env.LUCKY5_MIXED_TEST_UPGRADE === '1';
if (rehearseUpgrade) {
    const connection = process.env.LUCKY5_DATABASE_CONNECTION;
    assert(/(?:^|;)Host=(?:127\.0\.0\.1|localhost)(?:;|$)/i.test(connection), 'Use a disposable database on loopback');
}

const processes = await startPublishedCluster(roots, candidate, legacy, rehearseUpgrade ? verifyUpgradeReadiness : undefined);
try {
    const browser = await chromium.launch();
    try {
        await verifyMixedSteps(browser, processes);
    } finally {
        await browser.close();
    }
} finally {
    await processes.stop();
}

async function waitForHealth(node, path, expected) {
    const deadline = Date.now() + 15_000;
    let actual;
    do {
        const reply = await fetch(new URL('/health/' + path, roots[node]), { signal: AbortSignal.timeout(1000) }).catch(() => null);
        actual = reply?.status;
        if (actual === expected) return;
        await delay(100);
    } while (Date.now() < deadline);
    assert.equal(actual, expected, `node ${node} /health/${path}`);
}

async function verifyUpgradeReadiness() {
    await Promise.all([waitForHealth(0, 'live', 200), waitForHealth(1, 'ready', 200)]);
    await waitForHealth(0, 'ready', 503);
    console.log('Before migration the old binary was ready, and the new binary was live with readiness HTTP 503.');
    execFileSync('dotnet', ['run', '--project', 'server/tools/Lucky5.Database', '--', 'create-admin', 'admin'], {
        stdio: 'inherit', env: { ...process.env, LUCKY5_BOOTSTRAP_ADMIN_PASSWORD: adminPassword }
    });
    await Promise.all([waitForHealth(0, 'ready', 200), waitForHealth(1, 'ready', 200)]);
    console.log('Both binaries reported ready after the forward migration, without an API restart.');
}

async function request(node, path, token, body) {
    const response = await fetch(new URL('/api/' + path, roots[node]), {
        method: body === undefined ? 'GET' : 'POST',
        headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: 'Bearer ' + token } : {}) },
        body: body === undefined ? undefined : JSON.stringify(body)
    });
    return { status: response.status, ...(await response.json()) };
}

async function api(node, path, token, body, status = 200) {
    const reply = await request(node, path, token, body);
    assert.equal(reply.status, status, path);
    return reply.data;
}

async function verifyMixedSteps(browser, processes) {
    const admin = (await api(0, 'Auth/login', null, { username: 'admin', password: adminPassword })).tokens.accessToken;
    const username = 'mixed' + randomUUID().slice(0, 8);
    const password = 'Fixture' + randomUUID();
    const { userId } = await api(0, 'Admin/users/create', admin, { username, role: 'player', password, phoneNumber: '+96170111222' });
    const token = (await api(0, 'Auth/login', null, { username, password })).tokens.accessToken;
    async function connectHub(node) {
        const page = await browser.newPage();
        await page.goto(roots[node].href);
        await page.evaluate(async accessToken => {
            window.halfReceipts = [];
            window.mixedHub = new signalR.HubConnectionBuilder()
                .withUrl('/CarrePokerGameHub', { accessTokenFactory: () => accessToken }).build();
            window.mixedHub.on('DoubleUpWin', receipt => window.halfReceipts.push(receipt));
            await window.mixedHub.start();
        }, token);
        return page;
    }
    const hub = await connectHub(0);
    const invoke = (name, ...args) => hub.evaluate(({ name, args }) => window.mixedHub.invoke(name, ...args), { name, args });
    const snapshot = machine => api(0, `Game/machine/${machine}/cabinet-snapshot`, token);
    function envelope(type, current, payload) {
        const id = randomUUID();
        return {
            message_type: 'cabinet_command', schema_version: 'cabinet.v1',
            command_id: id, idempotency_key: id, command_type: type,
            machine_id: current.session.machine_id, session_id: current.session.session_id,
            expected_state_version: current.state_version, client_sequence_number: current.sequence_number + 1,
            sent_at_utc: new Date().toISOString(), payload
        };
    }
    const submit = (node, command, status) => api(node, 'Game/cabinet/command', token, command, status);
    const command = (node, type, current, payload) => submit(node, envelope(type, current, payload));

    for (const scenario of [{ machine: 1, splitFirst: true, writer: 0 }, { machine: 2, splitFirst: false, writer: 1 }]) {
        const { machine, splitFirst, writer } = scenario;
        execFileSync('dotnet', ['run', '--project', 'server/tests/Lucky5.BrowserFixture', '--',
            '--seed-take-half', userId, String(machine)], { stdio: 'inherit' });
        await invoke('JoinMachine', machine);
        const opening = await snapshot(machine);
        const roundId = opening.hand.round_id;
        assert.equal(opening.credits.pending_win_amount, '101');
        const originalCommand = splitFirst ? envelope('take_half', opening, { round_id: roundId, expected_round_index: 0 }) : null;
        const original = originalCommand ? await submit(0, originalCommand) : null;
        if (splitFirst) {
            assert.equal(original.action_result.currentAmount, 51);
        }
        const started = await command(writer, 'double_up_start', await snapshot(machine), { round_id: roundId });
        const switched = await command(writer, 'double_up_switch', started.snapshot, { round_id: roundId });
        const won = await command(writer, 'double_up_guess', switched.snapshot, { round_id: roundId, guess: 'Big' });
        assert.equal(won.action_result.status, 'Win');
        assert.equal(won.snapshot.double_up.current_round_index, 1);
        const beforeLate = await snapshot(machine);
        const oldReply = await request(1, 'Game/double-up/take-half', token, { roundId, expectedRoundIndex: 0 });
        const afterLate = await snapshot(machine);
        console.log(JSON.stringify({ splitFirst, advancingNode: writer === 0 ? 'candidate' : 'legacy', legacyHttpStatus: oldReply.status,
            before: beforeLate.credits.pending_win_amount, after: afterLate.credits.pending_win_amount }));
        assert.equal(oldReply.status, 400, 'A delayed step-0 input through the legacy node must be rejected');
        assert.equal(afterLate.state_version, beforeLate.state_version);
        assert.deepEqual(afterLate.credits, beforeLate.credits);
        const wrongLegacyAlias = await request(1, 'Game/double-up/half', token, { roundId, expectedRoundIndex: 0 });
        assert.equal(wrongLegacyAlias.status, 400);
        const oldCabinet = await submit(1, envelope('take_half', afterLate, { round_id: roundId, expected_round_index: 0 }), 400);
        assert.equal(oldCabinet.accepted, false);
        if (originalCommand) {
            const replay = await submit(1, originalCommand);
            assert.equal(replay.status, 'duplicate');
            assert.deepEqual(replay.snapshot, original.snapshot);
        }
        await assert.rejects(() => invoke('TakeHalfDoubleUp', roundId));
        await assert.rejects(() => invoke('TakeHalfDoubleUp', roundId, 1));
        await assert.rejects(() => invoke('TakeHalfDoubleUpAtStep', roundId));
        await assert.rejects(() => invoke('TakeHalfDoubleUpAtStep', roundId, -1), /Invalid double-up step/);
        await assert.rejects(() => invoke('TakeHalfDoubleUpAtStep', roundId, 0), /Double-up step changed/);
        assert.deepEqual((await snapshot(machine)).credits, beforeLate.credits);
        await invoke('TakeHalfDoubleUpAtStep', roundId, 1);
        const pending = splitFirst ? '51' : '101';
        await hub.waitForFunction(({ id, amount }) => window.halfReceipts.some(reply => reply.roundId === id
            && reply.currentRoundIndex === 1 && String(reply.currentAmount) === amount), { id: roundId, amount: pending });
        const half = await snapshot(machine);
        assert.equal(half.credits.pending_win_amount, pending);
        assert.equal(half.credits.machine_credits, '101');
        assert.equal(half.state_version, beforeLate.state_version + 1);
        await assert.rejects(() => invoke('TakeHalfDoubleUpAtStep', roundId, 1), /already used/);
        assert.deepEqual((await snapshot(machine)).credits, half.credits);
        const collected = await command(0, 'take_score', half, { round_id: roundId });
        assert.equal(collected.snapshot.credits.pending_win_amount, '0');
        assert.equal(collected.snapshot.credits.machine_credits, splitFirst ? '152' : '202');
        const history = await api(0, 'Auth/MemberHistory', token);
        const halves = history.filter(entry => entry.type === 'TakeHalf' && entry.reference === roundId.replaceAll('-', ''));
        assert.deepEqual(halves.map(entry => Number(entry.amount)).sort((a, b) => a - b), splitFirst ? [50, 51] : [101]);
        await invoke('LeaveMachine', machine);
    }

    execFileSync('dotnet', ['run', '--project', 'server/tests/Lucky5.BrowserFixture', '--',
        '--seed-take-half', userId, '3'], { stdio: 'inherit' });
    await invoke('JoinMachine', 3);
    const opening = await snapshot(3);
    await invoke('TakeHalfDoubleUp', opening.hand.round_id);
    const legacyHubSplit = await snapshot(3);
    assert.equal(legacyHubSplit.credits.machine_credits, '50');
    assert.equal(legacyHubSplit.credits.pending_win_amount, '51');
    console.log('Both releases shared PostgreSQL and Redis. The old node replayed the opening receipt. Stale REST, cabinet, and hub inputs posted no credits.');

    const roundId = opening.hand.round_id;
    const payload = { round_id: roundId };
    const started = await command(0, 'double_up_start', legacyHubSplit, payload);
    const switched = await command(0, 'double_up_switch', started.snapshot, payload);
    const won = await command(0, 'double_up_guess', switched.snapshot, { ...payload, guess: 'Big' });
    assert.equal(won.snapshot.credits.pending_win_amount, '102');
    const legacyHub = await connectHub(1);
    await legacyHub.evaluate(() => window.mixedHub.invoke('JoinMachine', 3));
    // Rehearse routing all traffic to the old release while retaining the forward schema.
    await processes.stopFirst();
    await waitForHealth(1, 'ready', 200);
    const legacyAfterCutover = await api(1, 'Game/machine/3/cabinet-snapshot', token);
    assert.equal(legacyAfterCutover.state_version, won.state_version);
    assert.deepEqual(legacyAfterCutover.credits, won.snapshot.credits);
    const delayed = await request(1, 'Game/double-up/half', token, { roundId, expectedRoundIndex: 0 });
    assert.equal(delayed.status, 400);
    assert.match(delayed.message, /take-half already used/i);
    const collected = await command(1, 'take_score', legacyAfterCutover, payload);
    assert.equal(collected.snapshot.credits.machine_credits, '152');
    assert.equal(collected.snapshot.credits.pending_win_amount, '0');
    const history = await api(1, 'Auth/MemberHistory', token);
    const postings = history.filter(entry => entry.reference === roundId.replaceAll('-', ''));
    assert.deepEqual(postings.filter(entry => entry.type === 'TakeHalf').map(entry => Number(entry.amount)), [50]);
    assert.deepEqual(postings.filter(entry => entry.type === 'DoubleUpCashout').map(entry => Number(entry.amount)), [102]);
    console.log('With the new process stopped and the migration retained, the old API rejected TAKE HALF and collected the 102 pending once.');
}
