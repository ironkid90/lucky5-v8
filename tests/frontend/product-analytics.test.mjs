import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

function loadAnalytics(options = {}) {
    const window = {
        ...(options.window || {}),
        LUCKY5_ANALYTICS_ENABLED: options.enabled ?? true,
        posthog: options.posthog
    };
    vm.runInNewContext(
        readFileSync('server/src/Lucky5.Api/wwwroot/js/product-analytics.js', 'utf8'),
        { window, TextEncoder, globalThis: window, console }
    );
    return window.Lucky5Analytics;
}

test('analytics drops personal and free-text properties before capture', () => {
    const captured = [];
    const analytics = loadAnalytics({
        posthog: {
            capture: (...args) => captured.push(args)
        }
    });

    analytics.track('cash_out_completed', {
        machine_id: 4,
        amount: 200,
        username: 'player-one',
        email: 'player@example.test',
        reason: 'operator note',
        wallet_balance: 800
    });

    assert.deepEqual(JSON.parse(JSON.stringify(captured)), [[
        'cash_out_completed',
        { machine_id: 4, amount: 200, wallet_balance: 800 }
    ]]);
});

test('identify requires a profile GUID and only sends role and agent group', () => {
    const calls = [];
    const analytics = loadAnalytics({
        posthog: {
            identify: (...args) => calls.push(['identify', ...args]),
            group: (...args) => calls.push(['group', ...args]),
            capture: () => {}
        }
    });

    assert.equal(analytics.identify('player-one', { role: 'player', agent_id: 'agent-1', email: 'x' }), false);
    assert.equal(
        analytics.identify('123e4567-e89b-12d3-a456-426614174000', { role: 'player', agent_id: 'agent-1' }),
        true
    );
    assert.deepEqual(JSON.parse(JSON.stringify(calls)), [
        ['identify', '123e4567-e89b-12d3-a456-426614174000', { role: 'player', agent_id: 'agent-1' }],
        ['group', 'agent', 'agent-1']
    ]);
});

test('analytics is a no-op when disabled or the SDK is unavailable', () => {
    const disabled = loadAnalytics({ enabled: false });
    assert.equal(disabled.track('login_completed', { role: 'player' }), false);
    assert.equal(disabled.captureException('api'), false);

    const unavailable = loadAnalytics({ enabled: true });
    assert.equal(unavailable.track('login_completed', { role: 'player' }), false);
});


test('analytics script tags contain real HTML line breaks', async () => {
    const html = await readFileSync('server/src/Lucky5.Api/wwwroot/index.html', 'utf8');
    assert.equal(html.includes('</script>\\n    <script src="/js/game.js'), false);
});

test('admin shell provides a no-op boundary before async analytics load', async () => {
    const shell = await readFileSync('server/src/Lucky5.Api/wwwroot/admin/js/admin-shell.js', 'utf8');
    assert.equal(shell.includes('Lucky5Analytics = {'), true);
    assert.equal(shell.includes('analyticsScript.async = false'), true);
});

test('analytics is a no-op by default and only accepts allowlisted event names', () => {
    const captured = [];
    const window = { posthog: { capture: (...args) => captured.push(args) } };
    vm.runInNewContext(
        readFileSync('server/src/Lucky5.Api/wwwroot/js/product-analytics.js', 'utf8'),
        { window, TextEncoder, globalThis: window, console }
    );
    assert.equal(window.Lucky5Analytics.isEnabled(), false);
    assert.equal(window.Lucky5Analytics.track('login_completed', { role: 'player' }), false);
    assert.equal(captured.length, 0);

    const enabled = loadAnalytics({ posthog: { capture: (...args) => captured.push(args) } });
    assert.equal(enabled.track('not_allowlisted_event', { role: 'player' }), false);
    assert.equal(enabled.track('login_completed', { role: 'player' }), true);
    assert.equal(captured.length, 1);
});

test('analytics redacts personal strings and error events include status and trace ID only', () => {
    const captured = [];
    const analytics = loadAnalytics({
        posthog: { capture: (...args) => captured.push(args) }
    });

    analytics.track('cash_out_completed', {
        context: 'player@example.test',
        error_code: 'Bearer supersecret123',
        trace_id: '0HN:ABC-123_valid',
        route: 'C:\\Users\\alice\\secret.txt',
        status_code: 200,
        amount: 100
    });
    assert.equal(captured.length, 1);
    assert.deepEqual(JSON.parse(JSON.stringify(captured[0][1])), {
        trace_id: '0HN:ABC-123_valid',
        status_code: 200,
        amount: 100
    });

    const error = analytics.captureError(503, '0HN:TRACE-42', 'api_get');
    assert.equal(error, true);
    assert.deepEqual(JSON.parse(JSON.stringify(captured[1])), [
        'client_error',
        { context: 'api_get', status_code: 503, trace_id: '0HN:TRACE-42' }
    ]);

    analytics.captureException('user@example.test token=abc', { status: 401, traceId: 'bad trace email@example.test' });
    assert.deepEqual(JSON.parse(JSON.stringify(captured[2][1])), {
        context: 'unknown',
        status_code: 401,
        trace_id: 'unavailable'
    });
});

test('analytics kill switch stops all outbound events and identify', () => {
    const captured = [];
    const analytics = loadAnalytics({
        posthog: {
            capture: (...args) => captured.push(['capture', ...args]),
            identify: (...args) => captured.push(['identify', ...args])
        }
    });
    const guid = '123e4567-e89b-12d3-a456-426614174000';
    assert.equal(analytics.track('login_completed', { role: 'player' }), true);
    assert.equal(analytics.setKillSwitch(true), true);
    assert.equal(analytics.isEnabled(), false);
    assert.equal(analytics.track('login_completed', { role: 'player' }), false);
    assert.equal(analytics.identify(guid, { role: 'player' }), false);
    assert.equal(analytics.captureError(500, 'trace-1', 'api_get'), false);
    assert.equal(captured.length, 1);
    analytics.setKillSwitch(false);
    assert.equal(analytics.track('login_completed', { role: 'player' }), true);
});

test('analytics sampling and rate limits drop excess events', () => {
    const captured = [];
    let now = 100000;
    const sampled = loadAnalytics({
        posthog: { capture: (...args) => captured.push(args) },
        window: {
            LUCKY5_ANALYTICS_SAMPLE_RATE: 0.5,
            LUCKY5_ANALYTICS_RANDOM: () => 0.49,
            LUCKY5_ANALYTICS_NOW: () => now
        }
    });
    assert.equal(sampled.track('login_completed', { role: 'player' }), true);
    assert.equal(sampled.track('login_completed', { role: 'player' }), true);

    const zeroSampled = loadAnalytics({
        posthog: { capture: (...args) => captured.push(args) },
        window: { LUCKY5_ANALYTICS_SAMPLE_RATE: 0 }
    });
    assert.equal(zeroSampled.track('login_completed', { role: 'player' }), false);

    const rateLimited = loadAnalytics({
        posthog: { capture: () => {} },
        window: { LUCKY5_ANALYTICS_NOW: () => now, LUCKY5_ANALYTICS_MAX_EVENTS_PER_WINDOW: 3 }
    });
    assert.equal(rateLimited.track('login_completed', { role: 'player' }), true);
    assert.equal(rateLimited.track('login_completed', { role: 'player' }), true);
    assert.equal(rateLimited.track('login_completed', { role: 'player' }), true);
    assert.equal(rateLimited.track('login_completed', { role: 'player' }), false);
    now += 10001;
    assert.equal(rateLimited.track('login_completed', { role: 'player' }), true);
});
