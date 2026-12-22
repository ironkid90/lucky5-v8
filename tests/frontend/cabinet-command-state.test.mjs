import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

function loadCommandStateModule() {
    const context = { window: {}, Set, Array, Number, Object, JSON };
    context.window = context;
    context.globalThis = context;
    vm.runInNewContext(
        readFileSync('server/src/Lucky5.Api/wwwroot/js/cabinet-command-state.js', 'utf8'),
        context
    );
    return context.CabinetCommandState;
}

test('HoldModel separates advisedHolds, userSelectedHolds, and effectiveHolds across initial deal, manual override, clear-all, and new round', () => {
    const mod = loadCommandStateModule();
    const holds = mod.createHoldModel();

    // 1. Initial authoritative deal snapshot with straight/flush/pair advice persisted by server
    const initial = holds.applyAuthoritativeSnapshot({
        roundId: 'round-1',
        phase: 'Dealt',
        advisedHolds: [0, 1, 2, 3],
        heldIndexes: [0, 1, 2, 3]
    });
    assert.deepEqual(Array.from(initial.advisedHolds), [0, 1, 2, 3]);
    assert.equal(initial.userSelectedHolds, null);
    assert.deepEqual(Array.from(initial.effectiveHolds), [0, 1, 2, 3]);
    assert.equal(initial.isUsingAdvice, true);
    assert.equal(initial.isManualOverride, false);

    // 2. Manual override: unholding index 0 preserves advisedHolds while updating userSelectedHolds & effectiveHolds
    const toggled = holds.computeManualToggle(0);
    assert.deepEqual(Array.from(toggled), [1, 2, 3]);
    const overridden = holds.setUserOverride(toggled);
    assert.deepEqual(Array.from(overridden.advisedHolds), [0, 1, 2, 3]);
    assert.deepEqual(Array.from(overridden.userSelectedHolds), [1, 2, 3]);
    assert.deepEqual(Array.from(overridden.effectiveHolds), [1, 2, 3]);
    assert.equal(overridden.isManualOverride, true);
    assert.equal(overridden.isUsingAdvice, false);

    // 3. Clear-all sets explicit empty override and subsequent snapshot never resurrects advice
    const cleared = holds.clearUserHolds();
    assert.deepEqual(Array.from(cleared.advisedHolds), [0, 1, 2, 3]);
    assert.deepEqual(Array.from(cleared.userSelectedHolds), []);
    assert.deepEqual(Array.from(cleared.effectiveHolds), []);
    const afterRefresh = holds.applyAuthoritativeSnapshot({
        roundId: 'round-1',
        phase: 'Dealt',
        advisedHolds: [0, 1, 2, 3],
        heldIndexes: []
    });
    assert.deepEqual(Array.from(afterRefresh.effectiveHolds), []);
    assert.deepEqual(Array.from(afterRefresh.advisedHolds), [0, 1, 2, 3]);
    assert.deepEqual(Array.from(afterRefresh.userSelectedHolds), []);

    // 4. Legacy/non-initialized deal (server held=[], advice=[0,2]) never invents holds client-side
    const legacy = holds.applyAuthoritativeSnapshot({
        roundId: 'round-2',
        phase: 'Dealt',
        advisedHolds: [0, 2],
        heldIndexes: []
    });
    assert.deepEqual(Array.from(legacy.advisedHolds), [0, 2]);
    assert.deepEqual(Array.from(legacy.effectiveHolds), []);
    assert.equal(legacy.isUsingAdvice, false);

    // 5. No-advice hand
    const noAdvice = holds.applyAuthoritativeSnapshot({
        roundId: 'round-3',
        phase: 'Dealt',
        advisedHolds: [],
        heldIndexes: []
    });
    assert.deepEqual(Array.from(noAdvice.advisedHolds), []);
    assert.deepEqual(Array.from(noAdvice.effectiveHolds), []);
    assert.equal(noAdvice.isUsingAdvice, false);

    // 6. Settling/drawn phase resets hold model cleanly
    const drawn = holds.applyAuthoritativeSnapshot({ roundId: 'round-3', phase: 'Drawn' });
    assert.equal(drawn.roundId, null);
    assert.deepEqual(Array.from(drawn.effectiveHolds), []);
});

test('explainManualBetRequirement returns exact reasons for every idle funding/stake scenario', () => {
    const mod = loadCommandStateModule();

    assert.equal(mod.explainManualBetRequirement({ balance: 0 }).code, 'INSUFFICIENT_CREDITS');
    assert.equal(mod.explainManualBetRequirement({ balance: 5000, lastPlayedStake: 10000, repeatStake: 0 }).code, 'REPEAT_STAKE_UNAFFORDABLE');
    assert.match(mod.explainManualBetRequirement({ balance: 5000, lastPlayedStake: 10000, repeatStake: 0 }).message, /5,000 CR BELOW LAST STAKE \(10,000\)/);
    assert.equal(mod.explainManualBetRequirement({ balance: 650, minBet: 2500 }).code, 'FINAL_HAND_BELOW_MIN');
    assert.equal(mod.explainManualBetRequirement({ balance: 10000, minBet: 2500 }).code, 'NO_ACTIVE_BET');
    assert.equal(mod.explainManualBetRequirement({ balance: 10000, repeatStake: 5000 }).code, 'REPEAT_ELIGIBLE');
    assert.equal(mod.explainManualBetRequirement({ balance: 5000, reservationId: 'r1', reservedStake: 2500 }).code, 'RESERVATION_ACTIVE');
    assert.equal(mod.explainManualBetRequirement({ balance: 40000000, machineClosed: true }).code, 'MACHINE_CLOSED');
});

test('deriveButtonStates derives every control and disabled reason from state machine including TAKE HALF per-step reset', () => {
    const mod = loadCommandStateModule();

    // Idle with unaffordable repeat stake -> DEAL disabled with exact reason, BET enabled
    const idleNeedBet = mod.deriveButtonStates({
        gameState: 'idle',
        balance: 3000,
        lastPlayedStake: 5000,
        repeatStake: 0,
        minBet: 2500
    });
    assert.equal(idleNeedBet.bet.enabled, true);
    assert.equal(idleNeedBet.deal.enabled, false);
    assert.match(idleNeedBet.deal.reason, /BELOW LAST STAKE/);
    assert.equal(idleNeedBet.cancel.enabled, false);

    // Double-up step with TAKE HALF unused vs already used
    const duFreshStep = mod.deriveButtonStates({
        gameState: 'doubleup',
        winAmount: 10000,
        duSwitchesRemaining: 2,
        takeHalfUsedThisStep: false
    });
    assert.equal(duFreshStep.bet.enabled, true);
    assert.equal(duFreshStep.bet.isSwitch, true);
    assert.equal(duFreshStep.big.enabled, true);
    assert.equal(duFreshStep.small.enabled, true);
    assert.equal(duFreshStep.takeScore.enabled, true);
    assert.equal(duFreshStep.takeHalf.enabled, true);

    const duUsedStep = mod.deriveButtonStates({
        gameState: 'doubleup',
        winAmount: 5000,
        duSwitchesRemaining: 0,
        takeHalfUsedThisStep: true
    });
    assert.equal(duUsedStep.bet.enabled, false);
    assert.match(duUsedStep.bet.reason, /NO SWITCHES/);
    assert.equal(duUsedStep.takeHalf.enabled, false);
    assert.match(duUsedStep.takeHalf.reason, /ALREADY USED/);
    assert.equal(duUsedStep.takeScore.enabled, true);

    // Locked disables all buttons with explicit lockReason
    const locked = mod.deriveButtonStates({ locked: true, lockReason: 'COMMAND IN PROGRESS', gameState: 'hold' });
    assert.equal(locked.deal.enabled, false);
    assert.equal(locked.deal.reason, 'COMMAND IN PROGRESS');
    assert.equal(locked.holds.every(h => !h.enabled), true);
});

test('CommandController centralizes busy gating, reload recovery, and corrupt storage cleanup', () => {
    const mod = loadCommandStateModule();
    const map = new Map();
    const storage = {
        getItem: (k) => map.get(k) ?? null,
        setItem: (k, v) => map.set(k, v),
        removeItem: (k) => map.delete(k)
    };
    const ctrl = mod.createCommandController({ storage });

    assert.equal(ctrl.beginBusy('deal'), true);
    assert.equal(ctrl.beginBusy('reserve_stake'), false);
    assert.equal(ctrl.isBusy(), true);
    assert.equal(ctrl.getBusyType(), 'deal');
    ctrl.endBusy();
    assert.equal(ctrl.isBusy(), false);

    const cmd = { command_id: 'c-1', command_type: 'deal', machine_id: 1 };
    ctrl.savePending('tester', 1, cmd);
    ctrl.clearInMemory();
    assert.deepEqual(JSON.parse(JSON.stringify(ctrl.readPending('tester', 1))), cmd);

    // Corrupt storage entry is safely removed instead of throwing
    ctrl.clearInMemory();
    map.set(ctrl.buildKey('tester', 1), '{broken-json');
    assert.equal(ctrl.readPending('tester', 1), null);
    assert.equal(map.has(ctrl.buildKey('tester', 1)), false);
});
