import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
import { test } from 'node:test';

test('every local script referenced by the cabinet shell exists', () => {
    const html = readFileSync('server/src/Lucky5.Api/wwwroot/index.html', 'utf8');
    const localSources = [...html.matchAll(/<script[^>]*\bsrc=["']([^"']+)["']/gi)]
        .map(match => match[1])
        .filter(source => source.startsWith('/'));
    const missing = localSources.filter(source => {
        const path = source.split('?')[0];
        return !existsSync(`server/src/Lucky5.Api/wwwroot${path}`);
    });
    assert.deepEqual(missing, []);
});
