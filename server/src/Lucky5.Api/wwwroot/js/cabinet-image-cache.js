/**
 * cabinet-image-cache.js — Immutable-versioned 52-card preloader & image cache.
 *
 * Keyed by immutable asset version (`lucky5-cards-<ASSET_VERSION>`), integrates
 * Cache API (when available) + decoded in-memory Image/objectURL map, provides
 * preload progress, purges obsolete cache versions, and generates deterministic
 * inline SVG card fallbacks so no card ever renders blank or pops in late.
 */
(function attachCabinetImageCache(global) {
    'use strict';

    const DEFAULT_ASSET_VERSION = 'cards-v2-20261222';
    const CACHE_PREFIX = 'lucky5-cards-';
    const RANKS = ['2', '3', '4', '5', '6', '7', '8', '9', '10', 'J', 'Q', 'K', 'A'];
    const SUITS = ['H', 'D', 'C', 'S'];
    const ALL_52_CODES = [];
    for (const r of RANKS) {
        for (const s of SUITS) ALL_52_CODES.push(r + s);
    }

    const SUIT_META = {
        H: { symbol: '\u2665', color: '#c81e1e' },
        D: { symbol: '\u2666', color: '#c81e1e' },
        C: { symbol: '\u2663', color: '#111111' },
        S: { symbol: '\u2660', color: '#111111' }
    };

    function resolveAssetVersion() {
        return String(global.GAME_CONFIG?.assets?.assetVersion || DEFAULT_ASSET_VERSION);
    }

    function normalizeCode(code) {
        if (!code) return 'BACK';
        const raw = String(code).trim().toUpperCase().replace(/^T([CDHS])$/, '10$1');
        if (raw === 'BACK' || raw === 'BSIDE') return 'BACK';
        if (/^(10|[2-9JQKA])[CDHS]$/.test(raw)) return raw;
        return 'BACK';
    }

    function buildVersionedUrl(baseUrl, version = resolveAssetVersion()) {
        if (!baseUrl || typeof baseUrl !== 'string') return '';
        if (baseUrl.startsWith('data:') || baseUrl.startsWith('blob:')) return baseUrl;
        const sep = baseUrl.includes('?') ? '&' : '?';
        if (baseUrl.includes('v=')) return baseUrl;
        return `${baseUrl}${sep}v=${encodeURIComponent(version)}`;
    }

    function cardRelativePath(code) {
        const norm = normalizeCode(code);
        return norm === 'BACK' ? 'cards/bside.png' : `cards/${norm}.png`;
    }

    function resolveCardBaseUrl(code) {
        const rel = cardRelativePath(code);
        if (global.Lucky5HQ && typeof global.Lucky5HQ.cardAssetUrl === 'function') {
            return global.Lucky5HQ.cardAssetUrl(rel);
        }
        return `/assets/images/${rel}`;
    }

    function buildFallbackSvgDataUrl(code) {
        const norm = normalizeCode(code);
        if (norm === 'BACK') {
            const svg = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 250 350">'
                + '<rect width="250" height="350" fill="#13294b" stroke="#000" stroke-width="6"/>'
                + '<rect x="16" y="16" width="218" height="318" fill="none" stroke="#ffd23a" stroke-width="4" stroke-dasharray="10 6"/>'
                + '<text x="125" y="185" text-anchor="middle" fill="#ffd23a" font-family="monospace" font-size="36" font-weight="bold">L5</text>'
                + '</svg>';
            return `data:image/svg+xml;charset=utf-8,${encodeURIComponent(svg)}`;
        }
        const rank = norm.slice(0, -1);
        const suit = norm.slice(-1);
        const meta = SUIT_META[suit] || { symbol: '?', color: '#111111' };
        const svg = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 250 350">'
            + '<rect width="250" height="350" fill="#ffffff" stroke="#000000" stroke-width="6"/>'
            + `<text x="24" y="58" fill="${meta.color}" font-family="monospace" font-size="48" font-weight="bold">${rank}</text>`
            + `<text x="24" y="102" fill="${meta.color}" font-family="monospace" font-size="42">${meta.symbol}</text>`
            + `<text x="125" y="218" text-anchor="middle" fill="${meta.color}" font-family="monospace" font-size="120">${meta.symbol}</text>`
            + `<text x="226" y="324" text-anchor="end" fill="${meta.color}" font-family="monospace" font-size="48" font-weight="bold">${rank}</text>`
            + '</svg>';
        return `data:image/svg+xml;charset=utf-8,${encodeURIComponent(svg)}`;
    }

    function createImageCache(options = {}) {
        const assetVersion = String(options.assetVersion || resolveAssetVersion());
        const cacheName = `${CACHE_PREFIX}${assetVersion}`;
        const cacheStorage = options.caches !== undefined
            ? options.caches
            : (typeof global.caches !== 'undefined' ? global.caches : null);
        const fetchImpl = options.fetchImpl
            || (typeof global.fetch === 'function' ? global.fetch.bind(global) : null);
        const urlApi = options.URL || (typeof global.URL !== 'undefined' ? global.URL : null);
        const ImageCtor = options.ImageCtor || (typeof global.Image === 'function' ? global.Image : null);

        // Map<versionedUrl, { src: string, status: 'ready'|'fallback', fromCache: boolean, isObjectUrl: boolean, img: Image|null }>
        const memory = new Map();
        const inflight = new Map();
        let preloadPromise = null;
        let lastProgress = { loaded: 0, total: 53, failed: 0, ready: false, version: assetVersion, rootKey: '' };
        const progressListeners = new Set();

        function notifyProgress() {
            const snap = { ...lastProgress };
            for (const listener of progressListeners) {
                try { listener(snap); } catch (_) { /* ignore */ }
            }
            return snap;
        }

        async function _openCache() {
            if (!cacheStorage || typeof cacheStorage.open !== 'function') return null;
            try {
                return await cacheStorage.open(cacheName);
            } catch (_) {
                return null;
            }
        }

        async function purgeOldVersions() {
            if (!cacheStorage || typeof cacheStorage.keys !== 'function') return 0;
            let purged = 0;
            try {
                const keys = await cacheStorage.keys();
                for (const key of keys) {
                    if ((key.startsWith(CACHE_PREFIX) || key === 'lucky5-images-v1') && key !== cacheName) {
                        await cacheStorage.delete(key);
                        purged += 1;
                    }
                }
            } catch (_) { /* ignore cache storage restrictions */ }
            return purged;
        }

        async function _decodeImage(src) {
            if (!ImageCtor) return null;
            return await new Promise((resolve, reject) => {
                const img = new ImageCtor();
                img.decoding = 'async';
                img.onload = () => {
                    if (typeof img.decode === 'function') {
                        img.decode().then(() => resolve(img)).catch(() => resolve(img));
                    } else {
                        resolve(img);
                    }
                };
                img.onerror = () => reject(new Error(`Failed to decode image: ${src}`));
                img.src = src;
            });
        }

        async function fetchCached(rawUrl, fallbackCode) {
            const versionedUrl = buildVersionedUrl(rawUrl, assetVersion);
            if (!versionedUrl) return buildFallbackSvgDataUrl(fallbackCode);

            const existing = memory.get(versionedUrl);
            if (existing) return existing.src;
            if (inflight.has(versionedUrl)) return await inflight.get(versionedUrl);

            const job = (async () => {
                let resolvedSrc = versionedUrl;
                let fromCache = false;
                let isObjectUrl = false;

                try {
                    const cache = await _openCache();
                    if (cache && fetchImpl) {
                        let response = null;
                        try { response = await cache.match(versionedUrl); } catch (_) { response = null; }
                        if (response && response.ok) {
                            fromCache = true;
                        } else {
                            const fetched = await fetchImpl(versionedUrl);
                            if (fetched && fetched.ok) {
                                try { await cache.put(versionedUrl, fetched.clone()); } catch (_) { /* quota/private mode */ }
                                response = fetched;
                            } else {
                                throw new Error(`HTTP ${fetched ? fetched.status : 'network'}`);
                            }
                        }
                        if (response && urlApi && typeof urlApi.createObjectURL === 'function' && typeof response.blob === 'function') {
                            const blob = await response.blob();
                            resolvedSrc = urlApi.createObjectURL(blob);
                            isObjectUrl = true;
                        }
                    } else if (fetchImpl && !ImageCtor) {
                        const fetched = await fetchImpl(versionedUrl);
                        if (!fetched || !fetched.ok) {
                            throw new Error(`HTTP ${fetched ? fetched.status : 'network'}`);
                        }
                    }

                    const decodedImg = await _decodeImage(resolvedSrc);
                    memory.set(versionedUrl, {
                        src: resolvedSrc,
                        status: 'ready',
                        fromCache,
                        isObjectUrl,
                        img: decodedImg
                    });
                    return resolvedSrc;
                } catch (_) {
                    if (isObjectUrl && urlApi && typeof urlApi.revokeObjectURL === 'function') {
                        try { urlApi.revokeObjectURL(resolvedSrc); } catch (_) { /* ignore */ }
                    }
                    const fallback = buildFallbackSvgDataUrl(fallbackCode);
                    memory.set(versionedUrl, {
                        src: fallback,
                        status: 'fallback',
                        fromCache: false,
                        isObjectUrl: false,
                        img: null
                    });
                    return fallback;
                } finally {
                    inflight.delete(versionedUrl);
                }
            })();

            inflight.set(versionedUrl, job);
            return await job;
        }

        function getResolvedSrc(rawUrl, fallbackCode) {
            const versionedUrl = buildVersionedUrl(rawUrl, assetVersion);
            const hit = memory.get(versionedUrl);
            if (hit) return hit.src;
            return versionedUrl || buildFallbackSvgDataUrl(fallbackCode);
        }

        function getCardSrc(code) {
            const norm = normalizeCode(code);
            return getResolvedSrc(resolveCardBaseUrl(norm), norm);
        }

        function isCardReady(code) {
            const norm = normalizeCode(code);
            const versionedUrl = buildVersionedUrl(resolveCardBaseUrl(norm), assetVersion);
            const hit = memory.get(versionedUrl);
            return Boolean(hit && hit.status === 'ready');
        }

        function hasCardFallback(code) {
            const norm = normalizeCode(code);
            const versionedUrl = buildVersionedUrl(resolveCardBaseUrl(norm), assetVersion);
            const hit = memory.get(versionedUrl);
            return Boolean(hit && hit.status === 'fallback');
        }

        async function preloadDeck(onProgress, opts = {}) {
            const includeBack = opts.includeBack !== false;
            const codes = includeBack ? ['BACK', ...ALL_52_CODES] : [...ALL_52_CODES];
            const concurrency = Math.max(1, Math.min(12, Number(opts.concurrency) || 8));
            const rootKey = opts.rootKey || (global.Lucky5HQ?.isOn?.() ? 'hq' : 'std');

            if (preloadPromise && preloadPromise.rootKey === rootKey && !opts.force) {
                let unsub = null;
                if (typeof onProgress === 'function') {
                    onProgress({ ...lastProgress });
                    if (!lastProgress.ready) {
                        unsub = addProgressListener(onProgress);
                    }
                }
                try {
                    const finalResult = await preloadPromise.promise;
                    if (typeof onProgress === 'function') onProgress({ ...finalResult });
                    return finalResult;
                } finally {
                    if (unsub) unsub();
                }
            }

            const run = (async () => {
                await purgeOldVersions();
                let loaded = 0;
                let failed = 0;
                const total = codes.length;
                lastProgress = { loaded: 0, total, failed: 0, ready: false, version: assetVersion, rootKey };
                if (typeof onProgress === 'function') onProgress({ ...lastProgress });
                notifyProgress();

                let cursor = 0;
                async function worker() {
                    while (cursor < codes.length) {
                        const code = codes[cursor++];
                        const baseUrl = resolveCardBaseUrl(code);
                        const versionedUrl = buildVersionedUrl(baseUrl, assetVersion);
                        await fetchCached(baseUrl, code);
                        const entry = memory.get(versionedUrl);
                        loaded += 1;
                        if (entry?.status === 'fallback') failed += 1;
                        lastProgress = {
                            loaded,
                            total,
                            failed,
                            ready: loaded >= total,
                            version: assetVersion,
                            rootKey
                        };
                        if (typeof onProgress === 'function') onProgress({ ...lastProgress });
                        notifyProgress();
                    }
                }

                const workers = [];
                for (let i = 0; i < Math.min(concurrency, codes.length); i++) {
                    workers.push(worker());
                }
                await Promise.all(workers);
                lastProgress = { loaded, total, failed, ready: true, version: assetVersion, rootKey };
                notifyProgress();
                return { ...lastProgress };
            })();

            preloadPromise = { rootKey, promise: run };
            return await run;
        }

        async function preload(urls, onProgress) {
            if (!Array.isArray(urls) || urls.length === 0) return { loaded: 0, total: 0, failed: 0 };
            let loaded = 0;
            let failed = 0;
            const total = urls.length;
            await Promise.allSettled(urls.map(async (url) => {
                const versioned = buildVersionedUrl(url, assetVersion);
                await fetchCached(url, 'BACK');
                loaded += 1;
                if (memory.get(versioned)?.status === 'fallback') failed += 1;
                if (typeof onProgress === 'function') onProgress({ loaded, total, failed });
            }));
            return { loaded, total, failed };
        }

        async function clear() {
            for (const entry of memory.values()) {
                if (entry.isObjectUrl && urlApi && typeof urlApi.revokeObjectURL === 'function') {
                    try { urlApi.revokeObjectURL(entry.src); } catch (_) { /* ignore */ }
                }
            }
            memory.clear();
            inflight.clear();
            preloadPromise = null;
            lastProgress = { loaded: 0, total: 53, failed: 0, ready: false, version: assetVersion, rootKey: '' };
            if (cacheStorage && typeof cacheStorage.delete === 'function') {
                try { await cacheStorage.delete(cacheName); } catch (_) { /* ignore */ }
            }
        }

        function addProgressListener(listener) {
            if (typeof listener !== 'function') return () => {};
            progressListeners.add(listener);
            return () => progressListeners.delete(listener);
        }

        return {
            ASSET_VERSION: assetVersion,
            CACHE_NAME: cacheName,
            ALL_52_CODES: Object.freeze([...ALL_52_CODES]),
            buildVersionedUrl: (url) => buildVersionedUrl(url, assetVersion),
            buildFallbackSvgDataUrl,
            resolveCardBaseUrl,
            fetchCached,
            getResolvedSrc,
            getCardSrc,
            isCardReady,
            hasCardFallback,
            preloadDeck,
            preload,
            purgeOldVersions,
            clear,
            getProgress: () => ({ ...lastProgress }),
            onProgress: addProgressListener
        };
    }

    const defaultInstance = createImageCache();

    global.CabinetImageCache = Object.freeze({
        ...defaultInstance,
        createImageCache,
        buildFallbackSvgDataUrl,
        buildVersionedUrl,
        ALL_52_CODES: Object.freeze([...ALL_52_CODES])
    });
})(typeof window !== 'undefined' ? window : globalThis);
