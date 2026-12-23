/**
 * cabinet-a11y-hud.js — Milestone 5 UI, Accessibility, Activity History & Keyboard Play.
 *
 * - Maps live game + sync states to explicit human-readable cabinet states:
 *   Ready, Dealing, Choose Holds, Drawing, Double-Up, Syncing, Offline, Conflict
 * - Distinguishes Server Confirmed vs Pending/Optimistic UI state
 * - Shows machine ID, short round ID, stake, accepted bet, balance, pending result, and last action
 * - Provides a focus-safe compact activity/history drawer (with Escape + focus restoration)
 * - Supports keyboard-only play, Escape handling for menu/drawers, and High Contrast mode
 */
(function attachCabinetA11yHud(global) {
    'use strict';

    const STATE_LABELS = Object.freeze({
        ready: 'Ready',
        dealing: 'Dealing',
        choose_holds: 'Choose Holds',
        drawing: 'Drawing',
        double_up: 'Double-Up',
        syncing: 'Syncing',
        offline: 'Offline',
        conflict: 'Conflict'
    });

    const HIGH_CONTRAST_STORAGE_KEY = 'lucky5-high-contrast';
    const MAX_ACTIVITY_ITEMS = 25;

    function resolveExplicitState(ctx = {}) {
        const syncState = String(ctx.syncState || 'ready').toLowerCase();
        if (syncState === 'offline') return { key: 'offline', label: STATE_LABELS.offline, tone: 'warn' };
        if (syncState === 'conflict') return { key: 'conflict', label: STATE_LABELS.conflict, tone: 'danger' };
        if (syncState === 'connecting' || syncState === 'syncing' || syncState === 'retrying' || ctx.syncBusy) {
            return { key: 'syncing', label: STATE_LABELS.syncing, tone: 'info' };
        }

        const gameState = String(ctx.gameState || 'idle').toLowerCase();
        if (gameState === 'dealing') return { key: 'dealing', label: STATE_LABELS.dealing, tone: 'busy' };
        if (gameState === 'hold') return { key: 'choose_holds', label: STATE_LABELS.choose_holds, tone: 'active' };
        if (gameState === 'drawing') return { key: 'drawing', label: STATE_LABELS.drawing, tone: 'busy' };
        if (gameState === 'doubleup' || gameState === 'du-waiting') {
            return { key: 'double_up', label: STATE_LABELS.double_up, tone: 'active' };
        }
        if (gameState === 'sync-pending') return { key: 'syncing', label: STATE_LABELS.syncing, tone: 'info' };
        return { key: 'ready', label: STATE_LABELS.ready, tone: 'ready' };
    }

    function shortRoundId(roundId) {
        if (!roundId || typeof roundId !== 'string') return '—';
        return roundId.replace(/-/g, '').slice(0, 8).toUpperCase();
    }

    function formatCredits(value) {
        const n = Number(value || 0);
        return Number.isFinite(n) ? Math.floor(n).toLocaleString() : '0';
    }

    function createActivityLog(maxItems = MAX_ACTIVITY_ITEMS) {
        const entries = [];
        function push(entry) {
            const record = {
                at: new Date().toISOString().slice(11, 19),
                action: String(entry?.action || 'ACTION').trim(),
                confirmed: Boolean(entry?.confirmed),
                detail: String(entry?.detail || '').trim(),
                stateVersion: Number.isFinite(Number(entry?.stateVersion)) ? Number(entry.stateVersion) : null,
                balance: entry?.balance !== undefined ? Number(entry.balance) : null
            };
            entries.unshift(record);
            if (entries.length > maxItems) entries.length = maxItems;
            return record;
        }
        function list() {
            return entries.map((e) => ({ ...e }));
        }
        function clear() {
            entries.length = 0;
        }
        return { push, list, clear };
    }

    const activityLog = createActivityLog();
    let lastHudState = null;
    let highContrastOn = false;
    let drawerOpener = null;

    function resolveInitialHighContrast() {
        try {
            const saved = global.localStorage?.getItem(HIGH_CONTRAST_STORAGE_KEY);
            if (saved === '1') return true;
            if (saved === '0') return false;
        } catch { /* ignore */ }
        try {
            return Boolean(global.matchMedia && global.matchMedia('(prefers-contrast: more)').matches);
        } catch {
            return false;
        }
    }

    function setHighContrast(enabled, persist = true) {
        highContrastOn = Boolean(enabled);
        if (typeof document !== 'undefined' && document.body) {
            document.body.classList.toggle('high-contrast', highContrastOn);
        }
        const toggleBtn = typeof document !== 'undefined' ? document.getElementById('btn-high-contrast') : null;
        if (toggleBtn) {
            toggleBtn.setAttribute('aria-pressed', String(highContrastOn));
            toggleBtn.textContent = highContrastOn ? 'HIGH CONTRAST: ON' : 'HIGH CONTRAST: OFF';
        }
        if (persist) {
            try { global.localStorage?.setItem(HIGH_CONTRAST_STORAGE_KEY, highContrastOn ? '1' : '0'); } catch { /* ignore */ }
        }
        return highContrastOn;
    }

    function renderActivityDrawer() {
        if (typeof document === 'undefined') return;
        const listEl = document.getElementById('cabinet-activity-list');
        if (!listEl) return;
        const rows = activityLog.list();
        if (rows.length === 0) {
            listEl.innerHTML = '<li class="activity-empty">NO ACTIVITY YET</li>';
            return;
        }
        listEl.innerHTML = '';
        for (const item of rows) {
            const li = document.createElement('li');
            li.className = `activity-item ${item.confirmed ? 'is-confirmed' : 'is-pending'}`;
            const badge = item.confirmed ? 'CONFIRMED' : 'PENDING';
            const ver = item.stateVersion !== null ? ` v${item.stateVersion}` : '';
            const bal = item.balance !== null ? ` • BAL ${formatCredits(item.balance)}` : '';
            const detail = item.detail ? ` — ${item.detail}` : '';
            li.textContent = `[${item.at}] ${item.action} (${badge}${ver})${detail}${bal}`;
            listEl.appendChild(li);
        }
    }

    function setActivityDrawerOpen(isOpen) {
        if (typeof document === 'undefined') return;
        const drawer = document.getElementById('cabinet-activity-drawer');
        if (!drawer) return;
        const container = document.getElementById('game-container');
        const open = Boolean(isOpen);
        const currentlyOpen = drawer.classList.contains('is-open');
        if (open && !currentlyOpen) {
            drawerOpener = document.activeElement;
            renderActivityDrawer();
            if (typeof global.syncOverlayInertState === 'function') global.syncOverlayInertState();
            else if (container) container.inert = true;
            drawer.classList.add('is-open');
            drawer.hidden = false;
            const closeBtn = document.getElementById('btn-close-activity');
            closeBtn?.focus({ preventScroll: true });
        } else if (!open && currentlyOpen) {
            drawer.classList.remove('is-open');
            drawer.hidden = true;
            if (typeof global.syncOverlayInertState === 'function') global.syncOverlayInertState();
            else if (container) container.inert = false;
            const target = (drawerOpener && drawerOpener.isConnected && !drawerOpener.disabled)
                ? drawerOpener
                : document.getElementById('btn-menu');
            drawerOpener = null;
            target?.focus({ preventScroll: true });
        }
    }

    function recordActivity(entry) {
        const rec = activityLog.push(entry);
        renderActivityDrawer();
        return rec;
    }

    function updateHud(ctx = {}) {
        const resolved = resolveExplicitState(ctx);
        const confirmed = ctx.confirmed !== false && !ctx.commandBusy && resolved.key !== 'syncing' && resolved.key !== 'offline';
        const machineLabel = Number(ctx.machineId) > 0
            ? `CAB #${Number(ctx.machineId)}${ctx.machineName ? ` ${String(ctx.machineName).toUpperCase()}` : ''}`
            : 'NO CABINET';
        const roundLabel = shortRoundId(ctx.roundId);
        const acceptedBet = Number(ctx.reservedStake || 0) > 0
            ? Number(ctx.reservedStake)
            : (ctx.roundId ? Number(ctx.currentBet || 0) : Number(ctx.repeatStake || 0));
        const pendingWin = Number(ctx.winAmount || 0);
        const lastAction = String(ctx.lastAction || activityLog.list()[0]?.action || 'READY').trim();
        const stateVersion = Number(ctx.stateVersion || 0);

        lastHudState = {
            stateKey: resolved.key,
            stateLabel: resolved.label,
            stateTone: resolved.tone,
            confirmed,
            confirmationLabel: confirmed ? 'CONFIRMED' : 'OPTIMISTIC',
            machineLabel,
            roundLabel,
            balance: Number(ctx.balance || 0),
            stake: Number(ctx.currentBet || 0),
            acceptedBet,
            pendingWin,
            lastAction,
            stateVersion
        };

        if (typeof document === 'undefined') return lastHudState;
        const bar = document.getElementById('cabinet-status-hud');
        if (!bar) return lastHudState;

        bar.dataset.cabinetState = resolved.key;
        bar.dataset.confirmed = confirmed ? '1' : '0';

        const stateEl = document.getElementById('hud-state-badge');
        if (stateEl) {
            stateEl.textContent = resolved.label.toUpperCase();
            stateEl.dataset.tone = resolved.tone;
        }
        const confirmEl = document.getElementById('hud-confirm-badge');
        if (confirmEl) {
            confirmEl.textContent = confirmed ? `CONFIRMED v${stateVersion}` : 'PENDING...';
            confirmEl.classList.toggle('is-optimistic', !confirmed);
        }
        const idEl = document.getElementById('hud-identity');
        if (idEl) {
            idEl.textContent = `${machineLabel} • RND ${roundLabel}`;
        }
        const summaryEl = document.getElementById('hud-ledger-summary');
        if (summaryEl) {
            const pendingPart = pendingWin > 0 ? ` • PEND ${formatCredits(pendingWin)}` : '';
            summaryEl.textContent = `BET ${formatCredits(acceptedBet)} • BAL ${formatCredits(ctx.balance || 0)}${pendingPart} • ${lastAction}`;
        }
        return lastHudState;
    }

    function isEditableTarget(target) {
        if (!target) return false;
        const tag = String(target.tagName || '').toUpperCase();
        return tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || Boolean(target.isContentEditable);
    }

    function mapKeyboardShortcut(event) {
        if (!event || event.ctrlKey || event.metaKey || event.altKey || event.repeat) return null;
        if (isEditableTarget(event.target)) return null;
        const key = String(event.key || '');
        if (key === 'Escape') return { action: 'escape' };
        if (/^[1-5]$/.test(key)) return { action: 'hold', index: Number(key) - 1 };
        switch (key.toLowerCase()) {
            case 'b': return { action: 'bet' };
            case 'd': return { action: 'deal' };
            case 'c': return { action: 'cancel' };
            case 'arrowup': return { action: 'big' };
            case 'arrowdown': return { action: 'small' };
            case 'h': return { action: 'take_half' };
            case 't': return { action: 'take_score' };
            case 'm': return { action: 'menu' };
            case 'l': return { action: 'activity' };
            default: return null;
        }
    }

    function wireKeyboardAndDrawers() {
        if (typeof document === 'undefined') return;
        setHighContrast(resolveInitialHighContrast(), false);

        const openActivityBtn = document.getElementById('btn-activity-log');
        const closeActivityBtn = document.getElementById('btn-close-activity');
        const highContrastBtn = document.getElementById('btn-high-contrast');

        openActivityBtn?.addEventListener('click', () => {
            if (typeof global.setMenuPanelOpen === 'function') global.setMenuPanelOpen(false);
            setActivityDrawerOpen(true);
        });
        closeActivityBtn?.addEventListener('click', () => setActivityDrawerOpen(false));
        highContrastBtn?.addEventListener('click', () => setHighContrast(!highContrastOn, true));

        document.addEventListener('keydown', (event) => {
            const modal = document.getElementById('admin-modal-container');
            if (modal && modal.style.display && modal.style.display !== 'none') return;

            const drawer = document.getElementById('cabinet-activity-drawer');
            const drawerOpen = Boolean(drawer && drawer.classList.contains('is-open'));
            const menuPanel = document.getElementById('menu-panel');
            const menuOpen = Boolean(menuPanel && menuPanel.classList.contains('is-open'));

            if (event.key === 'Tab' && (drawerOpen || menuOpen)) {
                const activeDialog = drawerOpen ? drawer : menuPanel;
                const focusables = Array.from(activeDialog.querySelectorAll('button:not([disabled]):not([hidden]), [href], input:not([disabled])'))
                    .filter(el => el.offsetParent !== null || el === document.activeElement);
                if (focusables.length > 0) {
                    const first = focusables[0];
                    const last = focusables[focusables.length - 1];
                    if (!activeDialog.contains(document.activeElement) || document.activeElement === (event.shiftKey ? first : last)) {
                        event.preventDefault();
                        (event.shiftKey ? last : first).focus();
                    }
                }
                return;
            }

            if (event.key === 'Escape') {
                if (drawerOpen) {
                    event.preventDefault();
                    setActivityDrawerOpen(false);
                    return;
                }
                if (menuOpen && typeof global.setMenuPanelOpen === 'function') {
                    event.preventDefault();
                    global.setMenuPanelOpen(false);
                    return;
                }
                return;
            }

            if (drawerOpen || menuOpen) return;

            const gameScreen = document.getElementById('game-screen');
            if (!gameScreen || !gameScreen.classList.contains('active') || gameScreen.inert) return;

            const shortcut = mapKeyboardShortcut(event);
            if (!shortcut) return;

            let targetBtn = null;
            if (shortcut.action === 'hold') {
                targetBtn = document.querySelector(`#hold-row .cab-hold[data-index="${shortcut.index}"]`);
            } else if (shortcut.action === 'bet') {
                targetBtn = document.getElementById('btn-bet');
            } else if (shortcut.action === 'deal') {
                targetBtn = document.getElementById('btn-deal');
            } else if (shortcut.action === 'cancel') {
                targetBtn = document.getElementById('btn-cancel');
            } else if (shortcut.action === 'big') {
                targetBtn = document.getElementById('btn-big');
            } else if (shortcut.action === 'small') {
                targetBtn = document.getElementById('btn-small');
            } else if (shortcut.action === 'take_half') {
                targetBtn = document.getElementById('btn-take-half');
            } else if (shortcut.action === 'take_score') {
                targetBtn = document.getElementById('btn-take-score');
            } else if (shortcut.action === 'menu') {
                targetBtn = document.getElementById('btn-menu');
            } else if (shortcut.action === 'activity') {
                event.preventDefault();
                setActivityDrawerOpen(true);
                return;
            }

            if (targetBtn && !targetBtn.disabled) {
                event.preventDefault();
                targetBtn.click();
            }
        });
    }

    if (typeof document !== 'undefined') {
        if (document.readyState === 'loading') {
            document.addEventListener('DOMContentLoaded', wireKeyboardAndDrawers);
        } else {
            wireKeyboardAndDrawers();
        }
    }

    global.CabinetA11yHud = Object.freeze({
        STATE_LABELS,
        resolveExplicitState,
        shortRoundId,
        createActivityLog,
        mapKeyboardShortcut,
        recordActivity,
        getActivity: () => activityLog.list(),
        clearActivity: () => { activityLog.clear(); renderActivityDrawer(); },
        updateHud,
        getHudState: () => (lastHudState ? { ...lastHudState } : null),
        setActivityDrawerOpen,
        setHighContrast,
        isHighContrast: () => highContrastOn
    });
})(typeof window !== 'undefined' ? window : globalThis);
