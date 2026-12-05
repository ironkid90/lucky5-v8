import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

const root = 'server/src/Lucky5.Api/wwwroot/js/';

function runtime() {
    const frames = new Map();
    let now = 0;
    let nextId = 0;
    const context = {
        console, performance: { now: () => now },
        requestAnimationFrame(callback) {
            frames.set(++nextId, callback);
            return nextId;
        },
        cancelAnimationFrame(id) { frames.delete(id); }
    };
    context.window = context;
    vm.createContext(context);
    for (const script of ['cabinet-clock.js', 'cabinet-pace-vnext.js']) {
        vm.runInContext(readFileSync(root + script, 'utf8'), context);
    }
    return {
        clock: context.CabinetClock, pace: context.CabinetPace,
        advance(ms) {
            now += ms;
            const callbacks = [...frames.values()];
            frames.clear();
            assert.equal(callbacks.length, 1, 'one animation frame request');
            callbacks[0](now);
        }
    };
}

test('cabinet timing uses 60 ticks per second on 60 Hz and 120 Hz displays', () => {
    for (const refreshRate of [60, 120]) {
        const { clock, advance } = runtime();
        let action;
        clock.delayTicks(8, () => { action = clock.getTickCount(); });
        for (let frame = 0; frame < refreshRate; frame++) advance(1000 / refreshRate);
        assert.equal(clock.getTickCount(), 60);
        assert.equal(action, 8);
    }
});

test('dropped frames never bunch cabinet updates or duplicate the animation loop', () => {
    const { clock, advance } = runtime();
    clock.stop();
    clock.start();
    advance(1000 / 60);
    advance(500);
    assert.equal(clock.getTickCount(), 2);
    advance(1000 / 60);
    assert.equal(clock.getTickCount(), 3);
});

test('the reel swaps behind the closed frame every eight ticks and stops cleanly', () => {
    const { clock, pace, advance } = runtime();
    const props = new Map();
    const frame = { style: { setProperty: props.set.bind(props), removeProperty: props.delete.bind(props) } };
    const changes = [];
    const stop = pace.shuffleCard(frame, () => changes.push(clock.getTickCount()), 8, 2);
    for (let i = 0; i < 6; i++) advance(1000 / 60);
    assert.equal(props.get('--du-shuffle-angle'), '90deg');
    for (let i = 0; i < 8; i++) advance(1000 / 60);
    assert.deepEqual(changes, [0, 6, 14]);
    stop();
    for (let i = 0; i < 16; i++) advance(1000 / 60);
    assert.deepEqual(changes, [0, 6, 14]);
    assert.equal(props.has('--du-shuffle-angle'), false);
});
