import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import vm from 'node:vm';

test('the production cabinet state locks and unlocks a reserved deal', () => {
    const window = {};
    const stateUrl = new URL('../../server/src/Lucky5.Api/wwwroot/js/cabinet-state-vnext.js', import.meta.url);
    vm.runInNewContext(readFileSync(stateUrl, 'utf8'), { window });
    const state = window.CabinetState;
    state.updateMachine({ gameState: 'idle', reservedStake: 2500, reservationId: 'fixture' });
    assert.equal(state.selectors().canDeal, true);
    const observations = [];
    state.subscribe(snapshot => observations.push(snapshot.presentation.locked));
    state.setPresentationLocked(true);
    assert.equal(state.selectors().canDeal, false);
    state.setPresentationLocked(false);
    assert.equal(state.selectors().canDeal, true);
    assert.deepEqual(observations, [true, false]);
});
