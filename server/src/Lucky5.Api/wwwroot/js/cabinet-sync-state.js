/* global window, document */
(function attachCabinetSyncState(global) {
    'use strict';

    const VALID_STATES = Object.freeze([
        'connecting',
        'syncing',
        'ready',
        'retrying',
        'offline',
        'conflict'
    ]);

    const LABELS = Object.freeze({
        connecting: 'CONNECTING',
        syncing: 'SYNCING',
        ready: 'READY',
        retrying: 'RETRYING',
        offline: 'OFFLINE',
        conflict: 'CONFLICT — REFRESHING'
    });

    const DEFAULT_MAX_RETRIES = 4;
    const DEFAULT_BASE_DELAY_MS = 1000;
    const DEFAULT_MAX_DELAY_MS = 15000;

    function computeRetryDelayMs(attempt, options = {}) {
        const baseMs = Number(options.baseDelayMs) > 0 ? Number(options.baseDelayMs) : DEFAULT_BASE_DELAY_MS;
        const maxMs = Number(options.maxDelayMs) > 0 ? Number(options.maxDelayMs) : DEFAULT_MAX_DELAY_MS;
        const rng = typeof options.random === 'function' ? options.random : Math.random;
        const exp = Math.min(baseMs * Math.pow(2, Math.max(0, attempt - 1)), maxMs);
        const jitterFraction = 0.7 + (0.6 * Math.max(0, Math.min(1, Number(rng()))));
        return Math.max(100, Math.round(exp * jitterFraction));
    }

    function createSyncController(options = {}) {
        const maxRetries = Number.isInteger(options.maxRetries) && options.maxRetries > 0
            ? options.maxRetries
            : DEFAULT_MAX_RETRIES;
        const setTimer = options.setTimeoutImpl || ((fn, ms) => global.setTimeout(fn, ms));
        const clearTimer = options.clearTimeoutImpl || ((id) => global.clearTimeout(id));
        const random = options.random || Math.random;

        let state = 'ready';
        let detail = '';
        let attempt = 0;
        let nextDelayMs = 0;
        let retryFn = null;
        let defaultRetryFn = typeof options.defaultRetryFn === 'function' ? options.defaultRetryFn : null;
        let retryTimer = null;
        let conflictClearTimer = null;
        let manualRetryVisible = false;
        const listeners = new Set();

        function snapshot() {
            return {
                state,
                label: LABELS[state] || state.toUpperCase(),
                detail,
                attempt,
                maxRetries,
                nextDelayMs,
                manualRetryVisible,
                exhausted: attempt >= maxRetries && state !== 'ready'
            };
        }

        function emit() {
            const snap = snapshot();
            for (const listener of listeners) {
                try { listener(snap); } catch (_) { /* ignore observer errors */ }
            }
            return snap;
        }

        function cancelScheduledRetry() {
            if (retryTimer !== null) {
                clearTimer(retryTimer);
                retryTimer = null;
            }
            nextDelayMs = 0;
        }

        function cancelConflictTimer() {
            if (conflictClearTimer !== null) {
                clearTimer(conflictClearTimer);
                conflictClearTimer = null;
            }
        }

        function setState(nextState, nextDetail = '', opts = {}) {
            if (!VALID_STATES.includes(nextState)) {
                throw new Error(`Invalid sync state: ${nextState}`);
            }
            cancelConflictTimer();
            if (nextState === 'ready') {
                cancelScheduledRetry();
                attempt = 0;
                retryFn = null;
                manualRetryVisible = false;
            } else if (opts.manualRetry !== undefined) {
                manualRetryVisible = Boolean(opts.manualRetry);
            }
            if (typeof opts.retryFn === 'function') {
                retryFn = opts.retryFn;
            }
            state = nextState;
            detail = String(nextDetail || '').trim();
            if (nextState === 'conflict' && Number(opts.autoClearMs) > 0) {
                conflictClearTimer = setTimer(() => {
                    conflictClearTimer = null;
                    if (state === 'conflict') {
                        setState('ready');
                    }
                }, Number(opts.autoClearMs));
            }
            return emit();
        }

        function scheduleRetry(fn, reason = '', opts = {}) {
            cancelScheduledRetry();
            cancelConflictTimer();
            if (typeof fn === 'function') {
                retryFn = fn;
            }
            if (opts.manualOnly || attempt >= maxRetries) {
                manualRetryVisible = true;
                attempt = maxRetries;
                state = opts.conflict ? 'conflict' : 'offline';
                detail = String(reason || 'Sync paused after retries — tap RETRY').trim();
                return emit();
            }

            attempt += 1;
            manualRetryVisible = true;
            state = opts.conflict ? 'conflict' : 'retrying';
            nextDelayMs = computeRetryDelayMs(attempt, {
                baseDelayMs: opts.baseDelayMs ?? options.baseDelayMs,
                maxDelayMs: opts.maxDelayMs ?? options.maxDelayMs,
                random
            });
            detail = String(reason || `Retrying (${attempt}/${maxRetries})...`).trim();
            const snap = emit();

            retryTimer = setTimer(async () => {
                retryTimer = null;
                if (typeof retryFn !== 'function') return;
                setState('syncing', `Reconciling (${attempt}/${maxRetries})...`, { manualRetry: true });
                try {
                    const ok = await retryFn();
                    if (ok !== false) {
                        setState('ready');
                        return;
                    }
                } catch (err) {
                    reason = err?.message || reason;
                }
                scheduleRetry(retryFn, reason, opts);
            }, nextDelayMs);

            return snap;
        }

        async function triggerManualRetry() {
            cancelScheduledRetry();
            attempt = 0;
            const fn = typeof retryFn === 'function' ? retryFn : defaultRetryFn;
            if (typeof fn !== 'function') {
                return setState('offline', 'Reconnect handler unavailable — reload cabinet', { manualRetry: true });
            }
            setState('syncing', 'Reconnecting...', { manualRetry: true });
            try {
                const ok = await fn();
                if (ok !== false) {
                    return setState('ready');
                }
                return scheduleRetry(fn, 'Could not reconcile state — try again');
            } catch (err) {
                return scheduleRetry(fn, err?.message || 'Retry failed');
            }
        }

        function setDefaultRetryHandler(fn) {
            defaultRetryFn = typeof fn === 'function' ? fn : null;
        }

        function subscribe(listener) {
            if (typeof listener !== 'function') return () => {};
            listeners.add(listener);
            return () => listeners.delete(listener);
        }

        return {
            VALID_STATES,
            LABELS,
            getState: snapshot,
            setState,
            scheduleRetry,
            cancelScheduledRetry,
            triggerManualRetry,
            setDefaultRetryHandler,
            subscribe
        };
    }

    const defaultController = createSyncController();

    function renderSyncBanner(snap) {
        if (typeof document === 'undefined') return;
        const viewport = document.getElementById('cabinet-viewport') || document.body;
        if (!viewport) return;

        let banner = document.getElementById('network-error-banner');
        if (!banner) {
            banner = document.createElement('div');
            banner.id = 'network-error-banner';
            banner.className = 'network-error-banner';
            banner.setAttribute('role', 'status');
            banner.setAttribute('aria-live', 'polite');
            banner.innerHTML =
                '<div class="sync-spinner" aria-hidden="true"></div>' +
                '<span class="network-error-text"></span>' +
                '<button type="button" class="sync-retry-btn" id="sync-retry-btn">RETRY</button>';
            viewport.appendChild(banner);
        }

        const retryBtn = banner.querySelector('#sync-retry-btn');
        if (retryBtn && !retryBtn.dataset.wired) {
            retryBtn.dataset.wired = '1';
            retryBtn.addEventListener('click', () => {
                defaultController.triggerManualRetry();
            });
        }

        banner.dataset.syncState = snap.state;
        const textEl = banner.querySelector('.network-error-text');
        const spinnerEl = banner.querySelector('.sync-spinner');

        if (snap.state === 'ready') {
            banner.style.display = 'none';
            if (spinnerEl) spinnerEl.style.display = 'none';
            if (retryBtn) retryBtn.style.display = 'none';
            return;
        }

        const suffix = snap.detail ? ` — ${snap.detail}` : '';
        if (textEl) textEl.textContent = `${snap.label}${suffix}`;
        const showSpinner = snap.state === 'connecting' || snap.state === 'syncing' || (snap.state === 'retrying' && !snap.exhausted);
        if (spinnerEl) spinnerEl.style.display = showSpinner ? 'inline-block' : 'none';
        if (retryBtn) retryBtn.style.display = (snap.manualRetryVisible || snap.state === 'offline' || snap.state === 'retrying') ? 'inline-block' : 'none';
        banner.style.display = 'flex';
    }

    defaultController.subscribe(renderSyncBanner);

    global.CabinetSyncState = Object.freeze({
        VALID_STATES,
        LABELS,
        computeRetryDelayMs,
        createSyncController,
        getState: () => defaultController.getState(),
        setState: (s, d, o) => defaultController.setState(s, d, o),
        scheduleRetry: (fn, r, o) => defaultController.scheduleRetry(fn, r, o),
        cancelScheduledRetry: () => defaultController.cancelScheduledRetry(),
        triggerManualRetry: () => defaultController.triggerManualRetry(),
        setDefaultRetryHandler: (fn) => defaultController.setDefaultRetryHandler(fn),
        subscribe: (fn) => defaultController.subscribe(fn),
        renderSyncBanner
    });
})(typeof window !== 'undefined' ? window : globalThis);
