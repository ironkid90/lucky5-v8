import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

function loadSyncModule() {
    const context = {
        window: {},
        setTimeout,
        clearTimeout,
        Math
    };
    context.window = context;
    context.globalThis = context;
    vm.runInNewContext(
        readFileSync('server/src/Lucky5.Api/wwwroot/js/cabinet-sync-state.js', 'utf8'),
        context
    );
    return context.CabinetSyncState;
}

test('CabinetSyncState supports all required explicit states and rejects unknown ones', () => {
    const sync = loadSyncModule();
    assert.deepEqual(
        Array.from(sync.VALID_STATES),
        ['connecting', 'syncing', 'ready', 'retrying', 'offline', 'conflict']
    );
    const ctrl = sync.createSyncController();
    for (const s of ['connecting', 'syncing', 'retrying', 'offline', 'conflict', 'ready']) {
        const snap = ctrl.setState(s, `detail-${s}`);
        assert.equal(snap.state, s);
    }
    assert.throws(() => ctrl.setState('indefinite_spinner'), /Invalid sync state/);
});

test('computeRetryDelayMs applies bounded exponential backoff with jitter', () => {
    const sync = loadSyncModule();
    const low = sync.computeRetryDelayMs(1, { baseDelayMs: 1000, maxDelayMs: 8000, random: () => 0 });
    const high = sync.computeRetryDelayMs(1, { baseDelayMs: 1000, maxDelayMs: 8000, random: () => 1 });
    assert.equal(low, 700);
    assert.equal(high, 1300);

    const capped = sync.computeRetryDelayMs(10, { baseDelayMs: 1000, maxDelayMs: 8000, random: () => 0.5 });
    assert.equal(capped, 8000);
});

test('bounded retry stops after maxRetries and exposes manual retry without permanent spinner', async () => {
    const sync = loadSyncModule();
    const timers = [];
    const ctrl = sync.createSyncController({
        maxRetries: 3,
        random: () => 0.5,
        setTimeoutImpl: (fn, ms) => {
            const entry = { fn, ms, cleared: false };
            timers.push(entry);
            return entry;
        },
        clearTimeoutImpl: (entry) => { if (entry) entry.cleared = true; }
    });

    let calls = 0;
    const failing = async () => {
        calls += 1;
        throw new Error('network down');
    };

    ctrl.scheduleRetry(failing, 'Lost connection');
    assert.equal(ctrl.getState().state, 'retrying');
    assert.equal(ctrl.getState().attempt, 1);
    assert.equal(ctrl.getState().manualRetryVisible, true);

    // Execute all 3 scheduled retries
    for (let i = 0; i < 3; i++) {
        const next = timers[i];
        assert.ok(next && !next.cleared);
        await next.fn();
    }

    assert.equal(calls, 3);
    assert.equal(timers.length, 3, 'No 4th unbounded timer may be scheduled');
    assert.equal(ctrl.getState().state, 'offline');
    assert.equal(ctrl.getState().exhausted, true);
    assert.equal(ctrl.getState().manualRetryVisible, true);

    // Manual retry succeeds and returns to ready
    let recovered = false;
    ctrl.scheduleRetry(async () => { recovered = true; return true; }, 'Tap RETRY', { manualOnly: true });
    assert.equal(ctrl.getState().state, 'offline');
    assert.equal(timers.length, 3, 'manualOnly schedules no background timer');
    await ctrl.triggerManualRetry();
    assert.equal(recovered, true);
    assert.equal(ctrl.getState().state, 'ready');
    assert.equal(ctrl.getState().manualRetryVisible, false);
});

test('game.js subscribes to canonical SignalR CabinetSnapshot/CabinetReplay events and visibilitychange', () => {
    const source = readFileSync('server/src/Lucky5.Api/wwwroot/js/game.js', 'utf8');
    assert.match(source, /hubConnection\.on\('CabinetSnapshot',\s*receiveCabinetSnapshot\)/);
    assert.match(source, /hubConnection\.on\('CabinetReplay',\s*handleCabinetReplay\)/);
    assert.match(source, /document\.addEventListener\('visibilitychange'/);
    assert.match(source, /cabinet_id:\s*machineId/);
    assert.match(source, /round_id:\s*envelopeRoundId/);
    assert.match(source, /IN_ROUND_COMMAND_TYPES/);
    assert.match(source, /_intentionalHubStop/);
});

test('conflict auto-clear cancels previous timer and respects manualRetry=false', () => {
    const sync = loadSyncModule();
    const timers = [];
    const ctrl = sync.createSyncController({
        setTimeoutImpl: (fn, ms) => {
            const entry = { fn, ms, cleared: false };
            timers.push(entry);
            return entry;
        },
        clearTimeoutImpl: (entry) => { if (entry) entry.cleared = true; }
    });

    ctrl.setState('conflict', 'First conflict', { manualRetry: false, autoClearMs: 1800 });
    assert.equal(ctrl.getState().manualRetryVisible, false);
    assert.equal(timers.length, 1);

    ctrl.setState('conflict', 'Second conflict', { manualRetry: false, autoClearMs: 1800 });
    assert.equal(timers[0].cleared, true, 'First conflict timer must be cancelled');
    assert.equal(timers.length, 2);
    timers[1].fn();
    assert.equal(ctrl.getState().state, 'ready');
});

test('manual retry during retrying uses registered retryFn and never spawns duplicate loops', async () => {
    const sync = loadSyncModule();
    const timers = [];
    const ctrl = sync.createSyncController({
        maxRetries: 3,
        setTimeoutImpl: (fn, ms) => {
            const entry = { fn, ms, cleared: false };
            timers.push(entry);
            return entry;
        },
        clearTimeoutImpl: (entry) => { if (entry) entry.cleared = true; }
    });

    let customCalls = 0;
    ctrl.setState('retrying', 'Double-up retry', {
        manualRetry: true,
        retryFn: async () => { customCalls += 1; return true; }
    });
    await ctrl.triggerManualRetry();
    assert.equal(customCalls, 1);
    assert.equal(ctrl.getState().state, 'ready');
    assert.equal(timers.length, 0);
});
