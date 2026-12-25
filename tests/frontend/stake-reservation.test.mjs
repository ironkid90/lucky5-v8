import assert from 'node:assert/strict';
import { test } from 'node:test';
import vm from 'node:vm';
import { readFileSync } from 'node:fs';
import { webcrypto } from 'node:crypto';

const source = readFileSync('server/src/Lucky5.Api/wwwroot/js/game.js', 'utf8');
function declaration(name) {
    const start = source.search(new RegExp(`^(?:async )?function ${name}\\(`, 'm'));
    assert.ok(start >= 0, name);
    return source.slice(start, source.indexOf('\n}', start) + 2);
}
function snapshot(version, reserved = 100, phase = 'idle', lastPlayedStake = 0, repeatStake = 0) {
    return { state_version: version, sequence_number: version, game_state: phase,
        credits: { machine_credits: 200 - reserved, reserved_stake: reserved, reservation_id: reserved ? 'reservation-1' : null,
            reservation_expires_utc: reserved ? '2030-01-01T00:00:00Z' : null, stake: 100,
            last_played_stake: lastPlayedStake, repeat_stake: repeatStake },
        session: { session_id: 'session-1' }, hand: { round_id: phase === 'hold' ? 'round-1' : null, cards: ['AS', 'KH', 'QC', 'JD', '9S'] } };
}
function runtime() {
    const storage = new Map();
    const c = { console, crypto: webcrypto, Date, setTimeout: cb => cb(),
        sessionStorage: { getItem: k => storage.get(k), setItem: (k,v) => storage.set(k,v), removeItem: k => storage.delete(k) },
        currentUsername: 'player', machineId: 1, clientStateVersion: 0, clientSequenceNumber: 0, cabinetSessionId: null, _lastAppliedStateVersion: 0,
        _pendingCabinetCommand: null, _cabinetCommandBusy: false, _stageAnimations: 0, _dealPresentation: null, _deferredCabinetSnapshot: null,
        holdInputRecovery: null, holdNeedsSnapshot: false, cabinetModalOpen: false, cabinetDeparturePending: false,
        takeScoreAnimating: false, isSpectatorMode: false,
        reservedStake: 0, reservationId: null, reservationExpiresUtc: null, currentBet: 0, lastPlayedStake: 0, repeatStake: 0,
        balance: 200, walletBalance: 0, gameState: 'idle', currentHandRank: null, handsPlayed: 0,
        jackpotRankArmed: false, betRampRunning: false, _actionLock: false, jackpotDrainActive: false,
        machines: [{ id: 1, minBet: 100, maxBet: 200, betIncrement: 100 }], GAME_RULES: { betStep: 100 }, T: {},
        HAND_DISPLAY: { Nothing: 'NO WIN' },
        machineJoined: true, holdIndexes: new Set(), duDealerCard: null,
        $$: () => [], requests: [], _isPresentationBusy: () => false,
        normalizeApiPayload: v => v,
        normalizeCabinetJackpots: () => null,
        parseCabinetNumber: (v, fallback = 0) => v == null ? fallback : Number(v),
        readCabinetField: (obj, ...keys) => keys.map(k => obj?.[k]).find(v => v !== undefined),
        showMessage: text => { c.message = text; },
        flashWinCards: () => {},
        resetDoubleUpAwardState: () => {},
        hasCabinetStage: () => false,
        CabinetClock: { delayMs: (_ms, callback) => callback() },
        syncMachineCreditsFromResponse: v => { if (v.machineCredits !== undefined) c.balance = Number(v.machineCredits); },
        buildRoundSnapshotFromCabinetSnapshot: s => s?.game_state === 'hold' ? { roundId: s.hand.round_id, cards: s.hand.cards, heldIndexes: [] } : null,
        restoreRoundFromSnapshot: r => { c.roundId = r.roundId; c.gameState = 'hold'; },
        refreshIdleMachineState: () => { c.gameState = 'idle'; },
        renderDealStage: (_cards, done) => { if (c.finishDealPresentation(c._dealPresentation)) done(); },
        renderDrawStage: (_cards, _held, done) => { if (done) done(); },
        apiCall: async (_method, path, command) => { c.requests.push({ path, command }); return { accepted: true, snapshot: snapshot(c.clientStateVersion + 1, command.command_type === 'reserve_stake' ? command.payload.bet_amount : 0, ['deal', 'repeat_deal'].includes(command.command_type) ? 'hold' : 'idle') }; },
        fetchCabinetSnapshot: async () => c.latest || snapshot(c.clientStateVersion, c.reservedStake)
    };
    for (const n of ['setButtonStates', 'updateStakeDisplay', 'updatePaytable', 'updateLobbyBalance', 'syncMachineSessionState',
        'playPress', 'updateBonusHandText', '_flushDeferredServerSnapshot', 'updateBonusBar', 'updateIdleOverlayVisibility',
        'updateWinIndicator', 'hideDuInfo', 'hideIdleTitle', 'resetDoubleUpPanelState', 'updateWinAmountDisplay', 'applyHeldIndexes', 'showIdleTitle']) c[n] = () => {};
    c.window = c;
    vm.createContext(c);
    vm.runInContext(['syncStakeReservation', 'pendingCommandStorageKey', 'readPendingCabinetCommand', 'savePendingCabinetCommand', 'submitCabinetCommand',
        'recoverPendingCabinetCommand', 'applyCabinetSnapshot', 'receiveCabinetSnapshot', 'fetchAndRestoreFromSnapshot', 'applyFreshCabinetSnapshot',
        'cabinetInputsLocked', 'needsHoldRecovery', 'cancelStakeReservation', 'doBet', 'finishDealPresentation', 'doDeal', 'leaveMachine',
        'playCabinetAction', 'syncWagerStateFromSnapshot', '_noteAppliedStateVersion',
        'cashInMachine', 'cashOutMachine'].map(declaration).join('\n'), c);
    return c;
}
test('BET reserves server credits before DEAL and mirrors the server reservation', async () => {
    const c = runtime();
    await c.doBet();
    assert.equal(c.requests[0].command.command_type, 'reserve_stake');
    assert.equal(c.requests[0].command.payload.bet_amount, 100);
    assert.equal(c.requests[0].command.schema_version, 'cabinet.v1');
    assert.equal(c.balance, 100);
    assert.equal(c.currentBet, 100);
    assert.equal(c.reservationId, 'reservation-1');
    c.balance = 0; // Reserved money does not need to exist in available credits again.
    c._stageAnimations = 1;
    await c.doDeal();
    assert.equal(c.requests.length, 1);
    c._stageAnimations = 0;
    await c.doDeal();
    assert.equal(c.requests[1].command.command_type, 'deal');
    assert.equal(c.requests[1].command.session_id, 'session-1');
    assert.equal(c.requests[1].command.payload.reservation_id, 'reservation-1');
    assert.equal(c.requests[1].command.payload.bet_amount, 100);
    assert.equal(c.gameState, 'hold');
    assert.equal(c.reservationId, null);
});
test('ambiguous reserve/deal retries retain the complete identity across reload', async () => {
    for (const kind of ['reserve_stake', 'deal']) {
        const c = runtime();
        let original;
        c.apiCall = async (_m,_p,command) => { original = JSON.stringify(command); throw new Error('lost response'); };
        await assert.rejects(c.submitCabinetCommand(kind, { bet_amount: 100, reservation_id: 'r' }));
        assert.ok(c._pendingCabinetCommand);
        c._pendingCabinetCommand = null; // simulate reload, keeping sessionStorage
        c.clientStateVersion = 42;
        c.apiCall = async (_m,_p,command) => {
            assert.equal(JSON.stringify(command), original);
            return { accepted: true, snapshot: snapshot(43, kind === 'deal' ? 0 : 100, kind === 'deal' ? 'hold' : 'idle') };
        };
        await c.recoverPendingCabinetCommand();
        assert.equal(c._pendingCabinetCommand, null);
    }
});
test('cancel refunds only after the authoritative response', async () => {
    const c = runtime();
    await c.doBet();
    await c.cancelStakeReservation();
    assert.equal(c.requests[1].command.command_type, 'cancel_stake');
    assert.equal(c.requests[1].command.payload.reservation_id, 'reservation-1');
    assert.equal(c.balance, 200);
    assert.equal(c.reservationId, null);
    assert.equal(c.currentBet, 0);
});
test('reconnect restores reservation, ignores stale snapshots, and applies expiry', async () => {
    const c = runtime();
    c.latest = snapshot(5);
    await c.fetchAndRestoreFromSnapshot();
    assert.equal(c.reservationId, 'reservation-1');
    assert.equal(c.currentBet, 100);
    assert.equal(c.receiveCabinetSnapshot(snapshot(4, 0)), false);
    assert.equal(c.balance, 100);
    assert.equal(c.clientStateVersion, 5);
    c.receiveCabinetSnapshot(snapshot(6, 0));
    assert.equal(c.reservationId, null);
    assert.equal(c.balance, 200);
});
test('lost DEAL is recovered before cancellation and cannot refund a consumed stake', async () => {
    const c = runtime();
    await c.doBet();
    c.apiCall = async () => { throw new Error('lost deal response'); };
    await c.doDeal();
    assert.equal(c._pendingCabinetCommand.command_type, 'deal');
    c.apiCall = async (_m,_p,command) => {
        assert.equal(command.command_type, 'deal');
        return { accepted: true, snapshot: snapshot(2, 0, 'hold') };
    };
    c.latest = snapshot(2, 0, 'hold');
    await c.cancelStakeReservation();
    assert.equal(c.gameState, 'hold');
    assert.equal(c.reservationId, null);
});
test('leave releases reservation even when realtime is disconnected', async () => {
    const c = runtime();
    await c.doBet();
    c.isHubConnected = () => false;
    await c.leaveMachine(1);
    assert.equal(c.requests.at(-1).command.command_type, 'cancel_stake');
    assert.equal(c.reservationId, null);
});

test('global configuration never replaces machine-specific stake limits', () => {
    assert.doesNotMatch(source, /SERVER_RULES\.(?:minStake|maxStake)/);
});

test('a dealt snapshot preserves absent and explicitly empty advice separately from saved holds', () => {
    const c = runtime();
    c.parseCabinetCard = code => ({ code });
    c.normalizeCabinetHandRank = () => 'Nothing';
    vm.runInContext(declaration('buildRoundSnapshotFromCabinetSnapshot'), c);
    const dealt = snapshot(5, 0, 'hold');
    dealt.hand.held_indexes = [2];
    assert.equal(c.buildRoundSnapshotFromCabinetSnapshot(dealt).advisedHolds, undefined);
    dealt.hand.advised_holds = [];
    const explicitEmpty = c.buildRoundSnapshotFromCabinetSnapshot(dealt);
    assert.deepEqual(Array.from(explicitEmpty.advisedHolds), []);
    assert.deepEqual(Array.from(explicitEmpty.heldIndexes), [2]);
    dealt.hand.advised_holds = [0, 1, 3, 4];
    assert.deepEqual(Array.from(c.buildRoundSnapshotFromCabinetSnapshot(dealt).advisedHolds), [0, 1, 3, 4]);
});

test('idle keeps the last played stake and the next BET reserves the minimum', async () => {
    const c = runtime();
    c.receiveCabinetSnapshot(snapshot(5, 0, 'idle', 200));
    assert.equal(c.currentBet, 200);
    assert.equal(c.reservedStake, 0);
    assert.equal(c.reservationId, null);
    await c.doBet();
    assert.equal(c.requests[0].command.payload.bet_amount, 100);
    assert.equal(c.currentBet, 100);
});

test('idle DEAL repeats the confirmed stake without a reservation', async () => {
    const c = runtime();
    c.receiveCabinetSnapshot(snapshot(5, 0, 'idle', 200, 200));
    await c.doDeal();
    assert.equal(c.requests.length, 1);
    assert.equal(c.requests[0].command.command_type, 'repeat_deal');
    assert.equal(JSON.stringify(c.requests[0].command.payload), '{"bet_amount":200,"initialize_advised_holds":true}');
    assert.equal(c.gameState, 'hold');
});

test('a losing DRAW applies its returned idle snapshot so the next DEAL repeats without BET', async () => {
    const c = runtime();
    await c.doBet();
    await c.doDeal();
    assert.equal(c.gameState, 'hold');
    assert.equal(c.repeatStake, 0);

    const idleSnapshot = snapshot(7, 0, 'idle', 100, 100);
    c.apiCall = async (_method, _path, command) => {
        c.requests.push({ path: _path, command });
        assert.equal(command.command_type, 'draw');
        return {
            accepted: true,
            status: 'accepted',
            state_version: 7,
            snapshot: idleSnapshot,
            action_result: {
                cards: ['AS', 'KH', 'QC', 'JD', '9S'], handRank: 'Nothing', winAmount: 0,
                doubleUpAvailable: false, walletBalanceAfterRound: 0, jackpotWon: 0
            }
        };
    };
    c.requests.length = 0;
    await c.doDeal();
    assert.equal(c.gameState, 'idle');
    assert.equal(c.repeatStake, 100);
    assert.equal(c.lastPlayedStake, 100);
    assert.equal(c.requests.length, 1);
    assert.equal(c.requests[0].command.command_type, 'draw');

    c.apiCall = async (_method, _path, command) => {
        c.requests.push({ path: _path, command });
        return { accepted: true, snapshot: snapshot(8, 0, 'hold') };
    };
    await c.doDeal();
    assert.equal(c.requests.at(-1).command.command_type, 'repeat_deal');
    assert.equal(c.requests.at(-1).command.payload.bet_amount, 100);
});

test('a displayed stake that cannot be repeated does not send DEAL', async () => {
    const c = runtime();
    c.receiveCabinetSnapshot(snapshot(5, 0, 'idle', 200));
    await c.doDeal();
    assert.equal(c.currentBet, 200);
    assert.equal(c.requests.length, 0);
});

test('cash-in and cash-out adopt wager fields from their command snapshot even if a follow-up refresh fails', async () => {
    const c = runtime();
    c.repeatStake = 0;
    c.balance = 0;
    c.walletBalance = 1000;
    c.fetchAndRestoreFromSnapshot = async () => { throw new Error('offline'); };
    c.apiCall = async (_method, _path, command) => {
        c.requests.push({ path: _path, command });
        if (command.command_type === 'cash_in') {
            return {
                accepted: true, status: 'accepted', state_version: 5,
                snapshot: snapshot(5, 0, 'idle', 100, 100),
                action_result: { machineCredits: 200, walletBalance: 800 }
            };
        }
        if (command.command_type === 'cash_out') {
            const emptied = snapshot(6, 0, 'idle', 100, 0);
            emptied.credits.machine_credits = 0;
            return {
                accepted: true, status: 'accepted', state_version: 6,
                snapshot: emptied,
                action_result: { machineCredits: 0, walletBalance: 1000 }
            };
        }
        throw new Error(`Unexpected ${command.command_type}`);
    };

    await c.cashInMachine(200);
    assert.equal(c.repeatStake, 100);
    assert.equal(c.lastPlayedStake, 100);
    await c.cashOutMachine();
    assert.equal(c.repeatStake, 0);
});
