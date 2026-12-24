import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

function loadAdminModule(role) {
    const context = { window: {}, currentRole: role, sessionStorage: { getItem: () => role, setItem: () => {} } };
    context.window = context;
    context.globalThis = context;
    vm.runInNewContext(readFileSync('server/src/Lucky5.Api/wwwroot/js/cabinet-admin-vnext.js', 'utf8'), context);
    return context.CabinetAdminVNext;
}

test('CabinetAdminVNext separates admin, auditor, tester, and player capabilities', () => {
    const admin = loadAdminModule('admin');
    assert.equal(admin.hasAdminConsoleAccess(), true);
    assert.equal(admin.isAdminWriter(), true);
    assert.equal(admin.isTabAllowed('players'), true);
    assert.equal(admin.isTabAllowed('rounds'), true);
    assert.equal(admin.isTabAllowed('agent-tools'), true);
    assert.equal(admin.isTabAllowed('audit'), true);

    const auditor = loadAdminModule('auditor');
    assert.equal(auditor.hasAdminConsoleAccess(), true);
    assert.equal(auditor.isAdminWriter(), false);
    assert.equal(auditor.isTabAllowed('audit'), true);
    assert.equal(auditor.isTabAllowed('rounds'), true);

    const tester = loadAdminModule('tester');
    assert.equal(tester.hasAdminConsoleAccess(), true);
    assert.equal(tester.isAdminWriter(), false);
    assert.equal(tester.isTabAllowed('machines'), true);
    assert.equal(tester.isTabAllowed('rounds'), true);
    assert.equal(tester.isTabAllowed('agent-tools'), true);
    assert.equal(tester.isTabAllowed('audit'), false);
    assert.equal(tester.isTabAllowed('players'), false);
    assert.equal(tester.isTabAllowed('dashboard'), false);

    const player = loadAdminModule('player');
    assert.equal(player.hasAdminConsoleAccess(), false);
    assert.equal(player.isAdminWriter(), false);
    assert.equal(player.isTabAllowed('machines'), false);
});

test('observed RTP is labelled as an insufficient sample until the configured minimum', () => {
    const admin = loadAdminModule('admin');
    const insufficient = admin.observedRtpPresentation({
        observedRtp: 2.08,
        sampleSize: 3,
        minimumSampleSize: 10_000,
        confidenceStatus: 'insufficient-sample'
    });
    assert.equal(insufficient.value, 'INSUFFICIENT SAMPLE');
    assert.equal(insufficient.confidence, 'NOT ESTABLISHED');
    assert.match(insufficient.detail, /SAMPLE 3 \/ 10,000 ROUNDS/);
    assert.match(insufficient.detail, /OBSERVED RATIO 208\.00%/);
    assert.equal(insufficient.sufficient, false);

    const noSample = admin.observedRtpPresentation({ observedRtp: 0, sampleSize: 0, minimumSampleSize: 10_000 });
    assert.equal(noSample.value, 'NO SAMPLE');
    assert.equal(noSample.sufficient, false);

    const descriptive = admin.observedRtpPresentation({
        observedRtp: 0.8,
        sampleSize: 10_000,
        minimumSampleSize: 10_000,
        confidenceStatus: 'minimum-sample-met'
    });
    assert.equal(descriptive.value, '80.00%');
    assert.equal(descriptive.confidence, 'DESCRIPTIVE ONLY');
    assert.match(descriptive.detail, /NO INTERVAL/);
    assert.equal(descriptive.sufficient, true);
});

test('round GUID validation accepts canonical GUIDs and rejects malformed or missing ids', () => {
    const admin = loadAdminModule('admin');
    assert.equal(admin.normalizeRoundGuid('  BD3FA978-00CA-4AD7-9C70-268C10656E92 '), 'bd3fa978-00ca-4ad7-9c70-268c10656e92');
    assert.equal(admin.normalizeRoundGuid(''), '');
    assert.equal(admin.normalizeRoundGuid('undefined'), '');
    assert.equal(admin.normalizeRoundGuid('123'), '');
});

test('recent-round inspector binds the row object GUID directly rather than reading a dataset attribute', () => {
    const source = readFileSync('server/src/Lucky5.Api/wwwroot/js/cabinet-admin-vnext.js', 'utf8');
    assert.match(source, /inspectButton\?\.addEventListener\('click', \(\) => inspectAdminRound\(round\.roundId\)\)/);
    assert.doesNotMatch(source, /inspectAdminRound\(btn\.dataset\.inspectRound\)/);
});
