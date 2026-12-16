// Per-tab client-side data cache (IndexedDB, with a localStorage fallback).
//
// Every tab page stores its latest successful payload here keyed by
// "<app-version>:<user-scope>:<key>" (built by Services/TabDataCache.cs) so the
// tab can render immediately on open — even when the network is slow or absent —
// and then refresh from the hub in the background.
//
// The store is a plain key -> JSON-string map. All failures degrade to the
// localStorage fallback and finally to a no-op, so a broken/blocked IndexedDB
// can never break a page.
(function () {
    'use strict';

    var DB_NAME = 'CompanioNationTabCache';
    var STORE = 'tabData';
    var LS_PREFIX = 'cnTabCache:';
    var dbPromise = null;

    function openDb() {
        if (dbPromise) return dbPromise;
        dbPromise = new Promise(function (resolve, reject) {
            if (!window.indexedDB) { reject(new Error('IndexedDB unavailable')); return; }
            var request = window.indexedDB.open(DB_NAME, 1);
            request.onupgradeneeded = function () {
                var db = request.result;
                if (!db.objectStoreNames.contains(STORE)) {
                    db.createObjectStore(STORE);
                }
            };
            request.onsuccess = function () { resolve(request.result); };
            request.onerror = function () { dbPromise = null; reject(request.error || new Error('open failed')); };
        });
        return dbPromise;
    }

    function lsGet(key) {
        try { return window.localStorage.getItem(LS_PREFIX + key); } catch (e) { return null; }
    }
    function lsSet(key, value) {
        try { window.localStorage.setItem(LS_PREFIX + key, value); return true; } catch (e) { return false; }
    }
    function lsRemove(key) {
        try { window.localStorage.removeItem(LS_PREFIX + key); } catch (e) { /* best-effort */ }
    }
    function lsClear() {
        try {
            var keys = [];
            for (var i = 0; i < window.localStorage.length; i++) {
                var k = window.localStorage.key(i);
                if (k && k.indexOf(LS_PREFIX) === 0) keys.push(k);
            }
            for (var j = 0; j < keys.length; j++) window.localStorage.removeItem(keys[j]);
        } catch (e) { /* best-effort */ }
    }

    window.cnTabCache = {
        async get(key) {
            try {
                var db = await openDb();
                return await new Promise(function (resolve) {
                    try {
                        var tx = db.transaction(STORE, 'readonly');
                        var request = tx.objectStore(STORE).get(key);
                        request.onsuccess = function () {
                            resolve(request.result === undefined ? lsGet(key) : request.result);
                        };
                        request.onerror = function () { resolve(lsGet(key)); };
                    } catch (e) {
                        resolve(lsGet(key));
                    }
                });
            } catch (e) {
                return lsGet(key);
            }
        },

        async set(key, value) {
            try {
                var db = await openDb();
                await new Promise(function (resolve, reject) {
                    var tx = db.transaction(STORE, 'readwrite');
                    tx.objectStore(STORE).put(value, key);
                    tx.oncomplete = function () { resolve(); };
                    tx.onerror = function () { reject(tx.error); };
                    tx.onabort = function () { reject(tx.error); };
                });
                lsRemove(key);
                return true;
            } catch (e) {
                // The IndexedDB write failed: remove any stale IndexedDB value for this key so
                // a later read falls back to the fresh localStorage copy instead of the older value.
                try {
                    var db = await openDb();
                    await new Promise(function (resolve) {
                        var tx = db.transaction(STORE, 'readwrite');
                        tx.objectStore(STORE).delete(key);
                        tx.oncomplete = function () { resolve(); };
                        tx.onerror = function () { resolve(); };
                        tx.onabort = function () { resolve(); };
                    });
                } catch (e2) { /* best-effort */ }
                return lsSet(key, value);
            }
        },

        async remove(key) {
            try {
                var db = await openDb();
                await new Promise(function (resolve) {
                    var tx = db.transaction(STORE, 'readwrite');
                    tx.objectStore(STORE).delete(key);
                    tx.oncomplete = function () { resolve(); };
                    tx.onerror = function () { resolve(); };
                    tx.onabort = function () { resolve(); };
                });
                lsRemove(key);
            } catch (e) {
                lsRemove(key);
            }
        },

        async clear() {
            lsClear();
            try {
                var db = await openDb();
                await new Promise(function (resolve) {
                    var tx = db.transaction(STORE, 'readwrite');
                    tx.objectStore(STORE).clear();
                    tx.oncomplete = function () { resolve(); };
                    tx.onerror = function () { resolve(); };
                    tx.onabort = function () { resolve(); };
                });
            } catch (e) { /* best-effort */ }
        }
    };

    // Explicit platform signal used to short-circuit the connect retry loop when the
    // browser knows there is no network, so the cached session/tabs render immediately.
    window.cnIsOffline = function () {
        return typeof navigator !== 'undefined' && navigator.onLine === false;
    };
})();
