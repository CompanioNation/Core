// Regression harness for the "Open notification settings" bridge in
// CompanioNationPWA/wwwroot/pwa-install.js.
//
// The Settings page relies on window.cnNotificationSettingsPlatform() to decide whether to
// show the button (native wrappers only) and on window.cnOpenNotificationSettings() to
// deep-link into the OS settings. The helper always returns { ok, platform, reason? } so the
// Settings page can show instructions and log a failure instead of silently doing nothing.
// The web path must NOT navigate to chrome:// (browsers block it), and the Android TWA
// hand-off must use the wrapper's companionation:// custom scheme — Trusted Web Activities
// block intent:// navigations ("Navigation is blocked").
//
// Run:  node CompanioNationPWA.Tests/Js/notification-settings.test.js
const fs = require('fs');
const path = require('path');
const vm = require('vm');

const SOURCE = path.join(__dirname, '..', '..', 'CompanioNationPWA', 'wwwroot', 'pwa-install.js');
const src = fs.readFileSync(SOURCE, 'utf8');

let failures = 0;
function check(name, condition, detail) {
    if (condition) {
        console.log('PASS  ' + name);
    } else {
        failures++;
        console.log('FAIL  ' + name + (detail ? '  -> ' + detail : ''));
    }
}

function build(opts) {
    opts = opts || {};
    const sandbox = {};
    sandbox.window = sandbox;
    sandbox.console = { log() { }, info() { }, warn() { }, error() { } };
    sandbox.setTimeout = setTimeout;
    sandbox.clearTimeout = clearTimeout;
    sandbox.setInterval = () => 0;
    sandbox.clearInterval = () => { };
    sandbox.atob = atob;
    sandbox.location = { href: '' };

    const documentListeners = {};
    sandbox.document = {
        referrer: opts.referrer || '',
        visibilityState: 'hidden',
        createElement: () => ({ setAttribute() { }, style: {}, appendChild() { } }),
        head: { appendChild() { } },
        body: { appendChild() { } },
        querySelectorAll: () => [],
        getElementById: () => null,
        addEventListener(type, handler) {
            (documentListeners[type] = documentListeners[type] || []).push(handler);
        }
    };
    sandbox.localStorage = {
        _data: {},
        getItem(k) { return Object.prototype.hasOwnProperty.call(this._data, k) ? this._data[k] : null; },
        setItem(k, v) { this._data[k] = String(v); },
        removeItem(k) { delete this._data[k]; }
    };
    sandbox.sessionStorage = {
        _data: opts.sessionData ? Object.assign({}, opts.sessionData) : {},
        getItem(k) { return Object.prototype.hasOwnProperty.call(this._data, k) ? this._data[k] : null; },
        setItem(k, v) { this._data[k] = String(v); },
        removeItem(k) { delete this._data[k]; }
    };
    sandbox.Notification = { permission: opts.permission || 'denied' };
    sandbox.matchMedia = () => ({ matches: false, addEventListener() { } });
    sandbox.addEventListener = () => { };
    sandbox.removeEventListener = () => { };
    sandbox.navigator = {
        userAgent: 'Mozilla/5.0',
        platform: '',
        maxTouchPoints: 0,
        serviceWorker: {
            ready: new Promise(() => { }),
            register: () => Promise.resolve(null),
            getRegistration: () => Promise.resolve(null),
            addEventListener() { },
            removeEventListener() { }
        }
    };
    if (opts.ios) {
        sandbox.webkit = {
            messageHandlers: {
                companioNation: {},
                'open-notification-settings': {
                    posted: 0,
                    postMessage() { this.posted++; }
                }
            }
        };
    }

    vm.createContext(sandbox);
    vm.runInContext(src, sandbox, { filename: 'pwa-install.js' });
    sandbox.__documentListeners = documentListeners;
    return sandbox;
}

function main() {
    // Web: there is no browser settings page we can open from script, so the button must
    // not render and the helper must report a structured failure (never a silent no-op).
    {
        const w = build({ referrer: '' });
        check('web platform is detected', w.cnNotificationSettingsPlatform() === 'web');
        const opened = w.cnOpenNotificationSettings();
        check('web open reports failure', opened && opened.ok === false && opened.platform === 'web', JSON.stringify(opened));
        check('web open carries a reason', !!opened.reason, JSON.stringify(opened));
        check('web open does not navigate to chrome://', w.location.href === '', 'href=' + w.location.href);
    }

    // Android TWA: Trusted Web Activities block intent:// navigations, so the hand-off uses
    // the wrapper's companionation:// custom scheme activity.
    {
        const w = build({ referrer: 'android-app://com.companionation.app/' });
        check('android_twa platform is detected', w.cnNotificationSettingsPlatform() === 'android_twa');
        const opened = w.cnOpenNotificationSettings();
        check('android_twa open reports success', opened && opened.ok === true && opened.platform === 'android_twa', JSON.stringify(opened));
        check('android_twa opens the custom-scheme handler',
            w.location.href === 'companionation://open-notification-settings',
            w.location.href);
        check('android_twa does not use a blocked intent:// URL',
            !w.location.href.startsWith('intent:'),
            w.location.href);
        check('android_twa referrer is remembered for reloads',
            w.sessionStorage.getItem('cn_is_twa') === '1',
            JSON.stringify(w.sessionStorage._data));
    }

    // A reload inside the TWA loses the android-app:// referrer; the session flag keeps the
    // TWA detected so the button still hands off instead of falling back to web instructions.
    {
        const w = build({ referrer: '', sessionData: { cn_is_twa: '1' } });
        check('android_twa platform survives a reload', w.cnNotificationSettingsPlatform() === 'android_twa');
    }

    // iOS native wrapper: post the message to the registered handler.
    {
        const w = build({ ios: true });
        check('ios platform is detected', w.cnNotificationSettingsPlatform() === 'ios');
        const opened = w.cnOpenNotificationSettings();
        check('ios open reports success', opened && opened.ok === true && opened.platform === 'ios', JSON.stringify(opened));
        check('ios open posts to open-notification-settings handler',
            w.webkit.messageHandlers['open-notification-settings'].posted === 1,
            'posted=' + w.webkit.messageHandlers['open-notification-settings'].posted);
        check('ios open does not navigate', w.location.href === '');
    }

    // iOS wrapper without the native handler: report failure instead of doing nothing.
    {
        const w = build({ referrer: '' });
        w.webkit = { messageHandlers: { companioNation: {} } };
        const opened = w.cnOpenNotificationSettings();
        check('ios missing handler reports failure', opened && opened.ok === false && opened.reason === 'missing-native-handler', JSON.stringify(opened));
    }

    // A failed hand-off reports back to the Settings page so it can show instructions and
    // log the error — the click must never be a silent no-op.
    {
        const w = build({ referrer: '' });
        const failures = [];
        w.cnSettingsDotNet = { invokeMethodAsync(name, platform, reason) { failures.push([name, platform, reason]); } };
        w.cnOpenNotificationSettings();
        check('failed hand-off reports to Settings', failures.length === 1, JSON.stringify(failures));
        check('failure reports the handler name', failures.length === 1 && failures[0][0] === 'OnOpenNotificationSettingsFailed', JSON.stringify(failures));
        check('failure reports the platform', failures.length === 1 && failures[0][1] === 'web', JSON.stringify(failures));

        // A successful TWA hand-off must NOT report a failure.
        const t = build({ referrer: 'android-app://com.companionation.app/' });
        const tFailures = [];
        t.cnSettingsDotNet = { invokeMethodAsync(name, platform, reason) { tFailures.push([name, platform, reason]); } };
        t.cnOpenNotificationSettings();
        check('successful hand-off does not report a failure', tFailures.length === 0, JSON.stringify(tFailures));
    }

    // Returning to the foreground re-reads the Settings push state, and the listener is
    // registered only once.
    {
        const w = build({});
        const calls = [];
        w.cnSettingsDotNet = { invokeMethodAsync(name) { calls.push(name); } };
        w.cnSettingsRegisterVisibilityRefresh();
        w.cnSettingsRegisterVisibilityRefresh();
        const handlers = w.__documentListeners['visibilitychange'] || [];
        check('visibility listener bound exactly once', handlers.length === 1, 'count=' + handlers.length);
        w.document.visibilityState = 'visible';
        handlers[0]();
        check('returning to foreground refreshes Settings push state',
            calls.length === 1 && calls[0] === 'OnSettingsVisible',
            JSON.stringify(calls));
        w.document.visibilityState = 'hidden';
        handlers[0]();
        check('hiding the app does not refresh Settings push state', calls.length === 1);
    }

    if (failures > 0) {
        console.error(failures + ' notification-settings check(s) failed.');
        process.exit(1);
    }
    console.log('All notification-settings checks passed.');
}

main();
