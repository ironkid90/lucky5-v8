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
