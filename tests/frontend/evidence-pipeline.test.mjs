import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import {
    parseArgs,
    parseDotnetTestSummary,
    parseNodeTestSummary,
    parsePlaywrightSummary,
    probeRenderQa,
    redactText,
    runWriteProbe
} from '../../tools/agents/evidence.mjs';

test('redactText removes tokens, embedded URL credentials, JSON secrets, PII, and user paths', () => {
    const sample = [
        'Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.abcdef123456',
        'Authorization: Basic dXNlcjpzZWNyZXRwYXNz',
        'Token: gho_1234567890abcdef1234567890abcdef',
        'PAT: github_pat_11ABCDEF1234567890_secretvalue',
        'JWT: eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c',
        'URL: https://username:mysecretpass@github.com/org/repo.git',
        'DB: postgres://admin:SuperSecretPass@db.example.com:5432/lucky5',
        'JSON: {"password": "my secret with spaces", "x-api-key": "abc-123-secret", "unrevealed_cards": "AS,KH"}',
        'JSONArray: {"deck": ["AS", "KH", "QC"], "unrevealed_cards": ["2C", "3D"]}',
        'KV: x-api-key="quoted secret value" password=super-secret-value',
        'Conn: Host=localhost;Database=lucky5;Username=postgres;Password=my_db_pass',
        'PII: player.one@example.com +961-70-123456',
        'Path: C:\\Users\\alice\\repo and /home/bob/repo'
    ].join('\n');

    const cleaned = redactText(sample);
    for (const leaked of [
        'eyJhbGci', 'dXNlcjpzZWNyZXRwYXNz', 'gho_123456', 'github_pat_11',
        'mysecretpass', 'SuperSecretPass', 'my secret with spaces', 'abc-123-secret',
        'AS,KH', '"AS"', '"3D"', 'quoted secret value', 'super-secret-value', 'my_db_pass',
        'player.one@example.com', '+961-70-123456', 'alice', 'bob'
    ]) {
        assert.equal(cleaned.includes(leaked), false, `Expected redacted output not to contain: ${leaked}`);
    }
    assert.match(cleaned, /\[REDACTED\]/);
});

test('parseNodeTestSummary ignores matching words inside test names and reads final summary footer', () => {
    const summary = parseNodeTestSummary([
        '✔ tests 888 pass 999 fail 777 skipped 666 inside title (1.2ms)',
        'ℹ tests 63',
        'ℹ suites 0',
        'ℹ pass 62',
        'ℹ fail 1',
        'ℹ skipped 0'
    ].join('\n'));
    assert.deepEqual(summary, { total: 63, passed: 62, failed: 1, skipped: 0 });
});

test('parseDotnetTestSummary aggregates totals across multiple test projects', () => {
    const summary = parseDotnetTestSummary([
        'Passed!  - Failed:     0, Passed:    10, Skipped:     1, Total:    11',
        'Failed!  - Failed:     2, Passed:    14, Skipped:     0, Total:    16'
    ].join('\n'));
    assert.deepEqual(summary, { failed: 2, passed: 24, skipped: 1, total: 27 });
});

test('parsePlaywrightSummary records browser pass, failure, skip, and flaky counts', () => {
    assert.deepEqual(parsePlaywrightSummary('29 passed (6.2m)'), {
        total: 29, passed: 29, failed: 0, skipped: 0, flaky: 0
    });
    assert.deepEqual(parsePlaywrightSummary('2 passed\n1 failed\n3 skipped\n1 flaky'), {
        total: 7, passed: 2, failed: 1, skipped: 3, flaky: 1
    });
});

test('probeRenderQa distinguishes JSON version payload from HTML SPA fallback', async () => {
    const htmlFallback = await probeRenderQa('https://qa.example.test', 1000, async (url) => ({
        status: 200,
        ok: true,
        headers: { get: () => url.endsWith('/health/version') ? 'text/html; charset=utf-8' : 'text/plain' },
        text: async () => url.endsWith('/health/version') ? '<!doctype html><html></html>' : 'Healthy'
    }));
    assert.equal(htmlFallback.health_live.ok, true);
    assert.equal(htmlFallback.version_endpoint.ok, false);
    assert.equal(htmlFallback.version_endpoint.reason, 'non_json_response');
    assert.equal(htmlFallback.deployed_sha, null);

    const jsonVersion = await probeRenderQa('https://qa.example.test', 1000, async (url) => ({
        status: 200,
        ok: true,
        headers: { get: () => url.endsWith('/health/version') ? 'application/json; charset=utf-8' : 'text/plain' },
        text: async () => url.endsWith('/health/version')
            ? JSON.stringify({ commit_sha: 'abc123def456', pad: 'x'.repeat(600) })
            : 'Healthy'
    }));
    assert.equal(jsonVersion.version_endpoint.ok, true);
    assert.equal(jsonVersion.deployed_sha, 'abc123def456');
    assert.equal(jsonVersion.sha_matches_expected, null);

    const mismatched = await probeRenderQa('https://qa.example.test', 1000, async (url) => ({
        status: 200,
        ok: true,
        headers: { get: () => url.endsWith('/health/version') ? 'application/json' : 'text/plain' },
        text: async () => url.endsWith('/health/version') ? JSON.stringify({ commit_sha: 'abc123def456' }) : 'Healthy'
    }), 'different-sha');
    assert.equal(mismatched.version_endpoint.ok, true);
    assert.equal(mismatched.sha_matches_expected, false);
});

test('parseArgs rejects unknown flags and missing values', () => {
    assert.throws(() => parseArgs(['--unknown-flag']), /Unknown flag/);
    assert.throws(() => parseArgs(['--out']), /requires a value/);
    assert.throws(() => parseArgs(['--out', '--skip-dotnet']), /requires a value/);
    const parsed = parseArgs(['--mode', 'preflight', '--skip-npm-ci', '--browser-evidence', 'artifacts/e2e.json']);
    assert.equal(parsed.mode, 'preflight');
    assert.equal(parsed.skipNpmCi, true);
    assert.deepEqual(parsed.browserEvidence, ['artifacts/e2e.json']);

    const release = parseArgs(['--expected-sha', 'abc123', '--skip-playwright', '--skip-docker', '--require-deployment']);
    assert.equal(release.expectedSha, 'abc123');
    assert.equal(release.skipPlaywright, true);
    assert.equal(release.skipDocker, true);
    assert.equal(release.requireDeployment, true);
});

test('runWriteProbe verifies write access and cleans up its probe file', () => {
    const dir = mkdtempSync(join(tmpdir(), 'lucky5-probe-'));
    try {
        const result = runWriteProbe(dir);
        assert.equal(result.ok, true);
        assert.equal(result.exit_code, 0);
    } finally {
        rmSync(dir, { recursive: true, force: true });
    }
});
