import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

function loadFeel() {
    const context = { window: {}, Map, Array, Math, Number, String, Object };
    context.window = context;
    context.globalThis = context;
    vm.runInNewContext(
        readFileSync('server/src/Lucky5.Api/wwwroot/js/cabinet-feel-vnext.js', 'utf8'),
        context
    );
    return context.CabinetFeel;
}

test('explainSettledDraw honestly describes wins, 4-to-flush/straight close calls, and unpaid pairs without mutating cards', () => {
    const feel = loadFeel();

    const winCards = ['AS', 'AD', 'KH', 'KC', '2S'];
    const win = feel.explainSettledDraw(winCards, 'Two Pair', 10000);
    assert.equal(win.kind, 'win');
    assert.equal(win.isCloseCall, false);
    assert.match(win.headline, /TWO PAIR — WON 10,000 CR/);

    const fourFlush = ['2H', '7H', '9H', 'KH', '4S'];
    const flushClose = feel.explainSettledDraw(fourFlush, 'Nothing', 0);
    assert.equal(flushClose.kind, 'close_call');
    assert.equal(flushClose.isCloseCall, true);
    assert.match(flushClose.headline, /4-TO-A-FLUSH/);
    assert.equal(flushClose.audioEvent, 'close-call');

    const fourStraight = ['6C', '7D', '8H', '9S', 'KD'];
    const straightClose = feel.explainSettledDraw(fourStraight, 'Nothing', 0);
    assert.equal(straightClose.kind, 'close_call');
    assert.equal(straightClose.isCloseCall, true);
    assert.match(straightClose.headline, /4-TO-A-STRAIGHT/);

    const onePair = ['AC', 'AD', '3H', '7S', '10C'];
    const pairLoss = feel.explainSettledDraw(onePair, 'OnePair', 0);
    assert.equal(pairLoss.kind, 'loss');
    assert.equal(pairLoss.isCloseCall, false);
    assert.match(pairLoss.headline, /PAIR OF ACES — TWO PAIR\+ PAYS/);

    // Original cards array is untouched (no outcome alteration)
    assert.deepEqual(fourFlush, ['2H', '7H', '9H', 'KH', '4S']);
});

test('explainDoubleUpResult honestly reflects settled ties, 1-rank close calls, wins, and 5S protection', () => {
    const feel = loadFeel();

    const tieLoss = feel.explainDoubleUpResult('8H', '8D', 'Big', 'Lose', 0);
    assert.equal(tieLoss.isCloseCall, true);
    assert.match(tieLoss.headline, /TIE \(8H vs 8D\)/);

    const oneOff = feel.explainDoubleUpResult('8H', '7S', 'Big', 'Lose', 0);
    assert.equal(oneOff.isCloseCall, true);
    assert.match(oneOff.headline, /1 RANK OFF \(8H vs 7S\)/);

    const safe = feel.explainDoubleUpResult('KH', '5S', 'Big', 'SafeFail', 20000);
    assert.equal(safe.kind, 'safe_fail');
    assert.match(safe.headline, /5♠ PROTECTED — 20,000 CR SAVED/);
    assert.equal(safe.audioEvent, 'lucky5');
});
