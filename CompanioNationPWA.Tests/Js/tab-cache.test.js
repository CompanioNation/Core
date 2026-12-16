// Regression test for wwwroot/js/tab-cache.js (per-tab offline data cache).
//
// Without IndexedDB available the cache must fall back to localStorage under the
// "cnTabCache:" prefix, leave unrelated localStorage keys (like loginGuid) untouched
// when cleared, and expose the explicit offline signal used by the SignalR client.
const fs = require('fs');
const path = require('path');
const vm = require('vm');
const assert = require('assert');

const source = fs.readFileSync(
    path.join(__dirname, '..', '..', 'CompanioNationPWA', 'wwwroot', 'js', 'tab-cache.js'), 'utf8');

function makeEnv({ onLine = true, idb } = {}) {
    const store = new Map();
    const localStorage = {
        get length() { return store.size; },
        key(i) { return Array.from(store.keys())[i] ?? null; },
        getItem(k) { return store.has(k) ? store.get(k) : null; },
        setItem(k, v) { store.set(k, String(v)); },
        removeItem(k) { store.delete(k); },
    };
    const window = { localStorage };
    if (idb) window.indexedDB = idb;
    const sandbox = { window, localStorage, navigator: { onLine }, console };
    vm.createContext(sandbox);
    vm.runInContext(source, sandbox);
    return { window, store, idb };
}

function makeFakeIndexedDb() {
    const data = new Map();
    const api = { failWrites: false };
    api.open = function () {
        const request = {};
        setTimeout(() => {
            request.result = {
                objectStoreNames: { contains: () => true },
                transaction() {
                    const tx = {};
                    tx.objectStore = () => ({
                        get(key) {
                            const r = {};
                            setTimeout(() => {
                                r.result = data.has(key) ? data.get(key) : undefined;
                                if (r.onsuccess) r.onsuccess();
                            }, 0);
                            return r;
                        },
                        put(value, key) {
                            if (api.failWrites) {
                                tx.error = new Error('write failed');
                                setTimeout(() => tx.onerror && tx.onerror(), 0);
                                return;
                            }
                            data.set(key, value);
                            setTimeout(() => tx.oncomplete && tx.oncomplete(), 0);
                        },
                        delete(key) {
                            data.delete(key);
                            setTimeout(() => tx.oncomplete && tx.oncomplete(), 0);
                        },
                        clear() {
                            data.clear();
                            setTimeout(() => tx.oncomplete && tx.oncomplete(), 0);
                        },
                    });
                    return tx;
                },
            };
            if (request.onsuccess) request.onsuccess();
        }, 0);
        return request;
    };
    return api;
}

(async () => {
    const { window, store } = makeEnv({ onLine: false });

    assert.strictEqual(window.cnIsOffline(), true, 'cnIsOffline reflects navigator.onLine === false');
    assert.strictEqual(makeEnv({ onLine: true }).window.cnIsOffline(), false);

    await window.cnTabCache.set('k1', '{"a":1}');
    assert.strictEqual(await window.cnTabCache.get('k1'), '{"a":1}');
    assert.ok(store.has('cnTabCache:k1'), 'fallback stores under the cnTabCache prefix');

    window.localStorage.setItem('loginGuid', 'keep-me');
    await window.cnTabCache.remove('k1');
    assert.strictEqual(await window.cnTabCache.get('k1'), null);

    await window.cnTabCache.set('k2', 'v2');
    await window.cnTabCache.clear();
    assert.strictEqual(await window.cnTabCache.get('k2'), null);
    assert.strictEqual(window.localStorage.getItem('loginGuid'), 'keep-me', 'clear must not touch unrelated keys');

    const idbEnv = makeEnv({ onLine: true, idb: makeFakeIndexedDb() });
    idbEnv.window.localStorage.setItem('cnTabCache:k3', 'legacy');
    assert.strictEqual(await idbEnv.window.cnTabCache.get('k3'), 'legacy',
        'an IndexedDB miss must fall back to localStorage');
    await idbEnv.window.cnTabCache.set('k3', 'fresh');
    assert.strictEqual(idbEnv.window.localStorage.getItem('cnTabCache:k3'), null,
        'a successful IndexedDB write must remove the stale localStorage fallback');
    assert.strictEqual(await idbEnv.window.cnTabCache.get('k3'), 'fresh');

    const idbFailEnv = makeEnv({ onLine: true, idb: makeFakeIndexedDb() });
    await idbFailEnv.window.cnTabCache.set('k4', 'old');
    idbFailEnv.idb.failWrites = true;
    await idbFailEnv.window.cnTabCache.set('k4', 'new');
    assert.strictEqual(await idbFailEnv.window.cnTabCache.get('k4'), 'new',
        'a failed IndexedDB update must not let the older IndexedDB value shadow localStorage');

    console.log('tab-cache.test.js passed');
})().catch(err => {
    console.error(err);
    process.exit(1);
});
