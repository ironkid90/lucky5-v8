import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

function loadAnalytics(options = {}) {
    const window = {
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
