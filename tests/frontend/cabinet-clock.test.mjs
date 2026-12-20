import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

const root = 'server/src/Lucky5.Api/wwwroot/js/';

function runtime(reducedMotion = false) {
    const frames = new Map();
    let now = 0;
    let nextId = 0;
    const context = {
        console, performance: { now: () => now },
        matchMedia: () => ({ matches: reducedMotion }),
        requestAnimationFrame(callback) {
            frames.set(++nextId, callback);
            return nextId;
        },
        cancelAnimationFrame(id) { frames.delete(id); }
    };
    context.window = context;
    vm.createContext(context);
    for (const script of ['game-config.js', 'cabinet-clock.js', 'cabinet-pace-vnext.js']) {
        vm.runInContext(readFileSync(root + script, 'utf8'), context);
    }
    return {
        clock: context.CabinetClock, pace: context.CabinetPace, timing: context.GAME_CONFIG.timing,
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

test('the reel has the same cadence as deal and draw and swaps behind the closed frame', () => {
    const { clock, pace, timing, advance } = runtime();
    assert.equal(timing.shuffleCycleTicks, timing.staggerFrames);
    assert.equal(timing.shuffleCycleTicks, timing.drawStaggerFrames);
    const props = new Map();
    const frame = { style: { setProperty: props.set.bind(props), removeProperty: props.delete.bind(props) } };
    const changes = [];
    const stop = pace.shuffleCard(frame, () => changes.push(clock.getTickCount()), timing.shuffleCycleTicks, timing.shuffleFlipTicks);
    for (let i = 0; i < 10; i++) advance(1000 / 60);
    assert.equal(props.get('--du-shuffle-angle'), '90deg');
    for (let i = 0; i < 12; i++) advance(1000 / 60);
    assert.deepEqual(changes, [0, 10, 22]);
    stop();
    for (let i = 0; i < 16; i++) advance(1000 / 60);
    assert.deepEqual(changes, [0, 10, 22]);
    assert.equal(props.has('--du-shuffle-angle'), false);
});

test('reduced motion keeps the waiting card stationary', () => {
    const { pace, advance } = runtime(true);
    let faces = 0;
    const stop = pace.shuffleCard({}, () => faces++);
    for (let i = 0; i < 60; i++) advance(1000 / 60);
    stop();
    assert.equal(faces, 0);
});
