import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

function loadImageCacheModule(extraGlobals = {}) {
    const context = {
        window: {},
        encodeURIComponent,
        Promise,
        Map,
        Set,
        ...extraGlobals
    };
    context.window = context;
    context.globalThis = context;
    vm.runInNewContext(
        readFileSync('server/src/Lucky5.Api/wwwroot/js/cabinet-image-cache.js', 'utf8'),
        context
    );
    return context.CabinetImageCache;
}

function createFakeCacheStorage(initialEntries = {}, initialKeys = []) {
    const buckets = new Map();
    for (const k of initialKeys) buckets.set(k, new Map());
    return {
        buckets,
        async open(name) {
            if (!buckets.has(name)) buckets.set(name, new Map(Object.entries(initialEntries)));
            const map = buckets.get(name);
            return {
                async match(key) { return map.get(key) || null; },
                async put(key, res) { map.set(key, res); }
            };
        },
        async keys() { return Array.from(buckets.keys()); },
        async delete(name) { return buckets.delete(name); }
    };
}

test('preloadDeck preloads all 52 card faces plus back, keys by immutable version, and purges obsolete versions', async () => {
    const storage = createFakeCacheStorage({}, ['lucky5-images-v1', 'lucky5-cards-old-v1']);
    const fetchedUrls = [];
    let objectUrlSeq = 0;

    const module = loadImageCacheModule({
        Lucky5HQ: { isOn: () => true, cardAssetUrl: (rel) => `/assets_hq/${rel}` }
    });
    const cache = module.createImageCache({
        assetVersion: 'cards-v2-immutable',
        caches: storage,
        fetchImpl: async (url) => {
            fetchedUrls.push(url);
            return {
                ok: true,
                status: 200,
                clone() { return this; },
                async blob() { return { size: 128, url }; }
            };
        },
        URL: {
            createObjectURL: () => `blob:lucky5-${++objectUrlSeq}`,
            revokeObjectURL: () => {}
        },
        ImageCtor: class FakeImage {
            set src(v) {
                this._src = v;
                queueMicrotask(() => this.onload && this.onload());
            }
            get src() { return this._src; }
        }
    });

    const progressUpdates = [];
    const summary = await cache.preloadDeck((p) => progressUpdates.push(p));

    assert.equal(summary.total, 53);
    assert.equal(summary.loaded, 53);
    assert.equal(summary.failed, 0);
    assert.equal(summary.ready, true);
    assert.equal(fetchedUrls.length, 53);
    assert.ok(fetchedUrls.every((u) => u.startsWith('/assets_hq/cards/') && u.includes('?v=cards-v2-immutable')));
    assert.equal(storage.buckets.has('lucky5-images-v1'), false, 'Legacy cache bucket must be purged');
    assert.equal(storage.buckets.has('lucky5-cards-old-v1'), false, 'Old version bucket must be purged');
    assert.equal(storage.buckets.has('lucky5-cards-cards-v2-immutable'), true);
    assert.ok(progressUpdates.length >= 53);
    assert.equal(cache.isCardReady('AS'), true);
    assert.match(cache.getCardSrc('AS'), /^blob:lucky5-/);

    // Warm cache second instance hits Cache API without network fetch
    let warmFetchCalls = 0;
    const warmCache = module.createImageCache({
        assetVersion: 'cards-v2-immutable',
        caches: storage,
        fetchImpl: async () => { warmFetchCalls += 1; throw new Error('Should not hit network on warm cache'); },
        URL: { createObjectURL: () => `blob:warm-${++objectUrlSeq}`, revokeObjectURL: () => {} },
        ImageCtor: class FakeImage {
            set src(v) { this._src = v; queueMicrotask(() => this.onload && this.onload()); }
            get src() { return this._src; }
        }
    });
    const warmSummary = await warmCache.preloadDeck();
    assert.equal(warmSummary.loaded, 53);
    assert.equal(warmSummary.failed, 0);
    assert.equal(warmFetchCalls, 0);
});

test('missing or failed card image produces safe inline SVG fallback without rejecting or blanking', async () => {
    const module = loadImageCacheModule({
        Lucky5HQ: { isOn: () => true, cardAssetUrl: (rel) => `/assets_hq/${rel}` }
    });
    const cache = module.createImageCache({
        assetVersion: 'cards-v2-fallback',
        caches: null, // disabled Cache API
        fetchImpl: async () => ({ ok: false, status: 503 }),
        ImageCtor: class FailingImage {
            set src(v) { this._src = v; queueMicrotask(() => this.onerror && this.onerror()); }
            get src() { return this._src; }
        }
    });

    const src = await cache.fetchCached('/assets_hq/cards/5S.png', '5S');
    assert.match(src, /^data:image\/svg\+xml/);
    assert.equal(decodeURIComponent(src).includes('5'), true);
    assert.equal(decodeURIComponent(src).includes('\u2660'), true);
    assert.equal(cache.hasCardFallback('5S'), true);

    const backSrc = module.buildFallbackSvgDataUrl('BACK');
    assert.match(backSrc, /^data:image\/svg\+xml/);
    assert.equal(decodeURIComponent(backSrc).includes('L5'), true);
});

test('second preloadDeck caller receives live progress updates and completion when reusing an in-flight preload', async () => {
    const module = loadImageCacheModule({
        Lucky5HQ: { isOn: () => true, cardAssetUrl: (rel) => `/assets_hq/${rel}` }
    });
    const cache = module.createImageCache({
        assetVersion: 'cards-v2-shared',
        caches: null,
        ImageCtor: class AsyncImage {
            set src(v) {
                this._src = v;
                setTimeout(() => this.onload && this.onload(), 1);
            }
            get src() { return this._src; }
        }
    });

    const first = cache.preloadDeck(null, { rootKey: 'hq', concurrency: 4 });
    const secondUpdates = [];
    const second = cache.preloadDeck((p) => secondUpdates.push(p), { rootKey: 'hq', concurrency: 4 });
    const [resA, resB] = await Promise.all([first, second]);
    assert.equal(resA.loaded, 53);
    assert.equal(resB.loaded, 53);
    assert.equal(resB.ready, true);
    assert.equal(secondUpdates.at(-1).loaded, 53);
    assert.equal(secondUpdates.at(-1).ready, true);
});

test('CabinetStage uses one cancellable scheduler namespace, reduced motion, and fast repeat deal', () => {
    const stageSource = readFileSync('server/src/Lucky5.Api/wwwroot/js/cabinet-stage-vnext.js', 'utf8');
    assert.match(stageSource, /STAGE_ANIM_NAMESPACE = 'cabinet-stage-cards'/);
    assert.match(stageSource, /cancelNamespace\(STAGE_ANIM_NAMESPACE\)/);
    assert.match(stageSource, /prefers-reduced-motion: reduce/);
    assert.match(stageSource, /options\.fastRepeat/);
    assert.match(stageSource, /CabinetImageCache\.getCardSrc/);

    // Execute CabinetStage in a minimal DOM sandbox to verify cancellation suppresses stale deal completion
    const cancelledNamespaces = [];
    const queued = [];
    const makeEl = (tag = 'div') => {
        const el = {
            tagName: tag.toUpperCase(),
            style: { setProperty() {} },
            dataset: {},
            className: '',
            children: [],
            attributes: {},
            classList: {
                _set: new Set(),
                add(...c) { c.forEach(x => this._set.add(x)); },
                remove(...c) { c.forEach(x => this._set.delete(x)); },
                toggle(c, f) { if (f) this._set.add(c); else this._set.delete(c); },
                contains(c) { return this._set.has(c); }
            },
            setAttribute(k, v) { this.attributes[k] = String(v); },
            getAttribute(k) { return k === 'src' ? (this.src || this.attributes.src || '') : (this.attributes[k] ?? null); },
            addEventListener() {},
            appendChild(child) { this.children.push(child); return child; },
            replaceChildren(...kids) { this.children = kids; },
            cloneNode() {
                const c = makeEl(tag);
                c.src = this.src;
                c.className = this.className;
                c.dataset = { ...this.dataset };
                return c;
            },
            querySelector(sel) {
                if (sel === '.card-face') return this.children.find(c => c.className === 'card-face') || null;
                return null;
            },
            querySelectorAll(sel) {
                if (sel === '.card-slot') return this.children.filter(c => c.className === 'card-slot');
                return [];
            }
        };
        return el;
    };
    const area = makeEl('div');
    const sandbox = {
        window: {},
        document: {
            getElementById: (id) => id === 'card-area' ? area : null,
            createElement: (tag) => makeEl(tag),
            querySelector: (sel) => {
                const m = /\.card-slot\[data-slot="(\d+)"\]/.exec(sel);
                if (m) return area.children[Number(m[1])] || null;
                return null;
            },
            querySelectorAll: () => []
        },
        Lucky5HQ: { isOn: () => true, cardAssetUrl: (rel) => `/assets_hq/${rel}` },
        CabinetImageCache: {
            getCardSrc: (code) => `blob:test-${code}`,
            buildFallbackSvgDataUrl: (code) => `data:image/svg+xml,${code}`
        },
        CabinetClock: {
            delayTicks(ticks, cb, opts) { queued.push({ ticks, cb, ns: opts?.namespace, cancelled: false }); },
            cancelNamespace(ns) {
                cancelledNamespaces.push(ns);
                for (const item of queued) if (item.ns === ns) item.cancelled = true;
            }
        },
        matchMedia: () => ({ matches: false }),
        Math,
        Set,
        Array
    };
    sandbox.window = sandbox;
    sandbox.globalThis = sandbox;
    vm.runInNewContext(stageSource, sandbox);

    let firstCompleted = false;
    sandbox.CabinetStage.dealCards(['AS', 'KH', 'QC', 'JD', '10S'], () => { firstCompleted = true; });
    assert.ok(queued.some(q => q.ns === 'cabinet-stage-cards'));
    sandbox.CabinetStage.cancelAllAnimations();
    assert.ok(cancelledNamespaces.includes('cabinet-stage-cards'));
    for (const item of queued) if (!item.cancelled) item.cb();
    assert.equal(firstCompleted, false, 'Cancelled deal must never invoke stale onComplete callback');

    // Verify CabinetStage loads after CabinetImageCache in index.html
    const html = readFileSync('server/src/Lucky5.Api/wwwroot/index.html', 'utf8');
    assert.ok(html.indexOf('/js/cabinet-image-cache.js') > 0);
    assert.ok(html.indexOf('/js/cabinet-image-cache.js') < html.indexOf('/js/game.js'));
    assert.ok(html.indexOf('/js/cabinet-image-cache.js') < html.indexOf('/js/cabinet-stage-vnext.js'));

    // Verify CSP allows blob: images and static card version caching exists in Program.cs
    const program = readFileSync('server/src/Lucky5.Api/Program.cs', 'utf8');
    assert.match(program, /img-src 'self' data: blob:;/);
    assert.match(program, /public, max-age=31536000, immutable/);
});
