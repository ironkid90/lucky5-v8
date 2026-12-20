/* global window */
(function (root) {
    'use strict';

    const MAX_EVENT_NAME_LENGTH = 64;
    const MAX_PROPERTY_COUNT = 32;
    const MAX_PROPERTY_LENGTH = 128;
    const MAX_PAYLOAD_BYTES = 4096;
    const EVENT_NAME_PATTERN = /^[a-z][a-z0-9_]{0,63}$/;
    const GUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[1-5][0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;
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

    function analyticsEnabled() {
        return root.LUCKY5_ANALYTICS_ENABLED === true
            || root.LUCKY5_ANALYTICS_ENABLED === 'true';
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
                if (value.length <= MAX_PROPERTY_LENGTH) result[key] = value;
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

    function track(eventName, properties) {
        if (!analyticsEnabled()
            || typeof eventName !== 'string'
            || eventName.length > MAX_EVENT_NAME_LENGTH
            || !EVENT_NAME_PATTERN.test(eventName)) {
            return false;
        }

        const target = sink();
        if (!target) return false;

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
        const target = sink();
        if (!target || typeof target.reset !== 'function') return false;
        try {
            target.reset();
            return true;
        } catch (_) {
            return false;
        }
    }

    function captureException(context) {
        return track('client_exception', {
            context: typeof context === 'string' ? context.slice(0, MAX_PROPERTY_LENGTH) : 'unknown'
        });
    }

    function installGlobalHandlers() {
        if (!root.addEventListener) return;
        root.addEventListener('error', () => captureException('window_error'));
        root.addEventListener('unhandledrejection', () => captureException('unhandled_rejection'));
    }

    root.Lucky5Analytics = {
        track,
        identify,
        reset,
        captureException,
        installGlobalHandlers,
        sanitizeProperties,
        validGuid
    };

    installGlobalHandlers();
})(typeof window !== 'undefined' ? window : globalThis);
