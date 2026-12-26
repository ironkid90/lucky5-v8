// ╔════════════════════════════════════════════════════════════════════════╗
// ║  LUCKY5 ENGINE  —  game.js                                           ║
// ║  Variant config lives in game-config.js (loaded before this file)    ║
// ╚════════════════════════════════════════════════════════════════════════╝
//
// Section map:
//   1. ENGINE BOOTSTRAP     — GAME_CONFIG aliases, card-code builder
//   2. RUNTIME STATE        — mutable session variables
//   3. API LAYER            — apiCall wrapper + endpoint helpers
//   4. SESSION MANAGEMENT   — machine session, token, credits
//   5. STATE MACHINE        — refreshIdleMachineState, restoreRoundFromSnapshot
//   6. RENDERING            — renderCards, renderDoubleUpCards
//   7. ANIMATION HELPERS    — startShuffle / stopShuffle, flash effects
//   8. JACKPOT & PAYTABLE   — updateJackpotDisplay, updatePaytable
//   9. ACTIONS              — doDeal, doDraw, doDoubleUp, doSwitch, TAKE/HOLD
//  10. SHELL / LOBBY        — showLobby, showWallet, showAdmin, initGame
//  11. DOM BOOTSTRAP        — DOMContentLoaded initialization

const API = resolveApiBase();

function resolveApiBase() {
    const meta = document.querySelector('meta[name="lucky5-api-base"]')?.content?.trim();
    const globalBase = typeof window !== 'undefined' ? window.LUCKY5_API_BASE_URL : '';
    const stored = (() => {
        try { return localStorage.getItem('lucky5_api_base') || ''; } catch (_) { return ''; }
    })();
    return (globalBase || meta || stored || '').replace(/\/$/, '');
}

const DEBUG_ENABLED = (() => {
    try {
        return window.location.search.includes('debug=1') || localStorage.getItem('lucky5_debug') === '1';
    } catch (_) {
        return false;
    }
})();

function debugLog(event, payload) {
    if (!DEBUG_ENABLED) return;
    console.debug(`[Lucky5] ${event}`, payload ?? '');
}

function normalizeRole(role) {
    return String(role || 'player').trim().toLowerCase();
}

let token = sessionStorage.getItem('lucky5_token') || null;
let currentUsername = sessionStorage.getItem('lucky5_username') || '';
let currentRole = normalizeRole(sessionStorage.getItem('lucky5_role'));
let balance = 0;
let walletBalance = 0;
let currentBet = 0;
let lastPlayedStake = 0;
let repeatStake = 0;
let reservedStake = 0;
let reservationId = null;
let reservationExpiresUtc = null;
let _cabinetCommandBusy = false;
let cabinetSessionId = null;
let _pendingCabinetCommand = null;
let holdInputRecovery = null;
let holdNeedsSnapshot = false;
// One harmless click is allowed after a recovery settles a hand so callers
// that initiated DEAL while the old HOLD view was visible can finish their
// input cycle without issuing a stale DRAW envelope.
let _recoveryClickAvailable = false;
let _deferredCabinetSnapshot = null;

let GAME_RULES = {
    betStep: 100,
    doubleUpMaxRounds: 5,
    doubleUpTakeHalfEnabled: true
};

async function loadGameRules() {
    try {
        const cacheKey = 'lucky5_game_rules';
        const cached = localStorage.getItem(cacheKey);
        if (cached) {
            GAME_RULES = { ...GAME_RULES, ...JSON.parse(cached) };
        }
        
        const res = await fetch(`${API}/api/config/rules?t=${Date.now()}`);
        if (res.ok) {
            const data = await res.json();
            if (data.configured && data.rules) {
                GAME_RULES = { ...GAME_RULES, ...data.rules };
                if (!GAME_RULES.betStep) GAME_RULES.betStep = 100;
                localStorage.setItem(cacheKey, JSON.stringify(GAME_RULES));
            }
        }
    } catch (e) {
        console.warn('Failed to load dynamic rules', e);
    }
}

let machineId = Number.parseInt(sessionStorage.getItem('lucky5_machineId') || '0', 10) || 0;
let roundId = null;
let cards = [];
let holdIndexes = new Set();
let advisedHolds = [];
let userSelectedHolds = null;
let gameState = 'idle';
let winAmount = 0;
let machines = [];
let paytable = {};
let pressSound = null;
let lastStateVersion = 0;
let lastSequenceNumber = 0;
let duSwitchesRemaining = 0;
let duIsNoLoseActive = false;
let duLuckyMultiplier = 1;
let duSessionStarted = false;
let duDealerCard = null;
let duCardTrail = [];
let duLastRenderedTrailLength = 0;
let duHighlightHandRank = null;
let duBoardBonusAmount = 0;
let duCurrentBonusAmount = 0;
let duSlotIndex = 0;
let duRoundIndex = 0;
let roundDoubleUpAvailable = false;
let takeHalfUsedThisStep = false;
let jackpots = null;
let takeScoreAnimating = false;
window.awardCollectionAction = null;
window.doubleUpRecovery = null;
let handsPlayed = 0;
let currentHandRank = null;
let jackpotRank = 14;
let active4kSlot = 0;
let machineSerial = 0;
let machineSerie = 0;
let machineKent = 0;
let hubConnection = null;
let machineJoined = false;
let jackpotRankArmed = false;
let machineCanCashOut = false;
let machineSessionClosed = false;
let machineCashOutThreshold = 0;
let adminUsers = [];
let adminAgents = [];
let adminMachines = [];
let lucky5FlashResetTimer = null;
let duCallToken = null;
let clientStateVersion = 0;
let clientSequenceNumber = 0;
let isSpectatorMode = false;
let cabinetModalOpen = false;
let cabinetDeparturePending = false;
let _initializingCabinet = false;
let heartbeatInterval = null;
let lastNetworkError = null;
let isOnline = typeof navigator !== 'undefined' ? navigator.onLine : true;

// ── SEAMLESS STATE SYNC ───────────────────────────────────────────────────
// Deferred server snapshot: when the active player is mid-action (animation,
// DU round, drain), server pushes are queued and applied on the next safe
// frame instead of interrupting the flow. This is the same pattern modern
// multiplayer games use — never interrupt the player's current interaction.
let _deferredServerSnapshot = null;
// Version of the currently deferred snapshot. Tracked separately from
// clientStateVersion so the flush guard compares against the version the
// deferred snapshot was actually built from — not whatever arrived last.
let _deferredServerSnapshotVersion = 0;
let _lastAppliedStateVersion = 0;

// Flush any deferred server snapshot when the action lock releases.
// Called at the end of every action that clears _actionLock.
// Top-level: invoked from doDeal/doDoubleUp/exitDoubleUp, so it must NOT live
// inside setupSignalR (a nested declaration is invisible to those callers).
function _flushDeferredServerSnapshot() {
    if (_deferredCabinetSnapshot && !_isPresentationBusy() && !_cabinetCommandBusy && !betRampRunning) {
        const latest = _deferredCabinetSnapshot;
        _deferredCabinetSnapshot = null;
        receiveCabinetSnapshot(latest);
    }
    if (!_deferredServerSnapshot) return;
    if (_isPresentationBusy()) return;
    const snap = _deferredServerSnapshot;
    const snapVersion = _deferredServerSnapshotVersion;
    _deferredServerSnapshot = null;
    _deferredServerSnapshotVersion = 0;
    // Version guard: apply only snapshots newer than what is on screen.
    // Equal versions mean "same state already rendered" — skip the re-render.
    if (snapVersion <= _lastAppliedStateVersion) return;
    if (snap === _RESET_SENTINEL) {
        // resetGameRuntimeState zeroes the version trackers — re-stamp after.
        resetGameRuntimeState({ clearSelection: false });
        _lastAppliedStateVersion = snapVersion;
        return;
    }
    restoreRoundFromSnapshot(snap);
    _lastAppliedStateVersion = snapVersion;
}

// Discard a queued server snapshot without applying it. Used when the local
// client has just completed an authoritative action (e.g. exiting double-up
// after a server-confirmed cashout) — the deferred snapshot predates that
// action and applying it would resurrect stale state.
function _discardDeferredServerSnapshot() {
    _deferredServerSnapshot = null;
    _deferredServerSnapshotVersion = 0;
}

// Number of card-stage animations currently running (deal/draw choreography).
let _stageAnimations = 0;
let _dealPresentation = null;
let _intentionalHubStop = false;

const IN_ROUND_COMMAND_TYPES = new Set([
    'hold', 'clear_holds', 'draw',
    'double_up_start', 'double_up_guess', 'double_up_switch',
    'swap_double_up_card', 'swap_challenger_card', 'take_half', 'take_score'
]);

// Deferred-snapshot sentinel for "server says machine went idle/closed" pushes
// that arrive mid-animation (no round snapshot to build).
const _RESET_SENTINEL = Object.freeze({ __reset: true });

// True while any animation or in-flight action owns the screen. Server pushes
// received during these windows are deferred and flushed on the next stable
// frame so they never stomp mid-flight choreography.
function _isPresentationBusy() {
    return _actionLock
        || jackpotDrainActive
        || takeScoreAnimating
        || _stageAnimations > 0
        || duCallToken !== null
        || gameState === 'dealing'
        || gameState === 'drawing';
}

// ── INPUT LOCKS ────────────────────────────────────────────────────────────
// Prevents double-click / rapid-fire during animations and transitions.
// _actionLock blocks deal/draw/DU-entry; jackpotDrainActive blocks all input
// during the jackpot drain animation.
let _actionLock = false;
let jackpotDrainActive = false;

// ── 1. ENGINE BOOTSTRAP ───────────────────────────────────────────────────
// Local aliases so engine logic never hard-codes variant-specific values.
// All values come from GAME_CONFIG (game-config.js, loaded first).

function activeMachineCloseThreshold() {
    return machines.find(machine => machine.id === machineId)?.closeThreshold || GAME_CONFIG.rules.machineCreditLimit;
}
const RANK_NAMES           = GAME_CONFIG.rules.rankNames;
const JACKPOT_HANDS        = GAME_CONFIG.rules.jackpotHands;
const JACKPOT_RESET        = GAME_CONFIG.rules.jackpotReset;
const HAND_DISPLAY         = GAME_CONFIG.paytableMap;
const CARD_BACK_SRC        = GAME_CONFIG.assets.cardBack;
const VARIANT_NAME         = String(GAME_CONFIG.meta.variantName || 'Lucky 5');
const DU_COPY              = GAME_CONFIG.doubleUp.copy || {};
const DU_LABEL_TEXT        = String(DU_COPY.label || 'DOUBLE UP');
const DU_ACE_RULE_TEXT     = String(DU_COPY.aceRule || 'ACE ALWAYS WIN');
const DU_GUESS_RULE_TEXT   = String(DU_COPY.guessRule || '');
const DU_LUCKY_RULE_TEXT   = String(DU_COPY.luckyRule || '5 NEVER LOSE');
const DU_BUYING_RULE_TEXT  = String(DU_COPY.buyingRule || 'WHEN BUYING');
const DU_PROMPT_TEXT       = String(DU_COPY.prompt || 'BIG / SMALL ?');
const DU_ACTIVE_SUFFIX     = String(DU_COPY.activeSuffix || 'ACTIVE');

// T = short timing alias; use T.propMs throughout instead of magic numbers.
const T = GAME_CONFIG.timing;

// Build the full 52-card code list (e.g. '2H', 'AS', '10D' …)
const ALL_CARD_CODES = [];
(function buildCardCodes() {
    const suits = ['H','D','C','S'];
    const ranks = ['2','3','4','5','6','7','8','9','10','J','Q','K','A'];
    for (const r of ranks) {
        for (const s of suits) { ALL_CARD_CODES.push(r + s); }
    }
})();
window.ALL_CARD_CODES = ALL_CARD_CODES;

// ── 2. RUNTIME STATE ──────────────────────────────────────────────────────
// Mutable session variables — reset on logout / machine leave.

const preloadedImages = {};
let _deckPreloadPromise = null;

function ensureDeckPreloaded(onProgress) {
    if (!window.CabinetImageCache || typeof window.CabinetImageCache.preloadDeck !== 'function') {
        return Promise.resolve({ loaded: 0, total: 0, failed: 0, ready: true });
    }
    const activeRoot = window.Lucky5HQ?.isOn?.() ? 'hq' : 'std';
    const progress = window.CabinetImageCache.getProgress?.();
    if (progress && progress.ready && (!progress.rootKey || progress.rootKey === activeRoot)) {
        if (typeof onProgress === 'function') onProgress(progress);
        return Promise.resolve(progress);
    }
    _deckPreloadPromise = window.CabinetImageCache.preloadDeck(onProgress, { rootKey: activeRoot }).then((result) => {
        if (window.CabinetStage && typeof window.CabinetStage.invalidateCardTemplates === 'function') {
            window.CabinetStage.invalidateCardTemplates();
        }
        if (window.CabinetStage && typeof window.CabinetStage.precacheAllCards === 'function') {
            window.CabinetStage.precacheAllCards();
        }
        return result;
    });
    return _deckPreloadPromise;
}

function preloadAllAssets() {
    return new Promise((resolve) => {
        let isFinished = false;

        function finishPreload() {
            if (isFinished) return;
            isFinished = true;
            assetsReady = true;
            const loader = document.getElementById('asset-loader');
            if (loader) {
                loader.classList.add('done');
                loader.style.pointerEvents = 'none';
                // VSYNC-locked fade-out so the loader dismiss never drifts from the clock.
                if (typeof CabinetClock !== 'undefined' && CabinetClock?.delayMs) {
                    CabinetClock.delayMs(500, () => { loader.style.display = 'none'; });
                } else {
                    setTimeout(() => { loader.style.display = 'none'; }, 500);
                }
            }
            resolve();
        }

        if (typeof CabinetClock !== 'undefined' && CabinetClock?.delayMs) {
            CabinetClock.delayMs(2500, () => {
                if (isFinished) return;
                console.warn('[AssetLoader] Preload timeout unblocker triggered after 2.5s');
                finishPreload();
            });
        } else {
            setTimeout(() => {
                if (isFinished) return;
                console.warn('[AssetLoader] Preload timeout unblocker triggered after 2.5s');
                finishPreload();
            }, 2500);
        }

        const shellPaths = [
            '/assets/images/board.png',
            '/assets/images/lucky5.png',
            '/assets/images/coin.png',
            '/assets/images/splash.png',
            '/assets/images/menu.png'
        ];
        const cardCount = window.CabinetImageCache ? 53 : 0;
        const total = shellPaths.length + cardCount;
        if (total === 0) {
            finishPreload();
            return;
        }

        let shellLoaded = 0;
        let cardsLoaded = 0;
        const fillEl = document.getElementById('loader-fill');
        const textEl = document.getElementById('loader-text');

        function updateProgress() {
            const loaded = Math.min(total, shellLoaded + cardsLoaded);
            const pct = Math.round((loaded / total) * 100);
            if (fillEl) fillEl.style.width = pct + '%';
            if (textEl) textEl.textContent = `LOADING CARDS ${cardsLoaded}/${cardCount || 53} (${pct}%)`;
            if (loaded >= total) {
                finishPreload();
            }
        }

        shellPaths.forEach(src => {
            const img = new Image();
            img.onload = () => { shellLoaded++; updateProgress(); };
            img.onerror = () => { shellLoaded++; updateProgress(); };
            img.src = src;
            preloadedImages[src] = img;
        });

        if (cardCount > 0) {
            ensureDeckPreloaded((progress) => {
                cardsLoaded = progress.loaded;
                updateProgress();
            }).then((result) => {
                cardsLoaded = result?.loaded ?? cardCount;
                updateProgress();
            }).catch(() => {
                cardsLoaded = cardCount;
                updateProgress();
            });
        }
    });
}

function randomCardSrc() {
    const code = ALL_CARD_CODES[Math.floor(Math.random() * ALL_CARD_CODES.length)];
    if (window.CabinetImageCache && typeof window.CabinetImageCache.getCardSrc === 'function') {
        return window.CabinetImageCache.getCardSrc(code);
    }
    return `/assets/images/cards/${code}.png`;
}

function $(sel) { return document.querySelector(sel); }
function $$(sel) { return document.querySelectorAll(sel); }

/**
 * Sanitize a string for safe HTML insertion. Escapes <, >, &, ", '.
 * Use this whenever user-controlled data might end up in innerHTML or similar.
 */
function safeHtml(text) {
    if (typeof text !== 'string') return '';
    var div = document.createElement('div');
    div.appendChild(document.createTextNode(text));
    return div.innerHTML;
}

// ── 3. API LAYER ─────────────────────────────────────────────────────────
// All backend calls go through apiCall().  Endpoint strings come from
// GAME_CONFIG.api so swapping the backend only requires editing game-config.js.
function normalizeApiPayload(value) {
    if (Array.isArray(value)) {
        return value.map(normalizeApiPayload);
    }

    if (!value || typeof value !== 'object') {
        return value;
    }

    const normalized = {};
    for (const [key, val] of Object.entries(value)) {
        const normalizedKey = key.length > 0
            ? key.charAt(0).toLowerCase() + key.slice(1)
            : key;
        normalized[normalizedKey] = normalizeApiPayload(val);
    }
    return normalized;
}
const transportClient = typeof Lucky5ApiClient !== 'undefined'
    ? new Lucky5ApiClient.ApiClient({ baseUrl: API, tokenProvider: () => token })
    : null;

function reportApiErrorForAnalytics(method, error) {
    if (!window.Lucky5Analytics?.captureError) return;
    const status = Number(error?.status || 0);
    const traceId = error?.traceId || error?.data?.traceId || error?.data?.TraceId || 'unavailable';
    window.Lucky5Analytics.captureError(status, traceId, `api_${String(method || 'request').toLowerCase()}`);
}

async function apiCall(method, path, body, signal) {
    try {
        return await apiCallCore(method, path, body, signal);
    } catch (error) {
        reportApiErrorForAnalytics(method, error);
        throw error;
    }
}

async function apiCallCore(method, path, body, signal) {
    if (transportClient) return transportClient.request(method, path, body, { signal });
    const opts = {
        method,
        signal,
        headers: { 'Content-Type': 'application/json' }
    };
    if (token) opts.headers['Authorization'] = `Bearer ${token}`;
    if (body) opts.body = JSON.stringify(body);
    const url = `${API}${path}`;
    debugLog('api:request', { method, url, body });
    const res = await fetch(url, opts);
    const raw = await res.text();
    let json = null;
    try {
        json = raw ? JSON.parse(raw) : null;
    } catch (_) {
        throw new Error(`Non-JSON response from ${path}: ${raw.slice(0, 160)}`);
    }
    const statusText = json?.status ?? json?.Status;
    const errors = json?.errors ?? json?.Errors;
    const message = json?.message ?? json?.Message;
    const payload = normalizeApiPayload(json?.data ?? json?.Data ?? json ?? null);
    const isSuccess = json?.success ?? json?.Success ?? true;
    const nestedMessage = payload?.error?.message || payload?.Error?.Message;
    const envelopeIsOk = String(message || '').trim().toUpperCase() === 'OK';
    const failMessage = nestedMessage || (!envelopeIsOk ? message : null) || errors?.[0] || 'Request failed';

    if (!res.ok || String(statusText || '').toLowerCase() === 'error' || isSuccess === false) {
        throw Object.assign(new Error(failMessage), { status: res.status, data: payload });
    }

    debugLog('api:response', { method, url, status: res.status, data: payload });
    return payload;
}

function updateViewportUnit() {
    const vh = window.innerHeight * 0.01;
    document.body.style.setProperty('--app-vh', `${vh}px`);
}

function hasCabinetStage() {
    return Boolean(window.CabinetStage) && Boolean(window.GAME_CONFIG?.features?.enableCabinetStage);
}

function finishDealPresentation(presentation) {
    if (!presentation || _dealPresentation !== presentation) return false;
    _dealPresentation = null;
    if (presentation.revealing) _stageAnimations--;
    if (window.CabinetState) CabinetState.setPresentationLocked(false);
    return true;
}

function renderDealStage(cardData, onComplete, options) {
    const presentation = _dealPresentation;
    presentation.revealing = true;
    _stageAnimations++;
    setButtonStates();
    const done = () => {
        if (!finishDealPresentation(presentation)) return;
        _flushDeferredServerSnapshot();
        onComplete();
    };
    if (hasCabinetStage()) {
        CabinetStage.dealCards(cardData, done, options);
        return;
    }
    renderCards(cardData, true);
    window.CabinetClock.delayMs(T.dealBaseMs + (4 * T.dealStaggerMs) + T.dealAnimDurationMs + 160, done);
}

function renderDrawStage(cardData, held, onComplete) {
    _stageAnimations++;
    setButtonStates();
    const done = () => {
        _stageAnimations = Math.max(0, _stageAnimations - 1);
        if (onComplete) onComplete();
        _flushDeferredServerSnapshot();
    };
    if (hasCabinetStage()) {
        CabinetStage.drawCards(cardData, held, done);
        return;
    }
    renderCards(cardData, false);
    window.CabinetClock.delayMs(T.dealBaseMs + (4 * T.dealStaggerMs) + T.dealAnimDurationMs + 160, done);
}

function normalizeDoubleUpTrailEntry(entry) {
    if (!entry) return null;

    if (entry.card || entry.label) {
        const card = entry.card && entry.card.code ? entry.card : null;
        return card ? {
            card,
            label: String(entry.label || '').trim().toUpperCase()
        } : null;
    }

    return entry.code ? { card: entry, label: '' } : null;
}

function getCabinetDoubleUpTrailEntries() {
    return Array.isArray(duCardTrail)
        ? duCardTrail.map(normalizeDoubleUpTrailEntry).filter(Boolean)
        : [];
}

function syncDoubleUpTrailFromServer(cardTrail, dealerCard, fallbackTrail = duCardTrail) {
    const normalizedServer = Array.isArray(cardTrail)
        ? cardTrail.filter(card => Boolean(card?.code)).map((card, index, all) => {
            const isDealer = dealerCard?.code && card.code === dealerCard.code && index === all.length - 1;
            return { card, label: isDealer ? 'DEALER' : 'PLAYED' };
        })
        : [];
    if (normalizedServer.length > 0) {
        return normalizedServer;
    }
    return fallbackTrail && fallbackTrail.length > 0 ? fallbackTrail : [];
}

function getCabinetDoubleUpTrailCards() {
    return getCabinetDoubleUpTrailEntries().map(entry => entry.card);
}

function bindSingleButton(id, handler) {
    const nodes = document.querySelectorAll(`#${id}`);
    if (nodes.length !== 1) {
        console.error(`[Lucky5] expected 1 node for #${id}, found ${nodes.length}`);
    }
    const node = nodes[0];
    if (!node) return;

    // Accessibility: ensure buttons are keyboard-operable
    if (node.tagName !== 'BUTTON' && node.tagName !== 'A') {
        node.setAttribute('role', 'button');
        node.setAttribute('tabindex', '0');
    }
    if (!node.getAttribute('aria-label') && !node.querySelector('.cab-key-label')) {
        node.setAttribute('aria-label', id.replace(/^(btn|admin)-/, '').replace(/-/g, ' ').toUpperCase());
    }

    const activate = () => {
        // Physical cabinet input may leave a button disabled while the
        // presentation state has already advanced.  Route the action through
        // the same state-aware handler instead of silently dropping the pick.
        if (window.CabinetInput) {
            window.CabinetInput.trigger(id, handler);
        } else {
            handler();
        }
    };

    node.addEventListener('click', activate);
    node.addEventListener('keydown', (e) => {
        if (e.key === 'Enter' || e.key === ' ') {
            e.preventDefault();
            activate();
        }
    });
}

window.render_game_to_text = function renderGameToText() {
    return JSON.stringify({
        mode: gameState,
        machineId,
        roundId,
        balance,
        currentBet,
        winAmount,
        machineJoined,
        machineSessionClosed,
        cards: Array.isArray(cards) ? cards.map(c => c?.code || null) : [],
        holds: Array.from(holdIndexes),
        doubleUp: {
            started: duSessionStarted,
            dealer: duDealerCard?.code || null,
            switchesRemaining: duSwitchesRemaining,
            noLose: duIsNoLoseActive,
            luckyMultiplier: duLuckyMultiplier,
            trail: getCabinetDoubleUpTrailEntries().map(entry => ({
                card: entry.card?.code || null,
                label: entry.label || ''
            }))
        },
        jackpots: {
            fullHouseRank: jackpotRank,
            activeFourOfAKindSlot: active4kSlot,
            machineSerial,
            machineSerie,
            machineKent
        },
        viewport: { innerWidth: window.innerWidth, innerHeight: window.innerHeight }
    });
};

window.advanceTime = function advanceTime(ms) {
    return new Promise(resolve => {
        if (window.CabinetClock) {
            window.CabinetClock.delayMs(ms, resolve);
        } else {
            setTimeout(resolve, Math.max(0, Number(ms) || 0));
        }
    });
};

function setActiveScreen(screenName) {
    debugLog('setActiveScreen', { screenName });
    if (screenName === 'admin' && !(window.CabinetAdminVNext?.hasAdminConsoleAccess?.() ?? (currentRole === 'admin'))) {
        screenName = 'lobby';
    }
    ['lobby','wallet','admin','game'].forEach(name => {
        const el = document.getElementById(`${name}-screen`);
        if (!el) return;
        const isActive = name === screenName;
        el.classList.toggle('active', isActive);
        debugLog('screen:toggle', { name, isActive, display: window.getComputedStyle(el).display, zIndex: window.getComputedStyle(el).zIndex });
    });
}

function setLobbyNavActive(target) {
    document.querySelectorAll('.lobby-nav-item').forEach(n => n.classList.remove('active'));
    if (!target) return;
    const activeNav = document.getElementById(`nav-${target}`);
    if (activeNav) activeNav.classList.add('active');
}

let _menuOpenerEl = null;

function syncOverlayInertState() {
    const container = document.getElementById('game-container');
    const menuPanel = document.getElementById('menu-panel');
    const drawer = document.getElementById('cabinet-activity-drawer');
    const modalOpen = Boolean(cabinetModalOpen);
    const menuOpen = Boolean(menuPanel && (menuPanel.classList.contains('is-open') || menuPanel.classList.contains('visible')));
    const drawerOpen = Boolean(drawer && drawer.classList.contains('is-open'));
    if (container) container.inert = modalOpen || menuOpen || drawerOpen;
    if (menuPanel) menuPanel.inert = modalOpen || drawerOpen;
    if (drawer) drawer.inert = modalOpen || menuOpen;
}
window.syncOverlayInertState = syncOverlayInertState;

function setMenuPanelOpen(isOpen) {
    if (isOpen && !token) return;
    const menuPanel = document.getElementById('menu-panel');
    if (!menuPanel) return;
    const nextOpen = Boolean(isOpen);
    const wasOpen = menuPanel.classList.contains('is-open');
    menuPanel.classList.toggle('is-open', nextOpen);
    menuPanel.classList.toggle('visible', nextOpen);
    document.body.classList.toggle('menu-open', nextOpen);
    if (nextOpen && !wasOpen) {
        _menuOpenerEl = document.activeElement;
        syncOverlayInertState();
        const firstBtn = menuPanel.querySelector('button:not([disabled]):not([hidden])');
        firstBtn?.focus({ preventScroll: true });
    } else if (!nextOpen && wasOpen) {
        syncOverlayInertState();
        if (cabinetModalOpen || cabinetDeparturePending) return;
        const drawer = document.getElementById('cabinet-activity-drawer');
        if (!drawer || !drawer.classList.contains('is-open')) {
            const target = (_menuOpenerEl && _menuOpenerEl.isConnected && !menuPanel.contains(_menuOpenerEl))
                ? _menuOpenerEl
                : document.getElementById('btn-menu');
            _menuOpenerEl = null;
            target?.focus({ preventScroll: true });
        }
    }
}
window.setMenuPanelOpen = setMenuPanelOpen;

function resetCabinetScrollOffsets() {
    for (const id of ['game-container', 'cabinet-viewport']) {
        const el = document.getElementById(id);
        if (!el) continue;
        if (el.scrollTop !== 0) el.scrollTop = 0;
        if (el.scrollLeft !== 0) el.scrollLeft = 0;
    }
}
window.addEventListener('resize', resetCabinetScrollOffsets, { passive: true });
document.addEventListener('focusin', () => {
    if (typeof requestAnimationFrame === 'function') requestAnimationFrame(resetCabinetScrollOffsets);
}, true);

function activateShellScreen(screenName, navTarget = screenName === 'game' ? null : screenName) {
    if (screenName === 'admin' && !(window.CabinetAdminVNext?.hasAdminConsoleAccess?.() ?? (currentRole === 'admin'))) {
        screenName = 'lobby';
        navTarget = 'lobby';
    }
    setMenuPanelOpen(false);
    setActiveScreen(screenName);
    setLobbyNavActive(navTarget);
    resetCabinetScrollOffsets();
}

function getMachineSessionPath(targetMachineId = machineId) {
    return `/api/Game/machine/${targetMachineId}/session`;
}

function getMachineActiveRoundPath(targetMachineId = machineId) {
    return `/api/Game/machine/${targetMachineId}/active-round`;
}

function getMachineCabinetSnapshotPath(targetMachineId = machineId) {
    return GAME_CONFIG.api.machineCabinetSnapshot(targetMachineId);
}

function getPlayerMachineResetPath(targetMachineId = machineId) {
    return `/api/Game/machine/${targetMachineId}/reset`;
}

function getAdminMachineResetPath(targetMachineId) {
    return `/api/Admin/machines/${targetMachineId}/reset`;
}

function getMachineCloseMessage(context = 'menu') {
    switch (context) {
        case 'take-score':
            return 'MACHINE CLOSED - TAKE SCORE THEN CASH OUT FROM MENU';
        case 'cashing-out':
            return 'MACHINE CLOSED - CASHING OUT...';
        default:
            return 'MACHINE CLOSED - CASH OUT FROM MENU TO CONTINUE';
    }
}

function clearCurrentMachineSelection() {
    machineId = 0;
    machineCanCashOut = false;
    machineSessionClosed = false;
    machineCashOutThreshold = 0;
    sessionStorage.removeItem('lucky5_machineId');
}

function resetGameRuntimeState({ clearSelection = false } = {}) {
    if (finishDealPresentation(_dealPresentation)) {
        window.CabinetStage?.cancelDeal?.();
        window.CabinetTransition?.flush();
    }
    stopShuffle();
    hideDuInfo();
    clearLucky5Effects();
    duCardTrail = [];
    duLastRenderedTrailLength = 0;
    duSessionStarted = false;
    resetDoubleUpPanelState();
    duDealerCard = null;
    roundDoubleUpAvailable = false;
    takeHalfUsedThisStep = false;
    takeScoreAnimating = false;
    if (window.awardCollectionAction) {
        window.awardCollectionAction.controller.abort();
        window.awardCollectionAction = null;
        if (window.CabinetState) CabinetState.setPresentationLocked(false);
    }
    if (window.doubleUpRecovery?.timer) {
        clearTimeout(window.doubleUpRecovery.timer);
        window.doubleUpRecovery.timer = null;
    }
    window.doubleUpRecovery?.controller.abort();
    window.doubleUpRecovery = null;
    if (window.CabinetSyncState) {
        window.CabinetSyncState.setState('ready');
    }
    currentHandRank = null;
    holdIndexes.clear();
    advisedHolds = [];
    userSelectedHolds = null;
    window.CabinetCommandState?.holds?.reset();
    window.CabinetCommandState?.commands?.clearInMemory();
    cards = [];
    gameState = 'idle';
    jackpotRankArmed = false;
    window.jackpotRankArmed = false;
    winAmount = 0;
    roundId = null;
    machineJoined = false;
    clientStateVersion = 0;
    clientSequenceNumber = 0;
    lastPlayedStake = 0;
    repeatStake = 0;
    cabinetSessionId = null;
    _lastAppliedStateVersion = 0;
    _pendingCabinetCommand = null;
    holdNeedsSnapshot = false;
    _recoveryClickAvailable = false;
    _deferredCabinetSnapshot = null;
    syncStakeReservation({ reservedStake: 0 });
    _discardDeferredServerSnapshot();

    if (clearSelection) {
        clearCurrentMachineSelection();
    }
}

function syncMachineSessionState(session) {
    machineSessionClosed = Boolean(session?.isMachineClosed);
    machineCanCashOut = Boolean(session?.canCashOut);
    const nextThreshold = Number(session?.cashOutThreshold);
    if (Number.isFinite(nextThreshold)) {
        machineCashOutThreshold = nextThreshold;
    }
}

function readCabinetField(source, ...keys) {
    if (!source || typeof source !== 'object') {
        return undefined;
    }

    for (const key of keys) {
        if (Object.prototype.hasOwnProperty.call(source, key) && source[key] != null) {
            return source[key];
        }
    }

    return undefined;
}

function parseCabinetNumber(value, fallback = 0) {
    const parsed = Number(value);
    return Number.isFinite(parsed) ? parsed : fallback;
}

function normalizeCabinetHandRank(handRank) {
    switch (String(handRank || '').trim()) {
        case 'RoyalFlush': return 'RoyalFlush';
        case 'StraightFlush': return 'StraightFlush';
        case 'FourOfAKind': return 'FourOfAKind';
        case 'FullHouse': return 'FullHouse';
        case 'Flush': return 'Flush';
        case 'Straight': return 'Straight';
        case 'ThreeOfAKind': return 'ThreeOfAKind';
        case 'TwoPair': return 'TwoPair';
        default: return 'Nothing';
    }
}

function parseCabinetCard(cardLike) {
    if (!cardLike) return null;

    const code = String(readCabinetField(cardLike, 'code', 'Code') || '').toUpperCase();
    if (!code) return null;

    return {
        code,
        rank: String(readCabinetField(cardLike, 'rank', 'Rank') || code.slice(0, -1)).toUpperCase(),
        suit: String(readCabinetField(cardLike, 'suit', 'Suit') || code.slice(-1)).toUpperCase()
    };
}

function normalizeCabinetJackpots(snapshotJackpot, snapshotMachine) {
    if (!snapshotJackpot) return null;

    // machine_serial / machine_serie / machine_kent live on the snapshot's
    // "machine" sub-object (CabinetMachineStateDto), not on "jackpot"
    // (CabinetJackpotDto). Prefer the machine object, but keep the legacy
    // lookup on snapshotJackpot as a fallback in case an older/alternate
    // snapshot shape ever nests them there.
    const machineSerialValue = readCabinetField(snapshotMachine, 'machineSerial', 'machine_serial')
        ?? readCabinetField(snapshotJackpot, 'machineSerial', 'machine_serial');
    const machineSerieValue = readCabinetField(snapshotMachine, 'machineSerie', 'machine_serie')
        ?? readCabinetField(snapshotJackpot, 'machineSerie', 'machine_serie');
    const machineKentValue = readCabinetField(snapshotMachine, 'machineKent', 'machine_kent')
        ?? readCabinetField(snapshotJackpot, 'machineKent', 'machine_kent');

    const activeSlot = String(readCabinetField(snapshotJackpot, 'activeFourOfAKindSlot', 'active_four_of_a_kind_slot') || 'A').toUpperCase();
    return {
        fullHouse: parseCabinetNumber(readCabinetField(snapshotJackpot, 'fullHouse', 'full_house')),
        fullHouseRank: parseCabinetNumber(readCabinetField(snapshotJackpot, 'fullHouseRank', 'full_house_rank'), jackpotRank),
        fourOfAKindA: parseCabinetNumber(readCabinetField(snapshotJackpot, 'fourOfAKindA', 'four_of_a_kind_a')),
        fourOfAKindB: parseCabinetNumber(readCabinetField(snapshotJackpot, 'fourOfAKindB', 'four_of_a_kind_b')),
        activeFourOfAKindSlot: activeSlot === 'B' ? 1 : 0,
        straightFlush: parseCabinetNumber(readCabinetField(snapshotJackpot, 'straightFlush', 'straight_flush')),
        machineSerial: String(machineSerialValue ?? machineSerial ?? ''),
        machineSerie: String(machineSerieValue ?? machineSerie ?? ''),
        machineKent: String(machineKentValue ?? machineKent ?? '')
    };
}

function isCabinetButtonEnabled(snapshot, buttonId) {
    const buttons = readCabinetField(snapshot, 'buttons');
    if (!Array.isArray(buttons)) return false;

    return buttons.some((button) => {
        const id = String(readCabinetField(button, 'id', 'Id') || '').toLowerCase();
        const enabled = readCabinetField(button, 'enabled', 'Enabled');
        return id === String(buttonId).toLowerCase() && Boolean(enabled);
    });
}

function syncStakeReservation(source) {
    if (!source || (source.reservedStake === undefined && source.reserved_stake === undefined)) return;
    reservedStake = parseCabinetNumber(readCabinetField(source, 'reservedStake', 'reserved_stake'));
    reservationId = readCabinetField(source, 'reservationId', 'reservation_id') || null;
    reservationExpiresUtc = readCabinetField(source, 'reservationExpiresUtc', 'reservation_expires_utc') || null;
    if (gameState === 'idle') currentBet = reservedStake || lastPlayedStake;
    jackpotRankArmed = Boolean(reservationId && reservedStake > 0);
    window.jackpotRankArmed = jackpotRankArmed;
    if (window.CabinetClientStores) CabinetClientStores.game.setState({ reservedStake, reservationId, reservationExpiresUtc, bet: currentBet });
    if (window.CabinetState) CabinetState.updateMachine({ reservedStake, reservationId, reservationExpiresUtc, currentBet, balance });
}

function pendingCommandStorageKey() {
    return window.CabinetCommandState?.commands
        ? window.CabinetCommandState.commands.buildKey(currentUsername, machineId)
        : `lucky5_command:${currentUsername}:${machineId}`;
}

function readPendingCabinetCommand() {
    if (window.CabinetCommandState?.commands) {
        const fromCtrl = window.CabinetCommandState.commands.readPending(currentUsername, machineId);
        if (fromCtrl) {
            _pendingCabinetCommand = fromCtrl;
            return fromCtrl;
        }
    }
    const stored = sessionStorage.getItem(pendingCommandStorageKey());
    if (_pendingCabinetCommand) return _pendingCabinetCommand;
    if (!stored) return null;
    try { return JSON.parse(stored); }
    catch (_) { sessionStorage.removeItem(pendingCommandStorageKey()); return null; }
}

function savePendingCabinetCommand(command) {
    _pendingCabinetCommand = command;
    if (window.CabinetCommandState?.commands) {
        window.CabinetCommandState.commands.savePending(currentUsername, machineId, command);
        return;
    }
    // Persist before sending, so a reload retries the exact same transaction.
    if (command) sessionStorage.setItem(pendingCommandStorageKey(), JSON.stringify(command));
    else sessionStorage.removeItem(pendingCommandStorageKey());
}

function cabinetCommandFailureMessage(error, fallback) {
    const data = error?.data;
    const nested = data?.error?.message || data?.Error?.Message
        || (data?.accepted === false ? (data?.status || data?.Status) : null);
    const raw = String(nested || error?.message || fallback || 'Command failed').trim();
    if (!raw || raw.toUpperCase() === 'OK') return fallback || 'Command failed';
    return raw.replace(/_/g, ' ').toUpperCase();
}

async function submitCabinetCommand(commandType, payload, retryOnStale = false, includeResult = false, signal) {
    if (_cabinetCommandBusy || window.CabinetCommandState?.commands?.isBusy?.()) throw new Error('COMMAND IN PROGRESS');
    const pending = readPendingCabinetCommand();
    if (window.doubleUpRecovery && !pending) throw new Error('SYNCING CABINET');
    if (pending && (pending.machine_id !== machineId || pending.command_type !== commandType)) {
        throw new Error('RECOVER PENDING COMMAND BEFORE CONTINUING');
    }
    const replayingHold = pending?.command_type === 'hold';
    const reconcileReplay = replayingHold || ['take_score', 'take_half', 'double_up_guess'].includes(pending?.command_type);
    // Reconnect and startup can replay a HOLD outside the input recovery path.
    // Its receipt confirms the write, while the hand still needs a current snapshot.
    if (replayingHold) holdNeedsSnapshot = true;
    const id = pending?.command_id || crypto.randomUUID();
    const normalizedCmd = String(commandType || '').toLowerCase();
    const isInRoundCmd = (typeof IN_ROUND_COMMAND_TYPES !== 'undefined'
        ? IN_ROUND_COMMAND_TYPES.has(normalizedCmd)
        : ['hold', 'clear_holds', 'draw', 'double_up_start', 'double_up_guess', 'double_up_switch',
            'swap_double_up_card', 'swap_challenger_card', 'take_half', 'take_score'].includes(normalizedCmd));
    const envelopeRoundId = payload?.round_id || (isInRoundCmd && typeof roundId === 'string' && roundId ? roundId : null);
    const command = pending || {
        message_type: 'cabinet_command', schema_version: 'cabinet.v1', command_id: id,
        command_type: commandType, session_id: cabinetSessionId, machine_id: machineId,
        cabinet_id: machineId,
        ...(envelopeRoundId ? { round_id: envelopeRoundId } : {}),
        expected_state_version: clientStateVersion, idempotency_key: id,
        client_sequence_number: clientSequenceNumber + 1,
        sent_at_utc: new Date().toISOString(), payload
    };
    savePendingCabinetCommand(command);
    _cabinetCommandBusy = true;
    window.CabinetCommandState?.commands?.beginBusy?.(commandType);
    window.CabinetA11yHud?.recordActivity?.({
        action: String(commandType || '').toUpperCase().replace(/_/g, ' '),
        confirmed: false,
        detail: 'Sent to server',
        stateVersion: clientStateVersion,
        balance
    });
    setButtonStates();
    let retryStale = false;
    try {
        const result = await apiCall('POST', '/api/Game/cabinet/command', command, signal);
        signal?.throwIfAborted();
        if (!result || typeof result.accepted !== 'boolean' || (result.accepted && !result.snapshot)) throw new Error('Incomplete command acknowledgement');
        savePendingCabinetCommand(null);
        if (!reconcileReplay && result.snapshot && (!includeResult || !result.accepted)) applyCabinetSnapshot(result.snapshot);
        if (!result.accepted) throw Object.assign(new Error(cabinetCommandFailureMessage({ data: result }, commandType + ' rejected')), { definitive: true, data: result });
        if (window.CabinetSyncState && window.CabinetSyncState.getState().state !== 'ready') {
            window.CabinetSyncState.setState('ready');
        }
        const snapCredits = readCabinetField(result.snapshot, 'credits') || {};
        const confirmedBalanceRaw = readCabinetField(snapCredits, 'machineCredits', 'machine_credits');
        const confirmedBalance = confirmedBalanceRaw !== undefined
            ? parseCabinetNumber(confirmedBalanceRaw, balance)
            : (result.snapshot ? parseCabinetNumber(readCabinetField(result.snapshot, 'balance', 'machineCredits'), balance) : balance);
        const confirmedVersion = parseCabinetNumber(
            readCabinetField(result.snapshot, 'stateVersion', 'state_version', 'version')
                ?? result.stateVersion ?? result.state_version,
            clientStateVersion);
        window.CabinetA11yHud?.recordActivity?.({
            action: String(commandType || '').toUpperCase().replace(/_/g, ' '),
            confirmed: true,
            detail: result.status === 'duplicate' ? 'Replayed receipt' : 'Server confirmed',
            stateVersion: confirmedVersion,
            balance: confirmedBalance
        });
        // A replay can return a historical receipt. Use it as a version floor for the fresh read.
        if (includeResult || reconcileReplay) _noteAppliedStateVersion(result);
        return includeResult ? result : result.snapshot;
    } catch (error) {
        signal?.throwIfAborted();
        // A lost response is NOT a rejection: never cancel/refund or mint another ID.
        const rejection = error.data;
        if (rejection?.accepted === false || error.definitive) {
            savePendingCabinetCommand(null);
            if (rejection?.snapshot) {
                if (reconcileReplay) _noteAppliedStateVersion(rejection.snapshot);
                else applyCabinetSnapshot(rejection.snapshot);
            }
            const status = String(rejection?.status || rejection?.Status || '').toLowerCase();
            const errCode = String(rejection?.error?.code || rejection?.Error?.Code || '').toUpperCase();
            const isConflictRejection = status === 'stale_state' || status === 'conflict'
                || ['STALE_STATE', 'ROUND_CONFLICT', 'RESERVATION_CONFLICT', 'SESSION_MISMATCH', 'CONCURRENT_WRITE_CONFLICT'].includes(errCode);
            if (retryOnStale && isConflictRejection) {
                retryStale = true;
            } else {
                if (isConflictRejection && window.CabinetSyncState) {
                    window.CabinetSyncState.setState('conflict', 'State refreshed from server', { manualRetry: false, autoClearMs: 1800 });
                }
                throw Object.assign(new Error(cabinetCommandFailureMessage(error, commandType + ' rejected')), {
                    data: rejection,
                    status: error.status,
                    definitive: true
                });
            }
        } else {
            throw error;
        }
    } finally {
        _cabinetCommandBusy = false;
        window.CabinetCommandState?.commands?.endBusy?.();
        setButtonStates();
    }
    if (retryStale) return submitCabinetCommand(commandType, payload, false, includeResult, signal);
}

async function playCabinetAction(commandType, payload, includeSnapshot = false, signal) {
    const receipt = await submitCabinetCommand(commandType, payload, false, true, signal);
    const result = receipt.actionResult ?? receipt.action_result;
    if (!result) throw new Error('COMMAND RESULT MISSING — SYNCING CABINET');
    return includeSnapshot ? { result, snapshot: receipt.snapshot, status: receipt.status } : result;
}

async function recoverPendingCabinetCommand(signal) {
    const recovery = window.awardCollectionAction ?? window.doubleUpRecovery ?? holdInputRecovery;
    if (!signal && recovery) return recovery.request;
    const pending = readPendingCabinetCommand();
    if (pending) {
        try { await submitCabinetCommand(pending.command_type, pending.payload, false, false, signal); }
        catch (error) { if (_pendingCabinetCommand) throw error; }
    }
}

function receiveCabinetSnapshot(snapshot) {
    if (!snapshot) return false;
    snapshot = normalizeApiPayload(snapshot);
    const sourceMachine = readCabinetField(snapshot, 'machineId', 'machine_id')
        ?? readCabinetField(readCabinetField(snapshot, 'session'), 'machineId', 'machine_id');
    if (sourceMachine && Number(sourceMachine) !== machineId) return false;
    // Lightweight jackpot notifications aren't cabinet state and must not erase a round.
    if (!readCabinetField(snapshot, 'gameState', 'game_state')) {
        if (snapshot.jackpots) updateJackpotDisplay(snapshot.jackpots);
        return false;
    }
    const version = Number(readCabinetField(snapshot, 'stateVersion', 'state_version') || 0);
    if (version < Math.max(clientStateVersion, _lastAppliedStateVersion)) return false;
    if (_isPresentationBusy() || _cabinetCommandBusy || betRampRunning) {
        const queuedVersion = Number(readCabinetField(_deferredCabinetSnapshot, 'stateVersion', 'state_version') || 0);
        if (version >= queuedVersion) _deferredCabinetSnapshot = snapshot;
        return false;
    }
    if (!applyCabinetSnapshot(snapshot)) return false;
    const round = buildRoundSnapshotFromCabinetSnapshot(snapshot);
    if (round) restoreRoundFromSnapshot(round);
    else refreshIdleMachineState(reservationId ? 'PRESS DEAL OR CANCEL' : null);
    _lastAppliedStateVersion = version;
    if (window.CabinetState) CabinetState.syncFromRuntime();
    return true;
}

async function cancelStakeReservation() {
    if (_cabinetCommandBusy || _actionLock || (gameState !== 'idle' && gameState !== 'sync-pending')) return;
    try {
        await recoverPendingCabinetCommand();
        await fetchAndRestoreFromSnapshot();
        if (gameState !== 'idle' || !reservationId) return;
        await submitCabinetCommand('cancel_stake', { reservation_id: reservationId });
        refreshIdleMachineState();
    } catch (error) { showMessage(error.message, 'lose'); }
}

function applyCabinetSnapshot(snapshot) {
    if (!snapshot) return null;

    const credits = readCabinetField(snapshot, 'credits') || {};
    const presentation = readCabinetField(snapshot, 'presentation') || {};
    const evaluation = readCabinetField(snapshot, 'evaluation') || {};
    const sessionState = readCabinetField(snapshot, 'session') || {};
    const normalizedJackpots = normalizeCabinetJackpots(readCabinetField(snapshot, 'jackpot'), readCabinetField(snapshot, 'machine'));

    const version = readCabinetField(snapshot, 'stateVersion', 'state_version', 'version');
    const sequence = readCabinetField(snapshot, 'sequenceNumber', 'sequence_number', 'sequence');
    if (Number(version || 0) < Math.max(clientStateVersion, _lastAppliedStateVersion)) return null;
    if (version !== null && version !== undefined) clientStateVersion = Number(version) || 0;
    if (sequence !== null && sequence !== undefined) clientSequenceNumber = Number(sequence) || 0;
    cabinetSessionId = readCabinetField(sessionState, 'sessionId', 'session_id') || cabinetSessionId;

    syncMachineCreditsFromResponse({
        machineCredits: readCabinetField(credits, 'machineCredits', 'machine_credits'),
        walletBalance: readCabinetField(credits, 'walletBalance', 'wallet_balance')
    });

    lastPlayedStake = parseCabinetNumber(readCabinetField(credits, 'lastPlayedStake', 'last_played_stake'), lastPlayedStake);
    repeatStake = parseCabinetNumber(readCabinetField(credits, 'repeatStake', 'repeat_stake'));
    syncStakeReservation(credits);
    const snapshotGameState = String(readCabinetField(snapshot, 'gameState', 'game_state') || 'idle').toLowerCase();
    if (reservedStake > 0 && reservationId) {
        currentBet = reservedStake;
    } else if (snapshotGameState !== 'idle') {
        const nextStake = parseCabinetNumber(readCabinetField(credits, 'stake'), currentBet);
        if (nextStake > 0) currentBet = nextStake;
    } else {
        currentBet = lastPlayedStake;
    }
    walletBalance = parseCabinetNumber(readCabinetField(credits, 'walletBalance', 'wallet_balance'), walletBalance);
    syncMachineSessionState({
        isMachineClosed: readCabinetField(sessionState, 'isMachineClosed', 'is_machine_closed'),
        canCashOut: readCabinetField(sessionState, 'canCashOut', 'can_cash_out'),
        cashOutThreshold: readCabinetField(credits, 'cashOutThreshold', 'cash_out_threshold'),
        isArmed: readCabinetField(sessionState, 'isArmed', 'is_armed')
    });

    if (window.CabinetClientStores) {
        CabinetClientStores.auth.setState({ balance, walletBalance });
        CabinetClientStores.game.setState({ reservedStake, reservationId, reservationExpiresUtc, bet: currentBet,
            stateVersion: clientStateVersion, sequenceNumber: clientSequenceNumber });
    }
    updateLobbyBalance();
    updateStakeDisplay();
    updatePaytable(currentHandRank);

    if (normalizedJackpots) {
        updateJackpotDisplay(normalizedJackpots);
    }

    return {
        gameState: String(readCabinetField(snapshot, 'gameState', 'game_state') || 'idle').toLowerCase(),
        pendingWinAmount: parseCabinetNumber(
            readCabinetField(credits, 'pendingWinAmount', 'pending_win_amount')
                ?? readCabinetField(evaluation, 'winAmount', 'win_amount'),
            0),
        message: String(
            readCabinetField(presentation, 'message')
                ?? readCabinetField(evaluation, 'message')
                ?? '').trim()
    };
}

function buildRoundSnapshotFromCabinetSnapshot(snapshot) {
    if (!snapshot) return null;

    const cabinetGameState = String(readCabinetField(snapshot, 'gameState', 'game_state') || '').toLowerCase();
    if (!['hold', 'win', 'double_up'].includes(cabinetGameState)) {
        return null;
    }

    const hand = readCabinetField(snapshot, 'hand') || {};
    const credits = readCabinetField(snapshot, 'credits') || {};
    const evaluation = readCabinetField(snapshot, 'evaluation') || {};
    const doubleUp = readCabinetField(snapshot, 'doubleUp', 'double_up') || {};

    const roundId = readCabinetField(doubleUp, 'roundId', 'round_id')
        || readCabinetField(hand, 'roundId', 'round_id');
    if (!roundId) {
        return null;
    }

    const heldIndexes = Array.isArray(readCabinetField(hand, 'heldIndexes', 'held_indexes'))
        ? readCabinetField(hand, 'heldIndexes', 'held_indexes')
            .map((index) => parseInt(index, 10))
            .filter((index) => Number.isFinite(index))
        : [];
    const advice = readCabinetField(hand, 'advisedHolds', 'advised_holds');

    const rawCards = (cabinetGameState === 'win' || cabinetGameState === 'double_up')
        ? readCabinetField(hand, 'resultCards', 'result_cards') || readCabinetField(hand, 'cards')
        : readCabinetField(hand, 'cards');

    const cardsForRestore = Array.isArray(rawCards)
        ? rawCards.map(parseCabinetCard).filter(Boolean)
        : [];

    const pendingWinAmount = parseCabinetNumber(
        readCabinetField(credits, 'pendingWinAmount', 'pending_win_amount')
            ?? readCabinetField(evaluation, 'winAmount', 'win_amount'),
        0);

    const takeHalfUsed = cabinetGameState !== 'hold'
        && !isCabinetButtonEnabled(snapshot, 'take_half')
        && isCabinetButtonEnabled(snapshot, 'take_score');

    const snapshotRound = {
        roundId,
        betAmount: parseCabinetNumber(readCabinetField(credits, 'stake'), currentBet),
        phase: cabinetGameState === 'hold' ? 'Dealt'
            : cabinetGameState === 'double_up' ? 'DoubleUp'
            : 'Drawn',
        handRank: normalizeCabinetHandRank(readCabinetField(evaluation, 'handRank', 'hand_rank')),
        cards: cardsForRestore,
        heldIndexes,
        advisedHolds: Array.isArray(advice) ? advice : undefined,
        pendingWinAmount,
        doubleUpAvailable: Boolean(readCabinetField(evaluation, 'doubleUpAvailable', 'double_up_available')),
        takeHalfUsed
    };

    if (snapshotRound.phase === 'DoubleUp') {
        snapshotRound.doubleUpSession = {
            dealerCard: parseCabinetCard(readCabinetField(doubleUp, 'dealerCard', 'dealer_card')),
            currentAmount: parseCabinetNumber(readCabinetField(doubleUp, 'currentAmount', 'current_amount'), pendingWinAmount),
            currentRoundIndex: parseCabinetNumber(readCabinetField(doubleUp, 'currentRoundIndex', 'current_round_index')),
            switchesRemaining: parseCabinetNumber(readCabinetField(doubleUp, 'switchesRemaining', 'switches_remaining')),
            isNoLoseActive: Boolean(readCabinetField(doubleUp, 'isNoLoseActive', 'is_no_lose_active')),
            isLucky5Active: Boolean(readCabinetField(doubleUp, 'isLucky5Active', 'is_lucky5_active')),
            luckyMultiplier: parseCabinetNumber(readCabinetField(doubleUp, 'luckyMultiplier', 'lucky_multiplier'), 1),
            cardTrail: Array.isArray(readCabinetField(doubleUp, 'cardTrail', 'card_trail'))
                ? readCabinetField(doubleUp, 'cardTrail', 'card_trail').map(parseCabinetCard).filter(Boolean)
                : []
        };
    }

    return snapshotRound;
}

function hasRecoverableMachineSession(session, cabinetSnapshot) {
    const sessionCredits = Number(session?.machineCredits);
    if (Number.isFinite(sessionCredits) && sessionCredits > 0) {
        return true;
    }

    if (Number(session?.reservedStake) > 0) return true;
    if (Boolean(session?.isMachineClosed) || Boolean(session?.canCashOut)) {
        return true;
    }

    if (!cabinetSnapshot) {
        return false;
    }

    const cabinetGameState = String(readCabinetField(cabinetSnapshot, 'gameState', 'game_state') || '').toLowerCase();
    if (['hold', 'win', 'double_up', 'closed'].includes(cabinetGameState)) {
        return true;
    }

    const credits = readCabinetField(cabinetSnapshot, 'credits') || {};
    const pendingWinAmount = parseCabinetNumber(readCabinetField(credits, 'pendingWinAmount', 'pending_win_amount'));
    const machineCredits = parseCabinetNumber(readCabinetField(credits, 'machineCredits', 'machine_credits'));

    return pendingWinAmount > 0 || machineCredits > 0;
}

function isMachineClosedForUi() {
    return machineSessionClosed || balance >= activeMachineCloseThreshold();
}

// ── 4. SESSION MANAGEMENT ──────────────────────────────────────────────
// Machine session, token helpers, credit sync.
async function fetchMachineSession(signal) {
    const session = await apiCall('GET', getMachineSessionPath(), undefined, signal);
    signal?.throwIfAborted();
    if (session?.sessionId || session?.session_id) {
        cabinetSessionId = session.sessionId || session.session_id;
    }
    syncStakeReservation(session);
    syncMachineCreditsFromResponse(session);
    syncMachineSessionState(session);
    walletBalance = session.walletBalance ?? walletBalance;
    updateLobbyBalance();
    return session;
}

async function fetchActiveRoundState() {
    return await apiCall('GET', getMachineActiveRoundPath());
}

// Seamless reconnection: fetch the authoritative cabinet snapshot and restore
// the full round state from it — including DU session, dealer card, trail, and
// switches remaining. This is the single recovery path used after reconnect,
// ensuring DU state is never lost (previously the fallback only fetched the
// active round, which could miss DU state).
async function fetchAndRestoreFromSnapshot(signal) {
    const requestedMachine = machineId;
    await recoverPendingCabinetCommand(signal);
    if (machineId !== requestedMachine) return false;
    const snapshot = await fetchCabinetSnapshot(signal);
    signal?.throwIfAborted();
    return machineId === requestedMachine && applyFreshCabinetSnapshot(snapshot);
}

function applyFreshCabinetSnapshot(snapshot) {
    const wasHoldRecovery = holdNeedsSnapshot;
    if (!receiveCabinetSnapshot(snapshot)) return false;
    holdNeedsSnapshot = false;
    if (wasHoldRecovery && gameState !== 'hold' && typeof _recoveryClickAvailable !== 'undefined') _recoveryClickAvailable = true;
    return true;
}

async function fetchCabinetSnapshot(signal) {
    if (!GAME_CONFIG.features.enableDisplaySnapshot) {
        return null;
    }

    return await apiCall('GET', getMachineCabinetSnapshotPath(), undefined, signal);
}

function needsHoldRecovery() {
    return holdNeedsSnapshot || readPendingCabinetCommand()?.command_type === 'hold';
}

async function recoverHoldBeforeInput() {
    const originalRound = roundId;
    const controller = new AbortController();
    const signal = AbortSignal.any([controller.signal, AbortSignal.timeout(10000)]);
    const recovery = { controller, request: null };
    holdInputRecovery = recovery;
    setButtonStates();
    try {
        recovery.request = fetchAndRestoreFromSnapshot(signal);
        if (!await recovery.request) throw new Error('Missing current cabinet snapshot');
        return gameState === 'hold' && roundId === originalRound;
    } catch {
        if (!controller.signal.aborted) showMessage('SYNCING CABINET - TRY AGAIN', 'lose');
        return false;
    } finally {
        holdInputRecovery = null;
        setButtonStates();
    }
}

async function cashInMachine(amount) {
    const { result: session, snapshot } = await playCabinetAction('cash_in', { amount }, true);
    syncMachineCreditsFromResponse(session);
    syncMachineSessionState(session);
    walletBalance = session.walletBalance ?? walletBalance;
    updateLobbyBalance();
    syncWagerStateFromSnapshot(snapshot);
    try { await fetchAndRestoreFromSnapshot(); } catch (_) {}
    return session;
}

async function cashOutMachine(signal) {
    const { result: session, snapshot } = await playCabinetAction('cash_out', {}, true, signal);
    signal?.throwIfAborted();
    syncMachineCreditsFromResponse(session);
    syncMachineSessionState(session);
    walletBalance = session.walletBalance ?? walletBalance;
    updateLobbyBalance();
    syncWagerStateFromSnapshot(snapshot);
    return session;
}

// Record the state version of any REST mutation result we apply locally, so the
// realtime push the server broadcasts for that same mutation is recognized as
// already-applied and skipped (prevents snapshot restore stomping choreographed
// local animation with an identical re-render).
function _noteAppliedStateVersion(source) {
    const appliedVersion = Number(source?.stateVersion ?? source?.state_version ?? source?.StateVersion ?? 0);
    if (Number.isFinite(appliedVersion) && appliedVersion > 0) {
        if (appliedVersion > clientStateVersion) clientStateVersion = appliedVersion;
        if (appliedVersion > _lastAppliedStateVersion) _lastAppliedStateVersion = appliedVersion;
    }
}

function syncMachineCreditsFromResponse(source) {
    const rawCredits = source?.machineCredits
        ?? source?.machineCreditsAfterRound
        ?? source?.walletBalanceAfterBet
        ?? source?.walletBalanceAfterRound
        ?? source?.walletBalance;
    const nextBalance = Number(rawCredits);
    if (Number.isFinite(nextBalance)) {
        balance = nextBalance;
    }
    _noteAppliedStateVersion(source);
    updateCredits();
    return balance;
}

// ── 5. STATE MACHINE ──────────────────────────────────────────────────
// Round-ending command results carry the new repeat stake in their snapshot,
// not in action_result. Apply those fields directly at the safe idle point so
// consecutive DEAL does not depend on a best-effort SignalR push.
function syncWagerStateFromSnapshot(snapshot) {
    if (!snapshot) return false;
    const credits = readCabinetField(snapshot, 'credits') || {};
    const session = readCabinetField(snapshot, 'session') || {};
    lastPlayedStake = parseCabinetNumber(
        readCabinetField(credits, 'lastPlayedStake', 'last_played_stake'), lastPlayedStake);
    repeatStake = parseCabinetNumber(readCabinetField(credits, 'repeatStake', 'repeat_stake'));
    syncStakeReservation(credits);
    syncMachineSessionState({
        isMachineClosed: readCabinetField(session, 'isMachineClosed', 'is_machine_closed'),
        canCashOut: readCabinetField(session, 'canCashOut', 'can_cash_out'),
        cashOutThreshold: readCabinetField(credits, 'cashOutThreshold', 'cash_out_threshold')
    });
    updateStakeDisplay();
    return true;
}

function refreshIdleMachineState(messageText = null, type = 'win') {
    stopShuffle();
    hideDuInfo();
    clearLucky5Effects();
    holdIndexes.clear();
    advisedHolds = [];
    userSelectedHolds = null;
    window.CabinetCommandState?.holds?.reset();
    duSessionStarted = false;
    resetDoubleUpPanelState();
    duDealerCard = null;
    duCardTrail = [];
    duLastRenderedTrailLength = 0;
    roundDoubleUpAvailable = false;
    takeHalfUsedThisStep = false;
    currentHandRank = null;
    winAmount = 0;
    roundId = null;
    takeScoreAnimating = false;
    gameState = 'idle';
    jackpotRankArmed = Boolean(reservationId);
    window.jackpotRankArmed = jackpotRankArmed;
    currentBet = reservationId ? reservedStake : lastPlayedStake;
    updateStakeDisplay();
    updatePaytable();
    updateBonusBar(null);
    updateWinIndicator(0);
    updateWinAmountDisplay(0);
    setButtonStates();

    if (messageText) {
        showMessage(messageText, type);
    } else if (isMachineClosedForUi()) {
        // Machine is closed — credits are at/above the limit.
        // Player can still cash out or continue DU if in progress.
        // No new deals are allowed.
        if (balance > 0) {
            showMessage(`MACHINE CLOSED - ${formatNum(balance)} CR - CASH OUT FROM MENU`, 'win');
        } else {
            showMessage(getMachineCloseMessage(), 'win');
        }
    } else if (reservationId || repeatStake > 0) {
        showMessage(idleStakePrompt());
    } else if (balance > 0 && machineCanCashOut) {
        showMessage(`CASH OUT AVAILABLE AT ${formatNum(machineCashOutThreshold)}`, 'win');
    } else if (balance > 0) {
        showMessage(idleStakePrompt());
    } else {
        showMessage('CASH IN FROM MENU');
    }

    showIdleTitle();
}

function playPress() {
     if (!pressSound) {
         pressSound = new Audio('/assets/images/press.mp3');
         pressSound.volume = 0.3;
     }
     pressSound.currentTime = 0;
     pressSound.play().catch(() => {});
 }

function formatNum(n) {
    return Math.floor(n).toLocaleString();
}

function escapeHtml(str) {
    if (!str) return '';
    return String(str)
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#39;');
}

function updateCredits() {
    $('#credits span').textContent = formatNum(balance);
}

function updateStakeDisplay() {
    $('#stake-display span').textContent = formatNum(currentBet);
}

function showMessage(text, type) {
    const msg = $('#game-message');
    msg.textContent = text;
    msg.className = type || '';
}

function _registerStoreDomSubscriptions() {
    if (typeof CabinetClientStores === 'undefined') return;

    CabinetClientStores.auth.subscribe((state) => {
        updateMenuVisibility();
        updateLobbyUsername();
        const lobbyBal = document.getElementById('lobby-balance');
        const lobbyWalBal = document.getElementById('lobby-wallet-bal');
        const walletBal = document.getElementById('wallet-balance');
        const fmt = formatNum(state.walletBalance);
        if (lobbyBal) lobbyBal.textContent = fmt;
        if (lobbyWalBal) lobbyWalBal.textContent = fmt;
        if (walletBal) walletBal.textContent = fmt;
    });

    CabinetClientStores.game.subscribe((state, prev) => {
        if (!prev) return;
        if (state.bet !== prev.bet) {
            updateStakeDisplay();
            updatePaytable();
        }
        if (state.winMeter !== prev.winMeter) {
            updateWinIndicator(state.winMeter);
            updateWinAmountDisplay(state.winMeter, getFourOfAKindSlotTag());
        }
        if (state.phase !== prev.phase) {
            setButtonStates();
        }
        if (state.holds !== prev.holds) {
            const slots = $$('.card-slot');
            const holdBtns = $$('.cab-hold');
            slots.forEach((slot, i) => {
                slot.classList.toggle('held', state.holds.includes(i));
            });
            holdBtns.forEach((btn, i) => {
                btn.classList.toggle('active', state.holds.includes(i));
            });
            if (window.CabinetStage) {
                for (let i = 0; i < 5; i++) CabinetStage.setHold(i, state.holds.includes(i));
            }
            updateIdleOverlayVisibility();
        }
        if (state.doubleUpState !== prev.doubleUpState) {
            updateDoubleUpInfoPanel();
        }
    });
}

async function reconcileCabinetFromServer() {
    if (!token) return true;
    if (window.doubleUpRecovery) {
        const recovery = window.doubleUpRecovery;
        if (recovery.timer) {
            clearTimeout(recovery.timer);
            recovery.timer = null;
        }
        recovery.attempts = 0;
        return await runSingleDoubleUpRecoveryAttempt(recovery);
    }
    if (!isHubConnected()) {
        const connected = await setupSignalR({ manageBanner: false });
        if (!connected) return false;
    }
    if (machineId > 0) {
        if (!machineJoined) {
            if (isSpectatorMode) await joinMachineAsSpectator(machineId);
            else await joinMachine(machineId);
        }
        const restored = await fetchAndRestoreFromSnapshot();
        // When an animation is mid-flight, receiveCabinetSnapshot defers the authoritative snapshot
        // into _deferredCabinetSnapshot to flush safely on completion; treat that as reconciled.
        if (!restored && !(_isPresentationBusy() && _deferredCabinetSnapshot)) return false;
    }
    return true;
}

if (window.CabinetSyncState && typeof window.CabinetSyncState.setDefaultRetryHandler === 'function') {
    window.CabinetSyncState.setDefaultRetryHandler(reconcileCabinetFromServer);
}
if (window.CabinetSyncState && typeof window.CabinetSyncState.subscribe === 'function') {
    window.CabinetSyncState.subscribe(() => {
        if (typeof syncCabinetA11yHud === 'function') syncCabinetA11yHud();
    });
}

function showNetworkErrorBanner(message, retryFn) {
    lastNetworkError = message;
    if (window.CabinetSyncState) {
        const wrappedRetry = typeof retryFn === 'function'
            ? async () => {
                if (retryFn === setupSignalR) {
                    return await reconcileCabinetFromServer();
                }
                const res = await retryFn();
                if (res === false) return false;
                return true;
            }
            : reconcileCabinetFromServer;
        window.CabinetSyncState.scheduleRetry(wrappedRetry, message || 'Connection interrupted', { offline: !isOnline });
        return;
    }
    let banner = document.getElementById('network-error-banner');
    if (!banner) {
        banner = document.createElement('div');
        banner.id = 'network-error-banner';
        banner.className = 'network-error-banner';
        banner.innerHTML = '<span class="network-error-text"></span>';
        (document.getElementById('cabinet-viewport') || document.body).appendChild(banner);
    }
    banner.querySelector('.network-error-text').textContent = message || 'OFFLINE';
    banner.style.display = 'flex';
}

function hideNetworkErrorBanner() {
    const banner = document.getElementById('network-error-banner');
    if (banner) banner.style.display = 'none';
    lastNetworkError = null;
    if (window.CabinetSyncState) {
        window.CabinetSyncState.setState('ready');
    }
}

function showOfflineBanner() {
    let banner = document.getElementById('offline-banner');
    if (!banner) {
        banner = document.createElement('div');
        banner.id = 'offline-banner';
        banner.className = 'offline-banner';
        banner.textContent = '⚠ OFFLINE — Waiting for connection...';
        document.body.appendChild(banner);
    }
    banner.style.display = 'block';
}

function hideOfflineBanner() {
    const banner = document.getElementById('offline-banner');
    if (banner) banner.style.display = 'none';
    showMessage('RECONNECTED');
}

function startHeartbeat() {
    stopHeartbeat();
    heartbeatInterval = setInterval(() => {
        if (isHubConnected() && machineId > 0) {
            invokeHub('Heartbeat').catch(() => {});
        }
    }, (window.GAME_CONFIG?.timing?.heartbeatMs || 15000));
}

function stopHeartbeat() {
    if (heartbeatInterval) {
        clearInterval(heartbeatInterval);
        heartbeatInterval = null;
    }
}

function normalizeLuckyMultiplier(value, fallback = 1) {
    const next = Number(value);
    if (Number.isFinite(next) && next > 1) {
        return Math.floor(next);
    }
    return fallback;
}

function normalizeHandRank(value) {
    const text = String(value || '').trim();
    if (!text || text === 'Nothing' || text === 'None') {
        return null;
    }

    return text.replace(/\s+/g, '');
}

function resetDoubleUpAwardState() {
    duHighlightHandRank = null;
    duBoardBonusAmount = 0;
    duCurrentBonusAmount = 0;
    duSlotIndex = 0;
}

function applyDoubleUpInfoCopy() {
    const labelEl = document.getElementById('du-label');
    const aceEl = document.getElementById('du-ace-info');
    const guessEl = document.getElementById('du-guess-info');
    const luckyEl = document.getElementById('du-lucky-info');

    if (labelEl) labelEl.textContent = DU_LABEL_TEXT;
    if (aceEl) aceEl.textContent = DU_ACE_RULE_TEXT;
    if (guessEl) guessEl.textContent = DU_GUESS_RULE_TEXT;
    if (luckyEl) luckyEl.textContent = DU_LUCKY_RULE_TEXT;
}

function updateDoubleUpInfoPanel() {
    applyDoubleUpInfoCopy();

    const panel = document.getElementById('du-info-panel');
    const luckyEl = document.getElementById('du-lucky-info');
    const buyingEl = document.getElementById('du-buying-info');
    const isLuckyActive = Boolean(duIsNoLoseActive);
    const banner = document.getElementById('lucky5-banner');
    const status = isLuckyActive ? 'LUCKY5 IS ACTIVE' : '';
    if (banner && banner.textContent !== status) banner.textContent = status;

    if (panel) {
        panel.classList.toggle('lucky5-active', isLuckyActive);
    }

    if (luckyEl) {
        luckyEl.classList.toggle('is-active', isLuckyActive);
    }

    if (buyingEl) {
        const luckySuffix = isLuckyActive
            ? duLuckyMultiplier > 1
                ? ` • x${duLuckyMultiplier} ${DU_ACTIVE_SUFFIX}`
                : ` • ${DU_ACTIVE_SUFFIX}`
            : '';
        buyingEl.textContent = `${DU_BUYING_RULE_TEXT}${luckySuffix}`;
    }
}

function syncDoubleUpPanelState(source, { preserveMultiplier = false } = {}) {
    duRoundIndex = Number(source?.currentRoundIndex || 0);
    duSwitchesRemaining = Number(source?.switchesRemaining || 0);
    duIsNoLoseActive = Boolean(source?.isLucky5Active || source?.isNoLoseActive);
    duHighlightHandRank = normalizeHandRank(source?.boardHandRank);
    duBoardBonusAmount = Number(source?.boardBonusAmount || 0);
    duCurrentBonusAmount = Number(source?.currentBonusAmount || 0);
    duSlotIndex = Number(source?.slotIndex || 0);

    if (duIsNoLoseActive) {
        const fallbackMultiplier = preserveMultiplier ? duLuckyMultiplier : 1;
        duLuckyMultiplier = normalizeLuckyMultiplier(source?.luckyMultiplier, fallbackMultiplier);
    } else {
        duLuckyMultiplier = 1;
    }

    updateDoubleUpInfoPanel();
}

function resetDoubleUpPanelState() {
    duRoundIndex = 0;
    duSwitchesRemaining = 0;
    duIsNoLoseActive = false;
    duLuckyMultiplier = 1;
    resetDoubleUpAwardState();
    updateDoubleUpInfoPanel();
}

function getLuckyActiveBannerText() {
    const variant = VARIANT_NAME.toUpperCase();
    const multiplierSuffix = duLuckyMultiplier > 1 ? ` X${duLuckyMultiplier}` : '';
    return `5\u2660 ${variant}${multiplierSuffix} ${DU_ACTIVE_SUFFIX}`;
}

function canStartDoubleUpFromWin() {
    return gameState === 'win' && roundDoubleUpAvailable && winAmount > 0 && !duSessionStarted;
}

// Game-state authoritative double-up check. Distinct from the global
// isDoubleUpMode() exported by cabinet-stage-vnext.js (UI-stage flag, which
// loads after this file and would shadow a same-named declaration here).
function isDoubleUpSessionActive() {
    return gameState === 'doubleup' || gameState === 'du-waiting' || duSessionStarted;
}

function showWinActionMessage() {
    if (winAmount <= 0) {
        return;
    }

    if (roundDoubleUpAvailable) {
        showMessage(`WIN: ${formatNum(winAmount)} - DOUBLE UP`, 'win');
        return;
    }

    if (takeHalfUsedThisStep) {
        showMessage(`WIN: ${formatNum(winAmount)} - TAKE SCORE`, 'win');
        return;
    }

    showMessage(`WIN: ${formatNum(winAmount)} - TAKE SCORE OR TAKE HALF`, 'win');
}

function updateWinIndicator(amount) {
    const el = $('#win-indicator');
    if (!el) return;
    if (amount > 0) {
        el.textContent = `WIN ${formatNum(amount)}`;
        el.classList.add('growing');
        window.CabinetClock.delayMs(500, () => el.classList.remove('growing'));
    } else {
        el.textContent = '';
    }
}

function updatePaytable(activeHand) {
    const highlightHand = gameState === 'doubleup'
        ? (duHighlightHandRank || normalizeHandRank(activeHand) || currentHandRank)
        : normalizeHandRank(activeHand);
    const highlightAmount = gameState === 'doubleup'
        ? (winAmount > 0 ? winAmount : duBoardBonusAmount)
        : (gameState === 'win' && winAmount > 0 ? winAmount : 0);
    const highlightClass = gameState === 'doubleup' ? 'du-highlight' : 'active';

    if (typeof PaytableCanvas !== 'undefined') {
        PaytableCanvas.setBet(currentBet);
        PaytableCanvas.setHighlight(highlightHand, highlightAmount);
    }

    $$('.pay-row').forEach(row => {
        const hand = row.dataset.hand;
        const mult = parseInt(row.querySelector('.pay-amount').dataset.mult) || 0;
        const payAmountEl = row.querySelector('.pay-amount');
        payAmountEl.textContent = formatNum(mult * currentBet);
        row.classList.remove('active', 'du-highlight');
        if (highlightHand && hand === highlightHand) {
            row.classList.add(highlightClass);
            if (highlightAmount > 0) {
                payAmountEl.textContent = formatNum(highlightAmount);
                // Set the DU multiplier data attribute (Bug #9):
                // The base paytable value (mult * currentBet) doubles with each
                // HI/LO win. Show "×N" prefix so the player sees how many wins
                // they've stacked. AI9 reference: 2 → 4 → 8 → 16...
                if (gameState === 'doubleup' && mult > 0 && currentBet > 0) {
                    const baseValue = mult * currentBet;
                    const multiplier = Math.max(1, Math.round(highlightAmount / baseValue));
                    payAmountEl.dataset.duMultiplier = multiplier;
                } else {
                    delete payAmountEl.dataset.duMultiplier;
                }
            } else {
                delete payAmountEl.dataset.duMultiplier;
            }
        } else {
            delete payAmountEl.dataset.duMultiplier;
        }
    });
}

function highlightPaytableDU(handRank, amount) {
    duHighlightHandRank = normalizeHandRank(handRank);
    updatePaytable(currentHandRank);
}

// ── 8. JACKPOT & PAYTABLE ───────────────────────────────────────────────
function updateJackpotDisplay(jp) {
    const prevJackpots = jackpots ? { ...jackpots } : null;
    if (jp) {
        jackpots = jp;
        if (jp.fullHouseRank) jackpotRank = jp.fullHouseRank;
        if (jp.activeFourOfAKindSlot !== undefined) active4kSlot = jp.activeFourOfAKindSlot;
    }
    if (!jackpots) return;
    if (window.CabinetPace) CabinetPace.animateJackpotCounters(jackpots, prevJackpots);

    // Machine-info-block jackpot counters: 4K-A, SF, 4K-B plus a dedicated FH meter.
    const jpA = document.querySelector('#jp-counter-a .jp-cval');
    const jpFh = document.querySelector('#jp-counter-fh .jp-cval');
    const jpCenter = document.querySelector('#jp-counter-center .jp-cval');
    const jpB = document.querySelector('#jp-counter-b .jp-cval');
    if (jpA) jpA.textContent = formatNum(jackpots.fourOfAKindA || 0);
    if (jpFh) jpFh.textContent = formatNum(jackpots.fullHouse || 0);
    if (jpCenter) jpCenter.textContent = formatNum(jackpots.straightFlush || 0);
    if (jpB) jpB.textContent = formatNum(jackpots.fourOfAKindB || 0);

    machineSerial = jackpots.machineSerial || 0;
    machineSerie = jackpots.machineSerie || 0;
    machineKent = jackpots.machineKent || 0;

    const serialEl = document.getElementById('mi-serial');
    if (serialEl) {
        serialEl.textContent = String(machineSerial || 0);
    }

    const serieEl = document.getElementById('mi-serie');
    if (serieEl) {
        serieEl.textContent = String(machineSerie || 0);
    }

    // Also update the du-info-panel serie value
    const duSerieEl = document.getElementById('du-serie-value');
    if (duSerieEl) {
        duSerieEl.textContent = String(machineSerie || 0);
    }

    const kentEl = document.getElementById('mi-kent');
    if (kentEl) {
        kentEl.textContent = String(machineKent || 0);
    }

    // Update Full House rank display (jackpot-selected highlight on paytable)
    const rankEl = document.getElementById('jp-fh-rank');
    if (rankEl) rankEl.textContent = RANK_NAMES[jackpotRank] || 'A';
    updateJackpotSelectedRow();
    updateActive4kHighlight();
    if (gameState === 'idle') {
        showIdleTitle();
    }

    // Legacy jackpot bar (if elements exist)
    const el4kA = document.getElementById('jp-4k-a-val');
    const el4kB = document.getElementById('jp-4k-b-val');
    const elFh = document.getElementById('jp-fh-val');
    const elSf = document.getElementById('jp-sf-val');
    if (el4kA) el4kA.textContent = formatNum(jackpots.fourOfAKindA || 0);
    if (el4kB) el4kB.textContent = formatNum(jackpots.fourOfAKindB || 0);
    if (elFh) elFh.textContent = formatNum(jackpots.fullHouse || 0);
    if (elSf) elSf.textContent = formatNum(jackpots.straightFlush || 0);
}

function updateActive4kHighlight() {
    document.querySelectorAll('[data-jackpot-slot^="4k-"]').forEach(node => {
        node.classList.remove('jp-active');
    });
    const activeCounter = document.querySelector(active4kSlot === 0
        ? '[data-jackpot-slot="4k-a"]'
        : '[data-jackpot-slot="4k-b"]');
    if (activeCounter) activeCounter.classList.add('jp-active');

    const starA = document.getElementById('jp-star-a');
    const starB = document.getElementById('jp-star-b');
    if (starA) starA.style.display = active4kSlot === 0 ? 'inline' : 'none';
    if (starB) starB.style.display = active4kSlot === 1 ? 'inline' : 'none';
}

function updateJackpotSelectedRow() {
    // Show solid box around the Full House row (FH jackpot rank is selected there).
    document.querySelectorAll('.pay-row').forEach(row => row.classList.remove('jackpot-selected'));
    const fhRow = document.querySelector('.pay-row.fh');
    if (fhRow) fhRow.classList.add('jackpot-selected');
}



function getFourOfAKindSlotTag(handRank = currentHandRank) {
    if (handRank !== 'FourOfAKind') {
        return '';
    }

    if (active4kSlot === 0) {
        return 'A';
    }

    if (active4kSlot === 1) {
        return 'B';
    }

    return '';
}

function updateWinAmountDisplay(amount, slotTag) {
    const valEl = document.getElementById('win-amount-value');
    const tagEl = document.getElementById('win-slot-tag');
    const container = document.getElementById('win-amount-display');
    const showSlotTag = slotTag === 'A' || slotTag === 'B';
    if (!valEl || !container) return;
    if (amount > 0) {
        valEl.textContent = formatNum(amount);
        if (tagEl) tagEl.textContent = showSlotTag ? slotTag : '';
        container.classList.add('visible');
    } else {
        valEl.textContent = '';
        if (tagEl) tagEl.textContent = '';
        container.classList.remove('visible');
    }
}

function updateBonusBar(handRank, jackpotWon) {
    const el = document.getElementById('bonus-text');
    const handTextEl = document.getElementById('bonus-hand-text');
    if (jackpotWon > 0) {
        const slotTag = getFourOfAKindSlotTag(handRank);
        const handLabel = handRank === 'FullHouse'
            ? `FH ${RANK_NAMES[jackpotRank] || 'A'}`
            : handRank === 'FourOfAKind' && slotTag
                ? `4K ${slotTag}`
                : HAND_DISPLAY[handRank] || 'JACKPOT';
        const jackpotMessage = `${handLabel} JACKPOT WON`;
        if (el) el.textContent = jackpotMessage;
    } else if (handRank && JACKPOT_HANDS.includes(handRank)) {
        const msg = handRank === 'FullHouse'
            ? `FH ${RANK_NAMES[jackpotRank]} JACKPOT`
            : `${HAND_DISPLAY[handRank]} JACKPOT`;
        if (el) el.textContent = msg;
    } else {
        if (el) el.textContent = '';
    }
}

function cardImagePath(card) {
 if (hasCabinetStage() && typeof CabinetStage.resolveCardFaceSrc === 'function') {
 return CabinetStage.resolveCardFaceSrc(card);
 }
    if (window.CabinetImageCache && typeof window.CabinetImageCache.getCardSrc === 'function') {
        return window.CabinetImageCache.getCardSrc(card?.code || 'BACK');
    }
    if (!card || !card.code) return CARD_BACK_SRC;
    return window.Lucky5HQ.cardAssetUrl(`cards/${card.code}.png`);
}

function fullHouseSelectorCode(rank = jackpotRank) {
    return `${RANK_NAMES[rank] || 'A'}S`;
}

function canAdjustJackpotRank() {
    return gameState === 'idle' && jackpotRankArmed;
}

// ── Idle overlay management ────────────────────────────────────────────────
let idleOverlayTimer = null;
let idleOverlayVisible = false;

function clearIdleOverlayTimer() {
    if (idleOverlayTimer) {
        if (typeof idleOverlayTimer === 'function') {
            idleOverlayTimer();
        } else {
            clearTimeout(idleOverlayTimer);
        }
        idleOverlayTimer = null;
    }
}

function showIdleOverlay() {
    const overlay = $('#idle-overlay');
    if (overlay && !idleOverlayVisible) {
        overlay.classList.add('visible');
        idleOverlayVisible = true;
    }
}

function hideIdleOverlay() {
    const overlay = $('#idle-overlay');
    if (overlay && idleOverlayVisible) {
        overlay.classList.remove('visible');
        idleOverlayVisible = false;
    }
}

function scheduleIdleSelectorReveal(onReveal) {
    clearIdleOverlayTimer();

    const holdMs = Math.max(
        0,
        Number(T.idleTitleHoldMs ?? T.idleOverlayAppearMs ?? 2200) || 0
    );

    idleOverlayTimer = window.CabinetClock.delayMs(holdMs, () => {
        if (gameState === 'idle' && holdIndexes.size === 0 && !isDoubleUpSessionActive()) {
            hideIdleOverlay();
            if (typeof onReveal === 'function') {
                onReveal();
            }
        }
    });
}

function updateIdleOverlayVisibility() {
    if (gameState !== 'idle' || holdIndexes.size > 0 || isDoubleUpSessionActive()) {
        hideIdleOverlay();
        clearIdleOverlayTimer();
    }
}

function showIdleTitle(animateSelector = false) {
    const area = $('#card-area');
    area.innerHTML = '';
    area.classList.remove('du-mode');
    const selector = document.createElement('div');
    selector.className = 'idle-selector';
    const card = document.createElement('div');
    card.className = 'idle-selector-card';
    
    if (!animateSelector) {
        card.innerHTML = CabinetStage.renderDomCard('AD');
        selector.appendChild(card);
        area.appendChild(selector);
        selector.style.visibility = 'visible';
        showIdleOverlay();
        scheduleIdleSelectorReveal(() => {
            if (!area.contains(selector)) {
                return;
            }
            card.innerHTML = CabinetStage.renderDomCard(fullHouseSelectorCode());
            card.classList.remove('is-flipping');
            void card.offsetWidth;
            card.classList.add('is-flipping');
        });
    } else {
        card.innerHTML = CabinetStage.renderDomCard(fullHouseSelectorCode());
        card.classList.add('is-flipping');
        selector.appendChild(card);
        area.appendChild(selector);
        hideIdleOverlay();
        clearIdleOverlayTimer();
    }
}

function hideIdleTitle() {
    const area = $('#card-area');
    area.innerHTML = '';
    hideIdleOverlay();
    clearIdleOverlayTimer();
}

// ── 6. RENDERING ─────────────────────────────────────────────────────────
function renderCards(cardData, animate) {
 if (hasCabinetStage()) {
 const normalizedCards = Array.isArray(cardData) ? cardData : [];
 if (animate) {
 CabinetStage.dealCards(normalizedCards);
 return;
 }
 CabinetStage.renderHand(normalizedCards, holdIndexes);
 return;
 }

 const area = $('#card-area');
    area.innerHTML = '';
    area.classList.remove('du-mode');
    for (let i = 0; i < 5; i++) {
        const slot = document.createElement('div');
        slot.className = 'card-slot';
        slot.dataset.slot = i;
        if (holdIndexes.has(i)) slot.classList.add('held');

        // All animation is now handled by cabinet-stage-vnext.js.
        // Legacy fallback renders cards immediately with no animation.

        const badge = document.createElement('div');
        badge.className = 'hold-badge';
        badge.textContent = 'HOLD';

        const cardImg = document.createElement('div');
        cardImg.className = 'card-face';
        cardImg.innerHTML = `<img src="${cardImagePath(cardData[i])}" alt="card">`;

        slot.appendChild(cardImg);
        slot.appendChild(badge);

        area.appendChild(slot);
    }
}

function flashWinCards() {
    $$('.card-slot').forEach(slot => slot.classList.add('winning'));
}

async function toggleHold(index) {
    await setConfirmedHolds(() => {
        if (window.CabinetCommandState?.holds && roundId && window.CabinetCommandState.holds.getState().roundId === roundId) {
            return new Set(window.CabinetCommandState.holds.computeManualToggle(index));
        }
        const next = new Set(holdIndexes);
        if (!next.delete(index)) next.add(index);
        return next;
    });
}

function cycleJackpotRank() {
    if (cabinetInputsLocked() || !canAdjustJackpotRank()) return;
    const nextRank = jackpotRank >= 14 ? 2 : jackpotRank + 1;
    submitCabinetCommand('jackpot_rank_change', { rank: nextRank }, true)
        .then(snapshot => {
            if (snapshot) receiveCabinetSnapshot(snapshot);
            const elRank = $('#jp-fh-rank');
            if (elRank) elRank.textContent = RANK_NAMES[jackpotRank] || 'A';
            updateBonusHandText();
            showIdleTitle(true);
        })
        .catch(error => {
            if (error?.definitive && error?.data?.snapshot) receiveCabinetSnapshot(error.data.snapshot);
            showMessage(error?.message || 'RANK CHANGE FAILED', 'lose');
        });
}

function getEffectiveHoldIndexes() {
    if (window.CabinetCommandState?.holds && roundId && window.CabinetCommandState.holds.getState().roundId === roundId) {
        return window.CabinetCommandState.holds.getEffectiveHolds();
    }
    return Array.from(holdIndexes).sort((a, b) => a - b);
}

function explainCurrentBetRequirement() {
    const machine = Array.isArray(machines) ? machines.find(m => m.id === machineId) : null;
    if (window.CabinetCommandState?.explainManualBetRequirement) {
        return window.CabinetCommandState.explainManualBetRequirement({
            balance,
            reservedStake,
            reservationId,
            repeatStake,
            lastPlayedStake,
            minBet: machine?.minBet || 0,
            machineClosed: isMachineClosedForUi()
        });
    }
    if (reservationId && reservedStake > 0) return { required: false, code: 'RESERVATION_ACTIVE', message: 'PRESS DEAL OR CANCEL' };
    if (repeatStake > 0) return { required: false, code: 'REPEAT_ELIGIBLE', message: 'PRESS DEAL TO REPEAT' };
    return { required: true, code: 'NO_ACTIVE_BET', message: 'PLACE YOUR BET' };
}

function idleStakePrompt() {
    return explainCurrentBetRequirement().message;
}

function cabinetInputsLocked() {
    return (typeof _initializingCabinet !== 'undefined' && _initializingCabinet)
        || cabinetModalOpen || cabinetDeparturePending || holdInputRecovery
        || takeScoreAnimating || window.doubleUpRecovery || isSpectatorMode || _cabinetCommandBusy
        || betRampRunning || _stageAnimations > 0 || _actionLock || jackpotDrainActive;
}

function updateCardHoldControls(locked) {
    $$('#card-area .card-slot').forEach(slot => {
        const index = Number(slot.dataset.slot);
        const code = cards[index]?.code?.toUpperCase();
        if (gameState !== 'hold' || isSpectatorMode || !code) {
            ['role', 'tabindex', 'aria-disabled', 'aria-pressed', 'aria-label'].forEach(attr => slot.removeAttribute(attr));
            return;
        }

        const face = /^(10|[2-9TJQKA])([CDHS])$/.exec(code);
        let label = `Hold card ${index + 1}`;
        if (face) {
            const [, rankCode, suitCode] = face;
            const rank = { A: 'ace', K: 'king', Q: 'queen', J: 'jack', T: '10' }[rankCode] || rankCode;
            const suit = { C: 'clubs', D: 'diamonds', H: 'hearts', S: 'spades' }[suitCode];
            label += `, ${rank} of ${suit}`;
        } else if (code === 'JOKERW') {
            label += ', joker';
        }
        slot.setAttribute('role', 'button');
        slot.tabIndex = locked ? -1 : 0;
        slot.setAttribute('aria-disabled', String(Boolean(locked)));
        slot.setAttribute('aria-pressed', String(holdIndexes.has(index)));
        slot.setAttribute('aria-label', label);
    });
}

function activateCardHold(event) {
    const slot = event.target.closest('.card-slot[role="button"]');
    if (!slot) return;
    if (event.type === 'keydown') {
        if (event.key !== 'Enter' && event.key !== ' ') return;
        event.preventDefault();
        if (event.repeat) return;
    }
    if (gameState !== 'hold' || cabinetInputsLocked()) return;

    const index = Number(slot.dataset.slot);
    const activeRoundId = roundId;
    const activate = () => {
        if (slot.isConnected && activeRoundId === roundId) toggleHold(index);
    };
    if (window.CabinetInput) window.CabinetInput.trigger(`cab-hold-${index}`, activate);
    else activate();
}

function setButtonStates() {
    const betBtn = $('#btn-bet');
    const dealBtn = $('#btn-deal');
    const cancelBtn = $('#btn-cancel');
    const holdBtns = $$('.cab-hold');
    const bigBtn = $('#btn-big');
    const smallBtn = $('#btn-small');
    const takeScoreBtn = $('#btn-take-score');
    const takeHalfBtn = $('#btn-take-half');

    const locked = cabinetInputsLocked();
    updateCardHoldControls(locked);

    const applyDisabledMeta = (btn, enabled, reason) => {
        if (!btn) return;
        btn.disabled = !enabled;
        if (!enabled && reason) {
            btn.dataset.disabledReason = reason;
            btn.title = reason;
        } else {
            delete btn.dataset.disabledReason;
            btn.title = '';
        }
    };

    if (window.CabinetCommandState?.deriveButtonStates) {
        const machine = Array.isArray(machines) ? machines.find(m => m.id === machineId) : null;
        const lockReason = (typeof _initializingCabinet !== 'undefined' && _initializingCabinet) ? 'SYNCING CABINET'
            : _cabinetCommandBusy ? 'COMMAND IN PROGRESS'
                : (holdInputRecovery || window.doubleUpRecovery) ? 'SYNCING CABINET'
                    : isSpectatorMode ? 'SPECTATOR MODE'
                        : cabinetDeparturePending ? 'LEAVING CABINET'
                            : cabinetModalOpen ? 'DIALOG OPEN'
                                : 'ANIMATION IN PROGRESS';
        const derived = window.CabinetCommandState.deriveButtonStates({
            locked,
            lockReason,
            machineClosed: isMachineClosedForUi(),
            gameState,
            balance,
            reservationId,
            reservedStake,
            repeatStake,
            lastPlayedStake,
            minBet: machine?.minBet || 0,
            canStartDoubleUp: canStartDoubleUpFromWin(),
            duSwitchesRemaining,
            winAmount,
            takeHalfEnabledByRules: Boolean(GAME_RULES.doubleUpTakeHalfEnabled),
            takeHalfUsedThisStep,
            canAdjustJackpotRank: canAdjustJackpotRank()
        });
        applyDisabledMeta(betBtn, derived.bet.enabled, derived.bet.reason);
        betBtn?.classList.toggle('is-switch', derived.bet.isSwitch);
        applyDisabledMeta(dealBtn, derived.deal.enabled, derived.deal.reason);
        applyDisabledMeta(cancelBtn, derived.cancel.enabled, derived.cancel.reason);
        applyDisabledMeta(bigBtn, derived.big.enabled, derived.big.reason);
        applyDisabledMeta(smallBtn, derived.small.enabled, derived.small.reason);
        applyDisabledMeta(takeScoreBtn, derived.takeScore.enabled, derived.takeScore.reason);
        applyDisabledMeta(takeHalfBtn, derived.takeHalf.enabled, derived.takeHalf.reason);
        holdBtns.forEach((btn, i) => {
            const h = derived.holds[i] || { enabled: false, fhTarget: false, reason: '' };
            applyDisabledMeta(btn, h.enabled, h.reason);
            if (i === 0) {
                btn.classList.toggle('fh-target', h.fhTarget);
                if (h.fhTarget) {
                    btn.removeAttribute('aria-pressed');
                    btn.setAttribute('aria-label', 'Select Full House jackpot rank');
                } else {
                    btn.setAttribute('aria-label', 'Hold slot 1');
                    btn.setAttribute('aria-pressed', String(btn.classList.contains('active')));
                }
            }
        });
        syncCabinetA11yHud();
        return;
    }

    if (locked) {
        betBtn.disabled = true;
        dealBtn.disabled = true;
        cancelBtn.disabled = true;
        bigBtn.disabled = true;
        smallBtn.disabled = true;
        takeScoreBtn.disabled = true;
        takeHalfBtn.disabled = true;
        holdBtns.forEach(btn => btn.disabled = true);
        return;
    }

    const machineClosed = isMachineClosedForUi();
    const isDoubleUp = gameState === 'doubleup';

    // BET button doubles as SWITCH during Double Up
    if (isDoubleUp) {
        betBtn.disabled = duSwitchesRemaining <= 0 || machineClosed;
        betBtn.classList.add('is-switch');
    } else {
        betBtn.disabled = gameState !== 'idle' || machineClosed;
        betBtn.classList.remove('is-switch');
    }

    const betReady = (Boolean(reservationId) && reservedStake > 0) || repeatStake > 0;
    dealBtn.disabled = !_recoveryClickAvailable && (!(gameState === 'idle' && betReady || gameState === 'hold') || machineClosed);
    cancelBtn.disabled = gameState !== 'hold' && !(gameState === 'idle' && reservationId);
    bigBtn.disabled = !(isDoubleUp || canStartDoubleUpFromWin());
    smallBtn.disabled = !(isDoubleUp || canStartDoubleUpFromWin());
    takeScoreBtn.disabled = !(gameState === 'win' || isDoubleUp);
    takeHalfBtn.disabled = !GAME_RULES.doubleUpTakeHalfEnabled || !(gameState === 'win' || isDoubleUp)
        || winAmount <= 1 || takeHalfUsedThisStep;

    holdBtns.forEach((btn, i) => {
        if (i === 0 && canAdjustJackpotRank()) {
            btn.disabled = false;
        } else {
            btn.disabled = gameState !== 'hold';
        }
        // Visual affordance: the first hold button doubles as the
        // Full-House jackpot rank cycler during idle+armed state. Tag it
        // with .fh-target so its visible and accessible label becomes FH.
        if (i === 0) {
            const adjustingJackpotRank = canAdjustJackpotRank();
            btn.classList.toggle('fh-target', adjustingJackpotRank);
            if (adjustingJackpotRank) {
                btn.removeAttribute('aria-pressed');
                btn.setAttribute('aria-label', 'Select Full House jackpot rank');
            } else {
                btn.setAttribute('aria-label', 'Hold slot 1');
                btn.setAttribute('aria-pressed', String(btn.classList.contains('active')));
            }
        }
    });
}

let betRampRunning = false;

async function doBet() {
    if (gameState === 'doubleup') { await doSwitchDealer(); return; }
    if (gameState !== 'idle' || betRampRunning || _stageAnimations > 0 || _actionLock || _cabinetCommandBusy) return;
    if (!machineJoined) {
        if (!isHubConnected()) {
            try { await setupSignalR(); } catch (_) {}
        }
        await joinMachine(machineId);
        if (!machineJoined) {
            console.warn('Machine join unavailable; continuing without realtime sync.');
        }
    }
    const machine = machines.find(m => m.id === machineId);
    if (!machine) return;
    betRampRunning = true;
    if (window.CabinetState) CabinetState.setPresentationLocked(true);
    setButtonStates();
    try {
        // Resolve an ambiguous previous action before creating another transaction.
        if (_pendingCabinetCommand || sessionStorage.getItem(pendingCommandStorageKey())) {
            await recoverPendingCabinetCommand();
            await fetchAndRestoreFromSnapshot();
            if (gameState !== 'idle') return;
        }
        const step = machine.betIncrement || GAME_RULES.betStep;
        const ramp = !reservationId;
        const funded = balance + reservedStake;
        if (funded < 1) throw new Error('CASH IN TO PLACE A BET');
        const firstStake = Math.min(Math.floor(funded), machine.minBet);
        const target = ramp || reservedStake >= machine.maxBet
            ? firstStake
            : Math.min(reservedStake + step, machine.maxBet);
        if (target > funded) throw new Error('NOT ENOUGH MACHINE CREDITS FOR NEXT BET');
        // Keep the last stake in the meter until the next reservation is accepted.
        const snapshot = await submitCabinetCommand('reserve_stake', { bet_amount: target });
        // Credits and reservation are confirmed before the cosmetic stake ramp.
        const confirmed = reservedStake;
        if (ramp) {
            const maxSteps = T.betRampMaxSteps || 12;
            const tickFrames = T.betRampTickFrames || 3;
            const displayStep = Math.max(1, step) * Math.ceil(confirmed / (Math.max(1, step) * maxSteps));
            for (let value = displayStep; value < confirmed; value += displayStep) {
                currentBet = value;
                playPress();
                updateStakeDisplay();
                updatePaytable();
                await new Promise(resolve => {
                    if (window.CabinetClock) {
                        CabinetClock.delayTicks(tickFrames, resolve);
                    } else {
                        setTimeout(resolve, tickFrames * 1000 / 60);
                    }
                });
            }
        }
        currentBet = confirmed;
        applyCabinetSnapshot(snapshot);
        playPress();
        updateBonusHandText();
        showMessage('PRESS DEAL OR CANCEL');
    } catch (error) {
        if (error.definitive && error.data?.snapshot) {
            // Queue authoritative snapshot so finally() flushes full phase/round convergence once betRampRunning clears.
            _deferredCabinetSnapshot = normalizeApiPayload(error.data.snapshot);
        }
        showMessage(error.message, 'lose');
    } finally {
        betRampRunning = false;
        if (window.CabinetState) CabinetState.setPresentationLocked(false);
        currentBet = reservedStake || lastPlayedStake;
        updateStakeDisplay();
        updatePaytable();
        setButtonStates();
        _flushDeferredServerSnapshot();
    }
}

async function doSwitchDealer() {
    if (_actionLock || jackpotDrainActive) return;
    if (gameState !== 'doubleup' || duSwitchesRemaining <= 0) return;
    _actionLock = true;
    try {
        if (window.CabinetState) CabinetState.setPresentationLocked(true);
        playPress();
        stopShuffle();
        const result = await playCabinetAction('double_up_switch', { round_id: roundId });
        _noteAppliedStateVersion(result);
        syncDoubleUpPanelState(result);
        winAmount = result.currentAmount;
        duDealerCard = result.dealerCard;

        duCardTrail = syncDoubleUpTrailFromServer(result.cardTrail, duDealerCard, duCardTrail);
        if ((!Array.isArray(duCardTrail) || duCardTrail.length === 0) && duDealerCard) {
            duCardTrail = [{ card: duDealerCard, label: 'DEALER' }];
        }

        const isLucky5 = result.status === 'Lucky5';
        if (isLucky5) {
            const flash = document.getElementById('lucky5-flash');
            if (flash) {
                flash.classList.remove('active');
                void flash.offsetWidth;
                flash.classList.add('active-quick');
            }
            // Wait for the quick flashes before revealing the 5S
            await new Promise(resolve => CabinetClock.delayTicks(T.duProtectedSwitchTicks || 30, resolve));
            if (flash) flash.classList.remove('active-quick');
            triggerLucky5Flash();
        }

        renderDoubleUpCards(duDealerCard, true, null, { pending: true });
        updatePaytable(currentHandRank);
        if (isLucky5) {
            showMessage(`${getLuckyActiveBannerText()}! WIN: ${formatNum(result.currentAmount)}`, 'win');
        } else {
            showMessage(`SWITCHED - WIN: ${formatNum(result.currentAmount)} (${duSwitchesRemaining} left)`, 'win');
        }
        setButtonStates();
    } catch (e) {
        showMessage(e.message, 'lose');
    } finally {
        _actionLock = false;
        if (window.CabinetState) CabinetState.setPresentationLocked(false);
        setButtonStates();
        _flushDeferredServerSnapshot();
    }
}

function clearLucky5Effects() {
    const flash = document.getElementById('lucky5-flash');
    if (flash) flash.classList.remove('active');

    const screen = document.getElementById('game-screen');
    if (screen) screen.classList.remove('lucky5-active');

    if (lucky5FlashResetTimer) {
        if (typeof lucky5FlashResetTimer === 'function') {
            lucky5FlashResetTimer();
        } else {
            clearTimeout(lucky5FlashResetTimer);
        }
        lucky5FlashResetTimer = null;
    }
}

function triggerLucky5Flash() {
    clearLucky5Effects();

    const flash = document.getElementById('lucky5-flash');
    if (flash) {
        void flash.offsetWidth;
        flash.classList.add('active');
    }

    if (hasCabinetStage()) CabinetStage.showLucky5Active();

    const screen = document.getElementById('game-screen');
    if (screen) {
        void screen.offsetWidth;
        screen.classList.add('lucky5-active');
        lucky5FlashResetTimer = window.CabinetClock.delayMs(T.lucky5FlashDurationMs, () => {
            screen.classList.remove('lucky5-active');
            lucky5FlashResetTimer = null;
        });
    }
}

function applyHeldIndexes(indexes) {
    const slots = $$('.card-slot');
    const holdBtns = $$('.cab-hold');
    holdBtns.forEach((button, i) => {
        const isHeld = indexes.includes(i);
        if (window.CabinetStage) {
            CabinetStage.setHold(i, isHeld);
        } else {
            slots[i]?.classList.toggle('held', isHeld);
            button.classList.toggle('active', isHeld);
        }
    });
}

function restoreRoundFromSnapshot(snapshot) {
    if (!snapshot) return;
    const wasHoldRecovery = holdNeedsSnapshot;

    const focusedCard = snapshot.roundId === roundId && document.activeElement?.matches('#card-area .card-slot[role="button"]')
        ? document.activeElement : null;
    stopShuffle();
    clearLucky5Effects();
    hideDuInfo();

    const phase = snapshot.phase;
    if (wasHoldRecovery && phase !== 'Dealt' && typeof _recoveryClickAvailable !== 'undefined') {
        _recoveryClickAvailable = true;
    }
    roundId = snapshot.roundId;
    currentBet = Number(snapshot.betAmount || currentBet);
    cards = Array.isArray(snapshot.cards) ? snapshot.cards : [];
    if (window.CabinetCommandState?.holds) {
        const holdState = window.CabinetCommandState.holds.applyAuthoritativeSnapshot(snapshot);
        advisedHolds = holdState.advisedHolds;
        userSelectedHolds = holdState.userSelectedHolds;
        holdIndexes = new Set(holdState.effectiveHolds);
    } else {
        advisedHolds = Array.isArray(snapshot.advisedHolds) ? [...snapshot.advisedHolds] : [];
        holdIndexes = new Set(Array.isArray(snapshot.heldIndexes) ? snapshot.heldIndexes : []);
    }
    currentHandRank = snapshot.handRank && snapshot.handRank !== 'Nothing' ? snapshot.handRank : null;
    roundDoubleUpAvailable = Boolean(snapshot.doubleUpAvailable);
    takeHalfUsedThisStep = Boolean(snapshot.takeHalfUsed);
    jackpotRankArmed = false;
    window.jackpotRankArmed = false;
    takeScoreAnimating = false;
    updateStakeDisplay();
    updatePaytable(currentHandRank);
    updateBonusBar(currentHandRank);

    if (typeof CabinetClientStores !== 'undefined') {
        CabinetClientStores.setGamePhase(phase === 'Dealt' ? 'hold' : phase === 'DoubleUp' ? 'doubleup' : 'idle');
        CabinetClientStores.setGameBet(currentBet);
        CabinetClientStores.setGameCards(cards);
        CabinetClientStores.setGameHolds(Array.from(holdIndexes));
        CabinetClientStores.setGameWinMeter(phase === 'Dealt' ? 0 : snapshot.pendingWinAmount || 0);
        if (snapshot.doubleUpSession) {
            const du = snapshot.doubleUpSession;
            CabinetClientStores.setGameDoubleUpState({
                dealerCard: du.dealerCard,
                currentAmount: du.currentAmount,
                switchesRemaining: du.switchesRemaining,
                isNoLoseActive: du.isNoLoseActive,
                luckyMultiplier: du.luckyMultiplier,
                trail: du.cardTrail,
                started: true
            });
        } else {
            CabinetClientStores.setGameDoubleUpState({
                dealerCard: null,
                currentAmount: 0,
                switchesRemaining: 0,
                isNoLoseActive: false,
                luckyMultiplier: 1,
                trail: [],
                started: false
            });
        }
    }

    if (phase === 'Dealt') {
        winAmount = 0;
        duSessionStarted = false;
        resetDoubleUpPanelState();
        duDealerCard = null;
        duCardTrail = [];
        duLastRenderedTrailLength = 0;
        gameState = 'hold';
        renderCards(cards, false);
        applyHeldIndexes(Array.from(holdIndexes));
        updateWinIndicator(0);
        updateWinAmountDisplay(0);
        showMessage('ROUND RESTORED - DRAW OR ADJUST');
        setButtonStates();
        if (focusedCard && !focusedCard.isConnected && !cabinetModalOpen && !cabinetDeparturePending && !isSpectatorMode) {
            $(`#card-area .card-slot[data-slot="${focusedCard.dataset.slot}"]`)?.focus({ preventScroll: true });
        }
        return;
    }

    if (phase === 'DoubleUp' && snapshot.doubleUpSession) {
        const duSnapshot = snapshot.doubleUpSession;
        winAmount = Number(duSnapshot.currentAmount || snapshot.pendingWinAmount || 0);
        duSessionStarted = true;
        duDealerCard = duSnapshot.dealerCard;
        syncDoubleUpPanelState(duSnapshot);
        duCardTrail = syncDoubleUpTrailFromServer(duSnapshot.cardTrail, duDealerCard, duCardTrail);
        if ((!Array.isArray(duCardTrail) || duCardTrail.length === 0) && duDealerCard) {
            duCardTrail = [{ card: duDealerCard, label: 'DEALER' }];
        }
        duLastRenderedTrailLength = 0;
        gameState = 'doubleup';
        showDuInfo();
        updateIdleOverlayVisibility();
        renderDoubleUpCards(duDealerCard, true, null, { pending: true });
        updateWinIndicator(winAmount);
        updateWinAmountDisplay(winAmount, getFourOfAKindSlotTag(currentHandRank));
        updatePaytable(currentHandRank);
        if (duIsNoLoseActive) {
            triggerLucky5Flash();
            showMessage(`${getLuckyActiveBannerText()}! DOUBLE UP: ${formatNum(winAmount)}`, 'win');
        } else {
            showMessage(`DOUBLE UP RESTORED - WIN: ${formatNum(winAmount)}`, 'win');
        }
        setButtonStates();
        return;
    }

    winAmount = Number(snapshot.pendingWinAmount || 0);
    duSessionStarted = false;
    resetDoubleUpPanelState();
    duDealerCard = null;
    duCardTrail = [];
    duLastRenderedTrailLength = 0;
    
    if (winAmount > 0) {
        gameState = 'win';
        renderCards(cards, false);
        updateWinIndicator(winAmount);
        updateWinAmountDisplay(winAmount, getFourOfAKindSlotTag(currentHandRank));
        showWinActionMessage();
    } else {
        gameState = 'idle';
        renderCards(cards, false);
        updateWinIndicator(0);
        updateWinAmountDisplay(0);
        showMessage(idleStakePrompt());
        CabinetClock.delayMs(T.postLossIdleTitleMs || 2500, () => {
            if (gameState === 'idle') showIdleTitle();
        });
    }
    
    setButtonStates();
}

// ── 9. ACTIONS ───────────────────────────────────────────────────────────
async function doDeal() {
    if (cabinetInputsLocked()) return;
    if (typeof _recoveryClickAvailable !== 'undefined' && _recoveryClickAvailable) {
        _recoveryClickAvailable = false;
        setButtonStates();
        return;
    }
    const holdRecoveryRequired = needsHoldRecovery();
    if (holdRecoveryRequired) {
        if (!await recoverHoldBeforeInput() || cabinetInputsLocked()) return;
    } else if (readPendingCabinetCommand()) {
        try {
            await recoverPendingCabinetCommand();
            await fetchAndRestoreFromSnapshot();
        } catch (error) {
            showMessage(error.message, 'lose');
        }
        return;
    }
    if (gameState === 'idle') {
        if (!machineJoined) {
            if (!isHubConnected()) {
                await setupSignalR();
            }
            await joinMachine(machineId);
            if (!machineJoined) {
                console.warn('Machine join unavailable; continuing without realtime sync.');
            }
        }
        const hasReservation = Boolean(reservationId) && reservedStake > 0;
        const stake = hasReservation ? reservedStake : repeatStake;
        if (stake <= 0) {
            const reason = typeof explainCurrentBetRequirement === 'function'
                ? explainCurrentBetRequirement().message
                : 'PLACE YOUR BET FIRST';
            showMessage(reason, 'lose');
            return;
        }
        playPress();
        gameState = 'dealing';
        const presentation = { revealing: false };
        _dealPresentation = presentation;
        if (window.CabinetState) CabinetState.setPresentationLocked(true);
        setButtonStates();
        showMessage('DEALING...');
        updateBonusBar(null);
        updateIdleOverlayVisibility();
        updateWinIndicator(0);
        hideDuInfo();
        hideIdleTitle();
        resetDoubleUpPanelState();
        duDealerCard = null;

        try {
            // Kick off / warm 52-card preload in parallel with the server DEAL command
            // so card faces are ready without ever blocking or deadlocking the visible deal.
            if (typeof ensureDeckPreloaded === 'function') {
                ensureDeckPreloaded().catch(() => {});
            }
            const isFastRepeatDeal = !hasReservation && repeatStake > 0;
            const payload = { bet_amount: stake, initialize_advised_holds: true };
            const snapshot = hasReservation
                ? await submitCabinetCommand('deal', { ...payload, reservation_id: reservationId })
                : await submitCabinetCommand('repeat_deal', payload);
            if (_dealPresentation !== presentation) return;
            const result = buildRoundSnapshotFromCabinetSnapshot(snapshot);
            if (!result || !Array.isArray(result.cards)) {
                throw new Error(`Deal response missing cards (keys: ${Object.keys(result || {}).join(',')})`);
            }
            roundId = result.roundId;
            lastPlayedStake = result.betAmount || currentBet;
            cards = result.cards;
            updateWinAmountDisplay(0);
            holdIndexes.clear();
            advisedHolds = [];
            userSelectedHolds = null;
            window.CabinetCommandState?.holds?.reset();
            $$('.cab-hold').forEach(btn => btn.classList.remove('active'));
            gameState = 'hold';

            const dealVersion = Number(readCabinetField(snapshot, 'stateVersion', 'state_version'));

            renderDealStage(cards, () => {
                // A newer snapshot can include an edit or CLEAR from another session during the reveal.
                if (gameState === 'hold' && roundId === result.roundId && clientStateVersion === dealVersion) {
                    if (_lastAppliedStateVersion < dealVersion) receiveCabinetSnapshot(snapshot);
                    const holdState = window.CabinetCommandState?.holds?.getState?.();
                    const advice = Array.isArray(result.advisedHolds) ? result.advisedHolds : undefined;
                    const autoHeld = Boolean(advice?.length)
                        && (holdState ? holdState.isUsingAdvice : (holdIndexes.size === advice.length && advice.every(index => holdIndexes.has(index))));
                    showMessage(autoHeld ? 'AUTO HOLD' : 'PRESS HOLDS TO KEEP CARD');
                }
                setButtonStates();
            }, { fastRepeat: isFastRepeatDeal });
        } catch (e) {
            if (!finishDealPresentation(presentation)) return;
            // Clear transitional 'dealing' state so _isPresentationBusy() does not block authoritative snapshot convergence.
            gameState = 'sync-pending';
            if (e.definitive && e.data?.snapshot) {
                if (!receiveCabinetSnapshot(e.data.snapshot) && applyCabinetSnapshot(e.data.snapshot)) {
                    const round = buildRoundSnapshotFromCabinetSnapshot(e.data.snapshot);
                    if (round) restoreRoundFromSnapshot(round);
                    else refreshIdleMachineState(e.message, 'lose');
                }
                showMessage(e.message, 'lose');
            } else {
                try {
                    const restored = await fetchAndRestoreFromSnapshot();
                    if (!restored) {
                        showMessage('SYNC FAILED — PRESS RETRY', 'lose');
                        if (typeof showNetworkErrorBanner === 'function') {
                            showNetworkErrorBanner('DEAL SYNC FAILED', typeof reconcileCabinetFromServer === 'function' ? reconcileCabinetFromServer : () => fetchAndRestoreFromSnapshot());
                        }
                    } else if (e.definitive) {
                        showMessage(e.message, 'lose');
                    }
                } catch (_) {
                    // Do not invent idle client state when server state is unknown; keep cabinet locked until snapshot converges.
                    showMessage(e.message, 'lose');
                    if (typeof showNetworkErrorBanner === 'function') {
                        showNetworkErrorBanner('DEAL SYNC FAILED', typeof reconcileCabinetFromServer === 'function' ? reconcileCabinetFromServer : () => fetchAndRestoreFromSnapshot());
                    }
                }
            }
            setButtonStates();
            _flushDeferredServerSnapshot();
        }
    } else if (gameState === 'hold') {
        playPress();
        gameState = 'drawing';
        if (window.CabinetState) CabinetState.setPresentationLocked(true);
        setButtonStates();
        showMessage('DRAWING...');
        updateIdleOverlayVisibility();

        try {
            const { result, snapshot: drawSnapshot } = await playCabinetAction('draw', {
                round_id: roundId,
                hold_indexes: typeof getEffectiveHoldIndexes === 'function' ? getEffectiveHoldIndexes() : Array.from(holdIndexes)
            }, true);
            if (!result || !Array.isArray(result.cards)) {
                throw new Error(`Draw response missing cards (keys: ${Object.keys(result || {}).join(',')})`);
            }
            cards = result.cards;
            winAmount = result.winAmount;
            syncMachineCreditsFromResponse(result);
            if (result.jackpots) updateJackpotDisplay(result.jackpots);

            renderDrawStage(cards, holdIndexes, () => {
                if (window.CabinetState) CabinetState.setPresentationLocked(false);
                const handName = result.handRank || 'Nothing';
                currentHandRank = handName !== 'Nothing' ? handName : null;
                roundDoubleUpAvailable = Boolean(result.doubleUpAvailable);
                updatePaytable(currentHandRank);
                handsPlayed++;
                jackpotRankArmed = false;

                if (winAmount > 0) {
                    holdIndexes.clear();
                    advisedHolds = [];
                    userSelectedHolds = null;
                    window.CabinetCommandState?.holds?.reset();
                    const jackpotWon = result.jackpotWon || 0;
                    const finalMachineCredits = result.walletBalanceAfterRound;
                    let msg = `${HAND_DISPLAY[handName] || handName} - WIN ${formatNum(winAmount)}!`;
                    if (jackpotWon > 0) {
                        msg = `${HAND_DISPLAY[handName] || handName} - JACKPOT WON!`;
                    }
                    showMessage(msg, 'win');
                    flashWinCards();
                    updateBonusBar(handName, result.jackpotWon);
                    if (currentHandRank) highlightPaytableDU(currentHandRank, winAmount);
                    updateWinIndicator(winAmount);
                    updateWinAmountDisplay(winAmount, getFourOfAKindSlotTag(handName));
                    gameState = 'win';
                    setButtonStates();
                    updateIdleOverlayVisibility();

                    const proceedToDoubleUp = async () => {
                        if (jackpotWon > 0) {
                            jackpotDrainActive = true;
                            _actionLock = true;
                            if (window.CabinetState) CabinetState.setPresentationLocked(true);
                            // Disable all buttons during jackpot drain
                            document.querySelectorAll('.cab-btn').forEach(b => b.style.pointerEvents = 'none');
                            await animateJackpotFill(jackpotWon, balance, handName);
                            if (result.jackpots) updateJackpotDisplay(result.jackpots);
                            // After the jackpot fills and the drain runs, clear the
                            // bonus-text "JACKPOT WON" message so it doesn't stick
                            // on screen. Fade out for a clean transition. The passive
                            // "4 OF A KIND WINS BONUS" hint comes back via
                            // updateBonusHandText() on the next idle/hold state.
                            const bonusEl = document.getElementById('bonus-text');
                            if (bonusEl) {
                                bonusEl.classList.add('clearing');
                                CabinetClock.delayTicks(30, () => {
                                    bonusEl.classList.remove('clearing');
                                    updateBonusBar(null);
                                });
                            }
                            // Show "JACKPOT COLLECTED!" for 1.5s before entering DU
                            showMessage('JACKPOT COLLECTED!', 'win');
                            await new Promise(r => CabinetClock.delayMs(1500, r));
                            jackpotDrainActive = false;
                            _actionLock = false;
                            _flushDeferredServerSnapshot();
                            if (window.CabinetState) CabinetState.setPresentationLocked(false);
                            // Re-enable buttons after jackpot collection
                            document.querySelectorAll('.cab-btn').forEach(b => b.style.pointerEvents = '');
                        }
                        machineSessionClosed = Number(finalMachineCredits) >= activeMachineCloseThreshold();
                        if (gameState === 'win') {
                            if (isMachineClosedForUi()) {
                                // Machine closure is not an implicit player cash-out.
                                // Keep the win outstanding for TAKE SCORE; the player
                                // must then choose CASH OUT from the menu.
                                syncWagerStateFromSnapshot(drawSnapshot);
                                machineSessionClosed = true;
                                showMessage(getMachineCloseMessage('take-score'), 'win');
                                setButtonStates();
                                return;
                            }
                            if (roundDoubleUpAvailable) {
                                CabinetClock.delayMs(T.winToDoubleUpDelayMs || 800, () => {
                                    startDoubleUpFlow();
                                });
                            } else {
                                showWinActionMessage();
                                setButtonStates();
                            }
                        }
                    };

                    proceedToDoubleUp();
                } else {
                    const lossExplanation = window.CabinetFeel?.explainSettledDraw
                        ? window.CabinetFeel.explainSettledDraw(cards, handName, 0)
                        : null;
                    showMessage(lossExplanation?.headline || HAND_DISPLAY[handName] || 'NO WIN', 'lose');
                    if (lossExplanation?.audioEvent && window.CabinetAudio) {
                        window.CabinetAudio.queue(lossExplanation.audioEvent, { priority: 'low' });
                    }
                    resetDoubleUpAwardState();
                    holdIndexes.clear();
                    advisedHolds = [];
                    userSelectedHolds = null;
                    window.CabinetCommandState?.holds?.reset();
                    $$('.card-slot').forEach(s => s.classList.remove('held'));
                    $$('.cab-hold').forEach(btn => btn.classList.remove('active'));
                    if (hasCabinetStage()) CabinetStage.clearAllHolds();
                    gameState = 'idle';
                    syncWagerStateFromSnapshot(drawSnapshot);
                    setButtonStates();
                    updatePaytable();
                    updateWinAmountDisplay(0);
                    updateIdleOverlayVisibility();
                    CabinetClock.delayMs(T.postLossIdleTitleMs || 2500, () => {
                        if (gameState === 'idle') showIdleTitle();
                    });
                }
            });
        } catch (e) {
            // Release transitional 'drawing' state so _isPresentationBusy() never blocks authoritative snapshot recovery.
            gameState = 'sync-pending';
            if (window.CabinetState) CabinetState.setPresentationLocked(false);
            if (e.definitive && e.data?.snapshot) {
                if (!receiveCabinetSnapshot(e.data.snapshot) && applyCabinetSnapshot(e.data.snapshot)) {
                    const round = buildRoundSnapshotFromCabinetSnapshot(e.data.snapshot);
                    if (round) restoreRoundFromSnapshot(round);
                    else refreshIdleMachineState(e.message, 'lose');
                }
                showMessage(e.message, 'lose');
            } else {
                try {
                    const restored = await fetchAndRestoreFromSnapshot();
                    if (!restored) {
                        showMessage('SYNC FAILED — PRESS RETRY', 'lose');
                        if (typeof showNetworkErrorBanner === 'function') {
                            showNetworkErrorBanner('DRAW SYNC FAILED', typeof reconcileCabinetFromServer === 'function' ? reconcileCabinetFromServer : () => fetchAndRestoreFromSnapshot());
                        }
                    } else if (e.definitive) {
                        showMessage(e.message, 'lose');
                    }
                } catch (_) {
                    // Never invent client state on failed draw sync; offer visible RETRY to pull authoritative snapshot.
                    showMessage(e.message || 'SYNC FAILED - PRESS RETRY', 'lose');
                    if (typeof showNetworkErrorBanner === 'function') {
                        showNetworkErrorBanner('DRAW SYNC FAILED', typeof reconcileCabinetFromServer === 'function' ? reconcileCabinetFromServer : () => fetchAndRestoreFromSnapshot());
                    }
                }
            }
            setButtonStates();
            _flushDeferredServerSnapshot();
        }
    }
}

async function cancelHold() {
    if (cabinetInputsLocked()) return;
    if (gameState === 'idle') return cancelStakeReservation();
    await setConfirmedHolds(() => new Set());
}

async function setConfirmedHolds(buildMask) {
    if (gameState !== 'hold' || cabinetInputsLocked()) return;
    if (needsHoldRecovery() && (!await recoverHoldBeforeInput() || cabinetInputsLocked())) return;
    playPress();
    try {
        const requestedMask = Array.from(buildMask()).sort((a, b) => a - b);
        const snapshot = await submitCabinetCommand('hold', {
            round_id: roundId,
            hold_indexes: requestedMask
        });
        if (window.CabinetCommandState?.holds) {
            window.CabinetCommandState.holds.setUserOverride(requestedMask);
        }
        receiveCabinetSnapshot(snapshot);
    } catch (error) {
        if (error.definitive && error.data?.snapshot) receiveCabinetSnapshot(error.data.snapshot);
        showMessage(error.message, 'lose');
    }
}

function showDuInfo() {
    updateDoubleUpInfoPanel();
    $('#du-info-panel').classList.add('visible');
    if (typeof DuBoardCanvas !== 'undefined') {
        DuBoardCanvas.setState('active', duBoardBonusAmount);
    }
}

function hideDuInfo() {
    const panel = $('#du-info-panel');
    if (!panel) return;
    panel.classList.remove('visible');
    panel.classList.remove('lucky5-active');

    const luckyEl = document.getElementById('du-lucky-info');
    if (luckyEl) luckyEl.classList.remove('is-active');
    
    if (typeof DuBoardCanvas !== 'undefined') {
        DuBoardCanvas.setState('hidden', 0);
    }
}

function renderDoubleUpCards(dealerCard, showShuffle, challengerCard) {
    if (typeof DuBoardCanvas !== 'undefined') {
        DuBoardCanvas.setCards(dealerCard, duCardTrail);
    }
    const stageOptions = arguments.length > 3 ? arguments[3] : null;
    if (hasCabinetStage()) {
        const trailCards = getCabinetDoubleUpTrailCards();
        const trailEntries = getCabinetDoubleUpTrailEntries();
        const cabinetTrail = trailEntries.length > 0 ? trailEntries : trailCards;
        const options = stageOptions || (showShuffle ? { pending: true } : {});
        if (challengerCard) {
            CabinetStage.updateDoubleUpTrail(cabinetTrail, dealerCard, challengerCard, options);
            return;
        }
        if (showShuffle) {
            if (cabinetTrail.length > 0) {
                CabinetStage.updateDoubleUpTrail(cabinetTrail, dealerCard, null, options);
            } else {
                CabinetStage.enterDoubleUp(dealerCard, cabinetTrail);
            }
            return;
        }
        CabinetStage.updateDoubleUpTrail(cabinetTrail, dealerCard, null, options);
        return;
    }

    const area = $('#card-area');
    area.innerHTML = '';
    area.classList.add('du-mode');

    stopShuffle();

    // 5-slot page model with carry-over.
    // Each page shows 4 trail cards + 1 active slot (shuffle or challenger) = 5 visible.
    // The LAST trail card of page N carries over as the FIRST trail card of page N+1,
    // giving players visual continuity across pages (step = maxTrailPerPage - 1 = 3).
    const MAX_TRAIL_PER_PAGE = GAME_CONFIG.doubleUp.maxTrailPerPage; // from game-config.js
    const CARRY_STEP = MAX_TRAIL_PER_PAGE - 1; // carry-over step
    let startIndex = 0;
    if (duCardTrail.length > MAX_TRAIL_PER_PAGE) {
        const overshoot = duCardTrail.length - MAX_TRAIL_PER_PAGE;
        const pages = Math.ceil(overshoot / CARRY_STEP);
        startIndex = pages * CARRY_STEP;
    }
    // isPageBreak: the viewport just advanced to a new page since the last render
    const isPageBreak = startIndex > 0 && duLastRenderedTrailLength <= startIndex;

    // Render visible trail cards (current page only)
    const cardsOnPage = duCardTrail.slice(startIndex);
    cardsOnPage.forEach((entry, pageSlot) => {
        const absIndex = startIndex + pageSlot;
        // Carry-over card (pageSlot=0 on a page break) was already visible — no animation.
        // New cards on the fresh page stagger in, skipping slot 0 (the carry-over).
        const isCarryOver = isPageBreak && pageSlot === 0;
        const isNew = !isCarryOver && (isPageBreak || absIndex >= duLastRenderedTrailLength);
        const staggerMs = isPageBreak && pageSlot > 0 ? (pageSlot - 1) * T.dealStaggerMs : 0;

        const slot = document.createElement('div');
        slot.className = 'du-card-slot du-trail-card' + (isNew ? ' du-new' : '');
        if (isNew && staggerMs > 0) slot.style.setProperty('--du-stagger', staggerMs + 'ms');

        const label = document.createElement('div');
        label.className = 'du-card-label';
        label.textContent = entry.label || '';

        const frame = document.createElement('div');
        frame.className = 'du-card-frame';
        if (pageSlot === cardsOnPage.length - 1) frame.classList.add('dealer-card');
        const isLucky = entry.card && entry.card.code === '5S';
        if (isLucky) frame.classList.add('lucky5-glow');
        frame.innerHTML = `<img src="${cardImagePath(entry.card)}" alt="card">`;

        slot.appendChild(label);
        slot.appendChild(frame);
        area.appendChild(slot);
    });

    // Update tracker so next call knows which cards were already visible
    duLastRenderedTrailLength = duCardTrail.length;

    if (challengerCard) {
        const challSlot = document.createElement('div');
        challSlot.className = 'du-card-slot du-chall-in';
        const challLabel = document.createElement('div');
        challLabel.className = 'du-card-label';
        challLabel.textContent = '';
        const challFrame = document.createElement('div');
        challFrame.className = 'du-card-frame';
        const challLucky = challengerCard.code === '5S';
        if (challLucky) challFrame.classList.add('lucky5-glow');
        challFrame.innerHTML = `<img src="${cardImagePath(challengerCard)}" alt="result">`;
        challSlot.appendChild(challLabel);
        challSlot.appendChild(challFrame);
        area.appendChild(challSlot);
    } else if (showShuffle) {
        const challSlot = document.createElement('div');
        challSlot.className = 'du-card-slot';
        challSlot.id = 'du-shuffle-slot';
        const challLabel = document.createElement('div');
        challLabel.className = 'du-card-label';
        challLabel.textContent = DU_PROMPT_TEXT;
        const challFrame = document.createElement('div');
        challFrame.className = 'du-card-frame';
        challFrame.id = 'du-shuffle-frame';
        challFrame.innerHTML = `<img src="${CARD_BACK_SRC}" alt="card">`;
        challSlot.appendChild(challLabel);
        challSlot.appendChild(challFrame);
        area.appendChild(challSlot);
        startShuffle();
    }
}

// ── 7. ANIMATION HELPERS ────────────────────────────────────────────────
let stopFallbackShuffle = null;

function startShuffle() {
    stopShuffle();
    const frame = document.getElementById('du-shuffle-frame');
    const face = frame?.querySelector('img');
    if (!face) return;
    frame.classList.add('du-shuffle-active');
    const stop = CabinetPace.shuffleCard(frame, () => { face.src = randomCardSrc(); },
        T.shuffleCycleTicks || 12, T.shuffleFlipTicks || 2);
    stopFallbackShuffle = () => {
        stop();
        face.src = CARD_BACK_SRC;
        frame.classList.remove('du-shuffle-active');
    };
}

function stopShuffle() {
    window.CabinetStage?.pauseDoubleUpShuffle?.();
    stopFallbackShuffle?.();
    stopFallbackShuffle = null;
}

async function startDoubleUpFlow() {
    if (_actionLock || jackpotDrainActive || takeScoreAnimating || window.doubleUpRecovery) return;
    if (gameState !== 'win') return;
    if (!roundDoubleUpAvailable || winAmount <= 0) {
        showWinActionMessage();
        setButtonStates();
        return;
    }

    _actionLock = true;
    try {
        const result = await playCabinetAction('double_up_start', { round_id: roundId });
        _noteAppliedStateVersion(result);
        duSessionStarted = true;
        syncDoubleUpPanelState(result);
        duDealerCard = result.dealerCard;
        duCardTrail = syncDoubleUpTrailFromServer(result.cardTrail, duDealerCard, duCardTrail);
        if ((!Array.isArray(duCardTrail) || duCardTrail.length === 0) && duDealerCard) {
            duCardTrail = [{ card: duDealerCard, label: 'DEALER' }];
        }
        duLastRenderedTrailLength = 0;
        gameState = 'doubleup';

        showDuInfo();
        if (duIsNoLoseActive) {
            triggerLucky5Flash();
            showMessage(`${getLuckyActiveBannerText()}! DOUBLE UP: ${formatNum(result.currentAmount)}`, 'win');
        } else {
            showMessage(`DOUBLE UP - WIN: ${formatNum(result.currentAmount)}`, 'win');
        }
        updateWinAmountDisplay(result.currentAmount, getFourOfAKindSlotTag(currentHandRank));
        updateWinIndicator(result.currentAmount);
        updatePaytable(currentHandRank);
        renderDoubleUpCards(duDealerCard, true, null, { pending: true });
        setButtonStates();
    } catch (e) {
        if ((e.message || '').toLowerCase().includes('not available')) {
            roundDoubleUpAvailable = false;
            showWinActionMessage();
            return;
        }
        showMessage(e.message, 'lose');
        try { await fetchAndRestoreFromSnapshot(); } catch (_) {}
    } finally {
        _actionLock = false;
        _flushDeferredServerSnapshot();
        setButtonStates();
    }
}

async function doDoubleUp(guess) {
    if (cabinetInputsLocked()) return;
    if (gameState !== 'doubleup') return;
    // Accept both cabinet labels (BIG/SMALL) and the HI/LOW terminology used
    // by the original AI9 gamble screen. Keep the API contract canonical.
    const normalizedGuess = String(guess || '').trim().toLowerCase();
    guess = normalizedGuess === 'hi' || normalizedGuess === 'high' || normalizedGuess === 'big'
        ? 'Big'
        : normalizedGuess === 'lo' || normalizedGuess === 'low' || normalizedGuess === 'small'
            ? 'Small'
            : guess;
    if (guess !== 'Big' && guess !== 'Small') return;
    _actionLock = true;
    if (window.CabinetState) CabinetState.setPresentationLocked(true);
    playPress();
    gameState = 'du-waiting';
    setButtonStates();
    showMessage('FLIPPING...', '');

    // Stop the cosmetic reel on the same input tick. Only the committed
    // response can reveal the challenger.
    stopShuffle();
    if (window.CabinetAudio) window.CabinetAudio.queue('anticipation', { priority: 'low' });

    const myToken = {};
    duCallToken = myToken;

    try {
        const { result, snapshot, status } = await playCabinetAction('double_up_guess', { round_id: roundId, guess }, true);
        if (status === 'duplicate') throw new Error('SYNCING CABINET...');
        const challengerLabel = String(guess || '').trim().toUpperCase();

        // Reveal phase: show the challenger card and outcome.
        CabinetClock.delayTicks(T.duRevealTicks || 15, () => {
            if (duCallToken !== myToken) return;

            _noteAppliedStateVersion(result);
            syncDoubleUpPanelState(result, { preserveMultiplier: true });
            duDealerCard = result.dealerCard;  // Update dealer card: challenger becomes new dealer on win
            renderDoubleUpCards(duDealerCard, false, result.challengerCard, {
                challengerLabel,
                outcome: result.status
            });

            if (result.status === 'Win') {
                winAmount = result.currentAmount;
                takeHalfUsedThisStep = !isCabinetButtonEnabled(snapshot, 'take_half');
                updateCredits();
                updateWinIndicator(winAmount);
                updateWinAmountDisplay(winAmount, getFourOfAKindSlotTag(currentHandRank));
                updatePaytable(currentHandRank);

                // Board bonus: if the 5-card DU board forms a paying hand,
                // it pays the base paytable as a bonus. Show it as a prominent
                // overlay that drains into credits separately from the DU doubling.
                if (duHighlightHandRank && duBoardBonusAmount > 0) {
                    showBoardBonusPopup(duHighlightHandRank, duBoardBonusAmount, winAmount);
                } else {
                    showMessage(`WIN! ${formatNum(winAmount)} — DOUBLE AGAIN?`, 'win');
                }
                gameState = 'doubleup';

                // Hold the revealed card visible for a moment (like a real machine),
                // then advance to the next shuffle slot.
                CabinetClock.delayTicks(T.duWinHoldTicks || 54, () => {
                    if (duCallToken !== myToken) return;
                    if (gameState === 'doubleup') {
                        duCardTrail.push({ card: result.challengerCard, label: challengerLabel });
                        duDealerCard = result.dealerCard;
                        duCardTrail = syncDoubleUpTrailFromServer(result.cardTrail, duDealerCard, duCardTrail);
                        renderDoubleUpCards(duDealerCard, true, null, { pending: true });
                        syncDoubleUpPanelState(result, { preserveMultiplier: true });
                        updatePaytable(currentHandRank);
                        _actionLock = false;
                        // DU is idle again (awaiting the next pick) — clear the
                        // call token so _isPresentationBusy() goes false and
                        // external pushes apply without waiting for DU exit.
                        duCallToken = null;
                        _flushDeferredServerSnapshot();
                        if (window.CabinetState) CabinetState.setPresentationLocked(false);
                    } else {
                        _actionLock = false;
                        duCallToken = null;
                        if (window.CabinetState) CabinetState.setPresentationLocked(false);
                    }
                    setButtonStates();
                });
            } else if (result.status === 'SafeFail') {
                roundDoubleUpAvailable = false;
                // NOTE: Do NOT call triggerLucky5Flash() here — SafeFail means
                // the challenger card was 5♠ which grants no-lose status for the
                // remainder of the round. The banner stays on; flashing mid-hand
                // interrupts the player's flow. Only the SWITCH action flashes.
                CabinetState.updatePresentation({ lucky5Active: true });
                const safeAmount = result.currentAmount;
                const collectHandRank = duHighlightHandRank || currentHandRank;
                // Credits are already settled server-side via FinalizeDoubleUp.
                // Show the protected amount, then animate drain to credits.
                const settledMachineCredits = Number(result.walletBalance ?? balance);
                balance = settledMachineCredits - safeAmount;
                updateCredits();
                updateWinIndicator(safeAmount);
                updateWinAmountDisplay(safeAmount, getFourOfAKindSlotTag(currentHandRank));
                showMessage(`SAFE! 5\u2660 SAVED ${formatNum(safeAmount)}`, 'win');
                stopShuffle();
                hideDuInfo();
                duSessionStarted = false;
                resetDoubleUpPanelState();
                clearLucky5Effects();
                CabinetClock.delayMs(T.drainDelayMs, async () => {
                    if (duCallToken !== myToken) return;
                    await animateDrainToCredits(safeAmount, balance, collectHandRank);
                    if (duCallToken !== myToken) return;
                    syncMachineCreditsFromResponse(result);
                    await fetchMachineSession();
                    syncWagerStateFromSnapshot(snapshot);
                    refreshIdleMachineState();
                    _actionLock = false;
                    duCallToken = null;
                    _flushDeferredServerSnapshot();
                    if (window.CabinetState) CabinetState.setPresentationLocked(false);
                    setButtonStates();
                });
            } else if (result.status === 'MachineClosed') {
                roundDoubleUpAvailable = false;
                const closedAmount = result.currentAmount;
                const collectHandRank = duHighlightHandRank || currentHandRank;
                const settledMachineCredits = Number(result.walletBalance ?? balance);
                balance = settledMachineCredits - closedAmount;
                updateCredits();
                updateWinIndicator(closedAmount);
                updateWinAmountDisplay(closedAmount, getFourOfAKindSlotTag(currentHandRank));
                showMessage('MACHINE CLOSED — SIPHONING WINNINGS...', 'win');
                stopShuffle();
                hideDuInfo();
                duSessionStarted = false;
                resetDoubleUpPanelState();
                clearLucky5Effects();

                machineSessionClosed = true;
                (async () => {
                    if (duCallToken !== myToken) return;
                    await animateDrainToCredits(closedAmount, balance, collectHandRank);
                    if (duCallToken !== myToken) return;
                    balance = settledMachineCredits;
                    updateCredits();
                    syncMachineCreditsFromResponse(result);
                    syncWagerStateFromSnapshot(snapshot);
                    refreshIdleMachineState();
                    _actionLock = false;
                    duCallToken = null;
                    _flushDeferredServerSnapshot();
                    if (window.CabinetState) CabinetState.setPresentationLocked(false);
                    setButtonStates();
                })();
            } else {
                roundDoubleUpAvailable = false;
                const lossAmount = winAmount;
                winAmount = 0;
                syncMachineCreditsFromResponse(result);
                resetDoubleUpAwardState();
                const duLossInfo = window.CabinetFeel?.explainDoubleUpResult
                    ? window.CabinetFeel.explainDoubleUpResult(duDealerCard, result.challengerCard, guess, 'Lose', 0)
                    : null;
                showMessage(duLossInfo?.headline || 'YOU LOSE!', 'lose');
                stopShuffle();
                hideDuInfo();
                duSessionStarted = false;
                resetDoubleUpPanelState();
                clearLucky5Effects();

                // Siphon: show the losing card briefly, then animate the displayed
                // win amount draining back to zero — player watches winnings disappear.
                if (lossAmount > 0) {
                    updateWinIndicator(lossAmount);
                    updateWinAmountDisplay(lossAmount, getFourOfAKindSlotTag(currentHandRank));
                    const collectHandRank = duHighlightHandRank || currentHandRank;
                    updatePaytable(collectHandRank);
                    // On DU loss, the player loses their winnings instantly —
                    // no drain animation. The win indicator simply clears.
                    // (Original behavior animated a reverse drain which was visually
                    // noisy and made losses feel punishing without purpose.)
                    updateWinIndicator(0);
                    updateWinAmountDisplay(0);
                    updatePaytable();
                    CabinetClock.delayTicks(T.duLossHoldTicks || 90, () => {
                        if (duCallToken !== myToken) return;
                        syncWagerStateFromSnapshot(snapshot);
                        exitDoubleUp();
                        _actionLock = false;
                        _flushDeferredServerSnapshot();
                        if (window.CabinetState) CabinetState.setPresentationLocked(false);
                    });
                } else {
                    updateWinIndicator(0);
                    updateWinAmountDisplay(0);
                    updatePaytable();
                    CabinetClock.delayTicks(T.duLossHoldTicks || 90, () => {
                        if (duCallToken !== myToken) return;
                        syncWagerStateFromSnapshot(snapshot);
                        exitDoubleUp();
                        _actionLock = false;
                        _flushDeferredServerSnapshot();
                        if (window.CabinetState) CabinetState.setPresentationLocked(false);
                    });
                }
            }
            setButtonStates();
        });
    } catch (e) {
        if (duCallToken === myToken) {
            duCallToken = null;
            gameState = 'doubleup';
            _actionLock = false;
            if (window.CabinetState) CabinetState.setPresentationLocked(false);
            if (e.definitive && e.data?.snapshot) {
                receiveCabinetSnapshot(e.data.snapshot);
                showMessage(e.message, 'lose');
            } else {
                window.doubleUpRecovery = { controller: new AbortController(), request: null };
            }
            _flushDeferredServerSnapshot();
            setButtonStates();
            if (window.doubleUpRecovery) {
                showMessage('SYNCING CABINET...');
                await syncAfterDoubleUpAction(window.doubleUpRecovery);
            }
        }
    }
}

/// Shows the board bonus popup when the DU board forms a paying hand.
/// This appears as an overlay after the 5th card lands, showing the bonus
/// hand and amount, then drains into the DU win amount.
function showBoardBonusPopup(handRank, bonusAmount, duWinAmount) {
    const handName = HAND_DISPLAY[handRank] || handRank;

    // Show the board bonus overlay prominently
    const bonusEl = document.getElementById('du-board-bonus');
    if (bonusEl) {
        bonusEl.querySelector('.du-board-bonus-hand').textContent = `${handName} BONUS!`;
        bonusEl.querySelector('.du-board-bonus-amount').textContent = `+${formatNum(bonusAmount)}`;
        bonusEl.classList.add('visible');
    }

    // Highlight the matching paytable row
    highlightPaytableDU(handRank, bonusAmount);

    // After the overlay displays, drain the bonus into the DU win amount
    const startOverlayDrain = () => {
        if (bonusEl) bonusEl.classList.remove('visible');

        // Animate the board bonus draining into win amount
        const payRow = document.querySelector(`.pay-row[data-hand="${handRank}"]`);
        const payAmountEl = payRow ? payRow.querySelector('.pay-amount') : null;
        const msgEl = document.getElementById('game-message');
        const startWinAmount = duWinAmount - bonusAmount;

        const duration = Math.min(3000, Math.max(800, bonusAmount / 500000 * 2000));

        const totalTicks = CabinetClock.msToTicks(duration);
        let elapsedTicks = 0;

        const tickHandler = function(tickCount) {
            elapsedTicks++;
            const progress = Math.min(elapsedTicks / totalTicks, 1);
            const ease = 1 - Math.pow(1 - progress, 3);
            const credited = Math.floor(bonusAmount * ease);
            const remaining = bonusAmount - credited;

            updateWinAmountDisplay(startWinAmount + credited, getFourOfAKindSlotTag(handRank));

            if (payAmountEl) payAmountEl.textContent = remaining > 0 ? formatNum(remaining) : '0';
            if (msgEl) {
                msgEl.textContent = `BOARD BONUS: ${formatNum(credited)} / ${formatNum(bonusAmount)}`;
                msgEl.className = 'win';
            }

            if (progress >= 1) {
                CabinetClock.unregisterHandler(tickHandler);
                syncMachineCreditsFromResponse({ machineCredits: balance });
                updateWinIndicator(duWinAmount);
                updateWinAmountDisplay(duWinAmount, getFourOfAKindSlotTag(currentHandRank));
                showMessage(`WIN ${formatNum(duWinAmount)} + ${formatNum(bonusAmount)} BOARD BONUS`, 'win');
            }
        };

        CabinetClock.registerHandler(tickHandler);
    };

    CabinetClock.delayMs(2500, startOverlayDrain);
}

function exitDoubleUp() {
    duCallToken = null;
    _actionLock = false;
    jackpotDrainActive = false;
    // Discard (don't flush) any deferred snapshot: exiting DU follows a
    // server-confirmed action, so the queued snapshot predates this state and
    // applying it would resurrect stale DU/win amounts mid-cleanup.
    _discardDeferredServerSnapshot();
    if (window.CabinetState) CabinetState.setPresentationLocked(false);
    // Re-enable all buttons after DU exit
    document.querySelectorAll('.cab-btn').forEach(b => b.style.pointerEvents = '');
    stopShuffle();
    hideDuInfo();
    if (hasCabinetStage()) CabinetStage.exitDoubleUp();
    duSessionStarted = false;
    resetDoubleUpPanelState();
    duDealerCard = null;
    duCardTrail = [];
    duLastRenderedTrailLength = 0;
    clearLucky5Effects();
    updateWinAmountDisplay(0);

    if (winAmount > 0) {
        gameState = 'win';
        updatePaytable(currentHandRank);
        setButtonStates();
        showWinActionMessage();
        showIdleTitle();
    } else {
        roundDoubleUpAvailable = false;
        takeHalfUsedThisStep = false;
        currentHandRank = null;
        gameState = 'idle';
        setButtonStates();
        updatePaytable();
        updateBonusBar(null);
        updateWinIndicator(0);
        showMessage(idleStakePrompt());
        showIdleTitle();
    }
}

function animateJackpotFill(amount, startBalance, handName) {
    return new Promise((resolve) => {
        // Jackpot drain: same scaling as animateDrainToCredits.
        // 40M → ~60s. The player watches the jackpot counter drain into their credits.
        const duration = Math.min(T.jackpotFillMaxMs, Math.max(T.jackpotFillMinMs, amount / 1_000_000 * 1500));
        const creditsSpan = $('#credits span');
        const winEl = $('#win-indicator');
        const msgEl = $('#game-message');
        let counterEl = null;
        let resetValue = 0;

        // Log which counter element is targeted for debugging
        console.log(`[JackpotFill] handName=${handName}, active4kSlot=${active4kSlot}, amount=${amount}`);

        if (handName === 'FullHouse') {
            counterEl = document.querySelector('#jp-counter-fh .jp-cval');
            console.log(`[JackpotFill] FullHouse counter selector: #jp-counter-fh .jp-cval → ${counterEl ? 'FOUND' : 'NOT FOUND'}`);
        } else if (handName === 'FourOfAKind') {
            // slot 0 = counter-a, slot 1 = counter-b
            const selector = active4kSlot === 0 ? '#jp-counter-a .jp-cval' : '#jp-counter-b .jp-cval';
            counterEl = document.querySelector(selector);
            console.log(`[JackpotFill] FourOfAKind counter selector: ${selector} → ${counterEl ? 'FOUND' : 'NOT FOUND'} (active4kSlot=${active4kSlot})`);
        } else if (handName === 'StraightFlush') {
            counterEl = document.querySelector('#jp-counter-center .jp-cval');
            console.log(`[JackpotFill] StraightFlush counter selector: #jp-counter-center .jp-cval → ${counterEl ? 'FOUND' : 'NOT FOUND'}`);
        } else {
            console.warn(`[JackpotFill] Unknown handName="${handName}" — no counter element will animate`);
        }
        resetValue = JACKPOT_RESET[handName] || 0;
        console.log(`[JackpotFill] JACKPOT_RESET["${handName}"] = ${resetValue}`);

        // Add visual freeze overlay during jackpot drain
        const cardArea = document.getElementById('card-area');
        if (cardArea) cardArea.classList.add('frozen');

        // Pre-win counter value equals the full amount won (entire jackpot is awarded).
        const jackpotStart = amount;

        const totalTicks = CabinetClock.msToTicks(duration);
        let elapsedTicks = 0;

        const tickHandler = function(tickCount) {
            elapsedTicks++;
            const progress = Math.min(elapsedTicks / totalTicks, 1);
            // ease-out cubic so the counter eases into its final value instead of
            // jumping in linear increments that read as jank on large jackpot fills.
            const eased = 1 - Math.pow(1 - progress, 3);
            const credited = Math.floor(amount * eased);
            balance = startBalance + credited;
            if (creditsSpan) creditsSpan.textContent = formatNum(balance);
            if (winEl) winEl.textContent = `JACKPOT ${formatNum(amount - credited)}`;
            if (msgEl) {
                msgEl.textContent = `JACKPOT TRANSFER ${formatNum(credited)} / ${formatNum(amount)}`;
                msgEl.className = 'win';
            }
            if (counterEl) {
                const current = Math.max(resetValue, jackpotStart - credited);
                counterEl.textContent = formatNum(current);
            }
            if (progress >= 1) {
                CabinetClock.unregisterHandler(tickHandler);
                balance = startBalance + amount;
                if (creditsSpan) creditsSpan.textContent = formatNum(balance);
                if (winEl) winEl.textContent = '';
                // Remove freeze overlay
                if (cardArea) cardArea.classList.remove('frozen');
                resolve();
            }
        };

        CabinetClock.registerHandler(tickHandler);
    });
}

function animateDrainToCredits(amount, startBalance, handRank = null, signal) {
    if (signal?.aborted) return Promise.resolve();
    return new Promise((resolve) => {
        takeScoreAnimating = true;
        setButtonStates();

        // Duration scales with amount: ~1.5s at 500K, ~60s at 40M.
        // Formula: amount / 1_000_000 * 1500, clamped to [countUpMinMs, countUpMaxMs].
        const totalDuration = Math.min(T.countUpMaxMs, Math.max(T.countUpMinMs, amount / 1_000_000 * 1500));
        const creditsEl = $('#credits');
        const creditsSpan = $('#credits span');
        const winEl = $('#win-indicator');
        const winAmountEl = $('#win-amount-value');
        const msgEl = $('#game-message');
        const payRow = handRank ? document.querySelector(`.pay-row[data-hand="${handRank}"]`) : null;
        const payAmountEl = payRow ? payRow.querySelector('.pay-amount') : null;

        if (payRow) {
            payRow.classList.remove('active');
            payRow.classList.add('du-highlight');
        }

        const totalTicks = CabinetClock.msToTicks(totalDuration);
        let elapsedTicks = 0;
        let lastTickToggle = 0;

        const tickHandler = function(tickCount) {
            if (signal?.aborted) return;
            elapsedTicks++;
            const progress = Math.min(elapsedTicks / totalTicks, 1);
            const ease = 1 - Math.pow(1 - progress, 3);
            // Use the eased progress for the drain so the credits meter eases into
            // its final value instead of snapping on the last tick (which caused
            // jank on large drains where the final increment was disproportionately
            // large relative to the preceding frames).
            const drained = Math.floor(amount * ease);
            const remaining = amount - drained;

            // Credits count UP (collecting winnings into balance)
            balance = startBalance + drained;
            if (creditsSpan) creditsSpan.textContent = formatNum(balance);

            // Win amount display counts DOWN
            if (winAmountEl) winAmountEl.textContent = remaining > 0 ? formatNum(remaining) : '';
            if (payAmountEl) payAmountEl.textContent = remaining > 0 ? formatNum(remaining) : '0';

            const toggleTicks = CabinetClock.msToTicks(T.creditTickMs || 30);
            if (elapsedTicks - lastTickToggle >= toggleTicks) {
                lastTickToggle = elapsedTicks;
                creditsEl.classList.toggle('credit-ticking');
                if (payRow) {
                    payRow.classList.toggle('du-highlight');
                }
            }

            if (remaining > 0) {
                if (winEl) winEl.textContent = `WIN ${formatNum(remaining)}`;
            } else {
                if (winEl) winEl.textContent = '';
            }

            if (msgEl) {
                msgEl.textContent = `COLLECTING...`;
                msgEl.className = 'win';
            }

            if (progress >= 1) {
                CabinetClock.unregisterHandler(tickHandler);
                signal?.removeEventListener('abort', cancel);
                // Snap to exact final values — no floating-point drift on the last frame.
                balance = startBalance + amount;
                if (creditsSpan) creditsSpan.textContent = formatNum(balance);
                updateCredits();
                if (winEl) winEl.textContent = '';
                if (winAmountEl) winAmountEl.textContent = '';
                if (payAmountEl) payAmountEl.textContent = '0';
                creditsEl.classList.remove('credit-ticking');
                if (payRow) payRow.classList.remove('du-highlight');
                if (!signal) takeScoreAnimating = false;
                updatePaytable();
                resolve();
            }
        };

        const cancel = () => {
            CabinetClock.unregisterHandler(tickHandler);
            creditsEl.classList.remove('credit-ticking');
            payRow?.classList.remove('du-highlight');
            resolve();
        };
        signal?.addEventListener('abort', cancel, { once: true });
        CabinetClock.registerHandler(tickHandler);
    });
}

async function runSingleDoubleUpRecoveryAttempt(recovery) {
    const { signal } = recovery.controller;
    if (signal.aborted || window.doubleUpRecovery !== recovery) return true;
    try {
        const attemptSignal = AbortSignal.any([signal, AbortSignal.timeout(10000)]);
        recovery.request = recoverPendingCabinetCommand(attemptSignal);
        await recovery.request;
        if (signal.aborted) return true;
        const snapshot = await fetchCabinetSnapshot(attemptSignal);
        if (signal.aborted) return true;
        if (receiveCabinetSnapshot(snapshot)) {
            window.doubleUpRecovery = null;
            if (window.CabinetSyncState) window.CabinetSyncState.setState('ready');
            setButtonStates();
            return true;
        }
    } catch (error) {
        if (signal.aborted) return true;
        console.warn('Double-up sync failed:', error.message);
    }
    return false;
}

async function syncAfterDoubleUpAction(recovery) {
    const { signal } = recovery.controller;
    if (signal.aborted || window.doubleUpRecovery !== recovery) return;
    const maxAttempts = 4;
    if (recovery.timer) {
        clearTimeout(recovery.timer);
        recovery.timer = null;
    }
    recovery.attempts = (recovery.attempts || 0) + 1;
    const manualRetryHandler = async () => {
        if (recovery.timer) {
            clearTimeout(recovery.timer);
            recovery.timer = null;
        }
        recovery.attempts = 0;
        return await runSingleDoubleUpRecoveryAttempt(recovery);
    };
    if (window.CabinetSyncState) {
        window.CabinetSyncState.setState('syncing', `Reconciling double-up (${recovery.attempts}/${maxAttempts})`, {
            manualRetry: true,
            retryFn: manualRetryHandler
        });
    }
    if (await runSingleDoubleUpRecoveryAttempt(recovery)) {
        return;
    }
    if (signal.aborted || window.doubleUpRecovery !== recovery) return;
    if (recovery.attempts >= maxAttempts) {
        showMessage('SYNC PAUSED — PRESS RETRY', 'lose');
        if (window.CabinetSyncState) {
            window.CabinetSyncState.scheduleRetry(manualRetryHandler, 'Could not reconcile double-up — tap RETRY', {
                offline: true,
                manualOnly: true
            });
        }
        return;
    }
    const delay = window.CabinetSyncState
        ? window.CabinetSyncState.computeRetryDelayMs(recovery.attempts, { baseDelayMs: 900, maxDelayMs: 4000 })
        : 2000;
    showMessage('SYNCING CABINET...');
    if (window.CabinetSyncState) {
        window.CabinetSyncState.setState('retrying', `Retrying (${recovery.attempts}/${maxAttempts})`, {
            manualRetry: true,
            retryFn: manualRetryHandler
        });
    }
    recovery.timer = setTimeout(() => {
        recovery.timer = null;
        syncAfterDoubleUpAction(recovery);
    }, delay);
}

async function mainTakeScore() {
    if (!(gameState === 'win' || gameState === 'doubleup') || takeScoreAnimating || window.doubleUpRecovery) return;
    const action = { controller: new AbortController(), request: null };
    const { signal } = action.controller;
    window.awardCollectionAction = action;
    takeScoreAnimating = true;
    if (window.CabinetState) CabinetState.setPresentationLocked(true);
    playPress();
    const collectHandRank = gameState === 'doubleup'
        ? (duHighlightHandRank || currentHandRank)
        : currentHandRank;

    try {
        action.request = playCabinetAction('take_score', { round_id: roundId }, true, signal);
        const { result, snapshot } = await action.request;
        if (signal.aborted) return;
        // Apply the settled snapshot after the credit drain has finished.
        receiveCabinetSnapshot(snapshot);
        syncWagerStateFromSnapshot(snapshot);
        stopShuffle();
        hideDuInfo();
        duSessionStarted = false;
        roundDoubleUpAvailable = false;
        takeHalfUsedThisStep = false;
        resetDoubleUpPanelState();
        clearLucky5Effects();
        winAmount = 0;
        gameState = 'idle';
        updatePaytable();
        updateBonusBar(null);
        updateWinAmountDisplay(0);
        updateWinIndicator(0);
        showIdleTitle();
        updateIdleOverlayVisibility();

        await animateDrainToCredits(result.currentAmount, balance, collectHandRank, signal);
        if (signal.aborted) return;
        syncMachineCreditsFromResponse(result);

        if (result.status === 'MachineClosed') {
            // Credits stay on the closed machine until the player explicitly
            // chooses CASH OUT from the menu.
            showMessage(getMachineCloseMessage(), 'win');
        }
    } catch (e) {
        if (signal.aborted) return;
        if (e.definitive && e.data?.snapshot) {
            showMessage(e.message, 'lose');
            receiveCabinetSnapshot(e.data.snapshot);
        } else {
            window.doubleUpRecovery = { controller: new AbortController(), request: null };
        }
    } finally {
        if (!signal.aborted) {
            window.awardCollectionAction = null;
            takeScoreAnimating = false;
            if (window.CabinetState) CabinetState.setPresentationLocked(false);
            _flushDeferredServerSnapshot();
            setButtonStates();
        }
    }
    if (!signal.aborted && window.doubleUpRecovery) {
        showMessage('SYNCING CABINET...');
        await syncAfterDoubleUpAction(window.doubleUpRecovery);
    }
}

async function mainTakeHalf() {
    if (cabinetInputsLocked() || !GAME_RULES.doubleUpTakeHalfEnabled || takeHalfUsedThisStep || winAmount <= 1
        || !(gameState === 'win' || gameState === 'doubleup')) return;
    const action = { controller: new AbortController(), request: null };
    const { signal } = action.controller;
    window.awardCollectionAction = action;
    takeScoreAnimating = true;
    if (window.CabinetState) CabinetState.setPresentationLocked(true);
    setButtonStates();
    playPress();

    try {
        action.request = playCabinetAction('take_half', { round_id: roundId, expected_round_index: duRoundIndex }, true, signal);
        const { result, snapshot, status } = await action.request;
        if (signal.aborted) return;
        if (status === 'duplicate') throw new Error('SYNCING CABINET...');
        if (!applyCabinetSnapshot(snapshot)) return;
        winAmount = result.currentAmount;
        takeHalfUsedThisStep = true;
        updateWinIndicator(winAmount);
        updateWinAmountDisplay(winAmount, getFourOfAKindSlotTag(currentHandRank));
        updatePaytable(currentHandRank);
        showMessage(machineSessionClosed
            ? `${formatNum(winAmount)} REMAINS - MACHINE CLOSED - DOUBLE UP OR CASH OUT`
            : `${formatNum(winAmount)} REMAINS - DOUBLE UP!`, 'win');

        if (gameState === 'win' && !machineSessionClosed) {
            const splitRound = roundId;
            CabinetClock.delayMs(T.takeHalfContinueMs, () => {
                if (gameState !== 'win' || roundId !== splitRound) return;
                if (roundDoubleUpAvailable) startDoubleUpFlow();
                else showWinActionMessage();
            });
        }
    } catch (e) {
        if (signal.aborted) return;
        if (e.definitive && e.data?.snapshot) {
            showMessage(e.message, 'lose');
            receiveCabinetSnapshot(e.data.snapshot);
        } else {
            window.doubleUpRecovery = { controller: new AbortController(), request: null };
        }
    } finally {
        if (!signal.aborted) {
            window.awardCollectionAction = null;
            takeScoreAnimating = false;
            if (window.CabinetState) CabinetState.setPresentationLocked(false);
            _flushDeferredServerSnapshot();
            setButtonStates();
        }
    }
    if (!signal.aborted && window.doubleUpRecovery) {
        showMessage('SYNCING CABINET...');
        await syncAfterDoubleUpAction(window.doubleUpRecovery);
    }
}

function duTakeScore() {
    mainTakeScore();
}

function duTakeHalf() {
    mainTakeHalf();
}

async function doLogin(username, password) {
    return await apiCall('POST', '/api/Auth/login', { username, password });
}

async function doSignup(username, password) {
    return await apiCall('POST', '/api/Auth/signup', { username, password, phoneNumber: '0000000000' });
}

async function doVerifyOtp(username, otpCode) {
    return await apiCall('POST', '/api/Auth/verify-otp', { username, otpCode });
}

function storeToken(t) {
    token = t;
    sessionStorage.setItem('lucky5_token', t);
    updateMenuVisibility();
}

function storeUserInfo(username, role) {
    currentUsername = username;
    currentRole = normalizeRole(role);
    sessionStorage.setItem('lucky5_username', currentUsername);
    sessionStorage.setItem('lucky5_role', currentRole);
    updateLobbyUsername();
}

function clearToken() {
    if (window.Lucky5Analytics) window.Lucky5Analytics.reset();
    token = null;
    currentUsername = '';
    currentRole = 'player';
    sessionStorage.removeItem('lucky5_token');
    sessionStorage.removeItem('lucky5_username');
    sessionStorage.removeItem('lucky5_role');
    sessionStorage.removeItem('lucky5_machineId');
    updateMenuVisibility();
    updateLobbyUsername();
}

async function setupSignalR(options = {}) {
    const manageBanner = options.manageBanner !== false;
    if (!token) return false;
    if (typeof signalR === 'undefined' || !signalR?.HubConnectionBuilder) {
        console.warn('SignalR client unavailable; continuing without realtime machine sync.');
        hubConnection = null;
        machineJoined = false;
        return false;
    }
    if (hubConnection) {
        const previous = hubConnection;
        hubConnection = null;
        _intentionalHubStop = true;
        try { await previous.stop(); } catch (_) {}
        finally { _intentionalHubStop = false; }
    }
    if (manageBanner && window.CabinetSyncState) {
        window.CabinetSyncState.setState('connecting', 'Connecting to cabinet');
    }
    const nextConnection = new signalR.HubConnectionBuilder()
        .withUrl(`${API}/CarrePokerGameHub`, { accessTokenFactory: () => token })
        .withAutomaticReconnect({
            nextRetryDelayInMilliseconds: retryContext => {
                // Bounded automatic reconnect (4 attempts) with jitter before handing off to manual RETRY.
                if (retryContext.previousRetryCount >= 4) return null;
                return window.CabinetSyncState
                    ? window.CabinetSyncState.computeRetryDelayMs(retryContext.previousRetryCount + 1, { baseDelayMs: 1000, maxDelayMs: 12000 })
                    : [1000, 2000, 5000, 10000][retryContext.previousRetryCount];
            }
        })
        .build();
    hubConnection = nextConnection;

    hubConnection.on('MachineStateUpdated', snapshot => {
        const version = readCabinetField(snapshot, 'stateVersion', 'state_version');
        if (version !== undefined && Number(version) <= _lastAppliedStateVersion) return;
        receiveCabinetSnapshot(snapshot);
    });

    hubConnection.on('SpectatorsChanged', (data) => {
        if (data && data.machineId === machineId) {
            const spectatorCountEl = document.getElementById('spectator-count') || (() => {
                const el = document.createElement('div');
                el.id = 'spectator-count';
                el.style.position = 'absolute';
                el.style.top = '10px';
                el.style.right = '10px';
                el.style.color = '#fff';
                el.style.fontFamily = 'VT323, monospace';
                el.style.fontSize = '24px';
                el.style.zIndex = '1000';
                document.body.appendChild(el);
                return el;
            })();
            spectatorCountEl.textContent = `SPECTATORS: ${data.count}`;
            spectatorCountEl.style.display = data.count > 0 ? 'block' : 'none';
        }
    });

    const handleCabinetReplay = replay => {
        const snap = replay?.snapshot || replay?.Snapshot;
        if (snap) {
            receiveCabinetSnapshot(snap);
            return;
        }
        const events = replay?.events || replay?.Events;
        if (Array.isArray(events) && events.length > 0) {
            const latestEvent = events[events.length - 1];
            const eventSnap = latestEvent?.payload?.snapshot || latestEvent?.Payload?.snapshot;
            if (eventSnap) receiveCabinetSnapshot(eventSnap);
        }
    };
    // Subscribe to both canonical hub event names and legacy aliases.
    hubConnection.on('CabinetSnapshot', receiveCabinetSnapshot);
    hubConnection.on('CabinetReplay', handleCabinetReplay);
    hubConnection.on('CabinetSnapshotEvent', receiveCabinetSnapshot);
    hubConnection.on('CabinetReplayEvent', handleCabinetReplay);

    hubConnection.on('Error', (err) => {
        console.error('SignalR error:', err);
    });

    hubConnection.on('LobbyMachinesUpdated', (machines) => {
        if (!Array.isArray(machines)) return;
        AVAILABLE_GAMES = machines.map(machine => {
            const minBet = machine.minBet;
            const maxBet = machine.maxBet;
            const isOccupied = Boolean(machine.isOccupied);
            const spectatorCount = Number(machine.spectatorCount) || 0;
            let status = 'playable';
            if (!machine.isOpen) {
                status = 'unavailable';
            } else if (isOccupied) {
                status = 'playing';
            }

            return {
                id: `machine-${machine.id}`,
                machineId: machine.id,
                name: machine.name.toUpperCase(),
                icon: '/assets/images/lucky5.png',
                status: status,
                minBet: minBet,
                maxBet: maxBet,
                isOccupied: isOccupied,
                activeSpectatorCount: spectatorCount,
                idleSecondsRemaining: machine.idleSecondsRemaining || 0,
                reservedUntilUtc: machine.reservedUntilUtc || null
            };
        });
        renderGameGrid();
    });

    hubConnection.onreconnecting((error) => {
        console.warn('[SignalR] Reconnecting...', error ? error.message : '');
        if (window.CabinetSyncState) {
            window.CabinetSyncState.setState('retrying', 'Reconnecting to server...', { manualRetry: true });
        }
        showMessage('RECONNECTING...');
    });

    hubConnection.onreconnected(async () => {
        console.log('[SignalR] Reconnected successfully.');
        if (window.CabinetSyncState) {
            window.CabinetSyncState.setState('syncing', 'Reconciling cabinet state');
        }
        if (machineId > 0) {
            try {
                if (isSpectatorMode) {
                    await invokeHub('JoinMachineAsSpectator', machineId);
                } else {
                    // Primary path: ReconnectSync returns a CabinetReplay with
                    // a full snapshot. The CabinetReplayEvent/CabinetSnapshotEvent
                    // handlers restore DU state from it.
                    await recoverPendingCabinetCommand();
                    await invokeHub('ReconnectSync', machineId, clientStateVersion, clientSequenceNumber);
                    await fetchAndRestoreFromSnapshot();
                }
                hideNetworkErrorBanner();
            } catch (err) {
                console.error('ReconnectSync failed, falling back to snapshot restore:', err);
                try {
                    if (isSpectatorMode) {
                        isSpectatorMode = false;
                    }
                    // Fallback: always fetch the authoritative cabinet snapshot
                    // to restore full state including DU. This guarantees the player
                    // resumes exactly where they left off — no lost DU sessions.
                    await joinMachine(machineId);
                    const restored = await fetchAndRestoreFromSnapshot();
                    if (!restored && (gameState === 'doubleup' || gameState === 'du-waiting')) {
                        // Snapshot didn't contain a recoverable round but we were
                        // in DU — reset to idle gracefully.
                        exitDoubleUp();
                        refreshIdleMachineState('SESSION RECOVERED', 'win');
                    }
                    hideNetworkErrorBanner();
                } catch (_) {
                    showNetworkErrorBanner('RECONCILE FAILED — TAP RETRY', () => fetchAndRestoreFromSnapshot());
                }
            }
        } else {
            hideNetworkErrorBanner();
        }
        startHeartbeat();
        if (gameState === 'idle') {
            refreshIdleMachineState();
        }
    });

    hubConnection.onclose((error) => {
        if (_intentionalHubStop || hubConnection !== nextConnection || !token) {
            return;
        }
        console.error('[SignalR] Connection closed permanently:', error ? error.message : 'unknown');
        hubConnection = null;
        machineJoined = false;
        stopHeartbeat();
        showNetworkErrorBanner('CONNECTION LOST — Click RETRY to reconnect', reconcileCabinetFromServer);
    });

    try {
        await hubConnection.start();
        if (manageBanner && window.CabinetSyncState) window.CabinetSyncState.setState('ready');
        startHeartbeat();
        return true;
    } catch (e) {
        console.error('SignalR connection failed:', e);
        machineJoined = false;
        _intentionalHubStop = true;
        try { await nextConnection.stop(); } catch (_) {}
        finally { _intentionalHubStop = false; }
        if (hubConnection === nextConnection) hubConnection = null;
        if (manageBanner) {
            showNetworkErrorBanner('SIGNALR CONNECTION FAILED — Click RETRY', reconcileCabinetFromServer);
        }
        return false;
    }
}

function isHubConnected() {
    if (!hubConnection) return false;
    if (typeof signalR !== 'undefined' && signalR.HubConnectionState) {
        return hubConnection.state === signalR.HubConnectionState.Connected;
    }
    return hubConnection.state === 'Connected';
}

function invokeHub(method, ...args) {
    if (transportClient) return transportClient.invokeHub(hubConnection, method, ...args);
    return hubConnection.invoke(method, ...args);
}

async function joinMachine(id) {
    if (!isHubConnected()) return;
    try {
        // Restore server state after joining; never erase a paid reservation locally.
        await invokeHub('JoinMachine', id);
        machineJoined = true;
        try {
            await fetchAndRestoreFromSnapshot();
        } catch (restoreError) {
            console.warn('Machine state restore after join failed:', restoreError);
        }
        updateStakeDisplay();
        setButtonStates();
    } catch (e) {
        console.error('JoinMachine failed:', e);
        machineJoined = false;
    }
}

async function joinMachineAsSpectator(id) {
    if (!isHubConnected()) return;
    try {
        await invokeHub('JoinMachineAsSpectator', id);
        machineJoined = true;
    } catch (e) {
        console.error('JoinMachineAsSpectator failed:', e);
        machineJoined = false;
    }
}

async function leaveMachine(id) {
    const collection = window.awardCollectionAction ?? window.doubleUpRecovery;
    if (collection) {
        if (collection.timer) {
            clearTimeout(collection.timer);
            collection.timer = null;
        }
        // Finish the outgoing request's local bookkeeping under its original machine key.
        // An aborted request leaves its unconfirmed command stored for the next visit.
        collection.controller.abort();
        await collection.request?.catch(() => {});
        if (window.CabinetSyncState) window.CabinetSyncState.setState('ready');
    } else {
        await fetchAndRestoreFromSnapshot();
        if (gameState === 'idle' && reservationId) {
            await submitCabinetCommand('cancel_stake', { reservation_id: reservationId });
        }
    }
    if (!isHubConnected()) return;
    try {
        await invokeHub('LeaveMachine', id);
        machineJoined = false;
    } catch (_) {}
}

async function leaveMachineAsSpectator(id) {
    if (!isHubConnected()) return;
    try {
        await invokeHub('LeaveMachineAsSpectator', id);
        machineJoined = false;
    } catch (_) {}
}

async function doLogout() {
    if (machineId > 0) {
        if (isSpectatorMode) {
            await leaveMachineAsSpectator(machineId);
        } else {
            await leaveMachine(machineId);
        }
    }
    if (hubConnection) {
        const active = hubConnection;
        hubConnection = null;
        _intentionalHubStop = true;
        try { await active.stop(); } catch (_) {}
        finally { _intentionalHubStop = false; }
    }
    stopHeartbeat();
    window.CabinetA11yHud?.setActivityDrawerOpen?.(false);
    setMenuPanelOpen(false);
    clearToken();
    resetGameRuntimeState({ clearSelection: true });
    balance = 0;
    walletBalance = 0;
    setActiveScreen(null);
    $('#auth-screen').style.display = '';
    $('#auth-error').textContent = '';
    
    // Reset admin/modal UI states on logout
    updateLobbyUsername();
    const adminModal = document.getElementById('admin-modal-container');
    if (adminModal) adminModal.style.display = 'none';
    cabinetModalOpen = false;
    syncOverlayInertState();
}

async function addDemoCredits() {
    return Promise.resolve();
}

// Available games will be populated from backend machines
let AVAILABLE_GAMES = [];

// ── 10. SHELL / LOBBY ──────────────────────────────────────────────────
async function loadAvailableMachines() {
    try {
        const machineData = await apiCall('GET', GAME_CONFIG.api.lobbyMachines);
        AVAILABLE_GAMES = machineData.map(machine => {
            const minBet = machine.minBet;
            const maxBet = machine.maxBet;
            const isOccupied = Boolean(machine.isOccupied);
            const spectatorCount = Number(machine.spectatorCount) || 0;
            let status = 'playable';
            if (!machine.isOpen) {
                status = 'unavailable';
            } else if (isOccupied) {
                status = 'playing';
            }

            return {
                id: `machine-${machine.id}`,
                machineId: machine.id,
                name: machine.name.toUpperCase(),
                icon: '/assets/images/lucky5.png',
                status: status,
                minBet: minBet,
                maxBet: maxBet,
                isOccupied: isOccupied,
                activeSpectatorCount: spectatorCount,
                idleSecondsRemaining: machine.idleSecondsRemaining || 0,
                reservedUntilUtc: machine.reservedUntilUtc || null
            };
        });
        return AVAILABLE_GAMES;
    } catch (e) {
        console.error('Failed to load machines:', e);
        AVAILABLE_GAMES = [{
            id: 'machine-1',
            machineId: 1,
            name: 'LUCKY 5',
            icon: '/assets/images/lucky5.png',
            status: 'playable'
        }];
        return AVAILABLE_GAMES;
    }
}


function updateLobbyBalance() {
    const fmt = formatNum(walletBalance);
    const lobbyBal = document.getElementById('lobby-balance');
    const lobbyWalBal = document.getElementById('lobby-wallet-bal');
    const walletBal = document.getElementById('wallet-balance');
    if (lobbyBal) lobbyBal.textContent = fmt;
    if (lobbyWalBal) lobbyWalBal.textContent = fmt;
    if (walletBal) walletBal.textContent = fmt;
    if (window.CabinetShell) CabinetShell.updateLobbyBalance(walletBalance);
}

function updateLobbyUsername() {
    const el = document.getElementById('lobby-username');
    if (el) el.textContent = currentUsername.toUpperCase() || 'PLAYER';
    const navAdmin = document.getElementById('nav-admin');
    const canOpenAdmin = window.CabinetAdminVNext?.hasAdminConsoleAccess?.() ?? (currentRole === 'admin');
    if (navAdmin) navAdmin.style.display = canOpenAdmin ? '' : 'none';
    const resetBtn = document.getElementById('btn-reset-machine');
    if (resetBtn) resetBtn.style.display = currentRole === 'admin' ? '' : 'none';
}

function updateMenuVisibility() {
    const menuBtn = document.getElementById('btn-menu');
    if (menuBtn) {
        menuBtn.style.display = token ? '' : 'none';
    }
}

function renderGameGrid() {
    if (window.CabinetShell) {
        const rawMachines = AVAILABLE_GAMES.map(g => ({
            id: g.machineId,
            name: g.name,
            minBet: g.minBet,
            maxBet: g.maxBet,
            isOpen: g.status !== 'unavailable',
            isOccupied: g.isOccupied,
            activeSpectatorCount: g.activeSpectatorCount,
            status: g.status
        }));
        CabinetShell.renderLobbyMachineCards(rawMachines, machine => {
            const options = machine.isOccupied ? { isSpectator: true } : {};
            openGame(`machine-${machine.id}`, machine.id, options);
        });
        return;
    }

    const grid = document.getElementById('lobby-game-grid');
    if (!grid) return;
    grid.innerHTML = '';

    AVAILABLE_GAMES.forEach(game => {
        const card = document.createElement('div');
        card.className = 'game-card' + (game.status !== 'playable' ? ' unavailable' : '');

        const iconDiv = document.createElement('div');
        iconDiv.className = 'game-card-icon';
        if (game.icon) {
            iconDiv.innerHTML = `<img src="${game.icon}" alt="${game.name}">`;
        } else {
            iconDiv.innerHTML = game.iconText || '?';
        }

        const nameDiv = document.createElement('div');
        nameDiv.className = 'game-card-name';
        nameDiv.textContent = game.name;

        // Status badge: READY / PLAYING / CLOSED
        const badge = document.createElement('div');
        badge.className = 'game-card-badge ';
        let badgeText = '';
        if (game.status === 'playable') {
            badge.classList.add('playable');
            badgeText = 'READY';
        } else if (game.status === 'playing') {
            badge.classList.add('playing');
            badgeText = 'PLAYING';
        } else {
            badge.classList.add('coming-soon');
            badgeText = 'CLOSED';
        }
        badge.textContent = badgeText;

        // Spectator count
        const specDiv = document.createElement('div');
        specDiv.className = 'game-card-spectators';
        specDiv.style.fontSize = '8px';
        specDiv.style.color = '#888';
        specDiv.style.marginTop = '4px';
        if (game.activeSpectatorCount > 0) {
            specDiv.textContent = `👁 ${game.activeSpectatorCount} SPECTATOR${game.activeSpectatorCount !== 1 ? 'S' : ''}`;
        } else if (game.isOccupied) {
            specDiv.textContent = 'IN USE';
        }

        // Occupancy is a bare state only. Occupant identity is intentionally absent
        // from lobby payloads (Ai9 Finding 2 class fix); the floor grid must not
        // reveal which player is at which machine, so there is no "BY <name>" here.

        // Show bet range if available
        const betInfo = document.createElement('div');
        betInfo.className = 'game-card-bet-info';
        betInfo.style.fontSize = '8px';
        betInfo.style.color = '#888';
        betInfo.style.marginTop = '4px';
        if (game.minBet && game.maxBet) {
            betInfo.textContent = `BET: ${formatNum(game.minBet)} - ${formatNum(game.maxBet)}`;
        }

        card.appendChild(iconDiv);
        card.appendChild(nameDiv);
        card.appendChild(betInfo);
        card.appendChild(specDiv);
        card.appendChild(badge);

        if (game.status === 'playable') {
            card.addEventListener('click', () => {
                const options = game.isOccupied ? { isSpectator: true } : {};
                openGame(game.id, game.machineId, options);
            });
        }

        grid.appendChild(card);
    });
}

async function openGame(gameId, selectedMachineId, options = {}) {
    if (window.Lucky5Analytics) {
        window.Lucky5Analytics.track('machine_selected', {
            machine_id: selectedMachineId,
            game_id: gameId,
            as_spectator: Boolean(options.isSpectator)
        });
    }
    // If a machine ID was provided, set it as the current machine
    if (selectedMachineId) {
        machineId = selectedMachineId;
    }
    sessionStorage.setItem('lucky5_machineId', machineId);

    // All our games are Lucky 5 machines, so just open the game screen
    if (gameId.startsWith('machine-')) {
        activateShellScreen('game', null);
        await initGame(options);
    }
}

async function showLobby() {
    activateShellScreen('lobby', 'lobby');
    updateLobbyBalance();
    if (window.Lucky5Analytics) {
        window.Lucky5Analytics.track('lobby_viewed', {
            wallet_balance: walletBalance
        });
    }
    updateLobbyUsername();
    if (window.CabinetBonus) CabinetBonus.checkAndShowBanner();
    // Load machines from backend before rendering
    await loadAvailableMachines();
    renderGameGrid();
}

function showWallet() {
    activateShellScreen('wallet', 'wallet');
    updateLobbyBalance();
    loadWalletHistory();
}

async function loadWalletHistory() {
    const list = document.getElementById('wallet-history-list');
    if (!list) return;

    try {
        const history = await apiCall('GET', GAME_CONFIG.api.memberHistory);
        if (!history || history.length === 0) {
            list.innerHTML = '<div class="wallet-history-empty">NO TRANSACTIONS YET</div>';
            return;
        }

        const recent = history.slice(0, 50);
        list.innerHTML = '';
        recent.forEach(entry => {
            const row = document.createElement('div');
            row.className = 'wallet-history-row';

            const info = document.createElement('div');
            info.className = 'wallet-history-info';

            const typeEl = document.createElement('div');
            typeEl.className = 'wallet-history-type';
            typeEl.textContent = formatTransactionType(entry.type);

            const dateEl = document.createElement('div');
            dateEl.className = 'wallet-history-date';
            dateEl.textContent = formatTransactionDate(entry.createdUtc);

            info.appendChild(typeEl);
            info.appendChild(dateEl);

            const amountEl = document.createElement('div');
            amountEl.className = 'wallet-history-amount ' + (entry.amount >= 0 ? 'positive' : 'negative');
            amountEl.textContent = (entry.amount >= 0 ? '+' : '') + formatNum(entry.amount);

            row.appendChild(info);
            row.appendChild(amountEl);
            list.appendChild(row);
        });
    } catch (e) {
        list.innerHTML = '<div class="wallet-history-empty">FAILED TO LOAD HISTORY</div>';
    }
}

function formatTransactionType(type) {
    if (!type) return 'UNKNOWN';
    const map = {
        'Bet': 'BET',
        'Win': 'WIN',
        'TransferBalance': 'TRANSFER',
        'MoveWinToBalance': 'WIN COLLECT',
        'UpdateCredit': 'CREDIT UPDATE',
        'DoubleUpWin': 'DOUBLE UP WIN',
        'DoubleUpLoss': 'DOUBLE UP LOSS',
        'JackpotWin': 'JACKPOT',
        'Cashout': 'CASHOUT',
        'TakeHalf': 'TAKE HALF',
        'MachineCashIn': 'MACHINE CASH IN',
        'MachineCashOut': 'MACHINE CASH OUT',
        'AdminCredit': 'ADMIN CREDIT',
        'AdminDebit': 'ADMIN DEBIT',
        'AdminMachineReset': 'ADMIN RESET'
    };
    return map[type] || type.toUpperCase();
}

function formatTransactionDate(utcStr) {
    try {
        const d = new Date(utcStr);
        return d.toLocaleDateString() + ' ' + d.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
    } catch {
        return utcStr;
    }
}

// ── Retro Cabinet Modal Utility ──
function showCustomModal({
    title = 'ADMIN CONTROL',
    message = '',
    fields = [], // array of { placeholder, value, type, numericOnly, validate }
    confirmText = 'CONFIRM',
    cancelText = 'CANCEL',
    isAlert = false,
    isConfirm = false
}) {
    return new Promise((resolve) => {
        const modal = document.getElementById('admin-modal-container');
        const titleEl = document.getElementById('admin-modal-title');
        const msgEl = document.getElementById('admin-modal-message');
        const inputsContainer = document.getElementById('admin-modal-inputs');
        const errorEl = document.getElementById('admin-modal-error');
        const confirmBtn = document.getElementById('admin-modal-btn-confirm');
        const cancelBtn = document.getElementById('admin-modal-btn-cancel');

        if (!modal) {
            console.error('Admin modal container not found in DOM.');
            resolve(null);
            return;
        }

        // Reset state
        titleEl.textContent = title.toUpperCase();
        msgEl.innerHTML = message.toUpperCase();
        errorEl.style.display = 'none';
        errorEl.textContent = '';
        inputsContainer.innerHTML = '';

        // Configure buttons
        confirmBtn.textContent = confirmText.toUpperCase();
        cancelBtn.textContent = cancelText.toUpperCase();
        cancelBtn.style.display = isAlert ? 'none' : '';

        // Generate inputs
        const inputElements = [];
        if (!isAlert && !isConfirm && fields.length > 0) {
            fields.forEach((field) => {
                const input = document.createElement('input');
                input.type = field.type || 'text';
                input.className = 'admin-input-lite';
                input.placeholder = (field.placeholder || '').toUpperCase();
                input.value = field.value || '';
                input.autocomplete = 'off';
                input.style.width = '100%';
                
                if (field.numericOnly) {
                    input.addEventListener('input', () => {
                        input.value = input.value.replace(/[^\d]/g, '');
                    });
                }
                
                inputsContainer.appendChild(input);
                inputElements.push({ element: input, config: field });
            });
        }

        const opener = document.activeElement;
        const menuPanel = $('#menu-panel');
        const tabStops = inputElements.map(({ element }) => element);
        if (!isAlert) tabStops.push(cancelBtn);
        tabStops.push(confirmBtn);

        const close = (value) => {
            modal.style.display = 'none';
            confirmBtn.removeEventListener('click', handleConfirm);
            cancelBtn.removeEventListener('click', handleCancel);
            document.removeEventListener('keydown', handleKeyDown, true);
            cabinetModalOpen = false;
            syncOverlayInertState();
            setButtonStates();
            if (!cabinetDeparturePending) {
                const focusTarget = menuPanel.contains(opener) && !menuPanel.classList.contains('is-open')
                    ? $('#btn-menu') : opener;
                focusTarget?.focus({ preventScroll: true });
            }
            resolve(value);
        };

        const handleConfirm = () => {
            if (!isAlert && !isConfirm) {
                const results = [];
                for (let i = 0; i < inputElements.length; i++) {
                    const { element, config } = inputElements[i];
                    const val = element.value.trim();
                    if (config.validate) {
                        const errMsg = config.validate(val);
                        if (errMsg) {
                            errorEl.textContent = errMsg.toUpperCase();
                            errorEl.style.display = 'block';
                            element.focus();
                            return;
                        }
                    }
                    results.push(val);
                }
                close(results);
            } else {
                close(true);
            }
        };

        const handleCancel = () => {
            close(null);
        };

        const handleKeyDown = (e) => {
            if (e.key === 'Tab') {
                const first = tabStops[0];
                const last = tabStops[tabStops.length - 1];
                if (!modal.contains(document.activeElement) || document.activeElement === (e.shiftKey ? first : last)) {
                    e.preventDefault();
                    (e.shiftKey ? last : first).focus();
                }
            } else if (e.key === 'Enter' && inputElements.some(({ element }) => element === e.target)) {
                e.preventDefault();
                e.stopPropagation();
                if (!e.repeat) handleConfirm();
            } else if (e.key === 'Escape' && !isAlert) {
                e.preventDefault();
                e.stopPropagation();
                e.stopImmediatePropagation();
                handleCancel();
            }
        };

        confirmBtn.addEventListener('click', handleConfirm);
        cancelBtn.addEventListener('click', handleCancel);
        document.addEventListener('keydown', handleKeyDown, true);
        cabinetModalOpen = true;
        syncOverlayInertState();
        setButtonStates();
        modal.style.display = 'flex';
        (inputElements[0]?.element ?? confirmBtn).focus();
    });
}

async function customAlert(title, message) {
    await showCustomModal({
        title,
        message,
        confirmText: 'OK',
        isAlert: true
    });
}

async function customConfirm(title, message) {
    const res = await showCustomModal({
        title,
        message,
        confirmText: 'YES',
        cancelText: 'NO',
        isConfirm: true
    });
    return !!res;
}

async function customPrompt(title, message, defaultValue = '', numericOnly = false, validateFn = null) {
    const res = await showCustomModal({
        title,
        message,
        fields: [{
            placeholder: message,
            value: defaultValue,
            numericOnly,
            validate: validateFn
        }],
        confirmText: 'SUBMIT',
        cancelText: 'CANCEL'
    });
    return res ? res[0] : null;
}

function updateAdminStats() {
    const statUsers = document.getElementById('admin-stat-users');
    const statAgents = document.getElementById('admin-stat-agents');
    const statMachines = document.getElementById('admin-stat-machines');
    if (statUsers) statUsers.textContent = formatNum(adminUsers.length || 0);
    if (statAgents) statAgents.textContent = formatNum(adminAgents.length || 0);
    if (statMachines) statMachines.textContent = formatNum(adminMachines.length || 0);
}

async function showAdmin() {
    if (!(window.CabinetAdminVNext?.hasAdminConsoleAccess?.() ?? (currentRole === 'admin'))) return;
    activateShellScreen('admin', 'admin');
    if (window.CabinetAdminVNext?.refreshRoleAndUi) {
        const info = await window.CabinetAdminVNext.refreshRoleAndUi();
        if (info.role === 'tester') {
            loadAdminMachines();
            return;
        }
    }
    loadAdminDashboard();
}

async function loadAdminUsers(query = '') {
    const wrap = document.getElementById('admin-users-list');
    if (!wrap) return;
    wrap.innerHTML = '<div class="wallet-history-empty">LOADING USERS...</div>';
    try {
        adminUsers = query
            ? await apiCall('GET', GAME_CONFIG.api.adminUserSearch(query))
            : await apiCall('GET', GAME_CONFIG.api.adminUsers);
        if (!adminUsers.length) {
            wrap.innerHTML = '<div class="wallet-history-empty">NO USERS FOUND</div>';
            updateAdminStats();
            return;
        }
        wrap.innerHTML = '';
        adminUsers.forEach(user => {
            const row = document.createElement('div');
            row.className = 'wallet-history-row admin-data-row';
            const role = escapeHtml(user.role || 'player').toUpperCase();
            const fullNameStr = user.fullName ? ` (${escapeHtml(user.fullName)})` : '';
            const phoneStr = user.phoneNumber ? ` • ${escapeHtml(user.phoneNumber)}` : '';
            const emailStr = user.email ? ` • ${escapeHtml(user.email)}` : '';
            const agentStr = user.agentName ? ` • AGENT: ${escapeHtml(user.agentName).toUpperCase()}` : '';

            row.innerHTML = `
                <div style="display:flex;align-items:center;margin-right:8px;">
                    <input type="checkbox" class="admin-user-checkbox" data-user-id="${user.userId}" data-admin-write style="width:16px;height:16px;cursor:pointer;">
                </div>
                <div class="wallet-history-info" style="flex:1;">
                    <div class="wallet-history-type">
                        ${escapeHtml(user.username).toUpperCase()}${fullNameStr}
                        <span class="admin-badge ${role === 'ADMIN' ? 'is-warn' : role === 'AGENT' ? 'is-good' : 'is-muted'}">${role}</span>
                        ${user.agentName ? `<span class="admin-badge is-good">AGENT: ${escapeHtml(user.agentName).toUpperCase()}</span>` : ''}
                    </div>
                    <div class="wallet-history-date">WALLET ${formatNum(user.walletBalance)}${phoneStr}${emailStr}${agentStr}</div>
                    <div class="wallet-history-date">LAST SEEN ${formatTransactionDate(user.lastSeenUtc)} • CREATED ${formatTransactionDate(user.createdUtc)}</div>
                </div>
                <div class="admin-row-actions" style="display:flex;flex-direction:column;gap:4px;">
                    <div style="display:flex;gap:4px;">
                        <button class="lobby-btn lobby-btn-sm" data-credit="${user.userId}" data-admin-write>+CREDIT</button>
                        <button class="lobby-btn lobby-btn-sm" data-debit="${user.userId}" data-admin-write>-DEBIT</button>
                    </div>
                    <div style="display:flex;gap:4px;">
                        <button class="lobby-btn lobby-btn-sm" data-role="${user.userId}" data-current-role="${user.role || 'Player'}" data-admin-write>ROLE</button>
                        <button class="lobby-btn lobby-btn-sm" data-assign-agent="${user.userId}" data-admin-write>AGENT</button>
                        <button class="lobby-btn lobby-btn-sm" data-view-user="${user.userId}" style="background:#1565c0;">VIEW</button>
                    </div>
                </div>
            `;
            wrap.appendChild(row);
        });

        wrap.querySelectorAll('.admin-user-checkbox').forEach(cb => {
            cb.addEventListener('change', updateSelectedUserCount);
        });
        wrap.querySelectorAll('[data-credit]').forEach(btn => btn.addEventListener('click', () => adminAdjustWallet(btn.dataset.credit, false)));
        wrap.querySelectorAll('[data-debit]').forEach(btn => btn.addEventListener('click', () => adminAdjustWallet(btn.dataset.debit, true)));
        wrap.querySelectorAll('[data-role]').forEach(btn => btn.addEventListener('click', () => adminSetUserRole(btn.dataset.role, btn.dataset.currentRole)));
        wrap.querySelectorAll('[data-assign-agent]').forEach(btn => btn.addEventListener('click', () => adminAssignSingleUserToAgent(btn.dataset.assignAgent)));
        wrap.querySelectorAll('[data-view-user]').forEach(btn => btn.addEventListener('click', () => adminViewPlayerDetail(btn.dataset.viewUser)));
        updateAdminStats();
        window.CabinetAdminVNext?.applyRoleUi?.();
    } catch (e) {
        wrap.innerHTML = `<div class="wallet-history-empty">${escapeHtml(e.message)}</div>`;
    }
}

async function adminAdjustWallet(userId, isDebit) {
    const title = isDebit ? 'DEBIT PLAYER WALLET' : 'CREDIT PLAYER WALLET';
    const message = `Adjust wallet balance for Player ID:<br><span style="color:#FFD700;">${userId}</span>`;
    
    const result = await showCustomModal({
        title,
        message,
        fields: [
            {
                placeholder: 'AMOUNT (e.g. 50000)',
                value: '200000',
                numericOnly: true,
                validate: (val) => {
                    if (!val) return 'Amount is required';
                    if (!/^\d+$/.test(val)) return 'Amount must contain positive digits only';
                    const num = Number(val);
                    if (num <= 0) return 'Amount must be greater than zero';
                    if (num > 100000000) return 'Amount exceeds limit of 100,000,000';
                    return null;
                }
            },
            {
                placeholder: 'REASON / NOTE',
                value: isDebit ? 'manual debit' : 'manual credit',
                validate: (val) => {
                    const clean = val.trim();
                    if (!clean) return 'Reason is required';
                    if (clean.length < 3) return 'Reason must be at least 3 characters';
                    if (clean.length > 100) return 'Reason must be under 100 characters';
                    if (!/^[a-zA-Z0-9\s._\-()!]+$/.test(clean)) {
                        return 'Reason contains invalid characters';
                    }
                    return null;
                }
            }
        ],
        confirmText: isDebit ? 'DEBIT' : 'CREDIT',
        cancelText: 'CANCEL'
    });

    if (!result) return;
    const [amountStr, reason] = result;
    const amount = Number(amountStr);

    try {
        await apiCall('POST', GAME_CONFIG.api.adminCredit, {
            targetUserId: userId,
            amount: isDebit ? -amount : amount,
            reason: reason.trim()
        });
        await customAlert('SUCCESS', `${isDebit ? 'Debited' : 'Credited'} ${formatNum(amount)} successfully.`);
        loadAdminUsers(document.getElementById('admin-user-search')?.value || '');
        const profile = await apiCall('GET', GAME_CONFIG.api.profile);
        walletBalance = profile.walletBalance;
        updateLobbyBalance();
    } catch (e) {
        await customAlert('ERROR', 'Failed: ' + e.message);
    }
}

async function loadAdminAgents() {
    const wrap = document.getElementById('admin-agents-list');
    if (!wrap) return;
    wrap.innerHTML = '<div class="wallet-history-empty">LOADING AGENTS...</div>';
    try {
        adminAgents = await apiCall('GET', GAME_CONFIG.api.agents);
        if (!adminAgents.length) {
            wrap.innerHTML = '<div class="wallet-history-empty">NO AGENTS FOUND</div>';
            updateAdminStats();
            return;
        }
        wrap.innerHTML = '';
        adminAgents.forEach(agent => {
            const row = document.createElement('div');
            row.className = 'wallet-history-row admin-data-row';
            const userCount = agent.userCount !== undefined ? agent.userCount : 0;
            row.innerHTML = `
                <div class="wallet-history-info">
                    <div class="wallet-history-type">${escapeHtml(agent.name || 'AGENT').toUpperCase()} <span class="admin-badge">${escapeHtml(agent.code || '').toUpperCase()}</span> <span class="admin-badge ${agent.isActive ? 'is-good' : 'is-muted'}">${agent.isActive ? 'ACTIVE' : 'INACTIVE'}</span> <span class="admin-badge is-good">${userCount} PLAYERS</span></div>
                    <div class="wallet-history-date">PHONE ${escapeHtml(agent.phoneNumber || 'NO PHONE')} • CREDIT POOL ${formatNum(agent.creditPool || 0)}</div>
                    <div class="wallet-history-date">CREATED ${formatTransactionDate(agent.createdUtc)}</div>
                </div>
                <div class="admin-row-actions">
                    <button class="lobby-btn lobby-btn-sm" data-agent-credit="${agent.id}" data-admin-write>+LOAD</button>
                    <button class="lobby-btn lobby-btn-sm" data-agent-view-users="${agent.id}">VIEW PLAYERS</button>
                </div>
            `;
            wrap.appendChild(row);
        });
        wrap.querySelectorAll('[data-agent-credit]').forEach(btn => btn.addEventListener('click', () => loadCreditForAgent(btn.dataset.agentCredit)));
        wrap.querySelectorAll('[data-agent-view-users]').forEach(btn => btn.addEventListener('click', () => viewAgentUsers(btn.dataset.agentViewUsers)));
        updateAdminStats();
        window.CabinetAdminVNext?.applyRoleUi?.();
    } catch (e) {
        wrap.innerHTML = `<div class="wallet-history-empty">${escapeHtml(e.message)}</div>`;
    }
}

async function createAdminAgent() {
    const nameInput = document.getElementById('admin-agent-name');
    const codeInput = document.getElementById('admin-agent-code');
    const phoneInput = document.getElementById('admin-agent-phone');
    const name = nameInput?.value.trim();
    const code = codeInput?.value.trim();
    const phoneNumber = phoneInput?.value.trim();

    // Validation
    if (!name) {
        await customAlert('VALIDATION ERROR', 'Agent Name is required.');
        nameInput?.focus();
        return;
    }
    if (name.length < 3 || name.length > 50 || !/^[a-zA-Z0-9\s._\-()]+$/.test(name)) {
        await customAlert('VALIDATION ERROR', 'Agent Name must be 3-50 characters and contain alphanumeric characters, spaces, or simple dashes.');
        nameInput?.focus();
        return;
    }

    if (!code) {
        await customAlert('VALIDATION ERROR', 'Agent Code is required.');
        codeInput?.focus();
        return;
    }
    if (code.length < 2 || code.length > 10 || !/^[A-Z0-9]+$/i.test(code)) {
        await customAlert('VALIDATION ERROR', 'Agent Code must be 2-10 alphanumeric characters.');
        codeInput?.focus();
        return;
    }

    if (!phoneNumber) {
        await customAlert('VALIDATION ERROR', 'Phone Number is required.');
        phoneInput?.focus();
        return;
    }
    if (!/^\+?[0-9\s\-()]{5,20}$/.test(phoneNumber)) {
        await customAlert('VALIDATION ERROR', 'Phone Number must be a valid format between 5 and 20 digits.');
        phoneInput?.focus();
        return;
    }

    try {
        await apiCall('POST', GAME_CONFIG.api.agents, { 
            name, 
            code: code.toUpperCase(), 
            phoneNumber 
        });
        if (nameInput) nameInput.value = '';
        if (codeInput) codeInput.value = '';
        if (phoneInput) phoneInput.value = '';
        await customAlert('SUCCESS', `Agent "${name.toUpperCase()}" has been created.`);
        await loadAdminAgents();
    } catch (e) {
        await customAlert('ERROR', 'Failed: ' + e.message);
    }
}

async function viewAgentUsers(agentId) {
    try {
        const users = await apiCall('GET', `/api/agent/${agentId}/users`);
        if (!users || !users.length) {
            await customAlert('AGENT PLAYERS', `Agent #${agentId} has no assigned players yet.`);
            return;
        }
        const userListStr = users.map(u => `• ${u.username} (${u.fullName || 'No Name'}) - Wallet: $${u.walletBalance} - Phone: ${u.phoneNumber || 'N/A'}`).join('\n');
        await customAlert(`PLAYERS FOR AGENT #${agentId}`, `Total: ${users.length} player(s)\n\n${userListStr}`);
    } catch (e) {
        await customAlert('ERROR', 'Failed to fetch agent players: ' + e.message);
    }
}

async function loadCreditForAgent(agentId) {
    const amountRaw = await customPrompt(
        'LOAD AGENT CREDIT POOL',
        'Enter credit pool load amount:',
        '200000',
        true, // numericOnly
        (val) => {
            if (!val) return 'Amount is required';
            if (!/^\d+$/.test(val)) return 'Amount must contain positive digits only';
            const num = Number(val);
            if (num <= 0) return 'Amount must be greater than zero';
            if (num > 10000000) return 'Amount exceeds limit of 10,000,000';
            return null;
        }
    );
    if (!amountRaw) return;
    const amount = Number(amountRaw);
    try {
        await apiCall('POST', GAME_CONFIG.api.agentLoadCredit(agentId), { amount, requestId: crypto.randomUUID(), reason: "Administrative pool funding" });
        await customAlert('SUCCESS', `Added ${formatNum(amount)} credits to agent pool successfully.`);
        await loadAdminAgents();
    } catch (e) {
        await customAlert('ERROR', 'Failed: ' + e.message);
    }
}

async function adminCreateUser() {
    const res = await showCustomModal({
        title: 'CREATE NEW USER',
        message: 'Enter user details for account creation:',
        fields: [
            { placeholder: 'FULL NAME (e.g. John Doe)', value: '', validate: v => v && v.trim().length >= 2 ? null : 'Full Name required (min 2 chars)' },
            { placeholder: 'PHONE NUMBER (e.g. +1234567890)', value: '', validate: v => v && /^\+?[0-9\s\-()]{5,20}$/.test(v.trim()) ? null : 'Valid phone number required' },
            { placeholder: 'USERNAME', value: '', validate: v => v && v.trim().length >= 3 && /^[a-zA-Z0-9_\-]+$/.test(v.trim()) ? null : 'Username required (3-30 chars, alphanumeric)' },
            { placeholder: 'PASSWORD', value: '', validate: v => v && v.length >= 6 ? null : 'Password required (min 6 chars)' },
            { placeholder: 'EMAIL (OPTIONAL)', value: '', validate: v => !v.trim() || /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(v.trim()) ? null : 'Invalid email format' },
            { placeholder: 'ROLE (Player / Agent / Admin / Auditor / Tester)', value: 'Player', validate: v => ['Player', 'Agent', 'Admin', 'Auditor', 'Tester'].includes(v.trim()) ? null : 'Role must be Player, Agent, Admin, Auditor, or Tester' }
        ],
        confirmText: 'CREATE',
        cancelText: 'CANCEL'
    });
    if (!res) return;
    const [fullName, phoneNumber, username, password, email, role] = res;
    try {
        await apiCall('POST', '/api/admin/users/create', {
            fullName: fullName.trim(),
            phoneNumber: phoneNumber.trim(),
            username: username.trim(),
            password,
            email: email.trim() || null,
            role: role.trim()
        });
        await customAlert('SUCCESS', `User "${username.trim()}" created successfully.`);
        loadAdminUsers();
    } catch (e) {
        await customAlert('ERROR', 'Failed to create user: ' + e.message);
    }
}

function updateSelectedUserCount() {
    const checked = document.querySelectorAll('.admin-user-checkbox:checked').length;
    const label = document.getElementById('admin-selected-count');
    if (label) label.textContent = `${checked} selected`;
}

async function adminBulkAssignAgent() {
    const checked = Array.from(document.querySelectorAll('.admin-user-checkbox:checked')).map(cb => cb.dataset.userId);
    if (!checked.length) {
        await customAlert('SELECTION REQUIRED', 'Please select at least one user using the checkboxes.');
        return;
    }
    if (!adminAgents || !adminAgents.length) {
        adminAgents = await apiCall('GET', GAME_CONFIG.api.agents);
    }
    if (!adminAgents.length) {
        await customAlert('NO AGENTS', 'No active agents available. Please create an agent first.');
        return;
    }

    const agentListStr = adminAgents.map(a => `${a.id}: ${a.name} (${a.code})`).join('\n');
    const res = await customPrompt(
        'ASSIGN TO AGENT',
        `Selected ${checked.length} user(s).\nAvailable Agents:\n${agentListStr}\n\nEnter Agent ID (or 0 to unassign):`,
        adminAgents[0].id.toString(),
        true,
        v => !isNaN(Number(v)) ? null : 'Enter a valid numeric Agent ID'
    );
    if (res === null) return;
    const agentId = Number(res);

    try {
        await apiCall('POST', '/api/admin/users/bulk-assign-agent', {
            userIds: checked,
            agentId: agentId === 0 ? null : agentId
        });
        await customAlert('SUCCESS', `Assigned ${checked.length} user(s) to agent.`);
        loadAdminUsers();
    } catch (e) {
        await customAlert('ERROR', 'Bulk assign failed: ' + e.message);
            }
        }

        // ──────────────────────────────────────────────────
        //  ADMIN — DASHBOARD
        // ──────────────────────────────────────────────────
        async function loadAdminDashboard() {
            try {
                const dashboard = await apiCall('GET', '/api/admin/dashboard');
                // Populate stats
                document.getElementById('db-stat-users').textContent = dashboard.userCount;
                document.getElementById('db-stat-players').textContent = dashboard.playerCount;
                document.getElementById('db-stat-agents').textContent = dashboard.adminCount > 0 ? '--' : dashboard.adminCount;
                document.getElementById('db-stat-admins').textContent = dashboard.adminCount;
                document.getElementById('db-stat-wallets').textContent = formatNum(dashboard.totalWalletBalance || 0);
                document.getElementById('db-stat-active-sessions').textContent = dashboard.activeMachineSessions;
                document.getElementById('db-stat-open-machines').textContent = `${dashboard.openMachineCount} / ${dashboard.machineCount}`;
                const rtp = window.CabinetAdminVNext?.observedRtpPresentation?.({
                    observedRtp: dashboard.observedRtp,
                    sampleSize: dashboard.observedRtpSampleSize,
                    minimumSampleSize: dashboard.observedRtpMinimumSampleSize,
                    confidenceStatus: dashboard.observedRtpConfidenceStatus
                }) || { value: '--', detail: '', sufficient: false };
                const rtpEl = document.getElementById('db-stat-rtp');
                if (rtpEl) {
                    rtpEl.textContent = rtp.value;
                    rtpEl.classList.toggle('is-insufficient', !rtp.sufficient);
                }
                const rtpMetaEl = document.getElementById('db-stat-rtp-meta');
                if (rtpMetaEl) rtpMetaEl.textContent = rtp.detail;
                document.getElementById('db-stat-c-in').textContent = formatNum(dashboard.totalCapitalIn || 0);
                document.getElementById('db-stat-c-out').textContent = formatNum(dashboard.totalCapitalOut || 0);
                document.getElementById('db-stat-credits-today').textContent = '--';
                document.getElementById('db-stat-debits-today').textContent = '--';
                document.getElementById('admin-stat-users').textContent = dashboard.userCount;
                document.getElementById('admin-stat-agents').textContent = '--';
                document.getElementById('admin-stat-machines').textContent = dashboard.machineCount;

                // Load recent ledger transactions
                const audit = await apiCall('GET', '/api/admin/audit?take=30').catch(() => []);
                const wrap = document.getElementById('admin-dashboard-ledger');
                if (!wrap) return;
                if (!audit || !audit.length) { wrap.innerHTML = '<div class="wallet-history-empty">NO RECENT ACTIVITY</div>'; return; }
                wrap.innerHTML = '';
                audit.forEach(entry => {
                    const row = document.createElement('div');
                    row.className = 'wallet-history-row admin-data-row';
                    row.innerHTML = `
                        <div class="wallet-history-info">
                            <div class="wallet-history-type">${escapeHtml(entry.action || 'ACTION').toUpperCase()} <span class="admin-badge is-muted">${escapeHtml(entry.entityType || '')}/${escapeHtml(entry.entityId || '')}</span></div>
                            <div class="wallet-history-date">${escapeHtml(entry.reason || '—')} • ${escapeHtml(entry.outcome || '')}</div>
                            <div class="wallet-history-date">${formatTransactionDate(entry.createdUtc)}</div>
                        </div>
                    `;
                    wrap.appendChild(row);
                });
            } catch (e) {
                console.error('Dashboard load failed:', e);
            }
        }

        // ──────────────────────────────────────────────────
        //  ADMIN — AUDIT LOG
        // ──────────────────────────────────────────────────
        async function loadAdminAuditLog() {
            const wrap = document.getElementById('admin-audit-list');
            if (!wrap) return;
            wrap.innerHTML = '<div class="wallet-history-empty">LOADING AUDIT LOG...</div>';
            try {
                const audit = await apiCall('GET', '/api/admin/audit?take=200');
                if (!audit || !audit.length) { wrap.innerHTML = '<div class="wallet-history-empty">NO AUDIT RECORDS</div>'; return; }
                wrap.innerHTML = '';
                audit.forEach(entry => {
                    const row = document.createElement('div');
                    row.className = 'wallet-history-row admin-data-row';
                    row.innerHTML = `
                        <div class="wallet-history-info">
            <div class="wallet-history-type">
                ${escapeHtml(entry.action || 'ACTION').toUpperCase()}
                <span class="admin-badge is-muted">${escapeHtml(entry.entityType || '').toUpperCase()} ▶ ${escapeHtml(entry.entityId || '—').toUpperCase()}</span>
                <span class="admin-badge">${escapeHtml(entry.outcome || '?').toUpperCase()}</span>
            </div>
            <div class="wallet-history-date">REASON: ${escapeHtml(entry.reason || '—')}</div>
            <div class="wallet-history-date">${formatTransactionDate(entry.createdUtc)} • ADMIN ${escapeHtml((entry.actorId || '').substring(0, 10))}</div>
        </div>
        `;
        wrap.appendChild(row);
        });
        } catch (e) {
            wrap.innerHTML = `<div class="wallet-history-empty">${escapeHtml(e.message)}</div>`;
            }
        }

        // ──────────────────────────────────────────────────
        //  ADMIN — PLAYER DETAIL VIEW
        // ──────────────────────────────────────────────────
        async function adminViewPlayerDetail(userId) {
            try {
                const detail = await apiCall('GET', `/api/admin/users/${userId}/detail`);
                const u = detail.user;
                const content = document.getElementById('admin-player-detail-content');
                if (!content) return;

                // Hide all panes, show detail
                ['dashboard', 'players', 'agents', 'machines', 'audit', 'player-detail'].forEach(t => {
                    const pane = document.getElementById(`admin-pane-${t}`);
                    if (pane) { pane.classList.remove('is-active'); pane.style.display = 'none'; }
                });
                const detailPane = document.getElementById('admin-pane-player-detail');
                if (detailPane) { detailPane.classList.add('is-active'); detailPane.style.display = 'block'; }

                content.innerHTML = `
                    <div class="wallet-history-row" style="background:#1a1a2e;padding:12px;border-radius:4px;margin-bottom:10px;">
                        <div class="wallet-history-type" style="font-size:16px;">${escapeHtml(u.username).toUpperCase()} — ${escapeHtml(u.displayName)}</div>
                        <div class="wallet-history-date">${escapeHtml(u.fullName || 'No Name')} • ${escapeHtml(u.role).toUpperCase()}</div>
                        <div class="wallet-history-date">${escapeHtml(detail.email || 'No email')} • ${escapeHtml(u.phoneNumber)}</div>
                        <div class="wallet-history-date">WALLET ${formatNum(u.walletBalance)} • CREDIT ${formatNum(detail.credit)} • TOTAL WINS ${detail.totalWins}</div>
                        <div class="wallet-history-date">AGENT ${detail.agentId || 'None'} • GENERATED ID ${escapeHtml(detail.generatedId)}</div>
                        <div class="wallet-history-date">CREATED ${formatTransactionDate(u.createdUtc)} • LAST SEEN ${formatTransactionDate(u.lastSeenUtc)}</div>
                        <div class="wallet-history-date">MINIMUM OUT ${formatNum(detail.minimumOut)} • BONUS COUNT ${detail.bonusRechargeCount} • NET LOSS ${formatNum(detail.sessionNetLoss)}</div>
                    </div>

                    <div class="wallet-history-title">RECENT LEDGER (25)</div>
                    ${(detail.recentLedger || []).length === 0 ? '<div class="wallet-history-empty">NO TRANSACTIONS</div>' :
                        (detail.recentLedger || []).map(entry => `
                            <div class="wallet-history-row admin-data-row">
                                <div class="wallet-history-info">
                                    <div class="wallet-history-type">${entry.type} <span class="admin-badge">${entry.amount >= 0 ? '+' + formatNum(entry.amount) : formatNum(entry.amount)}</span></div>
                                    <div class="wallet-history-date">BAL ${formatNum(entry.balanceAfter)} • ${entry.reference}</div>
                                    <div class="wallet-history-date">${formatTransactionDate(entry.createdUtc)}</div>
                                </div>
                            </div>
                        `).join('')}

                    <div class="wallet-history-title" style="margin-top:12px;">SESSIONS (${(detail.sessions || []).length})</div>
                    ${(detail.sessions || []).length === 0 ? '<div class="wallet-history-empty">NO ACTIVE SESSIONS</div>' :
                        (detail.sessions || []).map(session => `
                            <div class="wallet-history-row admin-data-row">
                                <div class="wallet-history-info">
                                    <div class="wallet-history-type">MACHINE ${session.machineId}: ${escapeHtml(session.machineName)}</div>
                                    <div class="wallet-history-date">CREDITS ${formatNum(session.machineCredits)} • CASH IN ${formatNum(session.totalCashIn)} • ${session.isMachineClosed ? 'CLOSED' : 'OPEN'}</div>
                                    <div class="wallet-history-date">SINCE ${formatTransactionDate(session.createdUtc)}</div>
                                </div>
                            </div>
                        `).join('')}

                    <div class="wallet-history-title" style="margin-top:12px;">ACTIVE ROUNDS (${(detail.activeRounds || []).length})</div>
                    ${(detail.activeRounds || []).length === 0 ? '<div class="wallet-history-empty">NO ACTIVE ROUNDS</div>' :
                        (detail.activeRounds || []).map(round => `
                            <div class="wallet-history-row admin-data-row">
                                <div class="wallet-history-info">
                                    <div class="wallet-history-type">MACHINE ${round.machineId}: ${escapeHtml(round.machineName)} <span class="admin-badge is-warn">${round.phase}</span></div>
                                    <div class="wallet-history-date">BET ${formatNum(round.betAmount)} • HAND ${escapeHtml(round.handRank)} • WIN ${formatNum(round.winAmount)}</div>
                                    <div class="wallet-history-date">${formatTransactionDate(round.createdUtc)} • AGE ${round.ageSeconds}s</div>
                                </div>
                            </div>
                        `).join('')}
                `;
            } catch (e) {
                await customAlert('ERROR', 'Failed to load player detail: ' + e.message);
            }
        }

async function adminSetUserRole(userId, currentRole) {
    const newRole = await customPrompt(
        'SET USER ROLE',
        `Current role: ${currentRole}\nEnter new role (Player / Agent / Admin / Auditor / Tester):`,
        currentRole,
        false,
        v => ['Player', 'Agent', 'Admin', 'Auditor', 'Tester'].includes(v.trim()) ? null : 'Role must be Player, Agent, Admin, Auditor, or Tester'
    );
    if (!newRole) return;
    try {
        await apiCall('POST', `/api/admin/users/${userId}/role`, { role: newRole.trim() });
        await customAlert('SUCCESS', `User role updated to ${newRole.trim()}.`);
        loadAdminUsers();
    } catch (e) {
        await customAlert('ERROR', 'Role update failed: ' + e.message);
    }
}

async function adminAssignSingleUserToAgent(userId) {
    if (!adminAgents || !adminAgents.length) {
        adminAgents = await apiCall('GET', GAME_CONFIG.api.agents);
    }
    const agentListStr = adminAgents.map(a => `${a.id}: ${a.name} (${a.code})`).join('\n');
    const res = await customPrompt(
        'ASSIGN AGENT TO USER',
        `Available Agents:\n${agentListStr}\n\nEnter Agent ID (or 0 to unassign):`,
        adminAgents.length ? adminAgents[0].id.toString() : '0',
        true,
        v => !isNaN(Number(v)) ? null : 'Enter a valid numeric Agent ID'
    );
    if (res === null) return;
    const agentId = Number(res);

    try {
        await apiCall('POST', '/api/admin/users/bulk-assign-agent', {
            userIds: [userId],
            agentId: agentId === 0 ? null : agentId
        });
        await customAlert('SUCCESS', 'Agent assigned successfully.');
        loadAdminUsers();
    } catch (e) {
        await customAlert('ERROR', 'Assign agent failed: ' + e.message);
    }
}

async function loadAdminMachines() {
    const wrap = document.getElementById('admin-machines-list');
    if (!wrap) return;
    window.CabinetAdminVNext?.loadAdminMachineOverview?.();
    wrap.innerHTML = '<div class="wallet-history-empty">LOADING MACHINES...</div>';
    try {
        adminMachines = await apiCall('GET', GAME_CONFIG.api.adminMachines);
        if (!adminMachines.length) {
            wrap.innerHTML = '<div class="wallet-history-empty">NO MACHINES FOUND</div>';
            updateAdminStats();
            return;
        }
        wrap.innerHTML = '';
        adminMachines.forEach(machine => {
            const row = document.createElement('div');
            row.className = 'wallet-history-row admin-data-row';
            const obsRtp = (Number(machine.observedRtp || 0) * 100).toFixed(2);
            const tgtRtp = (Number(machine.targetRtp || 0) * 100).toFixed(2);
            const rtp = window.CabinetAdminVNext?.observedRtpPresentation?.({
                observedRtp: machine.observedRtp,
                sampleSize: machine.roundCount,
                minimumSampleSize: machine.observedRtpMinimumSampleSize,
                confidenceStatus: machine.observedRtpConfidenceStatus
            });
            const sessionsHtml = (machine.sessions || []).map(s =>
                `<div class="wallet-history-date">\u25B6 ${escapeHtml(s.username || 'unknown').toUpperCase()} \u2022 ${formatNum(s.machineCredits)} CR \u2022 IN ${formatNum(s.totalCashIn)}${s.isMachineClosed ? ' \u2022 CLOSED' : ''}</div>`
            ).join('');
            row.innerHTML = `
                <div class="wallet-history-info">
                    <div class="wallet-history-type">#${machine.machineId} ${escapeHtml(machine.name || 'MACHINE')}</div>
                    <div class="wallet-history-date">${rtp ? escapeHtml(rtp.value) : `RTP ${obsRtp}%`} / TGT ${tgtRtp}% / ${escapeHtml(machine.phase || 'N/A')}</div>
                    ${rtp ? `<div class="wallet-history-date">${escapeHtml(rtp.detail)}</div>` : `<div class="wallet-history-date">SAMPLE ${formatNum(machine.roundCount || 0)} ROUNDS</div>`}
                    <div class="wallet-history-date">NET ${formatNum(machine.netSinceLastClose || 0)}</div>
                    <div class="wallet-history-date">5\u2660 DROUGHT ${machine.roundsSinceLucky5Hit || 0} \u2022 LIVE ${machine.activeRounds || 0}</div>
                    <div class="wallet-history-date">FH ${formatNum(machine.jackpotFullHouse || 0)} (${RANK_NAMES[machine.jackpotFullHouseRank] || 'A'})</div>
                    <div class="wallet-history-date">4K-A ${formatNum(machine.jackpotFourOfAKindA || 0)} / 4K-B ${formatNum(machine.jackpotFourOfAKindB || 0)}</div>
                    <div class="wallet-history-date">SF ${formatNum(machine.jackpotStraightFlush || 0)}</div>
                    ${sessionsHtml}
                </div>
                <div class="admin-row-actions">
                    <button class="lobby-btn lobby-btn-sm" data-reset-machine="${machine.machineId}" data-admin-write>RESET</button>
                </div>
            `;
            wrap.appendChild(row);
        });
        wrap.querySelectorAll('[data-reset-machine]').forEach(btn => btn.addEventListener('click', async () => {
            const yes = await customConfirm('RESET MACHINE', `Reset machine ${btn.dataset.resetMachine}? Active rounds must be empty.`);
            if (!yes) return;
            try {
                await apiCall('POST', getAdminMachineResetPath(btn.dataset.resetMachine));
                await customAlert('SUCCESS', `Machine ${btn.dataset.resetMachine} has been reset.`);
                await loadAdminMachines();
            } catch (e) {
                await customAlert('ERROR', e.message);
            }
        }));
        updateAdminStats();
        window.CabinetAdminVNext?.applyRoleUi?.();
    } catch (e) {
        wrap.innerHTML = `<div class="wallet-history-empty">${escapeHtml(e.message)}</div>`;
    }
}

async function runCabinetDeparture(action) {
    if (cabinetModalOpen || cabinetDeparturePending) return;
    cabinetDeparturePending = true;
    const cabinet = $('#game-screen');
    cabinet.inert = true;
    setButtonStates();
    try {
        const recovery = holdInputRecovery;
        if (recovery) {
            recovery.controller.abort();
            await recovery.request?.catch(() => {});
        }
        await action();
    } finally {
        cabinetDeparturePending = false;
        cabinet.inert = false;
        setButtonStates();
        if (cabinet.classList.contains('active')) $('#btn-menu').focus({ preventScroll: true });
    }
}

async function backToLobbyFromGame() {
    setMenuPanelOpen(false);
    if (gameState !== 'idle' && gameState !== 'win') {
        const yes = await customConfirm('LEAVE GAME', 'Leave the game? Any current round may be affected.');
        if (!yes) return;
    }
    const previousMachineId = machineId;
    if (previousMachineId > 0 && !isSpectatorMode) {
        await leaveMachine(previousMachineId);
    }
    resetGameRuntimeState({ clearSelection: true });
    await showLobby();
}

async function enterLobbyAfterLogin(profileData) {
    walletBalance = profileData.walletBalance;
    storeUserInfo(profileData.username, profileData.role);
    if (window.Lucky5Analytics) {
        window.Lucky5Analytics.identify(profileData.userId, {
            role: profileData.role,
            agent_id: profileData.agentId
        });
        window.Lucky5Analytics.track('login_completed', {
            role: profileData.role,
            wallet_balance: profileData.walletBalance
        });
    }
    $('#auth-screen').style.display = 'none';
    if (window.CabinetFirebase) {
        try {
            const cfg = await apiCall('GET', '/api/config/firebase');
            if (cfg && cfg.configured && cfg.config) {
                window.LUCKY5_FIREBASE_CONFIG = cfg.config;
                CabinetFirebase.init();
            }
        } catch (_) { /* non-critical */ }
    }
    await showLobby();
}

async function initGame(options = {}) {
    const { allowLobbyFallback = false } = options;
    isSpectatorMode = Boolean(options.isSpectator);
    _initializingCabinet = true;
    setButtonStates();
    // Reset per-machine state/version trackers so a newly joined machine is not
    // blocked by stale high-water marks carried over from a previous machine.
    clientStateVersion = 0;
    clientSequenceNumber = 0;
    _lastAppliedStateVersion = 0;
    _deferredCabinetSnapshot = null;
    _deferredServerSnapshotVersion = 0;
    reservedStake = 0;
    reservationId = null;
    reservationExpiresUtc = null;
    currentBet = 0;
    lastPlayedStake = 0;
    repeatStake = 0;
    try {
        const [machineData, rulesData] = await Promise.all([
            apiCall('GET', GAME_CONFIG.api.machines),
            apiCall('GET', GAME_CONFIG.api.defaultRules)
        ]);
        machines = machineData;
        paytable = rulesData.payoutMultipliers;
        if (machines.length > 0) {
            const selectedMachine = machines.find(m => m.id === machineId);
            const hasExplicitSelection = Number.isInteger(machineId) && machineId > 0;
            const activeMachine = selectedMachine || (!hasExplicitSelection ? machines[0] : null);

            if (!activeMachine) {
                throw new Error(`Selected machine ${machineId} is unavailable`);
            }

            if (!selectedMachine) {
                machineId = activeMachine.id;
            }

            sessionStorage.setItem('lucky5_machineId', machineId);
        }

        const profile = await apiCall('GET', GAME_CONFIG.api.profile);
        walletBalance = profile.walletBalance;
        if (typeof ensureDeckPreloaded === 'function') {
            // Bound preload wait before initial card restore so warm CacheStorage blobs
            // hydrate with zero network fetches while slow/broken networks never block entry.
            await Promise.race([
                ensureDeckPreloaded().catch(() => {}),
                new Promise(resolve => setTimeout(resolve, 600))
            ]);
        }
        await recoverPendingCabinetCommand();
        const session = await fetchMachineSession();
        updateCredits();
        updateStakeDisplay();
        updatePaytable();
        updateJackpotSelectedRow();
        updateBonusHandText();

        let cabinetSnapshot = null;
        try {
            const [machineState, cabinetSnapshotResponse] = await Promise.all([
                apiCall('GET', GAME_CONFIG.api.machineState(machineId)).catch(() => null),
                fetchCabinetSnapshot().catch(() => null)
            ]);
            cabinetSnapshot = cabinetSnapshotResponse;

            if (machineState && machineState.jackpots) {
                updateJackpotDisplay(machineState.jackpots);
            }

            if (!holdNeedsSnapshot) applyCabinetSnapshot(cabinetSnapshot);
        } catch (e) {}

        const reconciledHold = holdNeedsSnapshot && applyFreshCabinetSnapshot(cabinetSnapshot);
        // Prefer the authoritative cabinet snapshot (carries advised_holds, held_indexes, and double-up state);
        // fall back to legacy active-round endpoint only if cabinet snapshot is unavailable.
        const roundSnapshot = reconciledHold ? null
            : (holdNeedsSnapshot ? null : buildRoundSnapshotFromCabinetSnapshot(cabinetSnapshot))
                || (await fetchActiveRoundState());
        if (roundSnapshot) {
            restoreRoundFromSnapshot(roundSnapshot);
        } else if (!reconciledHold) {
            if (allowLobbyFallback && !hasRecoverableMachineSession(session, cabinetSnapshot)) {
                resetGameRuntimeState({ clearSelection: true });
                await showLobby();
                return;
            }
            gameState = 'idle';
            jackpotRankArmed = false;
            window.jackpotRankArmed = false;
            const snapshotState = holdNeedsSnapshot ? null : applyCabinetSnapshot(cabinetSnapshot);
            refreshIdleMachineState(snapshotState?.message || null);
        }

        await setupSignalR();
        if (isSpectatorMode) {
            await joinMachineAsSpectator(machineId);
            setButtonStates();
            showMessage('SPECTATOR MODE', 'win');
        } else {
            await joinMachine(machineId);
        }

    } catch (e) {
        showMessage('Error: ' + e.message, 'lose');
    } finally {
        _initializingCabinet = false;
        setButtonStates();
    }
}

// ── 11. DOM BOOTSTRAP ──────────────────────────────────────────────────
document.addEventListener('DOMContentLoaded', async () => {
    await loadGameRules();
    const urlParams = new URLSearchParams(window.location.search);
    const urlToken = urlParams.get('token') || urlParams.get('auth');
    if (urlToken) {
        storeToken(urlToken);
        urlParams.delete('token');
        urlParams.delete('auth');
        const newSearch = urlParams.toString();
        const newUrl = window.location.pathname + (newSearch ? '?' + newSearch : '');
        window.history.replaceState({}, '', newUrl);
    }

    applyDoubleUpInfoCopy();
    updateDoubleUpInfoPanel();
    updateViewportUnit();
    window.addEventListener('resize', updateViewportUnit);
    window.addEventListener('orientationchange', updateViewportUnit);
    debugLog('boot', { apiBase: API, userAgent: navigator.userAgent });
    if (window.Lucky5Analytics) window.Lucky5Analytics.track('auth_screen_viewed', { mode: 'login' });
    updateMenuVisibility();
    updateLobbyUsername();
    
    // Auto-enable wake lock on any user interaction gesture (touch, click, key)
    const enableWakeLock = () => {
        if (typeof Wakelock !== 'undefined') {
            Wakelock.toggle(true).catch(err => console.debug('WakeLock toggle failed:', err));
        }
    };
    window.addEventListener('click', enableWakeLock);
    window.addEventListener('touchstart', enableWakeLock);
    window.addEventListener('keydown', enableWakeLock);

    if (window.CabinetBonus) CabinetBonus.init();
    const authBtn = $('#auth-submit');
    if (authBtn) {
        authBtn.disabled = false;
        authBtn.textContent = 'LOGIN';
    }

    let assetsReady = false;
    preloadAllAssets().then(() => {
        assetsReady = true;
        if (authBtn && authBtn.textContent === 'LOADING...') {
            authBtn.disabled = false;
            authBtn.textContent = isLogin ? 'LOGIN' : 'SIGN UP';
        }
        if (window.CabinetStage) {
            CabinetStage.initButtonAssets();
            if (gameState === 'idle' && _stageAnimations === 0 && !cards.length) {
                CabinetStage.initCardSlots();
            }
            if (typeof CabinetStage.precacheAllCards === 'function') {
                CabinetStage.precacheAllCards();
            }
        }
    }).catch((err) => {
        console.warn('[AssetLoader] Preload catch:', err);
        assetsReady = true;
        if (authBtn && authBtn.textContent === 'LOADING...') {
            authBtn.disabled = false;
            authBtn.textContent = isLogin ? 'LOGIN' : 'SIGN UP';
        }
    });

    const authScreen = $('#auth-screen');
    const authError = $('#auth-error');
    const authToggle = $('#auth-toggle');
    const authForm = $('#auth-form');
    let isLogin = true;
    let pendingSignup = null;

    if (authForm) {
        authForm.addEventListener('submit', (e) => {
            e.preventDefault();
            if (authBtn) authBtn.click();
        });
    }

    if (authToggle) {
        authToggle.addEventListener('click', () => {
            isLogin = !isLogin;
            $('#auth-title').textContent = isLogin ? 'LOGIN' : 'SIGN UP';
            if (authBtn) authBtn.textContent = isLogin ? 'LOGIN' : 'SIGN UP';
            authToggle.innerHTML = isLogin
                ? '<span class="auth-toggle-label">NO ACCOUNT?</span> <span>SIGN UP</span>'
                : '<span class="auth-toggle-label">HAVE ACCOUNT?</span> <span>LOGIN</span>';
            if (authError) authError.textContent = '';
            pendingSignup = null;
            if (otpInput) otpInput.value = '';
            showOtpPanel(false);
        });
    }

    const otpPanel = $('#otp-panel');
    const otpInput = $('#auth-otp');
    const verifyOtpBtn = $('#auth-verify-otp');
    const resendOtpBtn = $('#auth-resend-otp');

    const setAuthBusy = (busy, label) => {
        if (authBtn) {
            authBtn.disabled = busy;
            authBtn.textContent = label || (isLogin ? 'LOGIN' : 'SIGN UP');
        }
        if (verifyOtpBtn) verifyOtpBtn.disabled = busy;
        if (resendOtpBtn) resendOtpBtn.disabled = busy;
    };

    const showOtpPanel = (show) => {
        if (!otpPanel) return;
        otpPanel.hidden = !show;
        if (show) otpInput?.focus();
    };

    const authFailureMessage = (error, fallback) => {
        const status = Number(error?.status || error?.data?.status || 0);
        const serverMessage = String(error?.message || '').trim();
        const isGenericMessage = !serverMessage || /^request failed/i.test(serverMessage);
        if (status === 409) return isGenericMessage ? 'That username is already in use.' : serverMessage;
        if (status === 429) return 'Too many attempts. Please wait and try again.';
        if (status === 403) return 'Registration is unavailable on this service.';
        if (status === 400) {
            return isGenericMessage
                ? 'The details could not be accepted. Check the details and try again.'
                : serverMessage;
        }
        if (status >= 500) return 'The service is temporarily unavailable. Please try again in a moment.';
        if (!navigator.onLine) return 'You appear to be offline. Check your connection and try again.';
        return fallback;
    };

    const finishLogin = async (username, password) => {
        const data = await doLogin(username, password);
        const accessToken = data?.tokens?.accessToken || data?.tokens?.AccessToken || data?.accessToken;
        if (!accessToken) throw new Error('Access token missing from login response');
        storeToken(accessToken);
        const profileData = data.profile || data.Profile || data;
        await enterLobbyAfterLogin(profileData);
    };

    if (authBtn) {
        authBtn.addEventListener('click', async () => {
            const usernameInput = $('#auth-username');
            const passwordInput = $('#auth-password');
            const username = usernameInput ? usernameInput.value.trim() : '';
            const password = passwordInput ? passwordInput.value.trim() : '';
            if (!username || !password) {
                if (authError) authError.textContent = 'Fill in all fields';
                return;
            }
            if (authError) authError.textContent = '';
            setAuthBusy(true, 'LOADING...');
            try {
                if (isLogin) {
                    await finishLogin(username, password);
                    return;
                }
                pendingSignup = { username, password };
                const signup = await doSignup(username, password);
                showOtpPanel(true);
                const previewCode = signup?.otp?.previewCode || signup?.otp?.PreviewCode || '';
                if (authError) {
                    authError.textContent = previewCode
                        ? `TEST CONFIRMATION CODE: ${previewCode} — enter it below to finish.`
                        : 'Enter the confirmation code sent to your account.';
                }
                setAuthBusy(false, 'SIGN UP');
            } catch (e) {
                console.error('[Auth] Sign-up/login failed', e);
                pendingSignup = null;
                showOtpPanel(false);
                if (authError) authError.textContent = authFailureMessage(e, 'Authentication failed. Please try again.');
                setAuthBusy(false);
            }
        });
    }

    verifyOtpBtn?.addEventListener('click', async () => {
        const otpCode = otpInput?.value.trim() || '';
        if (!pendingSignup || !/^\d{4,8}$/.test(otpCode)) {
            if (authError) authError.textContent = 'Enter the confirmation code from your message.';
            return;
        }
        setAuthBusy(true, 'VERIFYING...');
        try {
            await doVerifyOtp(pendingSignup.username, otpCode);
            const signup = pendingSignup;
            pendingSignup = null;
            showOtpPanel(false);
            await finishLogin(signup.username, signup.password);
        } catch (e) {
            console.error('[Auth] OTP verification failed', e);
            if (authError) authError.textContent = authFailureMessage(e, 'That confirmation code is invalid or expired.');
            setAuthBusy(false, 'SIGN UP');
        }
    });

    resendOtpBtn?.addEventListener('click', async () => {
        if (!pendingSignup) return;
        setAuthBusy(true, 'RESENDING...');
        try {
            const resent = await apiCall('POST', '/api/Auth/resend-otp', { username: pendingSignup.username });
            const previewCode = resent?.otp?.previewCode || resent?.otp?.PreviewCode || '';
            if (authError) {
                authError.textContent = previewCode
                    ? `TEST CONFIRMATION CODE: ${previewCode} — enter it below to finish.`
                    : 'A new confirmation code was requested.';
            }
        } catch (e) {
            console.error('[Auth] OTP resend failed', e);
            if (authError) authError.textContent = authFailureMessage(e, 'Unable to resend the code right now.');
        } finally {
            setAuthBusy(false, 'SIGN UP');
        }
    });

    bindSingleButton('btn-bet', doBet);
    bindSingleButton('btn-deal', doDeal);
    bindSingleButton('btn-cancel', cancelHold);
    bindSingleButton('btn-take-score', () => {
        if (gameState === 'doubleup') duTakeScore();
        else mainTakeScore();
    });
    bindSingleButton('btn-take-half', () => {
        if (gameState === 'doubleup') duTakeHalf();
        else mainTakeHalf();
    });

    const cardArea = $('#card-area');
    cardArea.addEventListener('click', activateCardHold);
    cardArea.addEventListener('keydown', activateCardHold);

    $$('.cab-hold').forEach(btn => {
        btn.addEventListener('click', () => {
            if (cabinetInputsLocked()) return;
            const idx = parseInt(btn.dataset.index);
            const activate = () => {
                if (idx === 0 && canAdjustJackpotRank()) cycleJackpotRank();
                else toggleHold(idx);
            };
            if (window.CabinetInput) window.CabinetInput.trigger(`cab-hold-${idx}`, activate);
            else activate();
        });
    });

    $('#btn-big').addEventListener('click', () => {
        const handler = () => {
            if (gameState === 'win') {
                startDoubleUpFlow();
            } else if (gameState === 'doubleup') {
                doDoubleUp('Big');
            }
        };
        if (window.CabinetInput) {
            window.CabinetInput.trigger('btn-big', handler);
        } else {
            handler();
        }
    });
    $('#btn-small').addEventListener('click', () => {
        const handler = () => {
            if (gameState === 'win') {
                startDoubleUpFlow();
            } else if (gameState === 'doubleup') {
                doDoubleUp('Small');
            }
        };
        if (window.CabinetInput) {
            window.CabinetInput.trigger('btn-small', handler);
        } else {
            handler();
        }
    });

    const menuBtn = $('#btn-menu');
    const menuPanel = $('#menu-panel');
    if (menuBtn && menuPanel) {
        menuBtn.addEventListener('click', () => {
            setMenuPanelOpen(true);
        });
        $('#btn-close-menu').addEventListener('click', () => {
            setMenuPanelOpen(false);
        });
        $('#btn-logout-menu').addEventListener('click', () => {
            setMenuPanelOpen(false);
            runCabinetDeparture(doLogout);
        });
        const cashInBtn = document.getElementById('btn-cash-in');
        if (cashInBtn) cashInBtn.addEventListener('click', async () => {
            try {
                if (gameState !== 'idle') throw new Error('Finish the current round first');
                const maxIn = walletBalance;
                if (maxIn <= 0) throw new Error('No wallet balance to deposit');
                setMenuPanelOpen(false);
                const raw = await customPrompt(
                    'CASH IN MACHINE',
                    `Enter amount to deposit (Max: ${formatNum(maxIn)}):`,
                    String(Math.min(200000, maxIn)),
                    true, // numericOnly
                    (val) => {
                        if (!val) return 'Amount is required';
                        if (!/^\d+$/.test(val)) return 'Amount must contain digits only';
                        const num = Number(val);
                        if (num <= 0) return 'Amount must be greater than zero';
                        if (num > maxIn) return `Amount exceeds available wallet balance (${formatNum(maxIn)})`;
                        return null;
                    }
                );
                if (!raw) return;
                const amount = Number(raw);
                const session = await cashInMachine(amount);
                await fetchMachineSession();
                refreshIdleMachineState(`CASHED IN ${formatNum(amount)} - MACHINE ${formatNum(session.machineCredits)}`, 'win');
                setMenuPanelOpen(false);
            } catch (e) {
                showMessage(e.message, 'lose');
            }
        });
        const cashOutBtn = document.getElementById('btn-cash-out');
        if (cashOutBtn) cashOutBtn.addEventListener('click', async () => {
            try {
                if (gameState !== 'idle') throw new Error('Finish the current round first');
                if (!machineCanCashOut) throw new Error(`Cash out unlocks at ${formatNum(machineCashOutThreshold)} or when the machine closes`);
                const session = await cashOutMachine();
                await fetchMachineSession();
                refreshIdleMachineState(`CASHED OUT - WALLET ${formatNum(session.walletBalance)}`, 'win');
                setMenuPanelOpen(false);
            } catch (e) {
                showMessage(e.message, 'lose');
            }
        });
        $('#btn-reset-machine').addEventListener('click', async () => {
            if (currentRole !== 'admin') return;
            const yes = await customConfirm('RESET MACHINE', 'Reset machine state only? Active rounds must be empty.');
            if (!yes) return;
            try {
                const snapshot = await submitCabinetCommand('reset_machine', {}, true);
                if (snapshot) receiveCabinetSnapshot(snapshot);
                setMenuPanelOpen(false);
                showMessage('MACHINE RESET COMPLETE', 'win');
                refreshIdleMachineState('MACHINE RESET COMPLETE', 'win');
            } catch (e) {
                showMessage('RESET FAILED: ' + e.message, 'lose');
            }
        });
    }

    const gameBackBtn = document.getElementById('game-back-lobby');
    if (gameBackBtn) {
        gameBackBtn.addEventListener('click', () => runCabinetDeparture(backToLobbyFromGame));
    }

    const lobbyLogoutBtn = document.getElementById('lobby-logout-btn');
    if (lobbyLogoutBtn) {
        lobbyLogoutBtn.addEventListener('click', doLogout);
    }

    const lobbyWalletBtn = document.getElementById('lobby-wallet-btn');
    if (lobbyWalletBtn) {
        lobbyWalletBtn.addEventListener('click', showWallet);
    }

    const walletBackBtn = document.getElementById('wallet-back-btn');
    if (walletBackBtn) {
        walletBackBtn.addEventListener('click', showLobby);
    }

    const adminBackBtn = document.getElementById('admin-back-btn');
    if (adminBackBtn) adminBackBtn.addEventListener('click', showLobby);

    // Admin Subnav Tab Switching
    document.querySelectorAll('.admin-tab-btn').forEach(btn => {
        btn.addEventListener('click', () => {
            const targetTab = btn.dataset.tab;
            if (window.CabinetAdminVNext && !window.CabinetAdminVNext.isTabAllowed(targetTab)) return;
            document.querySelectorAll('.admin-tab-btn').forEach(b => b.classList.remove('is-active'));
            document.querySelectorAll('.admin-tab-pane').forEach(p => {
                p.classList.remove('is-active');
                p.style.display = 'none';
            });

            btn.classList.add('is-active');
            const targetPane = document.getElementById(`admin-pane-${targetTab}`);
            if (targetPane) {
                targetPane.classList.add('is-active');
                targetPane.style.display = 'block';
            }

            // Lazy/refresh data on tab switch
                        if (targetTab === 'dashboard') loadAdminDashboard();
                        if (targetTab === 'players') loadAdminUsers(document.getElementById('admin-user-search')?.value || '');
                        if (targetTab === 'agents') loadAdminAgents();
                        if (targetTab === 'machines') loadAdminMachines();
                        if (targetTab === 'audit') loadAdminAuditLog();
                        if (targetTab === 'rounds') window.CabinetAdminVNext?.loadAdminRounds?.();
                        if (targetTab === 'agent-tools') window.CabinetAdminVNext?.loadAdminAgentRegistry?.();
        });
    });

    const adminUserSearchBtn = document.getElementById('admin-user-search-btn');
    if (adminUserSearchBtn) adminUserSearchBtn.addEventListener('click', () => loadAdminUsers(document.getElementById('admin-user-search')?.value || ''));
    const adminUserRefreshBtn = document.getElementById('admin-user-refresh-btn');
    if (adminUserRefreshBtn) adminUserRefreshBtn.addEventListener('click', () => {
        const input = document.getElementById('admin-user-search');
        if (input) input.value = '';
        loadAdminUsers('');
    });
    const adminCreateUserBtn = document.getElementById('admin-create-user-btn');
    if (adminCreateUserBtn) adminCreateUserBtn.addEventListener('click', adminCreateUser);
    const adminBulkAssignBtn = document.getElementById('admin-bulk-assign-btn');
    if (adminBulkAssignBtn) adminBulkAssignBtn.addEventListener('click', adminBulkAssignAgent);
    const adminMachineRefreshBtn = document.getElementById('admin-machine-refresh-btn');
    if (adminMachineRefreshBtn) adminMachineRefreshBtn.addEventListener('click', loadAdminMachines);
    const adminAgentCreateBtn = document.getElementById('admin-agent-create-btn');
    if (adminAgentCreateBtn) adminAgentCreateBtn.addEventListener('click', createAdminAgent);
    const adminAgentRefreshBtn = document.getElementById('admin-agent-refresh-btn');
    if (adminAgentRefreshBtn) adminAgentRefreshBtn.addEventListener('click', loadAdminAgents);
    const adminAuditRefreshBtn = document.getElementById('admin-audit-refresh-btn');
    if (adminAuditRefreshBtn) adminAuditRefreshBtn.addEventListener('click', loadAdminAuditLog);
    const adminPlayerDetailBackBtn = document.getElementById('admin-player-detail-back-btn');
    if (adminPlayerDetailBackBtn) adminPlayerDetailBackBtn.addEventListener('click', () => {
        // Switch back to players tab
        document.querySelectorAll('.admin-tab-btn').forEach(b => b.classList.remove('is-active'));
        const playerTabBtn = document.querySelector('.admin-tab-btn[data-tab="players"]');
        if (playerTabBtn) { playerTabBtn.classList.add('is-active'); playerTabBtn.click(); }
    });

    const navLobby = document.getElementById('nav-lobby');
    const navWallet = document.getElementById('nav-wallet');
    const navAdmin = document.getElementById('nav-admin');
    if (navLobby) navLobby.addEventListener('click', showLobby);
    if (navWallet) navWallet.addEventListener('click', showWallet);
    if (navAdmin) navAdmin.addEventListener('click', showAdmin);

    if (token) {
        authScreen.style.display = 'none';
        (async () => {
            try {
                const profile = await apiCall('GET', GAME_CONFIG.api.profile);
                walletBalance = profile.walletBalance;
                storeUserInfo(profile.username, profile.role);
                const savedMachine = sessionStorage.getItem('lucky5_machineId');
                if (savedMachine) {
                    machineId = parseInt(savedMachine, 10);
                    activateShellScreen('game', null);
                    await initGame({ allowLobbyFallback: true });
                } else {
                    await showLobby();
                }
            } catch (e) {
                clearToken();
                authScreen.style.display = '';
            }
        })();
    }

    if (typeof PaytableCanvas !== 'undefined') {
        PaytableCanvas.init();
    }
    
    if (typeof DuBoardCanvas !== 'undefined') {
        DuBoardCanvas.init();
    }

    scaleCabinet();
});

function scaleCabinet() {
    // FIXED 2026-06-27: Removed JS transform scaling that caused letterboxing.
    // The CSS layout system (cabinet-layout-vnext.css) now handles responsive
    // scaling via container queries (cqh/cqw units) and viewport-relative sizing.
    // This function is kept as a no-op for backward compatibility.
}

function updateBonusHandText() {
    const el = document.getElementById('bonus-hand-text');
    if (el) {
        el.textContent = "4 OF A KIND WINS BONUS";
    }
}

window.addEventListener('resize', scaleCabinet);

window.addEventListener('online', () => {
    isOnline = true;
    hideOfflineBanner();
    if (window.CabinetSyncState) {
        window.CabinetSyncState.setState('syncing', 'Back online — reconciling');
    }
    showMessage('RECONNECTED');
    if (token) {
        (async () => {
            try {
                const ok = await reconcileCabinetFromServer();
                if (ok) hideNetworkErrorBanner();
                else showNetworkErrorBanner('RECONCILE FAILED', reconcileCabinetFromServer);
            } catch (_) {
                showNetworkErrorBanner('RECONCILE FAILED', reconcileCabinetFromServer);
            }
        })();
    }
});

window.addEventListener('offline', () => {
    isOnline = false;
    showOfflineBanner();
    if (window.CabinetSyncState) {
        window.CabinetSyncState.setState('offline', 'Waiting for connection', { manualRetry: true });
    }
});

let _lastVisibilityHiddenAt = 0;
if (typeof document !== 'undefined') {
    document.addEventListener('visibilitychange', () => {
        if (document.visibilityState === 'hidden') {
            _lastVisibilityHiddenAt = Date.now();
            return;
        }
        if (document.visibilityState !== 'visible' || !token || machineId <= 0 || !isOnline) return;
        const sleptMs = _lastVisibilityHiddenAt > 0 ? Date.now() - _lastVisibilityHiddenAt : 0;
        _lastVisibilityHiddenAt = 0;
        // Reconcile whenever a tab wakes up after sleep or disconnected hub.
        if (sleptMs >= 1000 || !isHubConnected()) {
            (async () => {
                try {
                    if (window.CabinetSyncState) {
                        window.CabinetSyncState.setState('syncing', 'Syncing after wake');
                    }
                    const ok = await reconcileCabinetFromServer();
                    if (ok) hideNetworkErrorBanner();
                    else showNetworkErrorBanner('WAKE SYNC FAILED', reconcileCabinetFromServer);
                } catch (_) {
                    showNetworkErrorBanner('WAKE SYNC FAILED', reconcileCabinetFromServer);
                }
            })();
        }
    });
}
function syncCabinetA11yHud(lastActionOverride) {
    if (!window.CabinetA11yHud || typeof window.CabinetA11yHud.updateHud !== 'function') return;
    const activeMachine = Array.isArray(machines) ? machines.find(m => m.id === machineId) : null;
    const syncSnap = window.CabinetSyncState?.getState?.();
    const offlineNow = !isOnline || (typeof navigator !== 'undefined' && navigator.onLine === false);
    window.CabinetA11yHud.updateHud({
        gameState,
        syncState: offlineNow ? 'offline' : (syncSnap?.state || 'ready'),
        syncBusy: Boolean(holdInputRecovery || window.doubleUpRecovery || (typeof _initializingCabinet !== 'undefined' && _initializingCabinet)),
        commandBusy: Boolean(_cabinetCommandBusy || betRampRunning),
        confirmed: !_cabinetCommandBusy && !readPendingCabinetCommand(),
        machineId,
        machineName: activeMachine?.name || '',
        roundId,
        balance,
        currentBet,
        reservedStake,
        repeatStake,
        winAmount,
        stateVersion: clientStateVersion,
        lastAction: lastActionOverride || undefined
    });
}
