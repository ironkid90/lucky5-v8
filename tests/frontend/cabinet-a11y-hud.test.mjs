import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

function loadA11yHud() {
    const context = { window: {}, Date, Number, String, Math, Object, Array };
    context.window = context;
    context.globalThis = context;
    vm.runInNewContext(
        readFileSync('server/src/Lucky5.Api/wwwroot/js/cabinet-a11y-hud.js', 'utf8'),
        context
    );
    return context.CabinetA11yHud;
}

test('resolveExplicitState maps all 8 required Milestone 5 cabinet states unambiguously', () => {
    const hud = loadA11yHud();
    assert.equal(hud.resolveExplicitState({ gameState: 'idle', syncState: 'ready' }).label, 'Ready');
    assert.equal(hud.resolveExplicitState({ gameState: 'dealing', syncState: 'ready' }).label, 'Dealing');
    assert.equal(hud.resolveExplicitState({ gameState: 'hold', syncState: 'ready' }).label, 'Choose Holds');
    assert.equal(hud.resolveExplicitState({ gameState: 'drawing', syncState: 'ready' }).label, 'Drawing');
    assert.equal(hud.resolveExplicitState({ gameState: 'doubleup', syncState: 'ready' }).label, 'Double-Up');
    assert.equal(hud.resolveExplicitState({ gameState: 'hold', syncState: 'syncing' }).label, 'Syncing');
    assert.equal(hud.resolveExplicitState({ gameState: 'idle', syncState: 'offline' }).label, 'Offline');
    assert.equal(hud.resolveExplicitState({ gameState: 'idle', syncState: 'conflict' }).label, 'Conflict');
});

test('updateHud distinguishes server-confirmed vs optimistic state and surfaces machine/round identity', () => {
    const hud = loadA11yHud();
    const optimistic = hud.updateHud({
        gameState: 'dealing',
        syncState: 'ready',
        commandBusy: true,
        confirmed: false,
        machineId: 3,
        machineName: 'VIP 10K',
        roundId: '12345678-aaaa-bbbb-cccc-000000000001',
        balance: 90000,
        reservedStake: 10000,
        stateVersion: 4
    });
    assert.equal(optimistic.stateLabel, 'Dealing');
    assert.equal(optimistic.confirmed, false);
    assert.equal(optimistic.confirmationLabel, 'OPTIMISTIC');
    assert.equal(optimistic.machineLabel, 'CAB #3 VIP 10K');
    assert.equal(optimistic.roundLabel, '12345678');

    const confirmed = hud.updateHud({
        gameState: 'hold',
        syncState: 'ready',
        commandBusy: false,
        confirmed: true,
        machineId: 3,
        machineName: 'VIP 10K',
        roundId: '12345678-aaaa-bbbb-cccc-000000000001',
        balance: 90000,
        currentBet: 10000,
        stateVersion: 5
    });
    assert.equal(confirmed.stateLabel, 'Choose Holds');
    assert.equal(confirmed.confirmed, true);
    assert.equal(confirmed.confirmationLabel, 'CONFIRMED');
});

test('mapKeyboardShortcut covers keyboard-only play and ignores editable inputs or modified keys', () => {
    const hud = loadA11yHud();
    assert.deepEqual(JSON.parse(JSON.stringify(hud.mapKeyboardShortcut({ key: '1' }))), { action: 'hold', index: 0 });
    assert.deepEqual(JSON.parse(JSON.stringify(hud.mapKeyboardShortcut({ key: '5' }))), { action: 'hold', index: 4 });
    assert.deepEqual(JSON.parse(JSON.stringify(hud.mapKeyboardShortcut({ key: 'b' }))), { action: 'bet' });
    assert.deepEqual(JSON.parse(JSON.stringify(hud.mapKeyboardShortcut({ key: 'd' }))), { action: 'deal' });
    assert.deepEqual(JSON.parse(JSON.stringify(hud.mapKeyboardShortcut({ key: 'c' }))), { action: 'cancel' });
    assert.deepEqual(JSON.parse(JSON.stringify(hud.mapKeyboardShortcut({ key: 'ArrowUp' }))), { action: 'big' });
    assert.deepEqual(JSON.parse(JSON.stringify(hud.mapKeyboardShortcut({ key: 'ArrowDown' }))), { action: 'small' });
    assert.deepEqual(JSON.parse(JSON.stringify(hud.mapKeyboardShortcut({ key: 'h' }))), { action: 'take_half' });
    assert.deepEqual(JSON.parse(JSON.stringify(hud.mapKeyboardShortcut({ key: 't' }))), { action: 'take_score' });
    assert.deepEqual(JSON.parse(JSON.stringify(hud.mapKeyboardShortcut({ key: 'Escape' }))), { action: 'escape' });
    assert.equal(hud.mapKeyboardShortcut({ key: 'b', target: { tagName: 'INPUT' } }), null);
    assert.equal(hud.mapKeyboardShortcut({ key: 'd', ctrlKey: true }), null);
});

test('activityLog bounds history and tracks confirmed vs pending entries', () => {
    const hud = loadA11yHud();
    const log = hud.createActivityLog(3);
    log.push({ action: 'RESERVE STAKE', confirmed: false, stateVersion: 1 });
    log.push({ action: 'RESERVE STAKE', confirmed: true, stateVersion: 2 });
    log.push({ action: 'DEAL', confirmed: true, stateVersion: 3 });
    log.push({ action: 'DRAW', confirmed: true, stateVersion: 4 });
    const rows = log.list();
    assert.equal(rows.length, 3);
    assert.equal(rows[0].action, 'DRAW');
    assert.equal(rows[0].confirmed, true);
    assert.equal(rows[2].action, 'RESERVE STAKE');
});
