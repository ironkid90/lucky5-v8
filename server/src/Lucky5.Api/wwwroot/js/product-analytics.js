/* global window */
(function (root) {
    'use strict';

    const MAX_EVENT_NAME_LENGTH = 64;
    const MAX_PROPERTY_COUNT = 32;
    const MAX_PROPERTY_LENGTH = 128;
    const MAX_PAYLOAD_BYTES = 4096;
    const RATE_LIMIT_WINDOW_MS = 10_000;
    const DEFAULT_MAX_EVENTS_PER_WINDOW = 30;
    const KILL_SWITCH_STORAGE_KEY = 'lucky5_analytics_kill_switch';
    const EVENT_NAME_PATTERN = /^[a-z][a-z0-9_]{0,63}$/;
    const GUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
    const SAFE_CONTEXT_PATTERN = /^[a-z0-9_:-]{1,64}$/i;
    const SAFE_TRACE_PATTERN = /^[a-z0-9:._-]{1,80}$/i;
    const ALLOWED_EVENTS = new Set([
        'machine_selected', 'lobby_viewed', 'login_completed', 'auth_screen_viewed',
        'cash_out_completed', 'cash_in_completed', 'signup_completed', 'logout',
        'machine_entered', 'machine_left', 'bet_reserved', 'deal_completed',
        'hold_updated', 'draw_completed', 'double_up_started', 'double_up_guess',
        'take_half', 'take_score', 'client_exception', 'client_error', 'api_error'
    ]);
    const ALLOWED_PROPERTY_NAMES = new Set([
        'role', 'agent_id', 'mode', 'machine_id', 'game_id', 'as_spectator',
        'wallet_balance', 'machines_available', 'bonus_available', 'amount', 'pool_balance',
        'actor_role', 'is_first_funding', 'kind', 'bet_amount', 'round_id',
        'machine_credits_after', 'variant', 'command_type', 'status', 'error_code', 'phase',
        'hand_rank', 'win_amount', 'cards_held', 'jackpot_won', 'jackpot_amount',
        'amount_at_risk', 'action', 'guess', 'outcome', 'step_index', 'amount_before',
        'amount_after', 'steps', 'forced', 'rounds_played', 'machine_credits_left',
        'target', 'success', 'platform', 'context', 'status_code', 'route', 'trace_id'
    ]);
    const RESERVED_PROPERTY_NAMES = new Set([
        'username', 'user_name', 'name', 'full_name', 'email', 'phone', 'phone_number',
        'dob', 'date_of_birth', 'password', 'token', 'authorization', 'cookie',
        'session', 'session_id', 'sessionstorage', 'reason', 'message', 'stack'
    ]);
    const recentEventTimes = [];

    function analyticsKilled() {
        try {
            if (root.LUCKY5_ANALYTICS_KILL_SWITCH === true || root.LUCKY5_ANALYTICS_KILL_SWITCH === 'true') return true;
            if (root.LUCKY5_ANALYTICS_CONFIG && root.LUCKY5_ANALYTICS_CONFIG.killSwitch === true) return true;
            if (root.localStorage && root.localStorage.getItem(KILL_SWITCH_STORAGE_KEY) === '1') return true;
            const search = String(root.location && root.location.search || '');
            if (/[?&](?:analytics=(?:off|0|false)|analytics_kill=1)(?:&|$)/i.test(search)) return true;
        } catch (_) {
            return true;
        }
        return false;
    }

    function setKillSwitch(enabled) {
        const next = Boolean(enabled);
        root.LUCKY5_ANALYTICS_KILL_SWITCH = next;
        try {
            if (root.localStorage) {
                if (next) root.localStorage.setItem(KILL_SWITCH_STORAGE_KEY, '1');
                else root.localStorage.removeItem(KILL_SWITCH_STORAGE_KEY);
            }
        } catch (_) { /* storage may be unavailable */ }
        return analyticsKilled();
    }

    function analyticsEnabled() {
        return !analyticsKilled()
            && (root.LUCKY5_ANALYTICS_ENABLED === true || root.LUCKY5_ANALYTICS_ENABLED === 'true');
    }

    function sampleRate() {
        const raw = root.LUCKY5_ANALYTICS_SAMPLE_RATE;
        if (raw === undefined || raw === null || raw === '') return 1;
        const value = Number(raw);
        if (!Number.isFinite(value)) return 1;
        return Math.max(0, Math.min(1, value));
    }

    function shouldSample() {
        const rate = sampleRate();
        if (rate <= 0) return false;
        if (rate >= 1) return true;
        const rng = typeof root.LUCKY5_ANALYTICS_RANDOM === 'function' ? root.LUCKY5_ANALYTICS_RANDOM : Math.random;
        try { return rng() < rate; } catch (_) { return false; }
    }

    function withinRateLimit() {
        const now = typeof root.LUCKY5_ANALYTICS_NOW === 'function' ? Number(root.LUCKY5_ANALYTICS_NOW()) : Date.now();
        const max = Number.isFinite(Number(root.LUCKY5_ANALYTICS_MAX_EVENTS_PER_WINDOW))
            ? Math.max(1, Math.floor(Number(root.LUCKY5_ANALYTICS_MAX_EVENTS_PER_WINDOW)))
            : DEFAULT_MAX_EVENTS_PER_WINDOW;
        while (recentEventTimes.length > 0 && recentEventTimes[0] <= now - RATE_LIMIT_WINDOW_MS) {
            recentEventTimes.shift();
        }
        if (recentEventTimes.length >= max) return false;
        recentEventTimes.push(now);
        return true;
    }

    function validGuid(value) {
        return typeof value === 'string' && GUID_PATTERN.test(value);
    }

    function safeKey(key) {
        return typeof key === 'string'
            && /^[a-z][a-z0-9_]{0,63}$/.test(key)
            && ALLOWED_PROPERTY_NAMES.has(key.toLowerCase())
            && !RESERVED_PROPERTY_NAMES.has(key.toLowerCase());
    }

    function safeStringValue(key, value) {
        if (typeof value !== 'string' || value.length > MAX_PROPERTY_LENGTH) return null;
        const lower = key.toLowerCase();
        if (lower === 'context') return SAFE_CONTEXT_PATTERN.test(value) ? value.slice(0, 64) : null;
        if (lower === 'trace_id') return SAFE_TRACE_PATTERN.test(value) ? value.slice(0, 80) : null;
        if (/[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}/i.test(value)) return null;
        if (/(?:bearer\s+|token\s*[:=]|password\s*[:=]|secret\s*[:=]|authorization\s*[:=])/i.test(value)) return null;
        if (/[a-z]:\\users\\/i.test(value) || /\/home\/[^/\s]+/i.test(value)) return null;
        return value;
    }

    function sanitizeProperties(properties) {
        if (!properties || typeof properties !== 'object' || Array.isArray(properties)) {
            return {};
        }

        const result = {};
        for (const [key, value] of Object.entries(properties)) {
            if (Object.keys(result).length >= MAX_PROPERTY_COUNT || !safeKey(key)) {
                continue;
            }

            if (typeof value === 'string') {
                const safe = safeStringValue(key, value);
                if (safe !== null) result[key] = safe;
            } else if (typeof value === 'number' && Number.isFinite(value)) {
                result[key] = value;
            } else if (typeof value === 'boolean') {
                result[key] = value;
            }
        }

        const encoded = JSON.stringify(result);
        if (new TextEncoder().encode(encoded).length <= MAX_PAYLOAD_BYTES) {
            return result;
        }

        const compact = {};
        for (const [key, value] of Object.entries(result)) {
            compact[key] = value;
            if (new TextEncoder().encode(JSON.stringify(compact)).length > MAX_PAYLOAD_BYTES) {
                delete compact[key];
                break;
            }
        }
        return compact;
    }

    function sink() {
        const posthog = root.posthog;
        if (!posthog || typeof posthog.capture !== 'function') return null;
        return posthog;
    }

    function validEventName(eventName) {
        return typeof eventName === 'string'
            && eventName.length <= MAX_EVENT_NAME_LENGTH
            && EVENT_NAME_PATTERN.test(eventName)
            && ALLOWED_EVENTS.has(eventName);
    }

    function normalizeStatus(statusCode) {
        const numeric = Number(statusCode);
        return Number.isInteger(numeric) && numeric >= 0 && numeric <= 999 ? numeric : 0;
    }

    function sanitizeTraceId(traceId) {
        return typeof traceId === 'string' && SAFE_TRACE_PATTERN.test(traceId) ? traceId.slice(0, 80) : 'unavailable';
    }

    function sanitizeContext(context) {
        return typeof context === 'string' && SAFE_CONTEXT_PATTERN.test(context) ? context.slice(0, 64) : 'unknown';
    }

    function track(eventName, properties) {
        if (!analyticsEnabled() || !validEventName(eventName) || !shouldSample()) {
            return false;
        }
        const target = sink();
        if (!target) return false;
        if (!withinRateLimit()) return false;

        try {
            target.capture(eventName, sanitizeProperties(properties));
            return true;
        } catch (_) {
            return false;
        }
    }

    function identify(userId, traits) {
        if (!analyticsEnabled() || !validGuid(userId)) return false;
        const target = sink();
        if (!target || typeof target.identify !== 'function') return false;

        const safeTraits = sanitizeProperties({
            role: traits && traits.role,
            agent_id: traits && traits.agent_id
        });
        try {
            target.identify(userId, safeTraits);
            if (safeTraits.agent_id && typeof target.group === 'function') {
                target.group('agent', safeTraits.agent_id);
            }
            return true;
        } catch (_) {
            return false;
        }
    }

    function reset() {
        if (analyticsKilled()) return false;
        const target = sink();
        if (!target || typeof target.reset !== 'function') return false;
        try {
            target.reset();
            return true;
        } catch (_) {
            return false;
        }
    }

    function captureException(context, details) {
        const meta = details && typeof details === 'object' ? details : {};
        return track('client_exception', {
            context: sanitizeContext(context),
            status_code: normalizeStatus(meta.status_code ?? meta.status),
            trace_id: sanitizeTraceId(meta.trace_id ?? meta.traceId)
        });
    }

    function captureError(statusCode, traceId, context) {
        return track('client_error', {
            context: sanitizeContext(context || 'client_error'),
            status_code: normalizeStatus(statusCode),
            trace_id: sanitizeTraceId(traceId)
        });
    }

    function installGlobalHandlers() {
        if (!root.addEventListener) return;
        root.addEventListener('error', () => captureError(0, 'unavailable', 'window_error'));
        root.addEventListener('unhandledrejection', () => captureError(0, 'unavailable', 'unhandled_rejection'));
    }

    root.Lucky5Analytics = {
        track,
        identify,
        reset,
        captureException,
        captureError,
        installGlobalHandlers,
        sanitizeProperties,
        validGuid,
        isEnabled: analyticsEnabled,
        killSwitch: analyticsKilled,
        setKillSwitch,
        ALLOWED_EVENTS: Array.from(ALLOWED_EVENTS)
    };

    installGlobalHandlers();
})(typeof window !== 'undefined' ? window : globalThis);
