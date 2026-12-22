/* global window */
(function attachCabinetCommandState(global) {
    'use strict';

    function normalizeIndexList(values) {
        if (!values) return [];
        const list = Array.isArray(values) ? values : Array.from(values);
        return Array.from(new Set(
            list.map((v) => Number.parseInt(v, 10)).filter((n) => Number.isInteger(n) && n >= 0 && n <= 4)
        )).sort((a, b) => a - b);
    }

    function arraysEqual(a, b) {
        if (a.length !== b.length) return false;
        for (let i = 0; i < a.length; i++) if (a[i] !== b[i]) return false;
        return true;
    }

    function createHoldModel() {
        let roundId = null;
        let advisedHolds = [];
        let hasAdvice = false;
        let userSelectedHolds = null; // null => no manual override yet; array => explicit user mask (including [])
        let serverHeldIndexes = [];

        function reset() {
            roundId = null;
            advisedHolds = [];
            hasAdvice = false;
            userSelectedHolds = null;
            serverHeldIndexes = [];
            return getState();
        }

        function getEffectiveHolds() {
            if (userSelectedHolds !== null) return [...userSelectedHolds];
            return [...serverHeldIndexes];
        }

        function applyAuthoritativeSnapshot(snapshotRound) {
            if (!snapshotRound || snapshotRound.phase !== 'Dealt') {
                return reset();
            }
            const nextRoundId = snapshotRound.roundId || null;
            const isNewRound = nextRoundId !== roundId;
            roundId = nextRoundId;

            if (Array.isArray(snapshotRound.advisedHolds)) {
                advisedHolds = normalizeIndexList(snapshotRound.advisedHolds);
                hasAdvice = true;
            } else if (isNewRound) {
                advisedHolds = [];
                hasAdvice = false;
            }

            serverHeldIndexes = normalizeIndexList(snapshotRound.heldIndexes);

            if (isNewRound) {
                // On initial authoritative deal snapshot, advice is advisory unless server holds differ from advice.
                if (hasAdvice && arraysEqual(serverHeldIndexes, advisedHolds)) {
                    userSelectedHolds = null;
                } else if (serverHeldIndexes.length > 0 || (hasAdvice && advisedHolds.length > 0)) {
                    userSelectedHolds = [...serverHeldIndexes];
                } else {
                    userSelectedHolds = null;
                }
            } else if (userSelectedHolds !== null || !hasAdvice || !arraysEqual(serverHeldIndexes, advisedHolds)) {
                userSelectedHolds = [...serverHeldIndexes];
            }

            return getState();
        }

        function computeManualToggle(index) {
            const idx = Number.parseInt(index, 10);
            if (!Number.isInteger(idx) || idx < 0 || idx > 4) return getEffectiveHolds();
            const next = new Set(getEffectiveHolds());
            if (!next.delete(idx)) next.add(idx);
            return normalizeIndexList(next);
        }

        function setUserOverride(indexes) {
            userSelectedHolds = normalizeIndexList(indexes);
            serverHeldIndexes = [...userSelectedHolds];
            return getState();
        }

        function clearUserHolds() {
            return setUserOverride([]);
        }

        function getState() {
            const effective = getEffectiveHolds();
            const isUsingAdvice = userSelectedHolds === null && hasAdvice && advisedHolds.length > 0 && arraysEqual(effective, advisedHolds);
            return {
                roundId,
                advisedHolds: [...advisedHolds],
                hasAdvice,
                userSelectedHolds: userSelectedHolds === null ? null : [...userSelectedHolds],
                effectiveHolds: effective,
                isManualOverride: userSelectedHolds !== null,
                isUsingAdvice
            };
        }

        return {
            reset,
            applyAuthoritativeSnapshot,
            computeManualToggle,
            setUserOverride,
            clearUserHolds,
            getEffectiveHolds,
            getState
        };
    }

    function explainManualBetRequirement(ctx = {}) {
        const balance = Number(ctx.balance || 0);
        const reservedStake = Number(ctx.reservedStake || 0);
        const hasReservation = Boolean(ctx.reservationId) && reservedStake > 0;
        const repeatStake = Number(ctx.repeatStake || 0);
        const lastPlayedStake = Number(ctx.lastPlayedStake || 0);
        const minBet = Number(ctx.minBet || 0);
        const machineClosed = Boolean(ctx.machineClosed);

        if (machineClosed) {
            return {
                required: false,
                code: 'MACHINE_CLOSED',
                message: 'MACHINE CLOSED — CASH OUT FROM MENU'
            };
        }
        if (hasReservation) {
            return {
                required: false,
                code: 'RESERVATION_ACTIVE',
                message: 'PRESS DEAL OR CANCEL'
            };
        }
        if (repeatStake > 0) {
            return {
                required: false,
                code: 'REPEAT_ELIGIBLE',
                message: 'PRESS DEAL TO REPEAT'
            };
        }
        if (balance <= 0) {
            return {
                required: true,
                code: 'INSUFFICIENT_CREDITS',
                message: 'CASH IN FROM MENU TO BET'
            };
        }
        if (lastPlayedStake > 0 && balance < lastPlayedStake) {
            return {
                required: true,
                code: 'REPEAT_STAKE_UNAFFORDABLE',
                message: `PRESS BET — ${Math.floor(balance).toLocaleString()} CR BELOW LAST STAKE (${Math.floor(lastPlayedStake).toLocaleString()})`
            };
        }
        if (minBet > 0 && balance < minBet) {
            return {
                required: true,
                code: 'FINAL_HAND_BELOW_MIN',
                message: `PRESS BET FOR FINAL HAND (${Math.floor(balance).toLocaleString()} CR)`
            };
        }
        return {
            required: true,
            code: 'NO_ACTIVE_BET',
            message: 'PLACE YOUR BET'
        };
    }

    function deriveButtonStates(ctx = {}) {
        const locked = Boolean(ctx.locked);
        const machineClosed = Boolean(ctx.machineClosed);
        const gameState = String(ctx.gameState || 'idle');
        const isIdle = gameState === 'idle';
        const isHold = gameState === 'hold';
        const isWin = gameState === 'win';
        const isDoubleUp = gameState === 'doubleup';
        const hasReservation = Boolean(ctx.reservationId) && Number(ctx.reservedStake || 0) > 0;
        const repeatStake = Number(ctx.repeatStake || 0);
        const betReady = hasReservation || repeatStake > 0;
        const canStartDoubleUp = Boolean(ctx.canStartDoubleUp);
        const duSwitchesRemaining = Number(ctx.duSwitchesRemaining || 0);
        const winAmount = Number(ctx.winAmount || 0);
        const takeHalfEnabledByRules = ctx.takeHalfEnabledByRules !== false;
        const takeHalfUsedThisStep = Boolean(ctx.takeHalfUsedThisStep);
        const canAdjustJackpotRank = Boolean(ctx.canAdjustJackpotRank);
        const betReason = explainManualBetRequirement(ctx);

        if (locked) {
            const reason = String(ctx.lockReason || 'COMMAND OR ANIMATION IN PROGRESS');
            return {
                locked: true,
                betReason,
                bet: { enabled: false, isSwitch: isDoubleUp, reason },
                deal: { enabled: false, reason },
                cancel: { enabled: false, reason },
                big: { enabled: false, reason },
                small: { enabled: false, reason },
                takeScore: { enabled: false, reason },
                takeHalf: { enabled: false, reason },
                holds: [0, 1, 2, 3, 4].map(() => ({ enabled: false, fhTarget: false, reason }))
            };
        }

        const betEnabled = isDoubleUp
            ? (duSwitchesRemaining > 0 && !machineClosed)
            : (isIdle && !machineClosed);
        const betDisabledReason = betEnabled ? '' : (
            machineClosed ? 'MACHINE CLOSED — CASH OUT FIRST'
                : isDoubleUp ? 'NO SWITCHES REMAINING'
                    : 'BET ONLY AVAILABLE WHEN IDLE'
        );

        const dealEnabled = !machineClosed && ((isIdle && betReady) || isHold);
        const dealDisabledReason = dealEnabled ? '' : (
            machineClosed ? 'MACHINE CLOSED — CASH OUT FIRST'
                : isIdle ? betReason.message
                    : 'FINISH CURRENT ROUND ACTION FIRST'
        );

        const cancelEnabled = isHold || (isIdle && hasReservation);
        const cancelDisabledReason = cancelEnabled ? '' : 'NO HOLDS OR RESERVED BET TO CANCEL';

        const guessEnabled = isDoubleUp || canStartDoubleUp;
        const guessDisabledReason = guessEnabled ? '' : 'AVAILABLE DURING DOUBLE-UP';

        const takeScoreEnabled = isWin || isDoubleUp;
        const takeScoreDisabledReason = takeScoreEnabled ? '' : 'NO PENDING WIN TO COLLECT';

        const takeHalfEnabled = takeHalfEnabledByRules && (isWin || isDoubleUp) && winAmount > 1 && !takeHalfUsedThisStep;
        const takeHalfDisabledReason = takeHalfEnabled ? '' : (
            !takeHalfEnabledByRules ? 'TAKE HALF DISABLED BY RULES'
                : !(isWin || isDoubleUp) ? 'NO PENDING WIN TO SPLIT'
                    : winAmount <= 1 ? 'WIN TOO SMALL TO SPLIT'
                        : 'TAKE HALF ALREADY USED THIS STEP'
        );

        const holds = [0, 1, 2, 3, 4].map((index) => {
            if (index === 0 && canAdjustJackpotRank) {
                return { enabled: true, fhTarget: true, reason: '' };
            }
            return {
                enabled: isHold,
                fhTarget: false,
                reason: isHold ? '' : 'HOLD ONLY AVAILABLE AFTER DEAL'
            };
        });

        return {
            locked: false,
            betReason,
            bet: { enabled: betEnabled, isSwitch: isDoubleUp, reason: betDisabledReason },
            deal: { enabled: dealEnabled, reason: dealDisabledReason },
            cancel: { enabled: cancelEnabled, reason: cancelDisabledReason },
            big: { enabled: guessEnabled, reason: guessDisabledReason },
            small: { enabled: guessEnabled, reason: guessDisabledReason },
            takeScore: { enabled: takeScoreEnabled, reason: takeScoreDisabledReason },
            takeHalf: { enabled: takeHalfEnabled, reason: takeHalfDisabledReason },
            holds
        };
    }

    function createCommandController(options = {}) {
        const storage = options.storage !== undefined
            ? options.storage
            : (typeof global.sessionStorage !== 'undefined' ? global.sessionStorage : null);
        let busy = false;
        let busyType = null;
        let pending = null;
        let pendingKey = '';

        function buildKey(username, machineId) {
            return `lucky5_command:${username || ''}:${machineId || 0}`;
        }

        function readPending(username, machineId) {
            const key = buildKey(username, machineId);
            if (pending && pendingKey === key) return pending;
            if (!storage) return null;
            try {
                const raw = storage.getItem(key);
                if (!raw) return null;
                const parsed = JSON.parse(raw);
                if (!parsed || typeof parsed !== 'object' || !parsed.command_id || !parsed.command_type) {
                    storage.removeItem(key);
                    return null;
                }
                pending = parsed;
                pendingKey = key;
                return parsed;
            } catch (_) {
                try { storage.removeItem(key); } catch (_) { /* ignore */ }
                return null;
            }
        }

        function savePending(username, machineId, command) {
            const key = buildKey(username, machineId);
            pending = command || null;
            pendingKey = command ? key : '';
            if (!storage) return;
            try {
                if (command) storage.setItem(key, JSON.stringify(command));
                else storage.removeItem(key);
            } catch (_) { /* ignore storage quota/private mode */ }
        }

        function clearInMemory() {
            pending = null;
            pendingKey = '';
        }

        function beginBusy(commandType) {
            if (busy) return false;
            busy = true;
            busyType = commandType || 'unknown';
            return true;
        }

        function endBusy() {
            busy = false;
            busyType = null;
        }

        return {
            isBusy: () => busy,
            getBusyType: () => busyType,
            beginBusy,
            endBusy,
            buildKey,
            readPending,
            savePending,
            clearInMemory
        };
    }

    const defaultHoldModel = createHoldModel();
    const defaultCommandController = createCommandController();

    global.CabinetCommandState = Object.freeze({
        normalizeIndexList,
        createHoldModel,
        createCommandController,
        explainManualBetRequirement,
        deriveButtonStates,
        holds: defaultHoldModel,
        commands: defaultCommandController
    });
})(typeof window !== 'undefined' ? window : globalThis);
