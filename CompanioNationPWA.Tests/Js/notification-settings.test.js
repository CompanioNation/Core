// Regression harness for the "Open notification settings" bridge in
// CompanioNationPWA/wwwroot/pwa-install.js.
//
// The Settings page relies on window.cnNotificationSettingsPlatform() to decide whether to
// show the button (native wrappers only) and on window.cnOpenNotificationSettings() to
// deep-link into the OS settings. The web path must NOT navigate to chrome:// (browsers
// block it), and the Android TWA intent must carry the package as the EXTRA_APP_PACKAGE
// string extra (a `package=` parameter targets the wrong app and silently does nothing).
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
    // not render and the helper must report 'web' and do nothing.
    {
        const w = build({ referrer: '' });
        check('web platform is detected', w.cnNotificationSettingsPlatform() === 'web');
        const opened = w.cnOpenNotificationSettings();
        check('web open returns false', opened === false);
        check('web open does not navigate to chrome://', w.location.href === '', 'href=' + w.location.href);
    }

    // Android TWA: open the system notification settings for our package via the
    // EXTRA_APP_PACKAGE string extra, without a target package parameter.
    {
        const w = build({ referrer: 'android-app://com.companionation.app/' });
        check('android_twa platform is detected', w.cnNotificationSettingsPlatform() === 'android_twa');
        const opened = w.cnOpenNotificationSettings();
        check('android_twa open returns true', opened === true);
        check('android_twa intent targets APP_NOTIFICATION_SETTINGS',
            w.location.href.startsWith('intent://#Intent;action=android.settings.APP_NOTIFICATION_SETTINGS;'),
            w.location.href);
        check('android_twa intent carries EXTRA_APP_PACKAGE extra',
            w.location.href.includes('S.android.provider.extra.APP_PACKAGE=com.companionation.app;'),
            w.location.href);
        check('android_twa intent does not set a target package',
            !w.location.href.includes('package='),
            w.location.href);
    }

    // iOS native wrapper: post the message to the registered handler.
    {
        const w = build({ ios: true });
        check('ios platform is detected', w.cnNotificationSettingsPlatform() === 'ios');
        const opened = w.cnOpenNotificationSettings();
        check('ios open returns true', opened === true);
        check('ios open posts to open-notification-settings handler',
            w.webkit.messageHandlers['open-notification-settings'].posted === 1,
            'posted=' + w.webkit.messageHandlers['open-notification-settings'].posted);
        check('ios open does not navigate', w.location.href === '');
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
