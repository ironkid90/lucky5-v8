import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { chromium } from 'playwright';
import { startPublishedCluster } from './lucky5-managed-api.mjs';

const roots = [process.env.LUCKY5_NODE_A, process.env.LUCKY5_NODE_B].map(value => new URL(value));
assert(roots.every(url => ['localhost', '127.0.0.1', '[::1]'].includes(url.hostname)),
    'Use two local disposable API instances');
const adminPassword = process.env.LUCKY5_FIXTURE_ADMIN_PASSWORD;
assert(adminPassword, 'Set the disposable administrator password');
const machine = 1;
const tag = randomUUID().slice(0, 7);
const password = 'Fixture' + randomUUID();
const phone = '+96170111222';

async function api(node, path, token, body, expectedStatus = 200) {
    const response = await fetch(new URL('/api/' + path, roots[node]), {
        method: body === undefined ? 'GET' : 'POST',
        headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: 'Bearer ' + token } : {}) },
        body: body === undefined ? undefined : JSON.stringify(body)
    });
    assert.equal(response.status, expectedStatus, path);
    return (await response.json()).data;
}

async function login(node, username, password) {
    return (await api(node, 'Auth/login', null, { username, password })).tokens.accessToken;
}

const directory = process.env.LUCKY5_RELEASE_DIRECTORY;
const processes = directory ? await startPublishedCluster(roots, directory) : null;
try {
    await verifyCluster();
} finally {
    await processes?.stop();
}

async function verifyCluster() {
    const admin = await login(0, 'admin', adminPassword);
    const agentAccounts = [];
    for (const prefix of ['a', 'b']) {
        const code = prefix + tag;
        const agent = await api(1, 'Agent', admin, { code, name: 'Cluster fixture ' + code, phoneNumber: phone });
        assert(agent.initialPassword);
        agentAccounts.push({ ...agent, token: await login(0, code, agent.initialPassword) });
    }
    const [agent, other] = agentAccounts;
    const player = await api(0, 'Admin/users/create', admin, {
        username: 'player' + tag, role: 'player', password, phoneNumber: phone, agentId: agent.id
    });
    const competitor = await api(1, 'Admin/users/create', admin, {
        username: 'competitor' + tag, role: 'player', password, phoneNumber: phone
    });
    const playerToken = await login(1, player.username, password);

    await api(0, 'Agent/' + agent.id + '/load-credit', admin, {
        requestId: randomUUID(), amount: 10000, reason: 'Initial fixture funding'
    });
    const transfer = 'Agent/' + agent.id + '/users/' + player.userId + '/transfer';
    const funding = { requestId: randomUUID(), amount: 3000, reason: 'Player funding' };
    const sent = await Promise.all([api(0, transfer, agent.token, funding), api(1, transfer, agent.token, funding)]);
    assert.deepEqual(sent[0], sent[1]);
    assert.equal(sent[0].walletBalance, 3000);
    const collection = await api(1, transfer, agent.token, {
        requestId: randomUUID(), amount: -500, reason: 'Player collection'
    });
    assert.equal(collection.poolBalance, 7500);
    assert.equal(collection.walletBalance, 2500);
    const dates = new URLSearchParams({
        from: new Date(Date.now() - 60000).toISOString(),
        until: new Date(Date.now() + 60000).toISOString()
    });
    const reconcile = 'Agent/' + agent.id + '/credits/reconciliation?' + dates;
    const totals = await api(0, reconcile, agent.token);
    assert.equal(totals.openingBalance, 0);
    assert.equal(totals.closingBalance, 7500);
    assert.equal(totals.discrepancy, 0);
    assert.equal(totals.receiptCount, 3);
    await api(0, 'Agent/' + agent.id + '/credits', other.token, undefined, 401);
    await api(1, 'Agent/' + other.id + '/users/' + player.userId + '/transfer', other.token,
        { requestId: randomUUID(), amount: -10, reason: 'Out of scope' }, 401);

    const browser = await chromium.launch();
    try {
        async function hub(node, token) {
            const page = await browser.newPage();
            await page.goto(roots[node].href);
            await page.evaluate(async accessToken => {
                window.fixtureEvents = [];
                window.fixtureHub = new signalR.HubConnectionBuilder()
                    .withUrl('/CarrePokerGameHub', { accessTokenFactory: () => accessToken }).build();
                window.fixtureHub.on('MachineStateUpdated', snapshot => window.fixtureEvents.push(snapshot));
                await window.fixtureHub.start();
            }, token);
            return page;
        }

        const seated = await hub(0, playerToken);
        await seated.evaluate(id => window.fixtureHub.invoke('JoinMachine', id), machine);
        const contender = await hub(1, await login(0, competitor.username, password));
        await assert.rejects(() => contender.evaluate(id => window.fixtureHub.invoke('JoinMachine', id), machine));

        const snapshotPath = 'Game/machine/' + machine + '/cabinet-snapshot';
        const commandPath = 'Game/cabinet/command';
        const initial = await api(0, snapshotPath, playerToken);
        function command(type, snapshot, payload) {
            const id = randomUUID();
            return {
                message_type: 'cabinet_command', schema_version: 'cabinet.v1',
                command_id: id, command_type: type, session_id: snapshot.session.session_id, machine_id: snapshot.session.machine_id,
                expected_state_version: snapshot.state_version, idempotency_key: id,
                client_sequence_number: snapshot.sequence_number + 1, sent_at_utc: new Date().toISOString(), payload
            };
        }

        const deposit = command('cash_in', initial, { amount: 2500 });
        const replies = await Promise.all([api(0, commandPath, playerToken, deposit), api(1, commandPath, playerToken, deposit)]);
        assert.deepEqual(replies.map(reply => reply.status).sort(), ['accepted', 'duplicate']);
        const deposited = replies[0];
        assert.equal(Number(deposited.snapshot.credits.wallet_balance), 0);
        assert.equal(Number(deposited.snapshot.credits.machine_credits), 2500);

        const reserved = await api(1, commandPath, playerToken, command('reserve_stake', deposited.snapshot, { bet_amount: 2500 }));
        const detailsPath = 'Admin/users/' + player.userId + '/detail';
        const reservedReport = (await api(0, detailsPath, admin)).machineCreditReconciliation;
        assert.equal(reservedReport.cashIn, 2500);
        assert.equal(reservedReport.expectedCredits, 2500);
        assert.equal(reservedReport.availableCredits, 0);
        assert.equal(reservedReport.reservedStake, 2500);
        assert.equal(reservedReport.difference, 0);
        await api(1, detailsPath, agent.token, undefined, 401);
        await seated.waitForFunction(version => window.fixtureEvents.some(snapshot => snapshot.state_version === version
            && 'wallet_balance' in snapshot.credits), reserved.state_version, { timeout: 15000 });
        await contender.evaluate(id => window.fixtureHub.invoke('JoinMachineAsSpectator', id), machine);
        const deal = command('deal', reserved.snapshot, {
            bet_amount: 2500, reservation_id: reserved.snapshot.credits.reservation_id, initialize_advised_holds: true
        });
        const dealt = processes
            ? await processes.loseCommittedReply(playerToken, deal, () => seated.waitForFunction(
                () => window.fixtureHub.state === 'Disconnected', undefined, { timeout: 15000 }))
            : await api(1, commandPath, playerToken, deal);
        function verifyOriginalDeal(replay) {
            assert.equal(replay.status, 'duplicate');
            assert.equal(replay.command_id, dealt.command_id);
            assert.equal(replay.idempotency_key, dealt.idempotency_key);
            assert.equal(replay.state_version, dealt.state_version);
            assert.equal(replay.sequence_number, dealt.sequence_number);
            assert.deepEqual(replay.snapshot, dealt.snapshot);
        }
        assert.equal(dealt.snapshot.game_state, 'hold');
        assert.deepEqual(dealt.snapshot.hand.held_indexes, dealt.snapshot.hand.advised_holds);
        verifyOriginalDeal(await api(1, commandPath, playerToken, deal));
        await contender.waitForFunction(version => window.fixtureEvents.some(snapshot => snapshot.state_version === version
            && !('wallet_balance' in snapshot.credits)
            && !('authenticated_user_id' in snapshot.session)), dealt.state_version, { timeout: 15000 });

        const rejoined = await hub(1, playerToken);
        await rejoined.evaluate(id => window.fixtureHub.invoke('JoinMachine', id), machine);
        const heldIndexes = dealt.snapshot.hand.held_indexes.includes(0) ? [] : [0];
        const held = await api(1, commandPath, playerToken, command('hold', dealt.snapshot, {
            round_id: dealt.snapshot.hand.round_id, hold_indexes: heldIndexes
        }));
        assert.equal(held.status, 'accepted');
        assert.equal(held.state_version, dealt.state_version + 1);
        assert.deepEqual(held.snapshot.hand.held_indexes, heldIndexes);
        if (processes) await processes.restartFirst();
        verifyOriginalDeal(await api(0, commandPath, playerToken, deal));
        const restored = await api(0, snapshotPath, playerToken);
        assert.equal(restored.state_version, held.state_version);
        assert.equal(restored.hand.round_id, dealt.snapshot.hand.round_id);
        assert.deepEqual(restored.hand.held_indexes, heldIndexes);
        assert.equal(Number(restored.credits.machine_credits), 0);
        if (!processes) await seated.evaluate(id => window.fixtureHub.invoke('LeaveMachine', id), machine);
        assert.equal((await api(1, snapshotPath, playerToken)).hand.round_id, restored.hand.round_id);
        await rejoined.evaluate(id => window.fixtureHub.invoke('LeaveMachine', id), machine);
        assert.equal((await api(0, snapshotPath, playerToken)).game_state, 'idle');
        const settledReport = (await api(1, detailsPath, admin)).machineCreditReconciliation;
        assert.equal(settledReport.dealWagers, 2500);
        assert.equal(settledReport.drawAntes, 0);
        assert.equal(settledReport.cashOut, settledReport.settledAwards);
        assert.equal(settledReport.pendingAwards, 0);
        assert.equal(settledReport.expectedCredits, 0);
        assert.equal(settledReport.difference, 0);

        const receiptPath = 'Agent/' + agent.id + '/credits?requestId=' + funding.requestId + '&playerId=' + player.userId;
        const matched = await api(0, receiptPath, agent.token);
        assert.equal(matched.length, 1);
        assert.equal(matched[0].requestId, funding.requestId);
        await api(1, receiptPath, other.token, undefined, 401);
        const statement = await fetch(new URL('/api/Agent/' + agent.id + '/credits.csv?requestId=' + funding.requestId, roots[0]), {
            headers: { Authorization: 'Bearer ' + agent.token }
        });
        assert.equal(statement.status, 200);
        assert.match(await statement.text(), /Player funding/);
        await api(0, 'Agent/' + other.id + '/assign-user/' + player.userId, admin, {});
        const history = await api(1, 'Admin/audit?action=user.assign_agent&targetId=' + player.userId, admin);
        assert.equal(history.length, 2);
        assert.equal(history[0].metadata.previousAgentId, String(agent.id));
        assert.equal(history[0].metadata.agentId, String(other.id));
        assert.equal(history[1].metadata.previousAgentId, '');
        assert.equal(history[1].metadata.agentId, String(agent.id));
        assert.deepEqual(await api(0, transfer, agent.token, funding), sent[0]);
        await api(0, transfer, agent.token, { requestId: randomUUID(), amount: 1, reason: 'Previous assignment' }, 401);
        assert.equal((await api(0, receiptPath, agent.token)).length, 1);

        const audit = await api(1, 'Admin/audit?action=credit.transfer&take=1', admin);
        assert.equal(audit.length, 1);
        assert.equal(audit[0].action, 'credit.transfer');
        const older = await api(0, 'Admin/audit?action=credit.transfer&beforeSequence=' + audit[0].sequenceNumber, admin);
        assert(older.every(row => row.sequenceNumber < audit[0].sequenceNumber));
        const denials = await api(1, 'Admin/audit?outcome=denied&action=operator.request', admin);
        assert(denials.length >= 2);
        const csv = await fetch(new URL('/api/Admin/audit.csv?action=credit.transfer', roots[0]), {
            headers: { Authorization: 'Bearer ' + admin }
        });
        assert.equal(csv.status, 200);
        assert.match(await csv.text(), /credit.transfer/);
        const adminPage = await browser.newPage();
        await adminPage.goto(new URL('/admin/login.html', roots[0]).href);
        await adminPage.locator('#admin-login-username').fill('admin');
        await adminPage.locator('#admin-login-password').fill(adminPassword);
        await adminPage.locator('#admin-login-submit').click();
        await adminPage.waitForURL('**/admin/overview.html');
        await adminPage.goto(new URL('/admin/agents.html', roots[0]).href);
        await adminPage.getByRole('row').filter({ hasText: agent.name })
            .getByRole('button', { name: 'View users' }).click();
        await adminPage.getByLabel('Receipt ID').fill(funding.requestId);
        await adminPage.getByRole('button', { name: 'Find receipts' }).click();
        await adminPage.locator('#agent-credit-statement').getByText(funding.requestId, { exact: true }).waitFor();
        const downloaded = adminPage.waitForEvent('download');
        await adminPage.getByRole('button', { name: 'Export statement' }).click();
        assert.equal((await downloaded).suggestedFilename(), 'lucky5-credit-statement.csv');

        await adminPage.goto(new URL('/admin/users.html', roots[0]).href);
        await adminPage.getByRole('row').filter({ hasText: player.username }).getByRole('button', { name: 'View', exact: true }).click();
        const reconciliation = adminPage.getByRole('region', { name: 'Machine credit reconciliation' });
        await reconciliation.getByRole('heading', { name: 'Machine credit reconciliation' }).waitFor();
        assert.equal(await reconciliation.getByRole('row', { name: /DEAL wagers/ }).getByRole('cell').innerText(), (2500).toLocaleString());
        assert.equal(await reconciliation.getByRole('row', { name: /Difference/ }).getByRole('cell').innerText(), '0');

        console.log('Two API nodes passed pool accounting, machine credit reconciliation, scope, deposit deduplication, seat reconnect, notification, forced settlement, reassignment history and browser statement export.');
        if (processes) {
            console.log('Killed API A after DEAL committed and before the client received the reply. API B replayed DEAL and saved a manual HOLD. Restarted API A replayed the original DEAL receipt and restored the edited hand.');
            const splitMachine = 2;
            execFileSync('dotnet', ['run', '--project', 'server/tests/Lucky5.BrowserFixture', '--',
                '--seed-take-half', player.userId, String(splitMachine)], { stdio: 'inherit' });
            const splitSnapshot = 'Game/machine/' + splitMachine + '/cabinet-snapshot';
            const splitter = await hub(0, playerToken);
            await splitter.evaluate(id => window.fixtureHub.invoke('JoinMachine', id), splitMachine);
            const beforeSplit = await api(0, splitSnapshot, playerToken);
            const roundId = beforeSplit.hand.round_id;
            assert.equal(beforeSplit.credits.pending_win_amount, '101');
            const half = command('take_half', beforeSplit, { round_id: roundId, expected_round_index: 0 });
            const committed = await processes.loseCommittedReply(playerToken, half, () => splitter.waitForFunction(
                () => window.fixtureHub.state === 'Disconnected', undefined, { timeout: 15000 }));
            assert.equal(committed.snapshot.credits.machine_credits, '50');
            assert.equal(committed.snapshot.credits.pending_win_amount, '51');
            const replay = await api(1, commandPath, playerToken, half);
            assert.equal(replay.status, 'duplicate');
            assert.deepEqual(replay.snapshot, committed.snapshot);
            const resumed = await hub(1, playerToken);
            await resumed.evaluate(id => window.fixtureHub.invoke('JoinMachine', id), splitMachine);
            await processes.restartFirst();
            const start = await api(1, commandPath, playerToken, command('double_up_start', replay.snapshot, { round_id: roundId }));
            assert.equal(start.snapshot.double_up.current_round_index, 0);
            assert.equal(start.snapshot.buttons.find(button => button.id === 'take_half').enabled, false);
            const switched = await api(1, commandPath, playerToken, command('double_up_switch', start.snapshot, { round_id: roundId }));
            assert.equal(switched.snapshot.credits.pending_win_amount, '51');
            const won = await api(1, commandPath, playerToken, command('double_up_guess', switched.snapshot, { round_id: roundId, guess: 'Big' }));
            assert.equal(won.snapshot.double_up.current_round_index, 1);
            assert.equal(won.snapshot.credits.pending_win_amount, '102');
            assert.equal(won.snapshot.buttons.find(button => button.id === 'take_half').enabled, true);
            const late = await api(0, commandPath, playerToken, command('take_half', won.snapshot, {
                round_id: roundId, expected_round_index: 0
            }), 400);
            assert.match(late.error.message, /step changed/i);
            const aliasPaths = ['Game/double-up/half', 'Game/double-up/take-half'];
            async function splitAlias(node, path, expectedRoundIndex) {
                return fetch(new URL('/api/' + path, roots[node]), {
                    method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: 'Bearer ' + playerToken },
                    body: JSON.stringify({ roundId, expectedRoundIndex })
                });
            }
            const oldAliases = await Promise.all(aliasPaths.map((path, node) => splitAlias(node, path)));
            assert.deepEqual(oldAliases.map(response => response.status), [400, 400]);
            const stepOne = await Promise.all(aliasPaths.map((path, node) => splitAlias(node, path, 1)));
            assert.deepEqual(stepOne.map(response => response.status).sort(), [200, 400]);
            const afterSecond = await api(0, splitSnapshot, playerToken);
            assert.equal(afterSecond.state_version, won.state_version + 1);
            assert.equal(afterSecond.credits.machine_credits, '101');
            assert.equal(afterSecond.credits.pending_win_amount, '51');
            const oldReceipt = await api(0, commandPath, playerToken, half);
            assert.equal(oldReceipt.status, 'duplicate');
            assert.deepEqual(oldReceipt.snapshot, committed.snapshot);
            const collected = await api(1, commandPath, playerToken, command('take_score', afterSecond, { round_id: roundId }));
            assert.equal(collected.snapshot.credits.machine_credits, '152');
            assert.equal(collected.snapshot.credits.pending_win_amount, '0');
            const history = await api(0, 'Auth/MemberHistory', playerToken);
            const halves = history.filter(entry => entry.type === 'TakeHalf' && entry.reference === roundId.replaceAll('-', ''));
            assert.deepEqual(halves.map(entry => Number(entry.amount)).sort((a, b) => a - b), [50, 51]);
            console.log('TAKE HALF step 0 survived committed reply loss, and the two REST aliases raced on step 1. The two splits posted 50 and 51, and collection brought credits to 152 with zero pending.');
        }
    } finally {
        await browser.close();
    }
}
