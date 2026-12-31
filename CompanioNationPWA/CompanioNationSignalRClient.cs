using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.JSInterop;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CompanioNation.Shared;
using CompanioNationPWA.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.Configuration;


namespace CompanioNationPWA
{

    /// <summary>
    /// Long-lived SignalR client that fronts the CompanioNation API hub for the Blazor
    /// WebAssembly PWA. Registered as a <b>singleton</b> in
    /// <see cref="Program"/>, so a single <see cref="HubConnection"/> is shared for the
    /// whole app session.
    ///
    /// <para><b>Connection lifecycle</b> (all in one place — do not reimplement per call):</para>
    /// <list type="bullet">
    ///   <item><see cref="Initialize"/> lazily builds + starts the connection and is safe to
    ///   call before every hub method; it fast-paths when already connected and is guarded
    ///   by <c>_semaphore</c>.</item>
    ///   <item><see cref="BuildHubConnection"/> configures automatic reconnect
    ///   (<see cref="InfiniteRetryPolicy"/>) plus mobile-friendly ServerTimeout /
    ///   KeepAliveInterval / HandshakeTimeout, and wires the Reconnecting / Reconnected /
    ///   Closed handlers.</item>
    ///   <item>The initial connect loop is <b>time-boxed (30s)</b> so a down server can never
    ///   leave the semaphore — and therefore every hub call — blocked forever.</item>
    ///   <item>The <c>Closed</c> handler triggers <see cref="SafeReinitializeAsync"/> so the
    ///   app self-heals in the background without surfacing unobserved task exceptions.</item>
    /// </list>
    ///
    /// <para><b>Calling hub methods — the standard pattern.</b> Prefer
    /// <see cref="InvokeHubAsync{T}"/> (or <see cref="InvokeHubVoidAsync"/> for no-result
    /// calls) for any method that just does Initialize → invoke → (optional
    /// <c>InvalidCredentials</c> → <see cref="RequestLogin"/>) → return. These helpers
    /// centralize connect/retry, treat <see cref="TimeoutException"/> and a dropped
    /// connection as transient, trigger the login prompt on
    /// <see cref="ErrorCodes.InvalidCredentials"/>, and log unexpected errors via
    /// <see cref="LogError(System.Exception, string)"/>. Only hand-roll try/Initialize/catch
    /// when a method needs bespoke handling (e.g. subscription errors via
    /// <see cref="RequestSubscription"/>, streaming, or custom return shaping).</para>
    ///
    /// <para><b>Error logging</b> flows through <see cref="LogError(System.Exception, string)"/>,
    /// which degrades to <c>LogErrorPassive</c> (local storage) when the hub is unavailable
    /// so nothing is lost while offline.</para>
    /// </summary>
    public class CompanioNationSignalRClient : ICompanioNationSignalRClient
    {
        // Define an event that MainLayout can subscribe to
        public event Action OnLoginRequested;
        public event Action OnSubscriptionRequested;
        public event Action OnHubConnecting;
        public event Action OnHubConnected;
        public event Action OnHubDisconnected;
        public event Action OnStateHasChanged;
        public event Action OnUpdateAvailable;
        public event Action OnEmailVerificationRequired;
        public event Action<bool, string> OnCutoverChanged;
        // Raised when a hub method reports that the database schema it needs has not been
        // deployed yet (ErrorCodes.DatabaseUpdateInProgress). Carries the server's message.
        public event Action<string> OnDatabaseUpdate;
        public async Task RequestLogin()
        {
            // During SSR prerendering, skip browser-only JS calls silently.
            if (_isPrerendering)
            {
                _loginGuid = null;
                _currentUser = null;
                OnLoginRequested?.Invoke();
                return;
            }

            // Invalidate the saved login token so hub calls stop re-triggering the
            // login popup with the same bad token. Clear the in-memory token, the
            // persisted localStorage value, AND the cached profile. RequestLogin is the
            // single funnel every invalid-credentials path goes through, so clearing
            // all three here means no caller has to remember to do it itself.
            _loginGuid = null;
            _currentUser = null;
            try { await _jsRuntime.InvokeVoidAsync("localStorage.removeItem", "loginGuid"); }
            catch { /* best-effort — localStorage may not be available */ }
            await ClearLocalCachesAsync();

            // Cancel the push subscription since the session is no longer valid
            await _jsRuntime.InvokeVoidAsync("window.unregisterPush");

            // A forced logout means we don't know who will log in next — it may be a
            // different account on a shared device. Treat it as a fresh user and reset the
            // per-device push opt-out so the next session starts with push available.
            await _jsRuntime.InvokeVoidAsync("window.setPushOptOut", false);

            // Trigger the Login event
            OnLoginRequested?.Invoke();
        }

        public void RequestSubscription()
        {
            // Trigger the Subscription event
            OnSubscriptionRequested?.Invoke();
        }

        // Raises OnCutoverChanged without letting a throwing subscriber (MainLayout)
        // turn a successful hub call into a failed wrapper. The overlay is best-effort
        // UI state; a handler bug must never corrupt the hub call's actual result.
        private async void RaiseCutoverChanged(bool active, string message)
        {
            try
            {
                OnCutoverChanged?.Invoke(active, message ?? string.Empty);
            }
            catch (Exception ex)
            {
                await LogInfo($"OnCutoverChanged handler threw: {ex.Message}");
            }
        }

        // Same discipline as RaiseCutoverChanged: a throwing UI handler must never corrupt
        // the hub call's actual result.
        private async void RaiseDatabaseUpdate(string message)
        {
            try
            {
                OnDatabaseUpdate?.Invoke(message ?? string.Empty);
            }
            catch (Exception ex)
            {
                await LogInfo($"OnDatabaseUpdate handler threw: {ex.Message}");
            }
        }

        private bool IsSubscriptionError(int errorCode)
        {
            return errorCode >= ErrorCodes.SubscriptionRequired && 
                   errorCode <= ErrorCodes.UsageLimitExceeded;
        }

        /// <summary>
        /// Maps a server error code to the text shown to the user. Codes whose wording the client
        /// owns are localized here so they render in the user's language; every other code keeps
        /// the message the server sent.
        /// </summary>
        private static string ErrorMessageFor(int errorCode, string serverMessage)
        {
            return errorCode == ErrorCodes.CompanioNitaDailyLimitReached
                ? CompanioNitaStrings.CompanioNita_DailyLimitReached
                : serverMessage;
        }

        /// <summary>
        /// Interprets a leading \u0001 stream chunk. Returns IsError=true when the chunk was an
        /// error marker (the stream must then stop) with the text to show the user, which is
        /// empty when the caller has already been sent to the login flow.
        /// </summary>
        private async Task<(bool IsError, string Message)> InterpretStreamErrorMarkerAsync(string chunk)
        {
            if (chunk.Length == 0 || chunk[0] != '\u0001')
                return (false, "");

            string errorInfo = chunk[1..];
            int colonIdx = errorInfo.IndexOf(':');
            if (colonIdx > 0 && int.TryParse(errorInfo[..colonIdx], out int errorCode))
            {
                if (errorCode == ErrorCodes.InvalidCredentials)
                {
                    await RequestLogin();
                    return (true, "");
                }

                if (errorCode == ErrorCodes.ServiceUnavailable)
                {
                    // The server is frozen for a promotion. Same soft outcome as a gated
                    // wrapper call: show the overlay, which says it all, and no stream text.
                    RaiseCutoverChanged(true, errorInfo[(colonIdx + 1)..]);
                    return (true, "");
                }

                if (IsSubscriptionError(errorCode))
                    RequestSubscription();

                // Unrecognized error code (e.g. content violation): surface the human-readable
                // message without the numeric prefix.
                return (true, $"⚠️ {ErrorMessageFor(errorCode, errorInfo[(colonIdx + 1)..])}");
            }

            return (true, $"⚠️ {errorInfo}");
        }

        private class LogEntry
        {
            public DateTime timestamp { get; set; }
            public string message { get; set; }
            public string version { get; set; }
        }


        private readonly IJSRuntime _jsRuntime;
        private readonly NavigationManager _navigationManager;
        private readonly IConfiguration _configuration;
        private HubConnection? _hubConnection;
        private readonly bool _isPrerendering; // True during SSR, when IJSRuntime is a stub

        /// <summary>
        /// True during SSR prerendering when the hub connection and JS interop
        /// are unavailable. Pages can check this to branch their data-loading
        /// strategy (e.g. use HttpClient instead of SignalR).
        /// </summary>
        public bool IsPrerendering => _isPrerendering;

        // The _loginGuid stores the login state token so that we don't have to keep passing in the username and password
        private string? _loginGuid = null;
        private readonly SemaphoreSlim _semaphore = new SemaphoreSlim(1); // Keep this static as it's managing shared access

        private string? _currentVersion = null;

        // Whole-bundle client/server version skew, computed once at connect. This is the
        // server side of the "an upgrade must never generate an error" invariant: when it is
        // true, contract-shaped failures (HubException / JsonException / JSException) are
        // upgrade artifacts rather than product bugs, so LogError raises the update toast and
        // records one INFO breadcrumb instead of emailing. Stale stable-filename JS assets are
        // detected separately from the error text (see IsVersionSkewReport) because the .NET
        // bundle itself is current in that case.
        private bool _versionMismatch = false;

        // Single-flight guard for the post-connect handshake. Connect() runs hub invocations
        // that begin with Initialize(), and Initialize() itself drives Connect() after
        // StartAsync — so if the connection drops in that window (or a reconnect lands
        // mid-handshake) a second Connect() would run the whole handshake twice and fire
        // OnHubConnected twice. (Blazor WASM is single-threaded, so plain fields are race-free.)
        //
        // The handshake is a TASK, not a bool, so a caller that arrives while it is still
        // running AWAITS the same handshake instead of returning with CurrentUser still null.
        // Returning early here is what made boot-time auth resolution read CurrentUser==null
        // and render the entry page even though the server had already validated the token.
        private Task<bool>? _handshakeTask = null;

        // Flows with the async execution context, so ONLY the nested Initialize() called
        // from inside the handshake (via InvokeHubAsync -> Initialize) sees this as true
        // and skips the wait — a plain bool was true for EVERY caller during the handshake,
        // which let concurrent callers (e.g. MainLayout.ResolveAuth) skip the wait too and
        // read CurrentUser==null a split-second before the handshake finished.
        private static readonly AsyncLocal<bool> _insideHandshake = new();

        // Single-flight guard for the local-log flush, so a live error arriving while a
        // reconnect-triggered flush is already sending can never double-send the buffer.
        private bool _flushingLocalLog = false;

        // True while Logout() is tearing down the session. The connect handshake consults it to
        // skip the post-connect push re-validation — otherwise a Logout that has to (re)connect
        // would see the handshake RE-REGISTER the very subscription it is trying to remove.
        private bool _loggingOut = false;

        private UserDetails? _currentUser = null;
        public UserDetails? CurrentUser => _currentUser;

        // ── Offline session fallback ──
        // The resolved profile is mirrored to localStorage under the persisted login token
        // so the app can still render the logged-in shell (with cached tab data) when the
        // server is unreachable. It is only restored AFTER a connect attempt fails — the
        // online path still waits for the server handshake exactly as before, so a revoked
        // token can never be papered over. Cleared by RequestLogin / Logout / DeleteProfile.
        private const string CachedSessionKey = "cachedSession";
        private string? _photosBaseUrl;
        private string? _badgeIconsBaseUrl;

        private sealed class CachedSession
        {
            public string? Token { get; set; }
            public UserDetails? User { get; set; }
            public string? PhotosBaseUrl { get; set; }
            public string? BadgeIconsBaseUrl { get; set; }
        }

        private async Task<bool> IsOfflineAsync()
        {
            if (_isPrerendering) return false;
            try { return await _jsRuntime.InvokeAsync<bool>("cnIsOffline"); }
            catch { return false; }
        }

        private async Task PersistSessionAsync()
        {
            if (_isPrerendering) return;
            try
            {
                if (_currentUser == null || string.IsNullOrWhiteSpace(_loginGuid))
                {
                    await _jsRuntime.InvokeVoidAsync("localStorage.removeItem", CachedSessionKey);
                    return;
                }

                var session = new CachedSession
                {
                    Token = _loginGuid,
                    User = _currentUser,
                    PhotosBaseUrl = _photosBaseUrl,
                    BadgeIconsBaseUrl = _badgeIconsBaseUrl,
                };
                await _jsRuntime.InvokeVoidAsync("localStorage.setItem", CachedSessionKey, JsonSerializer.Serialize(session));
            }
            catch
            {
                // Best-effort offline cache.
            }
        }

        /// <summary>
        /// Restores the locally cached session when the server is unreachable. Returns true
        /// only when it actually restored <see cref="CurrentUser"/> from the cache; it never
        /// overrides an already-resolved user and never accepts a cache written for a
        /// different login token.
        /// </summary>
        private async Task<bool> RestoreCachedSessionAsync()
        {
            if (_isPrerendering || _currentUser != null) return false;
            try
            {
                if (string.IsNullOrWhiteSpace(_loginGuid)) return false;
                string? json = await _jsRuntime.InvokeAsync<string>("localStorage.getItem", CachedSessionKey);
                if (string.IsNullOrWhiteSpace(json)) return false;

                CachedSession? session = JsonSerializer.Deserialize<CachedSession>(json);
                if (session?.User == null || string.IsNullOrWhiteSpace(session.Token)) return false;
                if (!string.Equals(session.Token, _loginGuid, StringComparison.OrdinalIgnoreCase)) return false;

                _photosBaseUrl = session.PhotosBaseUrl ?? _photosBaseUrl;
                _badgeIconsBaseUrl = session.BadgeIconsBaseUrl ?? _badgeIconsBaseUrl;
                Util.InitializePhotoBaseUrl(_photosBaseUrl);
                Util.InitializeBadgeIconBaseUrl(_badgeIconsBaseUrl);
                _currentUser = session.User;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Clears the cached session and all per-tab cached data (shared device / logout).</summary>
        private async Task ClearLocalCachesAsync()
        {
            if (_isPrerendering) return;
            try { await _jsRuntime.InvokeVoidAsync("localStorage.removeItem", CachedSessionKey); }
            catch { /* best-effort */ }
            try { await _jsRuntime.InvokeVoidAsync("cnTabCache.clear"); }
            catch { /* best-effort */ }
        }

        private string GetHubUrl()
        {
            var configuredUrl = _configuration["SignalR:HubUrl"];
            if (string.IsNullOrWhiteSpace(configuredUrl)) configuredUrl = "";
            string absoluteUri = _navigationManager.ToAbsoluteUri(configuredUrl).ToString();
            return absoluteUri;
        }


        public CompanioNationSignalRClient(IJSRuntime i_JS, NavigationManager navigationManager, IConfiguration configuration)
        {
            _jsRuntime = i_JS;
            _navigationManager = navigationManager;
            _configuration = configuration;
            _hubConnection = null;

            // During SSR prerendering, IJSRuntime is a stub that throws. Detect this so
            // we can skip all browser-only operations (hub connection, localStorage, etc.).
            // Check the runtime type name since UnsupportedJavaScriptRuntime isn't public API.
            _isPrerendering = _jsRuntime.GetType().Name == "UnsupportedJavaScriptRuntime";
        }

        public async Task<string> GetPWAVersion()
        {
            return Util.GetCurrentVersion();
        }
        public async Task<string> GetCurrentVersion()
        {
            return _currentVersion;
        }

        // The purpose of this method is to initialize the Hub Connection so that it is
        //  in a Connected state and able to call methods
        // Virtual so tests can substitute a no-op connect (the real path builds a live
        // HubConnection and negotiates over the network, which tests must not do).
        public virtual async Task Initialize()
        {
            // During SSR prerendering, skip all hub/browser setup silently.
            if (_isPrerendering) return;

            // Fast path — no need to take the lock when we're already connected.
            // Still wait for an in-flight handshake so callers see a resolved CurrentUser.
            if (_hubConnection is { State: HubConnectionState.Connected })
            {
                await WaitForHandshakeAsync();
                return;
            }

            bool started = false;
            await _semaphore.WaitAsync();
            try
            {
                if (_hubConnection is { State: HubConnectionState.Connected })
                {
                    // Connected while we were waiting for the lock — still wait for any
                    // in-flight handshake so CurrentUser is resolved on return.
                    await WaitForHandshakeAsync();
                    return;
                }

                // The built-in automatic reconnect may already be re-establishing the
                // connection. Give it a chance to finish before we intervene.
                if (_hubConnection is { State: HubConnectionState.Connecting or HubConnectionState.Reconnecting })
                {
                    await WaitForConnectedAsync(TimeSpan.FromSeconds(10));
                    if (_hubConnection.State == HubConnectionState.Connected)
                    {
                        // The reconnected handler drives the handshake; wait for it so the
                        // caller still observes a resolved CurrentUser.
                        await WaitForHandshakeAsync();
                        return;
                    }

                    // The built-in reconnect hasn't completed in time. Stop it so
                    // the StartAsync loop below gets a fresh Disconnected connection
                    // instead of throwing on a Reconnecting one.
                    try { await _hubConnection.StopAsync(); }
                    catch (Exception ex) { await LogInfo($"StopAsync during reconnect cleanup: {ex.Message}"); }
                }

                // Build the connection once and reuse it; automatic reconnect keeps it
                // alive across transient network drops.
                if (_hubConnection == null)
                {
                    BuildHubConnection();
                }

                // Populate the persisted login token BEFORE releasing the lock. A concurrent
                // caller can observe the connection as Connected (and therefore fast-path past
                // this lock) the instant StartAsync completes, so this read must happen here to
                // guarantee the token is never observed as null in that window. Connect() re-reads
                // it too, which is cheap and keeps the reconnect path self-contained.
                try
                {
                    _loginGuid = await _jsRuntime.InvokeAsync<string>("localStorage.getItem", "loginGuid");
                }
                catch (Exception ex)
                {
                    await LogInfo($"Could not read persisted login token: {ex.Message}");
                }

                // Guarded: a throwing subscriber must not abandon the connect attempt (the
                // semaphore is released in finally, but StartAsync and the Connect() handshake
                // would be skipped if this exception escaped).
                try
                {
                    OnHubConnecting?.Invoke();
                }
                catch (Exception handlerEx)
                {
                    await LogInfo($"OnHubConnecting handler threw: {handlerEx.Message}");
                }

                // (Re)start with bounded, backing-off retries. We deliberately cap the
                // total time so a temporarily unreachable server can never leave this
                // lock — and therefore every hub call — blocked indefinitely.
                //
                // Offline fast path: when the browser reports no network, or a connect attempt
                // fails while a cached session can be restored, skip the retry window so the
                // cached session and cached tab data render immediately. The next hub call
                // re-attempts the connection (the built-in automatic reconnect still handles
                // any connection that was started and then dropped). Online behavior is
                // unchanged — a reachable server still connects on the first attempt.
                DateTime deadline = DateTime.UtcNow.AddSeconds(30);
                int attempt = 0;
                bool offline = await IsOfflineAsync();
                while (!offline)
                {
                    attempt++;
                    try
                    {
                        await _hubConnection.StartAsync();
                        Console.WriteLine("CONNECTED to the SignalR Hub!");
                        started = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (await RestoreCachedSessionAsync())
                        {
                            await LogInfo($"SignalR connect failed ({ex.Message}); using cached session.");
                            OnHubDisconnected?.Invoke();
                            break;
                        }

                        if (DateTime.UtcNow >= deadline || await IsOfflineAsync())
                        {
                            await LogInfo($"SignalR initial connect gave up after {attempt} attempt(s): {ex.Message}");
                            OnHubDisconnected?.Invoke();
                            break; // Release the lock; the next call (or reconnect) retries.
                        }

                        int delay = GetRetryDelay(attempt);
                        Console.WriteLine($"Connection attempt {attempt} failed. Retrying in {delay}ms.");
                        await Task.Delay(delay);
                    }
                }
            }
            finally
            {
                _semaphore.Release();
            }

            if (!started)
            {
                // Offline / server unreachable: fall back to the cached session so the app
                // renders (with cached tab data) instead of blocking. Reconnection happens on
                // the next hub call (any user action), which re-runs this same path. Notify
                // the layout whenever a user is resolvable (restored now or already cached) so
                // a caller that never reads CurrentUser still converges on the logged-in state.
                if (await RestoreCachedSessionAsync() || _currentUser != null)
                {
                    OnStateHasChanged?.Invoke();
                }
                return;
            }

            // The post-connect handshake (version check, session validation, local-log dump,
            // push re-validation) runs OUTSIDE the semaphore. It performs hub invocations that
            // begin with Initialize(); re-entering the semaphore while it was still held would
            // deadlock. Now that StartAsync has completed and the lock is free, the nested
            // Initialize() takes the fast path (already Connected).
            if (started)
            {
                await Connect();
            }
        }

        // Builds a fresh hub connection with mobile-friendly resilience settings and
        // wires up the reconnect lifecycle handlers. Called once; the instance is reused.
        private void BuildHubConnection()
        {
            string url = GetHubUrl();
            Console.WriteLine($"***Building New Hub Connection*** on {url}");

            _hubConnection = new HubConnectionBuilder()
                .WithUrl(url)
                .WithAutomaticReconnect(new InfiniteRetryPolicy())
                .Build();

            // Tuned for flaky mobile networks: give the server longer to respond before
            // assuming the connection is dead, and send keep-alive pings more often so a
            // genuinely dropped connection is detected (and reconnected) quickly.
            _hubConnection.ServerTimeout = TimeSpan.FromSeconds(60);
            _hubConnection.KeepAliveInterval = TimeSpan.FromSeconds(15);
            _hubConnection.HandshakeTimeout = TimeSpan.FromSeconds(30);

            // Server→client cutover signal. The server broadcasts only "back up"
            // (active=false) when the promotion gate clears, so a client that is already
            // showing the overlay dismisses it immediately. Activation is deliberately
            // NOT broadcast — it must remain driven by the client's own hub traffic, so
            // an idle client is never surprised by the overlay springing to life.
            _hubConnection.On<bool, string>("CutoverChanged", (active, message) =>
            {
                if (!active)
                    RaiseCutoverChanged(false, message ?? string.Empty);
            });

            _hubConnection.Reconnecting += (error) =>
            {
                Console.WriteLine("Reconnecting to the SignalR Hub...");
                OnHubConnecting?.Invoke();
                return Task.CompletedTask;
            };

            _hubConnection.Reconnected += async (connectionId) =>
            {
                Console.WriteLine("RECONNECTED to the SignalR Hub.");
                await Connect(); // Revalidate version and session; fires OnHubConnected on success
            };

            _hubConnection.Closed += (error) =>
            {
                Console.WriteLine("SignalR connection closed." + (error != null ? $" Error: {error.Message}" : ""));
                OnHubDisconnected?.Invoke();

                // Automatic reconnect has been exhausted (or the connection was closed
                // while offline). Re-establish in the background without blocking callers.
                _ = SafeReinitializeAsync();
                return Task.CompletedTask;
            };
        }

        // Waits (polling) until the connection reports Connected or the timeout elapses.
        private async Task WaitForConnectedAsync(TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (_hubConnection != null
                   && _hubConnection.State != HubConnectionState.Connected
                   && DateTime.UtcNow < deadline)
            {
                await Task.Delay(200);
            }
        }

        // How long a single hub call pauses waiting for the connection to become active
        // before it gives up. Kept modest because the caller is often a user-initiated
        // action; the invocation loops retry a bounded number of times on top of this.
        private static readonly TimeSpan ConnectionRecoveryWait = TimeSpan.FromSeconds(15);

        /// <summary>
        /// Pauses a hub call while the connection is not active and the built-in automatic
        /// reconnect is still working, then reports whether the connection is now usable so
        /// the caller can retry. This is the shared "wait until connected, then proceed"
        /// behavior for every invocation path: a transient Disconnected/Connecting/Reconnecting
        /// state (a backgrounded mobile app, a flaky slow link, a mid-deploy blip) is a normal
        /// condition, NOT an application error, so it must never be logged or emailed.
        /// </summary>
        private async Task<bool> WaitForConnectionRecoveryAsync(string methodName)
        {
            // Connecting/Reconnecting: the automatic reconnect owns re-establishment, so
            // simply pause until it finishes (bounded) rather than fighting it.
            if (_hubConnection is { State: HubConnectionState.Connecting or HubConnectionState.Reconnecting })
            {
                Console.WriteLine($"Connection not active in {methodName}; waiting for automatic reconnect to finish.");
                await WaitForConnectedAsync(ConnectionRecoveryWait);
                return _hubConnection.State == HubConnectionState.Connected;
            }

            // Disconnected (or not built yet). Drive a fresh connect. The semaphore is no
            // longer held during the Connect() handshake, so re-entering Initialize() here is
            // safe. The CurrentCount check is defense-in-depth: if a connect is somehow still
            // in progress (StartAsync loop holding the lock), just wait for it to finish.
            if (_semaphore.CurrentCount > 0)
            {
                await Initialize();
            }
            else
            {
                Console.WriteLine($"Connection not active in {methodName}; a connect is already in progress, waiting.");
                await WaitForConnectedAsync(ConnectionRecoveryWait);
            }

            return _hubConnection?.State == HubConnectionState.Connected;
        }

        // Background reconnect used by the Closed handler. Debounced and fully guarded so
        // a reconnect failure can never surface as an unobserved task exception.
        private async Task SafeReinitializeAsync()
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3));
                await Initialize();
            }
            catch (Exception ex)
            {
                await LogInfo($"Background reconnect failed: {ex.Message}");
            }
        }

        // Retry policy for the built-in automatic reconnect: keep trying forever with a
        // capped backoff so the app self-heals whenever the network returns.
        private sealed class InfiniteRetryPolicy : IRetryPolicy
        {
            public TimeSpan? NextRetryDelay(RetryContext retryContext) =>
                retryContext.PreviousRetryCount switch
                {
                    < 5 => TimeSpan.FromSeconds(1),
                    < 10 => TimeSpan.FromSeconds(3),
                    < 15 => TimeSpan.FromSeconds(5),
                    < 20 => TimeSpan.FromSeconds(10),
                    _ => TimeSpan.FromSeconds(30),
                };
        }


        private int GetRetryDelay(int attempt)
        {
            if (attempt <= 5) return 1000; // 1 second for attempts 1-5
            if (attempt <= 10) return 3000; // 3 seconds for attempts 6-10
            if (attempt <= 15) return 5000; // 5 seconds for attempts 11-15
            if (attempt <= 20) return 10000; // 10 seconds for attempts 16-20
            return 30000; // 30 seconds for attempts beyond 20
        }

        // Optimized Connect which does only one SignalR call for fast loading
        //
        // Connect to the SignalR Server
        // 1. Check Version
        // Store current version in localStorage
        // OnConnect or OnReconnect - get current version and compare with stored version
        // If different, then update
        // 2. Validate the LoginToken, if there is one saved
        // 3. Dump the local log asynchronously if there is one
        private Task<bool> Connect()
        {
            // Single-flight: concurrent callers await the SAME in-flight handshake rather
            // than returning true immediately (which left CurrentUser unresolved for
            // everyone who arrived while the handshake was still running).
            if (_handshakeTask is { } inFlight)
                return inFlight;

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _handshakeTask = tcs.Task;
            _ = RunHandshakeAsync(tcs);
            return tcs.Task;
        }

        private async Task RunHandshakeAsync(TaskCompletionSource<bool> tcs)
        {
            bool previous = _insideHandshake.Value;
            _insideHandshake.Value = true;
            bool ok;
            try
            {
                // ConnectCoreAsync catches its own exceptions and returns false; this
                // try/catch is a last-resort guard so a waiter can never deadlock on an
                // uncompleted handshake task.
                ok = await ConnectCoreAsync();
            }
            catch (Exception ex)
            {
                await LogError(ex, "Handshake failed unexpectedly.");
                ok = false;
            }
            finally
            {
                _insideHandshake.Value = previous;
            }

            tcs.TrySetResult(ok);
            _handshakeTask = null;
        }

        // Waits for an in-flight handshake (if any) so a caller can rely on CurrentUser
        // being resolved. Never waits when called from INSIDE the handshake itself (the
        // nested Initialize() on the same async flow sees the AsyncLocal flag and skips it).
        private async Task WaitForHandshakeAsync()
        {
            if (_insideHandshake.Value) return;
            if (_handshakeTask is { } inFlight)
                await inFlight;
        }

        private async Task<bool> ConnectCoreAsync()
        {
            try
            {

                // Read the locally persisted login Token
                // load the login GUID if there is one in local storage
                _loginGuid = await _jsRuntime.InvokeAsync<string>("localStorage.getItem", "loginGuid");

                // CONNECT TO THE SIGNALR HUB
                //  *** CALL THIS EVEN IF _loginGuid is null, so we can get the Version Number, and Photos Base URL!
                string serverVersion = string.Empty;
                try
                {
                    ResponseWrapper<ConnectResult> result = await InvokeHubAsync<ConnectResult>("Connect", new ConnectRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
                    serverVersion = result.Version ?? string.Empty;

                    if (result.IsSuccess)
                    {
                        Util.InitializePhotoBaseUrl(result.Data.PhotosBaseUrl);
                        Util.InitializeBadgeIconBaseUrl(result.Data.BadgeIconsBaseUrl);
                        _photosBaseUrl = result.Data.PhotosBaseUrl;
                        _badgeIconsBaseUrl = result.Data.BadgeIconsBaseUrl;
                        Console.WriteLine("Photos Base Url: " + result.Data.PhotosBaseUrl);
                        if (result.Data.CurrentUser != null )
                        {
                            _currentUser = result.Data.CurrentUser.Data;
                            if (result.Data.CurrentUser.ErrorCode == ErrorCodes.InvalidCredentials)
                            {
                                // Invalid login token — RequestLogin() clears the in-memory token,
                                // the cached profile, and localStorage, then shows the login prompt.
                                await RequestLogin();
                            }
                            else if (_currentUser != null)
                            {
                                // Mirror the validated profile so the app can boot offline from it.
                                await PersistSessionAsync();

                                // Guarantee the UI converges on the resolved session even if a
                                // concurrent caller (e.g. MainLayout.ResolveAuth) read CurrentUser
                                // as null a moment before the handshake finished. Without this the
                                // layout could stay stuck on the entry page despite a valid session.
                                OnStateHasChanged?.Invoke();
                            }
                        }
                    }

                    // Breadcrumb (Info, never emailed): the server already proved the token is
                    // valid; this records what the CLIENT did with it, so a "server says logged in,
                    // UI says logged out" mismatch can be pinned to the exact decision point.
                    try
                    {
                        await LogInfo(
                            $"Client Connect handshake done: " +
                            $"currentUser={(CurrentUser is null ? "null" : $"set(userId={CurrentUser.UserId})")}, " +
                            $"loginGuid={(string.IsNullOrWhiteSpace(_loginGuid) ? "null" : "set")}, " +
                            $"hubState={_hubConnection?.State}");
                    }
                    catch { /* breadcrumb must never affect the handshake */ }
                }
                catch (Exception connectEx)
                {
                    // Connect can throw during client/server version skew (its payload
                    // shape may differ). We still want to detect that skew so downstream
                    // hub errors are suppressed as "refresh available" instead of being
                    // logged as real errors. GetCurrentVersion has the smallest possible
                    // surface for skew, so use it as a fallback.
                    await LogInfo($"Connect failed (will still check version): {connectEx.Message}");
                    try { serverVersion = await InvokeHubRawAsync<string>("GetCurrentVersion", new GetCurrentVersionRequest { ClientVersion = Util.GetCurrentVersion() }); }
                    catch (Exception versionEx) { await LogInfo($"GetCurrentVersion fallback failed: {versionEx.Message}"); }
                }


                _currentVersion = string.IsNullOrEmpty(serverVersion) ? null : serverVersion;

                // Detect client/server version skew. Both sides load their own copy
                // of CompanioNation.Shared, so a mismatch means THIS running bundle is
                // stale — the only case a refresh can fix. Never compare against the
                // version stored by the previous visit: after a deploy the first load has
                // already downloaded and booted the new build, so that stored value is
                // merely older. Doing so raised a pointless "refresh for the new version"
                // toast right after that slow first load — and again after a refresh that
                // was prompted by a skew result which never ran this handshake.
                _versionMismatch = IsClientStaleForServerVersion(_currentVersion, Util.GetCurrentVersion());
                if (_versionMismatch)
                {
                    OnUpdateAvailable?.Invoke();
                }

                // Asynchronously flush the local log if there is one
                _ = FlushLocalLogAsync();

                // Validate push subscription on every connect/reconnect for logged-in users.
                // This catches expired or browser-cleared subscriptions and re-registers them.
                // Skipped while logging out: the handshake can repopulate _currentUser/_loginGuid
                // from a still-valid persisted token, and re-registering here would fight the
                // clear Logout is performing.
                if (!_loggingOut && _currentUser != null && !string.IsNullOrWhiteSpace(_loginGuid))
                {
                    _ = ValidateAndRefreshPushSubscriptionAsync();
                }

                // Signal "connected" only AFTER the handshake completed successfully, so
                // subscribers never observe a half-initialized session. Both the initial
                // connect path and the Reconnected handler land here, which keeps the event
                // ordering consistent (it used to fire before Connect() on reconnect but
                // after it on the initial path). Guarded so a subscriber exception can't
                // fail the handshake or be mistaken for a connection failure.
                try
                {
                    OnHubConnected?.Invoke();
                }
                catch (Exception handlerEx)
                {
                    await LogInfo($"OnHubConnected handler threw: {handlerEx.Message}");
                }

                return true;

            }
            catch (Exception ex)
            {
                Console.WriteLine($"REALLY UNEXPECTED Connecting Exception: {ex.Message} {ex.StackTrace}");
                // Log this passively to the local log since we may not be able to connect to the server at this point
                await LogErrorPassive(await BuildErrorDetails("REALLY UNEXPECTED Connecting Exception:", ex, null));

                return false;
            }
        }

        // ──── Resilient hub invocation ────
        //
        // Every ResponseWrapper-returning hub call should go through InvokeHubAsync so
        // that connection setup, transient-drop retries, credential handling and error
        // logging are handled in exactly one place (see the class summary for the rules).

        /// <summary>
        /// Central, resilient wrapper around a hub invocation that returns a
        /// <see cref="ResponseWrapper{T}"/>. It ensures the connection is established,
        /// transparently retries once if the connection went inactive between
        /// <see cref="Initialize"/> and the invoke, treats server timeouts as transient
        /// (logged to the console only, never re-thrown), triggers the login prompt on
        /// an <c>InvalidCredentials</c> result, and logs any unexpected exception to the
        /// server. Callers always receive a non-null wrapper and can rely on
        /// <c>IsSuccess</c>/<c>Data</c>; a failure yields a <see cref="ResponseWrapper{T}.Fail"/>
        /// wrapper whose <c>Data</c> is <c>default</c>.
        /// </summary>
        /// <typeparam name="T">The payload type carried by the response wrapper.</typeparam>
        /// <param name="methodName">The hub method name to invoke.</param>
        /// <param name="args">Arguments to forward to the hub method.</param>
        /// <summary>
        /// Per-call behavior flags for the hub-invocation helpers. Callers OPT IN or OUT of
        /// a behavior explicitly instead of the helper branching on a method-name string.
        /// </summary>
        [Flags]
        private enum HubInvokeOptions
        {
            None = 0,

            /// <summary>Prompt the user to log in when the server returns <see cref="ErrorCodes.InvalidCredentials"/>.</summary>
            RequestLoginOnInvalidCredentials = 1 << 0,

            /// <summary>Fire the "update available" prompt when the server returns <see cref="ErrorCodes.ClientUpgradeRequired"/>.</summary>
            PromptUpdateOnUpgradeRequired = 1 << 1,

            /// <summary>Report unexpected failures (HubException/generic) to the server error log.</summary>
            LogFailures = 1 << 2,

            /// <summary>Surface the "verify your email" gate when the server returns <see cref="ErrorCodes.EmailNotVerified"/>.</summary>
            PromptVerifyOnEmailNotVerified = 1 << 3,

            Default = RequestLoginOnInvalidCredentials | PromptUpdateOnUpgradeRequired | PromptVerifyOnEmailNotVerified | LogFailures,
        }

        /// <summary>
        /// True when an exception is a connection-STATE artifact rather than an application
        /// failure — i.e. the invoke could not run, or was torn down, because the connection was
        /// not active at that instant:
        /// <list type="bullet">
        ///   <item><see cref="InvalidOperationException"/> — "InvokeCoreAsync cannot be called if
        ///   the connection is not active".</item>
        ///   <item><see cref="TaskCanceledException"/> — the invoke was aborted while the
        ///   connection was reconnecting/tearing down (the client-side counterpart of the
        ///   transport giving up).</item>
        /// </list>
        /// These are transient: the automatic reconnect resolves them. Every invocation path
        /// therefore pauses-and-retries them and NEVER reports them through the error/email
        /// pipeline. Note the invoke paths always pass <see cref="CancellationToken.None"/>, so no
        /// legitimate caller cancellation exists to mask here.
        /// </summary>
        private static bool IsConnectionStateFailure(Exception ex)
            => ex is InvalidOperationException or TaskCanceledException;

        /// <summary>
        /// Sets the cached <see cref="CurrentUser"/> unverified flag so the layout's
        /// verification gate reflects the server's authoritative state, then notifies
        /// listeners. A soft auth outcome — never logged, buffered, or emailed.
        /// </summary>
        private void MarkCurrentUserUnverified()
        {
            var user = _currentUser;
            if (user is not null && user.Verified)
            {
                user.Verified = false;
                OnStateHasChanged?.Invoke();
            }
        }

        /// <summary>
        /// THE single hub-invocation path for every method that returns a
        /// <see cref="ResponseWrapper{T}"/>. It owns connection setup, transient retry,
        /// and the first-class soft results configured by <paramref name="options"/>:
        /// <see cref="ErrorCodes.InvalidCredentials"/> (login prompt) and
        /// <see cref="ErrorCodes.ClientUpgradeRequired"/> (update prompt).
        /// <see cref="ErrorCodes.ServiceUnavailable"/> (cutover overlay) and
        /// <see cref="ErrorCodes.DatabaseUpdateInProgress"/> (schema-publish notice) are
        /// always handled here, unconditionally.
        /// Call sites must NOT re-check any of these codes — they are handled here.
        /// </summary>
        private async Task<ResponseWrapper<T>> InvokeHubAsync<T>(string methodName, object? request, HubInvokeOptions options = HubInvokeOptions.Default)
        {
            if (_isPrerendering)
                return ResponseWrapper<T>.Fail(ErrorCodes.UnknownError, "Hub unavailable during SSR prerendering.");

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    await Initialize();
                    ResponseWrapper<T> result = await _hubConnection.InvokeCoreAsync<ResponseWrapper<T>>(methodName, new object?[] { request }, CancellationToken.None);

                    if (!result.IsSuccess && result.ErrorCode == ErrorCodes.ServiceUnavailable)
                    {
                        // The hub cutover gate is active — the server is frozen for a
                        // staging→production promotion. Show the branded maintenance
                        // overlay immediately; do NOT log (it is an expected transient
                        // state, and the response is a deliberate refusal, not breakage).
                        RaiseCutoverChanged(true, result.Message);
                        return result;
                    }

                    // A completed call is NOT proof the gate is open: one that started just
                    // before the freeze finishes normally while the server is already
                    // refusing everything else, and dismissing on it made the overlay flash
                    // for about a second. Only the server's CutoverChanged(false) broadcast
                    // and a status poll that returns 200 dismiss it (see MainLayout).

                    if (!result.IsSuccess && result.ErrorCode == ErrorCodes.DatabaseUpdateInProgress)
                    {
                        // The running build needs a schema version the deployed database does
                        // not have yet — a DACPAC publish is still in flight. This is a
                        // deliberate, short-lived refusal (minutes), NOT breakage: tell the
                        // user the feature is coming shortly and never log or buffer it.
                        RaiseDatabaseUpdate(result.Message);
                        return result;
                    }

                    if (!result.IsSuccess && result.ErrorCode == ErrorCodes.InvalidCredentials)
                    {
                        // Session expired/invalid. The fail wrapper is still returned so the
                        // caller can fall back to its default value; whether to prompt login
                        // is caller-configurable (e.g. the Login method itself opts out).
                        if ((options & HubInvokeOptions.RequestLoginOnInvalidCredentials) != 0)
                        {
                            await RequestLogin();
                        }
                        return result;
                    }

                    if (!result.IsSuccess && result.ErrorCode == ErrorCodes.ClientUpgradeRequired)
                    {
                        // A soft contract result, NOT an error. Never log or buffer it.
                        if ((options & HubInvokeOptions.PromptUpdateOnUpgradeRequired) != 0)
                        {
                            OnUpdateAvailable?.Invoke();
                        }
                        return ResponseWrapper<T>.Fail(
                            ErrorCodes.ClientUpgradeRequired,
                            "A new version of CompanioNation is available. Please refresh to continue.");
                    }

                    if (!result.IsSuccess && result.ErrorCode == ErrorCodes.EmailNotVerified)
                    {
                        // Unverified email is a soft auth outcome, never an error. Mark the
                        // cached user unverified so the layout's verification gate reflects the
                        // server's authoritative state, and (when the caller opts in) raise the
                        // event that surfaces the "Check your email" gate. Call sites must NOT
                        // re-check this code — it is handled here.
                        MarkCurrentUserUnverified();
                        if ((options & HubInvokeOptions.PromptVerifyOnEmailNotVerified) != 0)
                        {
                            OnEmailVerificationRequired?.Invoke();
                        }
                        return result;
                    }

                    return result;
                }
                catch (Exception ex) when (IsConnectionStateFailure(ex))
                {
                    // The connection was not active (InvalidOperationException) or the invoke was
                    // torn down while reconnecting (TaskCanceledException). This is a transient
                    // state (a backgrounded mobile app, a flaky slow link, a mid-deploy blip) —
                    // NOT an application error. Pause until the connection becomes active again,
                    // then retry; if it never recovers within the attempts, soft-fail WITHOUT
                    // logging so a transient state can't reach the error/email pipeline.
                    Console.WriteLine($"Connection not active in {methodName}; pausing until connected, then retrying: {ex.Message}");
                    if (attempt >= 3 || !await WaitForConnectionRecoveryAsync(methodName))
                    {
                        return ResponseWrapper<T>.Fail(ErrorCodes.UnknownError, "The connection is not available right now. Please try again.");
                    }
                }
                catch (HttpRequestException ex) when (attempt <= 2)
                {
                    // Browser-level network failure (e.g., "TypeError: Failed to fetch").
                    // Transient — delay and retry a couple of times before soft-failing.
                    Console.WriteLine($"Transient network error in {methodName} (attempt {attempt}): {ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(3));
                }
                catch (WebSocketException ex) when (attempt <= 2)
                {
                    // WebSocket transport broken (e.g. connection dropped mid-message).
                    // Transient — delay and retry a couple of times before soft-failing.
                    Console.WriteLine($"Transient WebSocket error in {methodName} (attempt {attempt}): {ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(3));
                }
                catch (TimeoutException ex)
                {
                    // Server did not respond in time — almost always a transient network
                    // drop. Don't spam the server error log; surface a soft failure.
                    Console.WriteLine($"Transient timeout in {methodName}: {ex.Message}");
                    return ResponseWrapper<T>.Fail(ErrorCodes.UnknownError, "The server did not respond. Please try again.");
                }
                catch (HubException ex)
                {
                    // Our hub methods return ResponseWrapper and never throw, so a
                    // HubException here is almost always client/server version skew
                    // (a parameter signature mismatch after a partial deploy). When we
                    // already detected the skew, surface the update prompt and skip the
                    // error report rather than spamming it for a known transient state.
                    if (_versionMismatch)
                    {
                        Console.WriteLine($"Version-skew hub error in {methodName}: {ex.Message}");
                        OnUpdateAvailable?.Invoke();
                        return ResponseWrapper<T>.Fail(ErrorCodes.UnknownError, "A new version is available. Please refresh to continue.");
                    }

                    // A HubException means the SERVER method threw. The server's
                    // ErrorLoggingHubFilter has already logged it in full (stack trace plus
                    // request context) and paged the developer, so reporting it again from the
                    // client would double the error-email budget for a single failure. Record a
                    // client-side breadcrumb instead (information level, never emails).
                    if ((options & HubInvokeOptions.LogFailures) != 0)
                    {
                        await LogInfo($"Hub method {methodName}() threw on the server: {ex.Message} (already logged server-side).");
                    }
                    return ResponseWrapper<T>.Fail(ErrorCodes.UnknownError, ex.Message);
                }
                catch (Exception ex)
                {
                    if ((options & HubInvokeOptions.LogFailures) != 0)
                    {
                        await LogError(ex, $"{methodName}()");
                    }
                    return ResponseWrapper<T>.Fail(ErrorCodes.UnknownError, ex.Message);
                }
            }

            // Exhausted transient retries without a definitive server answer.
            return ResponseWrapper<T>.Fail(ErrorCodes.UnknownError, "Unable to reach the server.");
        }

        /// <summary>
        /// The single hub-invocation path for methods that return NO payload (currently
        /// <c>RequestPasswordReset</c> and <c>ReceiveFeedback</c>, plus the local-log flush).
        /// Shares the same connect/retry/transient handling as <see cref="InvokeHubAsync{T}"/>,
        /// but has no ResponseWrapper to inspect. Returns <c>true</c> only when the invoke
        /// completed, so callers (e.g. the log flush) can clear state on confirmed delivery.
        /// </summary>
        private async Task<bool> InvokeHubVoidAsync(string methodName, object? request, HubInvokeOptions options = HubInvokeOptions.Default)
        {
            if (_isPrerendering) return false;

            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    await Initialize();
                    await _hubConnection.InvokeCoreAsync(methodName, typeof(object), new object?[] { request }, CancellationToken.None);
                    return true;
                }
                catch (Exception ex) when (IsConnectionStateFailure(ex))
                {
                    // Connection not active, or the invoke was torn down mid-reconnect — a
                    // transient state, not an error. Pause until it recovers and retry; give up
                    // silently once the attempts are exhausted (no logging, so this can never
                    // reach the error/email pipeline).
                    Console.WriteLine($"Connection not active in {methodName}; pausing until connected, then retrying: {ex.Message}");
                    if (attempt >= 3 || !await WaitForConnectionRecoveryAsync(methodName))
                    {
                        return false;
                    }
                }
                catch (HttpRequestException ex) when (attempt <= 2)
                {
                    Console.WriteLine($"Transient network error in {methodName} (attempt {attempt}): {ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(3));
                }
                catch (WebSocketException ex) when (attempt <= 2)
                {
                    Console.WriteLine($"Transient WebSocket error in {methodName} (attempt {attempt}): {ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(3));
                }
                catch (TimeoutException ex)
                {
                    Console.WriteLine($"Transient timeout in {methodName}: {ex.Message}");
                    return false;
                }
                catch (HubException ex)
                {
                    if (_versionMismatch)
                    {
                        Console.WriteLine($"Version-skew hub error in {methodName}: {ex.Message}");
                        OnUpdateAvailable?.Invoke();
                        return false;
                    }

                    // See InvokeHubAsync: the server already logged this exception through
                    // ErrorLoggingHubFilter, so only record a non-paging breadcrumb here.
                    if ((options & HubInvokeOptions.LogFailures) != 0)
                    {
                        await LogInfo($"Hub method {methodName}() threw on the server: {ex.Message} (already logged server-side).");
                    }
                    return false;
                }
                catch (Exception ex)
                {
                    if ((options & HubInvokeOptions.LogFailures) != 0)
                    {
                        await LogError(ex, $"{methodName}()");
                    }
                    return false;
                }
            }

            // Exhausted transient retries without a definitive answer.
            return false;
        }

        /// <summary>
        /// Scalar-only hub invocation for the rare methods that do NOT return a
        /// <see cref="ResponseWrapper{T}"/> (e.g. <c>GetCurrentVersion</c>). Everything
        /// ResponseWrapper-based MUST use <see cref="InvokeHubAsync{T}"/> so login/upgrade
        /// handling stays centralized. Transient exceptions are retried; anything else
        /// propagates to the caller.
        /// </summary>
        private async Task<T> InvokeHubRawAsync<T>(string methodName, object? request)
        {
            if (_isPrerendering)
                throw new InvalidOperationException("Cannot invoke hub methods during SSR prerendering.");

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await Initialize();
                    return await _hubConnection.InvokeCoreAsync<T>(methodName, new object?[] { request }, CancellationToken.None);
                }
                catch (Exception ex) when (IsConnectionStateFailure(ex))
                {
                    // Connection not active, or the invoke was torn down mid-reconnect, during a
                    // long-running operation (e.g. JS interop for photo processing). Transient —
                    // pause until the automatic reconnect completes, then retry; otherwise let the
                    // exception reach the caller.
                    Console.WriteLine($"Connection not active in {methodName}; pausing until connected, then retrying: {ex.Message}");
                    if (attempt >= 3 || !await WaitForConnectionRecoveryAsync(methodName))
                    {
                        throw;
                    }
                }
                catch (HttpRequestException ex) when (attempt <= 2)
                {
                    // Browser-level network failure (e.g., "TypeError: Failed to fetch").
                    // Transient — delay and retry a couple of times, then let the caller
                    // handle it with its custom error logic.
                    Console.WriteLine($"Transient network error in {methodName} (attempt {attempt}): {ex.Message}");
                    await Task.Delay(3000);
                }
                catch (WebSocketException ex) when (attempt <= 2)
                {
                    // WebSocket transport broken (e.g. connection dropped mid-message).
                    // Transient — delay and retry, then let the caller handle it.
                    Console.WriteLine($"Transient WebSocket error in {methodName} (attempt {attempt}): {ex.Message}");
                    await Task.Delay(3000);
                }
            }
        }

        /// <summary>Sends the current push-notification token to the server for this login.</summary>
        public async Task UpdatePushToken(string pushToken)
        {
            // Respect an explicit opt-out even for asynchronously delivered tokens (e.g. a
            // native iOS FCM refresh arriving after the user turned push off): a token must
            // never silently re-enable delivery the user deliberately stopped.
            if (await IsPushOptedOutAsync())
            {
                Console.WriteLine("[Push] UpdatePushToken: user opted out — ignoring token.");
                return;
            }
            await SendPushTokenAsync(pushToken, _loginGuid);
        }

        /// <summary>
        /// Turns push notifications OFF for this device: clears the server-side push token, records
        /// the client-side opt-out, and unsubscribes the browser-side Web Push subscription (which
        /// is what makes an off→on toggle a genuine reset). Returns true only when the server token
        /// was actually cleared; on failure nothing is torn down and the caller can surface an error.
        /// </summary>
        public async Task<bool> DisablePushNotificationsAsync()
        {
            // Suppress the connect-time push re-validation for the duration of the disable, exactly
            // like Logout does. If SendPushTokenAsync has to reconnect the hub, the handshake's
            // ValidateAndRefreshPushSubscriptionAsync would otherwise race the clear (which still
            // sees the opt-out flag as false because we clear-first) and re-upload the token.
            _loggingOut = true;
            try
            {
                string? loginToken = _loginGuid;
                if (string.IsNullOrWhiteSpace(loginToken) && !_isPrerendering)
                {
                    try { loginToken = await _jsRuntime.InvokeAsync<string>("localStorage.getItem", "loginGuid"); }
                    catch { /* best-effort — localStorage may not be available */ }
                }

                // Clear the server token FIRST. If it fails (offline, server rejection, etc.) we
                // must NOT record the opt-out or tear anything down — otherwise the UI would claim
                // push is off while the server keeps sending.
                if (!await SendPushTokenAsync("", loginToken))
                {
                    return false;
                }

                // Record the opt-out BEFORE unsubscribing so a concurrent connect-time validation
                // (which reads the same flag) cannot re-register the device in the gap.
                await _jsRuntime.InvokeVoidAsync("window.setPushOptOut", true);

                // Unsubscribe the Web Push subscription. No-op on native iOS (no service worker),
                // where the reset is achieved by clearing the server-side FCM token above and the
                // on-path re-requesting it.
                await _jsRuntime.InvokeVoidAsync("window.unregisterPush");

                return true;
            }
            catch (Exception ex)
            {
                await LogError(ex);
                return false;
            }
            finally
            {
                _loggingOut = false;
            }
        }

        /// <summary>
        /// Sends a push token for an EXPLICIT login token. Extracted so <see cref="Logout"/> can
        /// clear the token using the login token captured BEFORE it nulls the in-memory field —
        /// otherwise the clear request arrives with a null token and the server cannot identify
        /// which user's push token to remove. Returns true when the server accepted the update.
        /// </summary>
        private async Task<bool> SendPushTokenAsync(string pushToken, string? loginToken)
        {
            try
            {
                Console.WriteLine($"[Push] UpdatePushToken: sending token to server ({pushToken?.Length ?? 0} chars).");
                ResponseWrapper<bool> result = await UpdatePushTokenOnServerAsync(loginToken, pushToken);
                Console.WriteLine($"[Push] UpdatePushToken result: success={result?.IsSuccess}, message={result?.Message}");
                if (result?.IsSuccess == true)
                {
                    // A token the server actually stored ends the rejection streak.
                    Interlocked.Exchange(ref _pushTokenRejectedAlerted, 0);
                    return true;
                }

                // A rejected CLEAR stays silent: Logout and DisablePushNotificationsAsync deliberately
                // send an empty token with a login token that may already be stale, and a soft auth
                // outcome (expired session, throttling, ...) is routine state, not breakage.
                // A rejected REAL token is different — the device registered successfully, so the user
                // will silently receive nothing. That is a genuine failure and must be reported.
                // InvokeHubAsync only logs THROWN exceptions, never a returned failure result, so this
                // is the only place the rejection can be surfaced. A null result means the transport
                // already gave up (and was already reported there) — don't double-report it.
                if (!string.IsNullOrWhiteSpace(pushToken)
                    && result is { IsSuccess: false }
                    && !ErrorCodes.IsSoftAuthOutcome(result.ErrorCode))
                {
                    if (Interlocked.Exchange(ref _pushTokenRejectedAlerted, 1) == 0)
                    {
                        await LogError(
                            "[Push] The server REJECTED this device's push token — the user will not receive push notifications even though their device registered successfully. Investigate immediately.",
                            null,
                            $"errorCode={result.ErrorCode}; message={result.Message}");
                    }
                    else
                    {
                        Console.WriteLine("[Push] Push token is still being rejected by the server; alert already sent for this failure streak.");
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Push] UpdatePushToken failed: {ex.Message}");
                await LogError(ex);
                return false;
            }
        }

        /// <summary>
        /// Performs the hub round-trip for a push-token update. Extracted as a virtual seam so
        /// tests can assert the EXACT login token carried — <see cref="Logout"/> must clear the
        /// server-side token using the pre-logout token, and a regression here is otherwise
        /// invisible until users keep getting notifications after logging out.
        /// </summary>
        protected virtual async Task<ResponseWrapper<bool>> UpdatePushTokenOnServerAsync(string? loginToken, string pushToken)
        {
            // LogFailures only — deliberately NO RequestLoginOnInvalidCredentials: this is
            // background plumbing that also runs DURING Logout (with a deliberately stale
            // token) and after a successful login. Letting a routine InvalidCredentials here
            // raise the login prompt would wipe a JUST-established session (e.g. right after
            // Sign in with Apple) and eject the user to the entry page with no error —
            // the push-token clear failing is never a reason to touch the session.
            return await InvokeHubAsync<bool>("UpdatePushToken", new UpdatePushTokenRequest { LoginToken = loginToken, PushToken = pushToken, ClientVersion = Util.GetCurrentVersion() }, HubInvokeOptions.LogFailures);
        }

        /// <summary>
        /// Validates that the push subscription is still active and re-registers if needed.
        /// For native iOS apps, reads the FCM token. For web, validates the VAPID subscription.
        /// Safe to call on every connect/reconnect — it only re-subscribes when the subscription is missing.
        /// </summary>
        private async Task ValidateAndRefreshPushSubscriptionAsync()
        {
            try
            {
                // A user who turned push off in Settings must not be re-registered here. The JS
                // helper also refuses to (re)create a subscription while opted out, but gating
                // here avoids mis-reporting the resulting empty token as a "permission granted
                // yet registration failed" error.
                if (await IsPushOptedOutAsync())
                {
                    Console.WriteLine("[Push] ValidateAndRefreshPushSubscriptionAsync: user opted out — skipping push registration.");
                    return;
                }

                Console.WriteLine("[Push] ValidateAndRefreshPushSubscriptionAsync: validating push subscription...");
                string pushToken = await GetPushTokenAsync();
                // IMPORTANT: only send a genuinely non-empty token. On native iOS the FCM device
                // token arrives ASYNCHRONOUSLY (after APNs registration completes), so at connect
                // time GetPushTokenAsync often returns "" ("not ready yet"). Writing that empty
                // string would blank out the DB push token — the real token is delivered shortly
                // after via the OnFcmTokenChanged native callback, which forwards it to the server.
                if (!string.IsNullOrWhiteSpace(pushToken))
                {
                    // A working registration clears the alert latches so a LATER genuine regression
                    // in the same session is reported again.
                    Interlocked.Exchange(ref _webPushFailureAlerted, 0);
                    Interlocked.Exchange(ref _pushTokenInteropErrorAlerted, 0);
                    Console.WriteLine($"[Push] Push token obtained ({pushToken.Length} chars) — sending to server.");
                    await UpdatePushToken(pushToken);
                }
                else
                {
                    Console.WriteLine("[Push] GetPushTokenAsync returned null/empty — push registration skipped (token not ready yet).");
                    // Empty/null is normal in two cases: (a) the user hasn't granted permission yet,
                    // or (b) native iOS where the FCM token hasn't arrived yet (the async
                    // OnFcmTokenChanged callback will send the real token when it lands).
                    // Only alert when permission IS granted AND we are NOT on native iOS — that
                    // combination indicates a genuine web subscription/registration failure that
                    // needs immediate attention. On native iOS a not-ready token is expected, so we
                    // must not spam an alert while waiting for the async token.
                    bool isNativeIos = await IsNativeIosAppAsync();
                    bool permissionGranted = await IsPushPermissionGrantedAsync();

                    if (isNativeIos)
                    {
                        // Native iOS with granted permission but no token yet is normally just the
                        // async FCM token not having arrived. But if it NEVER arrives, that's a silent
                        // showstopper. Start a one-shot delayed watchdog that re-checks and only emails
                        // an alert if the token is STILL missing after a reasonable window.
                        if (permissionGranted)
                        {
                            StartNativeIosPushTokenWatchdog();
                        }
                        return;
                    }

                    if (!permissionGranted)
                    {
                        return;
                    }

                    // A context that physically cannot use Web Push (no PushManager, iOS Safari in a
                    // tab, a Brave-style policy blocker) is an environment, not a regression: record
                    // it as information instead of paging the developer, exactly as the explicit
                    // "Enable notifications" path classifies capability.
                    string capability = await GetPushCapabilityAsync();
                    if (capability is "unsupported" or "requires-install" or "brave")
                    {
                        await LogInfo($"[Push] Permission granted but this browser/context cannot use Web Push (capability={capability}) — non-actionable environment, not emailed.");
                        return;
                    }

                    // Web/Android with permission granted in a capable context: the service worker's
                    // activation can race the very first subscribe() on a fresh install, so retry
                    // briefly before declaring a failure. This method is fire-and-forget from the
                    // connect handshake, so the delays cost the user nothing.
                    string retryToken = pushToken;
                    for (int attempt = 1; attempt <= 2 && string.IsNullOrWhiteSpace(retryToken); attempt++)
                    {
                        Console.WriteLine($"[Push] Connect-time push validation: no token yet; retry {attempt}/2 after delay.");
                        await Task.Delay(TimeSpan.FromMilliseconds(750 * attempt));
                        retryToken = await GetPushTokenAsync();
                    }

                    if (!string.IsNullOrWhiteSpace(retryToken))
                    {
                        Interlocked.Exchange(ref _webPushFailureAlerted, 0);
                        Interlocked.Exchange(ref _pushTokenInteropErrorAlerted, 0);
                        Console.WriteLine($"[Push] Push token obtained on retry ({retryToken.Length} chars) — sending to server.");
                        await UpdatePushToken(retryToken);
                        return;
                    }

                    // This runs on every connect/reconnect, so an unfixable device state would
                    // otherwise burn the budgeted error-email quota (6 per 30 minutes) on every
                    // reload. Alert ONCE per failure streak, with the browser-reported reason
                    // attached so the single report is actually diagnosable.
                    if (Interlocked.Exchange(ref _webPushFailureAlerted, 1) == 0)
                    {
                        string? browserFailure = await GetPushSubscriptionFailureAsync();

                        // A browser push-service failure (FCM/GCM registration refused or
                        // unreachable) is a device/network condition — no Play Services, a blocked
                        // push service, broken push registration — that no app code can fix.
                        // Record a breadcrumb; emailing the developer about one device's push
                        // service cannot lead to a fix and only spends the error-email budget.
                        if (await GetPushSubscriptionFailureKindAsync() == "push-service-unavailable")
                        {
                            await LogInfo($"[Push] Push registration failed because the browser's push service is unavailable ({browserFailure ?? "no detail"}) — non-actionable device/network environment, not emailed.");
                        }
                        else
                        {
                            await LogError(
                                "[Push] Push registration FAILED despite notification permission being GRANTED — this user will not receive push notifications. Investigate immediately.",
                                null,
                                $"capability={capability}; browserFailure={browserFailure ?? "none recorded"}; interopError={_lastPushTokenError ?? "none"}");
                        }
                    }
                    else
                    {
                        Console.WriteLine("[Push] Push registration is still failing; alert already sent for this failure streak.");
                    }
                }
            }
            catch (Exception ex)
            {
                // Push validation is best-effort; don't block the connection flow
                Console.WriteLine($"[Push] Push subscription validation failed: {ex.Message}");
                await LogError("[Push] Push subscription validation threw an unexpected exception — user may not receive push notifications.", ex, null);
            }
        }

        // Latches the "permission granted but Web Push registration failed" alert so one broken
        // device cannot flood the budgeted error-email quota on every reconnect/reload.
        // Reset to 0 as soon as a token is successfully obtained.
        private int _webPushFailureAlerted;

        // Latches the separate "server rejected a valid push token" alert. Deliberately NOT the
        // same latch as _webPushFailureAlerted: the browser succeeding is exactly what resets that
        // one, and it is also the precondition for reaching the server, so a shared latch could
        // never suppress a repeated rejection.
        private int _pushTokenRejectedAlerted;

        // Guards against multiple overlapping iOS token watchdogs (e.g. from reconnect churn).
        private int _nativeIosPushWatchdogRunning;

        // Why the most recent GetPushTokenAsync call failed, e.g.
        // "window.getOrCreatePushSubscription threw JSException: ...". Carried into the
        // registration-failure alert so the cause is in the email itself. Without this the
        // alert only ever said "registration failed", and the exception detail was thrown
        // away, which made the October 2026 production reports undiagnosable.
        private string? _lastPushTokenError;

        // Latches the interop-failure email. GetPushTokenAsync is retried up to 3x per connect
        // and up to 4x per login, so an unfixed interop break would otherwise exhaust the
        // budgeted error-email quota (6 per 30 minutes) inside a single login.
        private int _pushTokenInteropErrorAlerted;

        /// <summary>
        /// Reads the browser-side classification of whether/how Web Push can work here
        /// ('available' | 'unsupported' | 'requires-install' | 'brave' | 'native-ios'), so an
        /// expected environment can be told apart from a genuine registration failure.
        /// Defaults to 'available' (i.e. "treat as a real failure") when the probe is unavailable.
        /// </summary>
        private async Task<string> GetPushCapabilityAsync()
        {
            try
            {
                return await _jsRuntime.InvokeAsync<string>("cnPushCapability") ?? "available";
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Push] Could not read push capability: {ex.Message}");
                return "available";
            }
        }

        /// <summary>
        /// Reads the browser-side reason recorded by the last failed subscription attempt
        /// (JS helper reason plus the browser error's name/message). Null when none was recorded.
        /// </summary>
        private async Task<string?> GetPushSubscriptionFailureAsync()
        {
            try
            {
                return await _jsRuntime.InvokeAsync<string?>("window.getPushSubscriptionFailure");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Push] Could not read push subscription failure reason: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Reads the browser-side classification of the last failed subscription attempt
        /// ('push-service-unavailable' | 'other'), or null when none was recorded.
        /// </summary>
        private async Task<string?> GetPushSubscriptionFailureKindAsync()
        {
            try
            {
                return await _jsRuntime.InvokeAsync<string?>("window.getPushSubscriptionFailureKind");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Push] Could not read push subscription failure kind: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// One-shot delayed watchdog for the native iOS "FCM token never arrives" showstopper.
        /// On native iOS the FCM token arrives asynchronously after a granted permission (via the
        /// OnFcmTokenChanged callback). If it never arrives, the user silently gets no push
        /// notifications. This waits ~45s and, if the token is STILL empty while permission remains
        /// granted, emails an alert. Fire-and-forget; guarded so only one runs at a time.
        /// </summary>
        private void StartNativeIosPushTokenWatchdog()
        {
            // Ensure only a single watchdog is in flight at any time.
            if (Interlocked.CompareExchange(ref _nativeIosPushWatchdogRunning, 1, 0) != 0)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(45));

                    // Re-check current state: the async OnFcmTokenChanged callback may have
                    // delivered the real token in the meantime, in which case there's nothing wrong.
                    if (!await IsNativeIosAppAsync() || !await IsPushPermissionGrantedAsync())
                    {
                        return;
                    }

                    string token = await GetPushTokenAsync();
                    if (string.IsNullOrWhiteSpace(token))
                    {
                        await LogError("[Push] SHOWSTOPPER: native iOS notification permission is GRANTED but no FCM push token arrived after 45s — this user will receive NO push notifications. Likely an APNs/FCM registration failure in the native wrapper. Investigate immediately.");
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Push] iOS token watchdog error: {ex.Message}");
                }
                finally
                {
                    Interlocked.Exchange(ref _nativeIosPushWatchdogRunning, 0);
                }
            });
        }

        /// <summary>
        /// Returns true when the user has actually granted push-notification permission
        /// (web: Notification.permission === 'granted'; native iOS: authorized/ephemeral/provisional).
        /// Used to distinguish a genuine registration failure from the normal "not opted in yet" state.
        /// </summary>
        private async Task<bool> IsPushPermissionGrantedAsync()
        {
            try
            {
                return await _jsRuntime.InvokeAsync<bool>("window.isPushPermissionGranted");
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Returns true when the user has explicitly turned push notifications off in Settings.
        /// Persisted client-side (localStorage) so the choice survives reloads and the
        /// connect-time validation does not silently re-register the device.
        /// </summary>
        private async Task<bool> IsPushOptedOutAsync()
        {
            try
            {
                return await _jsRuntime.InvokeAsync<bool>("window.isPushOptedOut");
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Returns true when running inside the native iOS app wrapper (WKWebView), where the
        /// FCM push token arrives asynchronously and an empty token at connect time is expected.
        /// </summary>
        private async Task<bool> IsNativeIosAppAsync()
        {
            try
            {
                return await _jsRuntime.InvokeAsync<bool>("window.isNativeIosApp");
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Returns the push token for the current device.
        /// For native iOS apps (WKWebView wrapper), returns the FCM device token.
        /// For web browsers, validates/creates a VAPID Web Push subscription and returns it as JSON.
        /// Returns empty string when native iOS is detected but the FCM token isn't ready yet.
        /// That empty string is NOT a request to clear the stored token: callers deliberately
        /// skip writing blank tokens (see ValidateAndRefreshPushSubscriptionAsync), because the
        /// real token arrives asynchronously via the FCM callback (OnFcmTokenChanged).
        /// </summary>
        private async Task<string> GetPushTokenAsync()
        {
            // Names the interop boundary currently in flight so a failure says WHICH call broke.
            // 'window.isNativeIosApp' failing means pwa-install.js did not load at all;
            // 'window.getOrCreatePushSubscription' failing means it loaded but the call threw.
            // That distinction is the whole difference between a deploy-skew artifact and a real bug.
            string stage = "window.isNativeIosApp";
            _lastPushTokenError = null;
            try
            {
                bool isNative = await _jsRuntime.InvokeAsync<bool>("window.isNativeIosApp");
                if (isNative)
                {
                    Console.WriteLine("[Push] GetPushTokenAsync: native iOS detected, reading FCM token.");
                    stage = "window.getFcmToken";
                    string fcmToken = await _jsRuntime.InvokeAsync<string>("window.getFcmToken");
                    Console.WriteLine($"[Push] FCM token: {(fcmToken is not null ? $"{fcmToken.Length} chars" : "not ready (null) — returning empty")}");
                    // Return "" (not null) when the FCM token isn't ready yet; callers treat
                    // empty as "not ready" and do not overwrite the stored token with it.
                    return fcmToken ?? "";
                }

                Console.WriteLine("[Push] GetPushTokenAsync: web browser detected, getting or creating VAPID subscription.");
                stage = "window.getOrCreatePushSubscription";
                string token = await _jsRuntime.InvokeAsync<string>("window.getOrCreatePushSubscription", Util.VapidPublicKey);
                Console.WriteLine($"[Push] VAPID subscription result: {(token is not null ? $"{token.Length} chars" : "null")}");
                return token;
            }
            catch (Exception ex)
            {
                _lastPushTokenError = $"{stage} threw {ex.GetType().Name}: {ex.Message}";
                Console.WriteLine($"[Push] GetPushTokenAsync failed: {_lastPushTokenError}");
                // One email per failure streak, not one per retry attempt.
                if (Interlocked.Exchange(ref _pushTokenInteropErrorAlerted, 1) == 0)
                {
                    await LogError($"[Push] GetPushTokenAsync threw while obtaining the push token — user will not receive push notifications. [{_lastPushTokenError}]", ex, null);
                }
                else
                {
                    Console.WriteLine("[Push] Interop failure already reported for this streak; not emailed again.");
                }
                return null;
            }
        }

        private async Task AppendToLocalLog(DateTime i_timestamp, string i_message, string i_version)
        {
            // During SSR prerendering, _jsRuntime is unavailable. Skip silently.
            if (_isPrerendering) return;

            try
            {
                // Retrieve the log entries from localStorage
                string logEntriesJson = await _jsRuntime.InvokeAsync<string>("localStorage.getItem", "errorLog");
                List<LogEntry> logEntries = string.IsNullOrWhiteSpace(logEntriesJson)
                    ? new List<LogEntry>()
                    : JsonSerializer.Deserialize<List<LogEntry>>(logEntriesJson);

                // Create a new log entry
                LogEntry newLog = new LogEntry
                {
                    timestamp = i_timestamp,
                    message = i_message,
                    version = i_version
                };

                // Append the new log entry to the list
                logEntries.Add(newLog);

                // Bound the backlog so a long offline stretch can't grow localStorage
                // without limit (and later produce an oversized single dump email).
                // Drop the oldest entries once the cap is reached.
                const int MaxLocalLogEntries = 25;
                if (logEntries.Count > MaxLocalLogEntries)
                {
                    logEntries.RemoveRange(0, logEntries.Count - MaxLocalLogEntries);
                }

                // Serialize the updated list back to JSON
                string updatedLogEntriesJson = JsonSerializer.Serialize(logEntries);

                // Store the updated log entries in localStorage
                await _jsRuntime.InvokeVoidAsync("localStorage.setItem", "errorLog", updatedLogEntriesJson);
            }
            catch (Exception ex)
            {
                // There's not much we can do if we get an error here, so just log it to the console
                Console.Error.WriteLine(ex.Message + ex.StackTrace);
            }
        }

        private async Task FlushLocalLogAsync()
        {
            // Only flush when the connection is actually up. If it isn't, do nothing: the
            // entries remain buffered and go out on the next successful connect — this is what
            // removes the old "Failed to send log to server" noise (we no longer fire a request
            // that can only fail and then report the failure).
            if (_isPrerendering || _flushingLocalLog) return;
            if (_hubConnection?.State != HubConnectionState.Connected) return;

            _flushingLocalLog = true;
            try
            {
                string logEntriesJson = await _jsRuntime.InvokeAsync<string>("localStorage.getItem", "errorLog");
                if (string.IsNullOrWhiteSpace(logEntriesJson)) return;

                List<LogEntry>? logEntries = JsonSerializer.Deserialize<List<LogEntry>>(logEntriesJson);
                if (logEntries == null || logEntries.Count == 0) return;

                // Drop entries recorded by an OLDER client build. After a PWA update the
                // backlog almost always contains version-skew artifacts (the cached old
                // bundle failed hub calls whose signatures changed mid-deploy, then queued
                // the failures locally because its own LogError arity was rejected). Those
                // are NOT real errors, but every updating client would otherwise dump them
                // straight into the error email pipeline — a flood that scales with the
                // number of clients. Entries recorded by the CURRENT build (e.g. genuine
                // offline failures) are kept and flushed in a single call below.
                string currentVersion = Util.GetCurrentVersion();
                List<LogEntry> actionable = logEntries
                    .Where(entry => !string.IsNullOrWhiteSpace(entry.version) &&
                                    string.Equals(entry.version, currentVersion, StringComparison.Ordinal))
                    .ToList();

                int staleSkipped = logEntries.Count - actionable.Count;
                if (staleSkipped > 0)
                {
                    Console.WriteLine($"Local log flush: discarding {staleSkipped} stale entr{(staleSkipped == 1 ? "y" : "ies")} recorded by an older client version (version-skew artifacts, not actionable).");
                }

                if (actionable.Count == 0)
                {
                    // Nothing worth reporting — clear the stale backlog silently.
                    await _jsRuntime.InvokeVoidAsync("localStorage.removeItem", "errorLog");
                    return;
                }

                // One batched message for the whole backlog. A single live entry goes out bare
                // (exactly like the old immediate LogError, no banner); multiple entries are
                // separated by a per-entry capture timestamp/version header so the one email
                // still shows when and on what build each failure happened.
                var sb = new StringBuilder();
                if (actionable.Count == 1)
                {
                    sb.Append(actionable[0].message ?? string.Empty);
                }
                else
                {
                    for (int i = 0; i < actionable.Count; i++)
                    {
                        if (i > 0) sb.Append("\n\n");
                        sb.Append("----- ");
                        sb.Append(actionable[i].timestamp.ToString("u"));
                        if (!string.IsNullOrWhiteSpace(actionable[i].version))
                        {
                            sb.Append("  v").Append(actionable[i].version);
                        }
                        sb.Append(" -----\n");
                        sb.Append(actionable[i].message ?? string.Empty);
                    }
                }

                // Send through the SAME connection-aware invocation path every hub call uses.
                // LogFailures is off so a failed send can never recurse back into LogError.
                bool sent = await InvokeHubVoidAsync("LogError", new LogErrorRequest
                {
                    ClientVersion = currentVersion,
                    Timestamp = DateTime.UtcNow,
                    Message = sb.ToString(),
                    Version = currentVersion
                }, HubInvokeOptions.None);

                // Ack only after the send succeeded, and only the entries we actually sent.
                // Removing the whole key would race with an entry appended while this send
                // was in flight (a second LogError is guarded from flushing, so its entry
                // would sit in the buffer and then be wiped unsent) — losing that log.
                if (sent)
                {
                    await AckFlushedEntriesAsync(actionable);
                }
            }
            catch (Exception ex)
            {
                // Keep the backlog for the next reconnect. Console-only: appending here would
                // grow the very buffer we are trying to keep bounded.
                Console.Error.WriteLine($"Local log flush failed (will retry on reconnect): {ex.Message} {ex.StackTrace}");
            }
            finally
            {
                _flushingLocalLog = false;
            }
        }

        /// <summary>
        /// Removes exactly the entries that were confirmed sent, preserving anything appended
        /// to the buffer while the send was in flight. Removes the whole key only when nothing
        /// remains. Matching is by recorded timestamp + message (sub-tick timestamps make this
        /// identity-unique within a session).
        /// </summary>
        private async Task AckFlushedEntriesAsync(List<LogEntry> sentEntries)
        {
            try
            {
                if (sentEntries.Count == 0) return;

                string logEntriesJson = await _jsRuntime.InvokeAsync<string>("localStorage.getItem", "errorLog");
                if (string.IsNullOrWhiteSpace(logEntriesJson)) return;

                List<LogEntry>? remaining = JsonSerializer.Deserialize<List<LogEntry>>(logEntriesJson);
                if (remaining == null || remaining.Count == 0) return;

                var sentKeys = new HashSet<string>(sentEntries.Select(EntryKey), StringComparer.Ordinal);
                remaining.RemoveAll(entry => sentKeys.Contains(EntryKey(entry)));

                if (remaining.Count == 0)
                {
                    await _jsRuntime.InvokeVoidAsync("localStorage.removeItem", "errorLog");
                }
                else
                {
                    await _jsRuntime.InvokeVoidAsync("localStorage.setItem", "errorLog", JsonSerializer.Serialize(remaining));
                }
            }
            catch (Exception ex)
            {
                // Worst case the flushed entries are re-sent on the next connect (at-least-once);
                // better than risking loss.
                Console.Error.WriteLine($"Local log ack failed: {ex.Message}");
            }
        }

        private static string EntryKey(LogEntry entry) => $"{entry.timestamp:O}\n{entry.message}";

        private string? _clientInfo;
        private bool _clientInfoLoaded;

        private async Task EnsureClientInfoAsync()
        {
            if (_clientInfoLoaded) return;

            var parts = new List<string>();
            try
            {
                // Each property is captured independently so a single unsupported API
                // (e.g. userAgentData in older Safari) can never wipe out the rest.
                async Task<string> CaptureAsync(string label, string expression)
                {
                    try
                    {
                        var value = await _jsRuntime.InvokeAsync<string>("eval", expression);
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            return $"{label}: {value}";
                        }
                    }
                    catch
                    {
                        // Best-effort: skip this property if the browser rejects it.
                    }
                    return string.Empty;
                }

                var userAgent = await CaptureAsync("UA", "navigator.userAgent ?? ''");
                var platform = await CaptureAsync("Platform", "navigator.userAgentData?.platform ?? navigator.platform ?? ''");
                var vendor = await CaptureAsync("Vendor", "navigator.vendor ?? ''");
                var languages = await CaptureAsync("Languages", "navigator.languages ? navigator.languages.join(',') : (navigator.language ?? '')");
                var userAgentData = await CaptureAsync("UAData", "navigator.userAgentData ? JSON.stringify(navigator.userAgentData) : ''");
                var screen = await CaptureAsync("Screen", "window.screen ? `${screen.width}x${screen.height} @${window.devicePixelRatio || 1}x dpr` : ''");
                var viewport = await CaptureAsync("Viewport", "`${window.innerWidth}x${window.innerHeight}`");
                var orientation = await CaptureAsync("Orientation", "screen.orientation?.type ?? ''");
                var timeZone = await CaptureAsync("TimeZone", "Intl.DateTimeFormat().resolvedOptions().timeZone ?? ''");
                var online = await CaptureAsync("Network", "navigator.onLine ? 'online' : 'offline'");
                var connection = await CaptureAsync("Connection", "navigator.connection ? `${navigator.connection.effectiveType || 'n/a'} (${navigator.connection.downlink || '?'} Mbps, rtt ${navigator.connection.rtt || '?'} ms)` : ''");
                var displayMode = await CaptureAsync("DisplayMode", "(window.matchMedia('(display-mode: standalone)').matches || window.matchMedia('(display-mode: fullscreen)').matches || window.matchMedia('(display-mode: minimal-ui)').matches || window.navigator.standalone === true) ? 'standalone/pwa' : 'browser-tab'");
                var nativeIos = await CaptureAsync("NativeShell", "typeof window.isNativeIosApp === 'function' && window.isNativeIosApp() ? 'apple' : ''");
                var nativeVersion = await CaptureAsync("NativeAppVersion", "typeof window.nativeAppVersion === 'string' && window.nativeAppVersion.length > 0 ? window.nativeAppVersion : ''");
                var memory = await CaptureAsync("DeviceMemory", "navigator.deviceMemory ? `${navigator.deviceMemory} GB` : ''");
                var cores = await CaptureAsync("HardwareConcurrency", "navigator.hardwareConcurrency ? `${navigator.hardwareConcurrency} cores` : ''");

                parts.AddRange(new[] { userAgent, platform, vendor, languages, userAgentData, screen, viewport, orientation, timeZone, online, connection, displayMode, nativeIos, nativeVersion, memory, cores }.Where(p => !string.IsNullOrWhiteSpace(p)));
                _clientInfo = string.Join("; ", parts);
            }
            catch (Exception ex)
            {
                _clientInfo = $"UA capture failed: {ex.Message}";
            }
            finally
            {
                _clientInfoLoaded = true;
            }
        }

        private static string SafeNavigationUri(string value) =>
            Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                ? uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped)
                : "unknown";

        private async Task<string> BuildErrorDetails(string message, Exception? exception, string? additionalInfo)
        {
            await EnsureClientInfoAsync();

            var sb = new StringBuilder();
            var baseMessage = string.IsNullOrWhiteSpace(message) ? "Unexpected client error" : message;
            sb.AppendLine(baseMessage);

            if (!string.IsNullOrWhiteSpace(additionalInfo))
            {
                sb.AppendLine($"AdditionalInfo: {additionalInfo}");
            }

            if (!string.IsNullOrWhiteSpace(_clientInfo))
            {
                sb.AppendLine($"Client: {_clientInfo}");
            }

            sb.AppendLine($"ClientVersion: {Util.GetCurrentVersion()}");
            sb.AppendLine($"ServerVersion: {_currentVersion ?? "unknown"}");
            sb.AppendLine($"HubState: {_hubConnection?.State}");
            sb.AppendLine($"HubConnectionId: {_hubConnection?.ConnectionId ?? "null"}");
            sb.AppendLine($"NavigationUri: {SafeNavigationUri(_navigationManager.Uri)}");
            sb.AppendLine($"LoginGuidPresent: {!string.IsNullOrWhiteSpace(_loginGuid)}");
            sb.AppendLine($"HasUser: {_currentUser != null}");
            sb.AppendLine($"UserId: {_currentUser?.UserId.ToString() ?? "not-logged-in"}");
            sb.AppendLine($"Email: {(string.IsNullOrWhiteSpace(_currentUser?.Email) ? "not-logged-in" : _currentUser.Email)}");
            sb.AppendLine($"TimestampLocal: {DateTime.Now:O}");
            sb.AppendLine($"TimestampUtc: {DateTime.UtcNow:O} (Vancouver: {Util.FormatVancouverTime(DateTime.UtcNow)})");

            if (exception != null)
            {
                // Chain rendering lives in exactly one place (CompanioNation.Shared) so the
                // browser client and the server error pipeline can never drift on format.
                ExceptionFormatter.AppendChain(sb, exception);
            }

            return sb.ToString();
        }

        public async Task LogError<T>(ResponseWrapper<T> error)
        {
            await LogError($"({error.ErrorCode} 0x{error.ErrorCode:X8}) {error.Message}");
        }
        public async Task LogError(Exception i_ex)
        {
            await LogError(i_ex, null);
        }

        public async Task LogError(Exception i_ex, string? i_additionalInfo)
        {
            await LogError("Client exception", i_ex, i_additionalInfo);
        }
        public async Task LogError(string i_message)
        {
            await LogError(i_message, null, null);
        }
        public async Task LogError(string i_message, Exception? i_ex, string? i_additionalInfo)
        {
            // VERSION-SKEW INVARIANT (never violate): an error produced BY an upgrade is never
            // actionable — it describes code that is no longer deployed — so it must never be
            // emailed. Every skew report ends the same way: raise the "new version available"
            // toast (a refresh is the only real remedy) and write ONE information-level
            // breadcrumb so the report stays diagnosable in the logs. Never buffer it either,
            // because the buffer is flushed into the same budgeted error-email quota.
            //
            // Two independent signals are recognised (see IsVersionSkewReport):
            //  (a) a stale stable-filename script (e.g. pwa-install.js) served from cache after
            //      a deploy, whose missing members break the CURRENT .NET's JS interop. The
            //      version compare cannot see this because the .NET bundle itself is current.
            //  (b) whole-bundle skew, where the client version does not match the server's.
            if (IsVersionSkewReport(i_message, i_ex, i_additionalInfo, _versionMismatch))
            {
                string cause = DescribeErrorCause(i_ex, i_additionalInfo);
                Console.WriteLine($"[VersionSkew] Not emailed (upgrade prompt raised): {i_message} [{cause}]");
                OnUpdateAvailable?.Invoke();
                await LogInfo($"Version skew — not emailed, upgrade prompt shown: {i_message} [{cause}]");
                return;
            }

            // Write-ahead: buffer FIRST so the entry is durable even if delivery can't happen
            // right now, then flush through the same connection-aware path every hub call uses.
            var formatted = await BuildErrorDetails(i_message, i_ex, i_additionalInfo);
            await LogErrorPassive(formatted);
            await FlushLocalLogAsync();
        }

        /// <summary>
        /// True when the server's build version differs from the version compiled into THIS
        /// running client bundle — the only condition a refresh can remedy. A server version
        /// that merely changed since the previous visit is NOT skew: the browser has already
        /// downloaded the new build (fingerprinted framework assets, boot files), so prompting
        /// a refresh there just made the user reload the version they were already running.
        /// Pure (no instance state) so it can be unit tested without a live JS runtime.
        /// </summary>
        /// <param name="serverVersion">Version reported by the server, or null/empty when unknown.</param>
        /// <param name="clientVersion">Version of the bundle actually executing in the browser.</param>
        protected static bool IsClientStaleForServerVersion(string? serverVersion, string? clientVersion) =>
            !string.IsNullOrEmpty(serverVersion) &&
            !string.Equals(clientVersion, serverVersion, StringComparison.Ordinal);

        /// <summary>
        /// True when a report is an artifact of a version upgrade rather than a product bug.
        /// Pure (no instance state) so it can be unit tested without a live JS runtime; the
        /// caller supplies the client/server mismatch flag it computed during the handshake.
        /// </summary>
        /// <param name="message">The report's headline message.</param>
        /// <param name="ex">The exception, when one was thrown.</param>
        /// <param name="additionalInfo">Caller context. Scanned because call sites often QUOTE
        /// the underlying interop failure here (e.g. the push alert's "interopError=..." field)
        /// instead of passing the exception object.</param>
        /// <param name="versionMismatch">True when the connect handshake proved the running
        /// bundle is stale relative to the server.</param>
        protected static bool IsVersionSkewReport(string? message, Exception? ex, string? additionalInfo, bool versionMismatch)
        {
            // (a) Stale stable-filename JS asset — detected from the failure text alone, so it
            // works even when the .NET bundle (and therefore the version compare) is current.
            if (IsStaleAssetJsException(message, ex) || IsStaleAssetJsMessage(additionalInfo))
            {
                return true;
            }

            // (b) Whole-bundle skew. Only exception kinds that a contract/shape change can
            // actually cause are treated as skew: a hub/serialization failure from a payload
            // the stale client misreads. Anything else is still reported, because a genuine
            // product bug that happens during a deploy window is still actionable.
            if (!versionMismatch || ex is null)
            {
                return false;
            }

            for (var e = ex; e is not null; e = e.InnerException)
            {
                if (e is HubException or JsonException or JSException)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Renders the most specific cause available for a report: the exception chain when
        /// there is one, else the caller's additional info. Collapsed to a single line so it
        /// stays greppable in the blob/App Insights logs.
        /// </summary>
        private static string DescribeErrorCause(Exception? ex, string? additionalInfo)
        {
            if (ex is not null)
            {
                // Chain rendering lives in exactly one place (CompanioNation.Shared) so the
                // client and the server error pipeline can never drift on format.
                var chain = new StringBuilder();
                ExceptionFormatter.AppendChain(chain, ex);
                return string.Join(" | ", chain.ToString()
                    .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(l => l.Trim()));
            }

            return string.IsNullOrWhiteSpace(additionalInfo) ? "no exception object" : additionalInfo.Trim();
        }

        /// <summary>
        /// True when the exception (or its inner chain) is a JS interop "missing member"
        /// failure ("The value 'window.X' is not a function", "Could not find 'X'") or a
        /// failed dynamic module fetch. Each engine words a failed module fetch differently —
        /// Chromium "Failed to fetch dynamically imported module", Firefox "error loading
        /// dynamically imported module", WebKit (every iOS browser) "Importing a module script
        /// failed" — the same three strings the shell's stale-boot guard uses in
        /// wwwroot/index.html. These are stale-asset (deploy-skew) or transient-fetch
        /// artifacts, not real errors.
        /// </summary>
        private static bool IsStaleAssetJsException(string? message, Exception? ex)
        {
            for (var e = ex; e is not null; e = e.InnerException)
            {
                if (IsStaleAssetJsMessage(e.Message)) return true;
            }
            return IsStaleAssetJsMessage(message);
        }

        private static bool IsStaleAssetJsMessage(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            return text.Contains("is not a function", StringComparison.Ordinal)
                || text.Contains("Could not find '", StringComparison.Ordinal)
                || text.Contains("Failed to fetch dynamically imported module", StringComparison.Ordinal)
                || text.Contains("error loading dynamically imported module", StringComparison.Ordinal)
                || text.Contains("Importing a module script failed", StringComparison.Ordinal);
        }

        public async Task LogClientError(ClientErrorReport errorReport)
        {
            if (errorReport == null)
            {
                return;
            }

            errorReport.UserId ??= _currentUser?.UserId;
            errorReport.Route ??= _navigationManager.Uri;
            errorReport.AppVersion ??= Util.GetCurrentVersion();

            // Route through the shared connection-aware path instead of hand-rolling
            // Initialize() + InvokeAsync. On failure the report is buffered so nothing is
            // lost; it flushes on the next successful connect.
            bool sent = await InvokeHubVoidAsync("LogClientError", new LogClientErrorRequest { ClientVersion = Util.GetCurrentVersion(), Report = errorReport }, HubInvokeOptions.None);
            if (!sent)
            {
                await LogErrorPassive(await BuildErrorDetails("Client JS error report (unsent)", null, JsonSerializer.Serialize(errorReport)));
            }
        }

        public async Task LogErrorPassive(string i_message)
        {
            await AppendToLocalLog(DateTime.UtcNow, i_message, Util.GetCurrentVersion());
        }

        /// <summary>
        /// Sends an informational message to the server's log pipeline (via the hub's
        /// LogInfo method, which writes at Information level and never emails).
        /// Best-effort: any failure is swallowed so a benign event can never escalate
        /// into an error or page the developer.
        /// </summary>
        public async Task LogInfo(string i_message)
        {
            // Deliberately silent: this channel is for non-actionable events and must never
            // page the developer. Routed through the shared connection-aware path (LogFailures
            // off, so a failure can never escalate into an error or an email).
            await InvokeHubVoidAsync("LogInfo", new LogInfoRequest { ClientVersion = Util.GetCurrentVersion(), Message = i_message }, HubInvokeOptions.None);
        }


        public async Task SetMessageCount(int messageCount)
        {
            if (_currentUser != null)
            {
                _currentUser.UnreadMessagesCount = messageCount;
                OnStateHasChanged?.Invoke();  // Make sure the UI is updated with the new unread message count
            }
        }

        /// <summary>Returns the current contest leaderboard, or null if the call fails.</summary>
        public async Task<List<Companion>> GetContestLeaderBoard()
        {
            ResponseWrapper<List<Companion>> result = await InvokeHubAsync<List<Companion>>("GetContestLeaderBoard", new GetContestLeaderBoardRequest { ClientVersion = Util.GetCurrentVersion() });
            return result.IsSuccess ? result.Data : null;
        }

        /// <summary>Returns a single CompanioNita advice entry by id, or null if the call fails.</summary>
        public async Task<CompanioNitaAdvice?> GetCompanionitaAdviceById(int adviceId)
        {
            ResponseWrapper<CompanioNitaAdvice> result = await InvokeHubAsync<CompanioNitaAdvice>("GetCompanioNitaAdviceById", new GetCompanioNitaAdviceByIdRequest { AdviceId = adviceId, LanguageCode = CultureService.GetCurrentCulture(), ClientVersion = Util.GetCurrentVersion() });
            return result.IsSuccess ? result.Data : null;
        }

        /// <summary>Returns a page of CompanioNita advice entries, or null if the call fails.</summary>
        public async Task<List<CompanioNitaAdvice>?> GetCompanionitaAdvice(int start, int count)
        {
            ResponseWrapper<List<CompanioNitaAdvice>> result = await InvokeHubAsync<List<CompanioNitaAdvice>>("GetCompanioNitaAdvice", new GetCompanioNitaAdviceRequest { Start = start, Count = count, LanguageCode = CultureService.GetCurrentCulture(), ClientVersion = Util.GetCurrentVersion() });
            return result.IsSuccess ? result.Data : null;
        }

        /// <summary>
        /// True when <paramref name="exception"/> is a transport-level connection drop —
        /// the PWA was backgrounded, the mobile network blipped, or the server recycled.
        /// These are EXPECTED on a mobile-first SignalR app, not bugs: automatic reconnect
        /// restores the connection, but a hub call or stream that was mid-flight cannot
        /// resume across the drop. The non-streaming invoke wrappers already treat these
        /// types as transient noise (console only, never emailed); streaming methods have
        /// no retry, so they must classify the drop the same way instead of routing it
        /// into the server error pipeline (local log + email on next reconnect).
        /// </summary>
        private bool IsExpectedConnectionDrop(Exception exception)
        {
            // Transport-level failures always mean the connection went away.
            if (exception is WebSocketException or HttpRequestException or TimeoutException)
            {
                return true;
            }

            // A call or stream surfaced an "inactive connection" InvalidOperationException
            // when the transport dropped before reconnect finished. Only trust that while
            // the connection is genuinely not Connected, so a real code bug that throws
            // InvalidOperationException while online is never masked.
            return exception is InvalidOperationException
                   && _hubConnection is { State: not HubConnectionState.Connected };
        }

        /// <summary>
        /// Streams CompanioNita's insight into a conversation, invoking the callback with
        /// the accumulated text after each chunk. Returns the full response when the
        /// stream completes; an ⚠️-prefixed message on subscription limits, or a friendly
        /// error string on failure. Unlike the non-streaming variant, the UI stays fully
        /// responsive while the server generates.
        /// </summary>
        public async Task<string> StreamAskCompanioNitaAboutConversationAsync(int userId, Action<string> onChunkReceived, Action<string>? onReasoningReceived = null)
        {
            try
            {
                await Initialize();
                var fullResponse = new StringBuilder();
                var reasoning = new StringBuilder();

                await foreach (string chunk in _hubConnection.StreamAsync<string>("StreamAskCompanioNitaAboutConversation", new StreamAskCompanioNitaAboutConversationRequest { LoginToken = _loginGuid, UserId = userId, ClientVersion = Util.GetCurrentVersion() }))
                {
                    // Check for error marker (subscription/validation errors from server)
                    (bool isError, string errorMessage) = await InterpretStreamErrorMarkerAsync(chunk);
                    if (isError)
                        return errorMessage;

                    // Reasoning chunk (display-only): accumulate it into a line-aligned
                    // tail so the "thinking" text reads like flowing prose with each
                    // completed line staying in place. It never enters the visible response.
                    if (chunk.Length > 0 && chunk[0] == '\u0002')
                    {
                        reasoning.Append(chunk[1..]);
                        SafeInvoke(onReasoningReceived, FormatReasoningForDisplay(reasoning));
                        continue;
                    }

                    fullResponse.Append(chunk);
                    SafeInvoke(onChunkReceived, fullResponse.ToString());
                }

                return fullResponse.ToString();
            }
            catch (Exception ex)
            {
                // Backgrounding the PWA (or a network blip) mid-generation drops the
                // transport; the stream cannot resume and automatic reconnect handles
                // the connection itself. That is expected user behavior, not an error —
                // surface the friendly failure but don't report it to the server.
                if (!IsExpectedConnectionDrop(ex))
                {
                    await LogError(ex);
                }
                return "⚠️ CompanioNita is having trouble right now. Please try again in a moment.";
            }
        }
        /// <summary>Sends a message to CompanioNita and returns its reply; an ⚠️-prefixed message on subscription limits, or an ERROR string on failure.</summary>
        public async Task<string> AskCompanioNita(int threadId, string i_message)
        {
            try
            {
                await Initialize();
                ResponseWrapper<string> result = await InvokeHubAsync<string>("AskCompanioNita", new AskCompanioNitaRequest { LoginToken = _loginGuid, ThreadId = threadId, Message = i_message, ClientVersion = Util.GetCurrentVersion() });

                if (!result.IsSuccess && result.ErrorCode == ErrorCodes.CompanioNitaDailyLimitReached)
                {
                    // Daily cap exhausted: show the friendly "ask again tomorrow" message
                    // without firing the subscribe/upsell screen (the user is already a
                    // subscriber; this is a rate cap, not a billing problem).
                    return $"⚠️ {ErrorMessageFor(result.ErrorCode, result.Message)}";
                }

                if (!result.IsSuccess && IsSubscriptionError(result.ErrorCode))
                {
                    // Subscription required, expired, or inactive.
                    // InvalidCredentials is handled centrally by InvokeHubAsync, so it
                    // never reaches this branch.
                    RequestSubscription();
                    return $"⚠️ {result.Message}";
                }

                return result.Data;
            }
            catch (Exception ex)
            {
                await LogError(ex);
                return "CompanioNita is having trouble right now. Please try again in a moment.";
            }
        }

        /// <summary>
        /// Streams CompanioNita's response, invoking the callback with the accumulated text after each chunk.
        /// Returns the full response when the stream completes.
        /// </summary>
        public async Task<string> StreamAskCompanioNitaAsync(int threadId, string i_message, Action<string> onChunkReceived, Action<string>? onReasoningReceived = null)
        {
            try
            {
                await Initialize();
                var fullResponse = new StringBuilder();
                var reasoning = new StringBuilder();

                await foreach (string chunk in _hubConnection.StreamAsync<string>("StreamAskCompanioNita", new StreamAskCompanioNitaRequest { LoginToken = _loginGuid, ThreadId = threadId, Message = i_message, ClientVersion = Util.GetCurrentVersion() }))
                {
                    // Check for error marker (subscription/validation errors from server)
                    (bool isError, string errorMessage) = await InterpretStreamErrorMarkerAsync(chunk);
                    if (isError)
                        return errorMessage;

                    // Reasoning chunk (display-only): accumulate it into a line-aligned
                    // tail so the "thinking" text reads like flowing prose with each
                    // completed line staying in place. It never enters the visible response.
                    if (chunk.Length > 0 && chunk[0] == '\u0002')
                    {
                        reasoning.Append(chunk[1..]);
                        SafeInvoke(onReasoningReceived, FormatReasoningForDisplay(reasoning));
                        continue;
                    }

                    fullResponse.Append(chunk);
                    SafeInvoke(onChunkReceived, fullResponse.ToString());
                }

                return fullResponse.ToString();
            }
            catch (Exception ex)
            {
                // Backgrounding the PWA (or a network blip) mid-generation drops the
                // transport; the stream cannot resume and automatic reconnect handles
                // the connection itself. That is expected user behavior, not an error —
                // surface the friendly failure but don't report it to the server.
                if (!IsExpectedConnectionDrop(ex))
                {
                    await LogError(ex);
                }
                return "⚠️ CompanioNita is having trouble right now. Please try again in a moment.";
            }
        }

        /// <summary>
        /// Invokes a streaming callback without allowing a thrown exception (e.g. from a
        /// page component that was disposed when the user navigated away) to abort the
        /// stream. Generation must keep running to completion so the server can persist
        /// the response for when the user returns.
        /// </summary>
        private static void SafeInvoke(Action<string>? callback, string value)
        {
            try
            {
                callback?.Invoke(value);
            }
            catch
            {
                // Best-effort UI notification; never let it stop the stream.
            }
        }

        // Reasoning deltas arrive as tiny fragments (often a single word), so the
        // "thinking" indicator accumulates them and shows a bounded, line-aligned tail
        // instead of overwriting in place with each fragment (which reads as an
        // unreadable marquee). Completed lines stay in place while the newest line
        // continues to build.
        private const int ReasoningTailMaxChars = 1200;

        private static string FormatReasoningForDisplay(StringBuilder reasoning)
        {
            // The model may reason about (or emit) HTML while working toward an HTML
            // answer; never show raw markup in the thinking indicator.
            string text = Util.StripHtmlTags(reasoning.ToString());

            if (text.Length <= ReasoningTailMaxChars)
                return text;

            // Drop only whole lines from the top so the visible window always begins
            // at a line boundary rather than cutting a sentence mid-word.
            string tail = text[^ReasoningTailMaxChars..];
            int newline = tail.IndexOf('\n');
            return newline > 0 && newline < tail.Length - 1
                ? tail[(newline + 1)..]
                : tail;
        }

        /// <summary>Creates a new CompanioNita advice thread; returns its id, or 0 on failure.</summary>
        public async Task<int> StartAdviceThreadAsync()
        {
            try
            {
                await Initialize();
                ResponseWrapper<int> result = await InvokeHubAsync<int>("StartAdviceThread", new StartAdviceThreadRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
return result.IsSuccess ? result.Data : 0;
            }
            catch (Exception ex)
            {
                await LogError(ex);
                return 0;
            }
        }

        /// <summary>Returns the caller's CompanioNita advice threads, newest first; null on failure.</summary>
        public async Task<List<AdviceThread>?> GetAdviceThreadsAsync()
        {
            ResponseWrapper<List<AdviceThread>> result = await InvokeHubAsync<List<AdviceThread>>("GetAdviceThreads", new GetAdviceThreadsRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
            return result.IsSuccess ? result.Data ?? [] : null;
        }

        /// <summary>Returns the question/answer exchanges of one CompanioNita advice thread, oldest first; null on failure.</summary>
        public async Task<List<AdviceExchange>?> GetAdviceExchangesAsync(int threadId)
        {
            try
            {
                await Initialize();
                ResponseWrapper<List<AdviceExchange>> result = await InvokeHubAsync<List<AdviceExchange>>("GetAdviceExchanges", new GetAdviceExchangesRequest { LoginToken = _loginGuid, ThreadId = threadId, ClientVersion = Util.GetCurrentVersion() });
                return result.IsSuccess ? result.Data ?? [] : null;
            }
            catch (Exception ex)
            {
                await LogError(ex);
                return null;
            }
        }

        /// <summary>Persists the active advice-thread id so a refresh resumes the same thread. Best-effort.</summary>
        public async Task SaveActiveThreadIdAsync(int threadId)
        {
            try
            {
                await _jsRuntime.InvokeVoidAsync("localStorage.setItem", "activeAdviceThreadId", threadId.ToString());
            }
            catch
            {
                // Best-effort — localStorage may be unavailable during prerendering.
            }
        }

        /// <summary>Returns the persisted active advice-thread id, or 0 when none/unavailable.</summary>
        public async Task<int> GetActiveThreadIdAsync()
        {
            try
            {
                string? stored = await _jsRuntime.InvokeAsync<string>("localStorage.getItem", "activeAdviceThreadId");
                return int.TryParse(stored, out int id) ? id : 0;
            }
            catch
            {
                return 0;
            }
        }

        /// <summary>
        /// Re-fetches the current user from the server so cached profile fields (e.g.
        /// subscription expiry) reflect a just-completed purchase. Used after the subscribe
        /// popup closes; <see cref="Initialize"/> alone does not refresh an already-connected session.
        /// </summary>
        public async Task RefreshCurrentUserAsync()
        {
            if (_isPrerendering) return;
            try
            {
                ResponseWrapper<UserDetails> result = await GetUserDetailsAsync();
                if (result.IsSuccess && result.Data != null)
                {
                    _currentUser = result.Data;
                    await PersistSessionAsync();
                    OnStateHasChanged?.Invoke();
                }
                // On InvalidCredentials, GetUserDetailsAsync -> InvokeHubAsync -> RequestLogin()
                // already cleared _currentUser and prompted login centrally — nothing to do here.
            }
            catch (Exception ex)
            {
                await LogError(ex, "RefreshCurrentUserAsync");
            }
        }

        /// <summary>
        /// Fetches the caller's profile via the lightweight "GetUserDetails" hub endpoint (the
        /// same stored procedure the connect handshake uses), without re-running the full connect
        /// sequence. Follows the standard <see cref="InvokeHubAsync{T}"/> convention so connection
        /// setup, transient retry, and credential handling stay centralized.
        /// </summary>
        public async Task<ResponseWrapper<UserDetails>> GetUserDetailsAsync()
        {
            return await InvokeHubAsync<UserDetails>("GetUserDetails", new GetUserDetailsRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
        }

        /// <summary>Returns the personalized advice list for the current user (prompts login if the session is invalid).</summary>
        public async Task<List<Advice>> GetAdvice()
        {
            ResponseWrapper<List<Advice>> result = await InvokeHubAsync<List<Advice>>("GetAdvice", new GetAdviceRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
            return result.Data;
        }

        /// <summary>Clears the local session and login token, stops push notifications, and unregisters the push subscription.</summary>
        public async Task Logout()
        {
            // Suppress the handshake's push re-validation for the duration of the logout so a
            // reconnect cannot re-register the subscription we are clearing below.
            _loggingOut = true;
            try
            {
                // Capture the login token BEFORE clearing the in-memory fields. Clearing the
                // server-side push token requires the token to identify WHICH user to clear; if
                // we nulled _loginGuid first and the hub is already Connected, Initialize()
                // fast-paths and never repopulates it, so the clear request would arrive with a
                // null token, be silently ignored, and push notifications would keep firing on
                // this device after the user logged out.
                string? loginToken = _loginGuid;
                if (string.IsNullOrWhiteSpace(loginToken) && !_isPrerendering)
                {
                    // The in-memory token may not be populated yet this session; fall back to the
                    // persisted token so the clear still reaches the right account.
                    try { loginToken = await _jsRuntime.InvokeAsync<string>("localStorage.getItem", "loginGuid"); }
                    catch { /* best-effort — localStorage may not be available */ }
                }

                // Invalidate the session immediately so no in-flight hub call keeps using the
                // old token while the push-clear round-trip is in progress.
                _currentUser = null;
                _loginGuid = null;
                await ClearLocalCachesAsync();

                await Initialize();
                await SendPushTokenAsync("", loginToken); // clear the push token so that we don't inadvertently keep sending push notifications

                // Clear the session LAST too: Initialize() (when it had to (re)connect) runs the
                // handshake, which re-reads the persisted token and re-populates BOTH _loginGuid
                // and _currentUser. A final null of both guarantees no session is left behind.
                _currentUser = null;
                _loginGuid = null;
                await _jsRuntime.InvokeVoidAsync("localStorage.removeItem", "loginGuid");
                await ClearLocalCachesAsync();

                // We don't want to keep getting notifications after the user logged out, someone unauthorized could see them
                await _jsRuntime.InvokeVoidAsync("window.unregisterPush");

                // A fresh login on this device must start with push available again: clear the
                // per-device opt-out recorded by the Settings toggle for the previous session.
                await _jsRuntime.InvokeVoidAsync("window.setPushOptOut", false);
            }
            catch (Exception ex)
            {
                await LogError(ex);
            }
            finally
            {
                _loggingOut = false;
            }
        }


        /// <summary>Returns the current user's settings (prompts login if the session is invalid); null on failure.</summary>
        public async Task<Settings?> GetSettingsAsync()
        {
            ResponseWrapper<Settings> result = await InvokeHubAsync<Settings>("GetSettings", new GetSettingsRequest { LanguageCode = CultureService.GetCurrentCulture(), ClientVersion = Util.GetCurrentVersion() });
            return result.Data;
        }

        private async Task DoLogin(ResponseWrapper<UserDetails> loginResult)
        {
            if (!loginResult.IsSuccess && loginResult.ErrorCode == ErrorCodes.ServiceUnavailable)
            {
                // The server is frozen for a promotion. This is not an auth outcome:
                // leave the existing session (CurrentUser/_loginGuid) untouched. The
                // maintenance overlay is already showing via InvokeHubAsync.
                OnStateHasChanged?.Invoke();
                return;
            }

            _currentUser = loginResult.Data;

            if (loginResult.IsSuccess)
            {
                // successful login
                _loginGuid = loginResult.Data.LoginToken?.ToString();  // Ensure safe access with '?' to avoid null reference exceptions
                if (!string.IsNullOrWhiteSpace(_loginGuid))
                {
                    // send the push token to the server (FCM for native iOS, VAPID for web).
                    // Only send a genuinely non-empty token: on native iOS the FCM token arrives
                    // asynchronously after login, so GetPushTokenAsync returns "" here ("not ready
                    // yet"). Writing that empty string would store a blank push token in the DB.
                    // The real token is delivered shortly after via the OnFcmTokenChanged native
                    // callback, which forwards it to the server.
                    //
                    // On web/Android, an empty result usually means the service worker isn't
                    // .ready yet (fresh install / first login race). Retry a few times so the new
                    // device's subscription DOES land in the DB and displaces the prior device's
                    // token — otherwise notifications continue firing on the old device.
                    string pushToken = await GetPushTokenAsync();
                    if (string.IsNullOrWhiteSpace(pushToken)
                        && !await IsNativeIosAppAsync()
                        // Don't retry for a user who turned push off in Settings: permission may still
                        // be granted, but there is nothing to wait for, and the retries would delay login.
                        && !await IsPushOptedOutAsync()
                        && await IsPushPermissionGrantedAsync())
                    {
                        for (int attempt = 1; attempt <= 3 && string.IsNullOrWhiteSpace(pushToken); attempt++)
                        {
                            Console.WriteLine($"[Push] DoLogin: web/Android permission granted but no token yet; retry {attempt}/3 after delay.");
                            await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt));
                            pushToken = await GetPushTokenAsync();
                        }
                    }
                    if (!string.IsNullOrWhiteSpace(pushToken))
                    {
                        await UpdatePushToken(pushToken);
                    }
                }
                else
                {
                    _loginGuid = null;
                }
            }
            else if (loginResult.ErrorCode == ErrorCodes.InvalidCredentials)
            {
                // invalid login credentials
                _loginGuid = null;
            }
            else
            {
                // some other error
                _loginGuid = null;
                // Soft user-state outcomes (throttled, update required, email not verified,
                // etc.) are surfaced to the user by the calling UI — they are NOT breakage
                // and must never page the developer. Only real failures are logged.
                if (!ErrorCodes.IsSoftAuthOutcome(loginResult.ErrorCode))
                {
                    await LogError($"Login() error code {loginResult.ErrorCode}");
                }
            }

            // Persist the authentication GUID in local storage if available
            if (!string.IsNullOrWhiteSpace(_loginGuid))
            {
                await _jsRuntime.InvokeVoidAsync("localStorage.setItem", "loginGuid", _loginGuid);
                await PersistSessionAsync();
            }
            else
            {
                await Logout();
            }

            // The layout is long-lived across client-side navigation, so notify it
            // immediately that the auth state changed (login or logout).
            OnStateHasChanged?.Invoke();
        }
        public async Task<ResponseWrapper<UserDetails>> Login(string i_email, string i_password)
        {
            try
            {
                await Initialize();

                ResponseWrapper<UserDetails> result = await InvokeHubAsync<UserDetails>(
                    "Login",
                    new LoginRequest { Email = i_email, Password = i_password, ClientVersion = Util.GetCurrentVersion() },
                    HubInvokeOptions.LogFailures | HubInvokeOptions.PromptUpdateOnUpgradeRequired);
                await DoLogin(result);
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "Login()");
                return ResponseWrapper<UserDetails>.Fail(ex.HResult, ex.Message);
            }
        }

        public async Task<ResponseWrapper<bool>> AcceptTermsAsync(int version)
        {
            try
            {
                await Initialize();
                return await InvokeHubAsync<bool>("AcceptTerms", new AcceptTermsRequest { LoginToken = _loginGuid, Version = version, ClientVersion = Util.GetCurrentVersion() });
            }
            catch (Exception ex)
            {
                await LogError(ex, "AcceptTermsAsync()");
                return ResponseWrapper<bool>.Fail(ex.HResult, ex.Message);
            }
        }

        public async Task<bool> IsLoggedIn()
        {
            try
            {
                _loginGuid = await _jsRuntime.InvokeAsync<string>("localStorage.getItem", "loginGuid");
                return !string.IsNullOrWhiteSpace(_loginGuid);
            }
            catch (Exception ex)
            {
                await LogError(ex);
                return false;
            }
        }

        public async Task<(int, Guid)> UploadPhotoAsync(IBrowserFile file)
        {
            try
            {
                await Initialize();

                (int processError, byte[]? imageData) = await ProcessImageFileAsync(file, aspectRatio: 2, maxPixels: 1000000, jpegQuality: 0.9);
                if (imageData == null)
                    return (processError, Guid.Empty);

                // Call the SignalR hub method to upload the photo.
                // Uses InvokeHubRawAsync to handle connection drops during JS processing.
                ResponseWrapper<Guid> result = await InvokeHubAsync<Guid>("UploadPhoto", new UploadPhotoRequest { LoginToken = _loginGuid, ImageData = imageData, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess)
                {
                    if (result.ErrorCode == ErrorCodes.InvalidCredentials)
                    {
                        return (-10, Guid.Empty);
                    }
                    else if (result.ErrorCode == ErrorCodes.FaceNotDetected)
                        return (-3, Guid.Empty); // No face detected
                    else
                        return (-4, Guid.Empty);
                }
                return (0, result.Data);
            }
            catch (Exception ex)
            {
                await LogError(ex, "UploadPhotoAsync()");
                return (ex.HResult, Guid.Empty);
            }
        }

        /// <summary>
        /// Client-side processing of a badge icon (square crop + downscale) using the browser
        /// canvas. Nothing is uploaded here — the caller holds the bytes and only uploads them
        /// when it decides to persist the badge, so abandoned edits never orphan a blob.
        /// </summary>
        public Task<(int ErrorCode, byte[]? Data)> ProcessBadgeIconAsync(IBrowserFile file)
            => ProcessImageFileAsync(file, aspectRatio: 1, maxPixels: 65536, jpegQuality: 0.9);

        /// <summary>
        /// Uploads already-processed badge icon bytes to the dedicated badge-icon container
        /// (admin only). Split from processing so the upload happens only on save.
        /// </summary>
        public async Task<ResponseWrapper<Guid>> AdminUploadBadgeIconAsync(byte[] imageData)
        {
            try
            {
                await Initialize();

                if (imageData == null || imageData.Length == 0)
                    return ResponseWrapper<Guid>.Fail(ErrorCodes.InvalidInput, "No image was provided.");

                return await InvokeHubAsync<Guid>("AdminUploadBadgeIcon", new AdminUploadBadgeIconRequest
                {
                    LoginToken = _loginGuid,
                    ImageData = imageData,
                    ClientVersion = Util.GetCurrentVersion()
                });
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminUploadBadgeIconAsync()");
                return ResponseWrapper<Guid>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Reads and client-side processes an uploaded image file into a JPEG byte array using
        /// the browser canvas (WASM-friendly alternative to ImageSharp). Shared by photo and
        /// badge-icon uploads so the processing rules live in exactly one place.
        /// Returns (0, bytes) on success; (-1, null) when too large; (-2, null) on processing failure.
        /// </summary>
        private async Task<(int ErrorCode, byte[]? Data)> ProcessImageFileAsync(IBrowserFile file, double aspectRatio, int maxPixels, double jpegQuality)
        {
            const long maxFileSize = 10485760; // 10 MB

            if (file.Size > maxFileSize)
                return (-1, null);

            if (file.Size <= 0)
                return (-2, null);

            var imageData = new byte[file.Size];
            await file.OpenReadStream(maxFileSize).ReadExactlyAsync(imageData);

            // Classify from the file's content, not its extension/content type: a JPEG saved
            // with a .heic extension (or a HEIC saved as .jpg) must take the decode path its
            // bytes require. Metadata is only a fallback for unrecognised content.
            if (!ImageFileKinds.IsImage(imageData, file.ContentType, file.Name))
                return (-2, null);

            // HEIC/HEIF is the iPhone / Apple Photos default; browsers other than Safari
            // cannot decode it, so those files go through the on-demand JS decoder.
            bool isHeic = ImageFileKinds.IsHeic(imageData, file.ContentType, file.Name);

            try
            {
                string inputBase64 = Convert.ToBase64String(imageData);
                string processedBase64;

                if (isHeic)
                {
                    HeicPhotoResult result = await _jsRuntime.InvokeAsync<HeicPhotoResult>(
                        "window.companioNationImage.processHeicPhotoBase64",
                        inputBase64,
                        aspectRatio,
                        maxPixels,
                        jpegQuality);

                    string? decoded = result?.Data;
                    if (string.IsNullOrWhiteSpace(decoded))
                    {
                        // The decoder returned no image: the HEIC is corrupt or uses an
                        // encoding libheif cannot decode. A user-facing outcome (the user
                        // sees the friendly "couldn't process" message), so a breadcrumb
                        // only — never an error email. Real decoder failures throw instead.
                        await LogInfo($"HEIC photo could not be decoded (corrupt or unsupported): {result?.DecodeError}. File: {file.Name}, Size: {file.Size}, ContentType: {file.ContentType}");
                        return (-2, null);
                    }

                    processedBase64 = decoded;
                }
                else
                {
                    processedBase64 = await _jsRuntime.InvokeAsync<string>(
                        "window.companioNationImage.processPhotoBase64",
                        inputBase64,
                        aspectRatio,
                        maxPixels,
                        jpegQuality);

                    if (string.IsNullOrWhiteSpace(processedBase64))
                        return (-2, null);
                }

                imageData = Convert.FromBase64String(processedBase64);
                if (imageData.Length == 0)
                    return (-2, null);

                return (0, imageData);
            }
            catch (Exception ex)
            {
                await LogError(ex, $"Client-side photo processing failed. File: {file.Name}, Size: {file.Size}, ContentType: {file.ContentType}");
                return (-2, null);
            }
        }

        /// <summary>
        /// Result of the HEIC decoder JS call. <see cref="Data"/> is the processed JPEG as
        /// base64; <see cref="DecodeError"/> carries libheif's own reason when the file could
        /// not be decoded (corrupt/unsupported), which is logged as a breadcrumb.
        /// </summary>
        private sealed class HeicPhotoResult
        {
            public string? Data { get; set; }
            public string? DecodeError { get; set; }
        }

        /// <summary>Adds a user to the current user's ignore list; false on failure.</summary>
        public async Task<bool> AddIgnore(int userId)
        {
            ResponseWrapper<bool> result = await InvokeHubAsync<bool>("AddIgnore", new AddIgnoreRequest { LoginToken = _loginGuid, UserId = userId, ClientVersion = Util.GetCurrentVersion() });
            return result.IsSuccess && result.Data;
        }

        /// <summary>Removes a user from the current user's ignore list; false on failure.</summary>
        public async Task<bool> RemoveIgnore(int userId)
        {
            ResponseWrapper<bool> result = await InvokeHubAsync<bool>("RemoveIgnore", new RemoveIgnoreRequest { LoginToken = _loginGuid, UserId = userId, ClientVersion = Util.GetCurrentVersion() });
            return result.IsSuccess && result.Data;
        }

        /// <summary>Reports a user for objectionable content.</summary>
        public async Task<ReportResult?> ReportUserAsync(ReportRequest request)
        {
            await Initialize();

            try
            {
                var result = await InvokeHubAsync<ReportResult>("ReportUser", new ReportUserRequest { LoginToken = _loginGuid, Report = request, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess)
                {
                    // Soft auth outcomes (unverified email, expired session, rate-limit, etc.)
                    // are expected user-facing state — never log/buffer/email them.
                    if (ErrorCodes.IsSoftAuthOutcome(result.ErrorCode))
                    {
                        return null;
                    }
                    await LogError(new Exception(result.Message), $"ReportUserAsync() ErrorCode={result.ErrorCode}");
                    return null;
                }
                return result.Data;
            }
            catch (Exception ex)
            {
                await LogError(ex, "ReportUserAsync()");
                return null;
            }
        }

        /// <summary>Gets all pending reports (admin only).</summary>
        public async Task<List<PendingReport>> GetPendingReportsAsync()
        {
            await Initialize();

            try
            {
                var result = await InvokeHubAsync<List<PendingReport>>("GetPendingReports", new GetPendingReportsRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess && result.ErrorCode == ErrorCodes.InvalidCredentials)
                {
                    return new List<PendingReport>();
                }
                return result.Data ?? new List<PendingReport>();
            }
            catch (Exception ex)
            {
                await LogError(ex, "GetPendingReportsAsync()");
                return new List<PendingReport>();
            }
        }

        /// <summary>Resolves a report (admin only).</summary>
        public async Task<bool> ResolveReportAsync(int reportId, int status)
        {
            await Initialize();

            try
            {
                var result = await InvokeHubAsync<bool>("ResolveReport", new ResolveReportRequest { LoginToken = _loginGuid, ReportId = reportId, Status = status, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess && result.ErrorCode == ErrorCodes.InvalidCredentials)
                {
                    return false;
                }
                return result.Data;
            }
            catch (Exception ex)
            {
                await LogError(ex, "ResolveReportAsync()");
                return false;
            }
        }

        /// <summary>Sets a user's mute status: muted users cannot send messages (admin only).</summary>
        public async Task<bool> SetMuteStatusAsync(int targetUserId, bool isMuted)
        {
            await Initialize();

            try
            {
                var result = await InvokeHubAsync<bool>("SetMuteStatus", new SetMuteStatusRequest { LoginToken = _loginGuid, TargetUserId = targetUserId, IsMuted = isMuted, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess && result.ErrorCode == ErrorCodes.InvalidCredentials)
                {
                    return false;
                }
                return result.Data;
            }
            catch (Exception ex)
            {
                await LogError(ex, "SetMuteStatusAsync()");
                return false;
            }
        }

        public async Task<UserConversation> StartUserConversationAsync(int userId)
        {
            await Initialize(); // Ensure the connection to SignalR Hub is established

            try
            {
                // Call the SignalR Hub method to get user details
                ResponseWrapper<UserConversation> result = await InvokeHubAsync<UserConversation>("StartUserConversation", new StartUserConversationRequest { LoginToken = _loginGuid, UserId = userId, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess && result.ErrorCode == ErrorCodes.InvalidCredentials)
                {
                    return null;
                }
                return result.Data;
            }
            catch (Exception ex)
            {
                await LogError(ex, "GetUserConversationAsync()");
                return null; // Return null or handle error appropriately
            }
        }

        /// <summary>Validates an email verification code; false if empty, invalid, or on error.</summary>
        public async Task<bool> CheckVerificationCode(string i_verificationCode)
        {
            if (string.IsNullOrEmpty(i_verificationCode)) return false;

            try
            {
                await Initialize();
                ResponseWrapper<object> result = await InvokeHubAsync<object>("CheckVerificationCode", new CheckVerificationCodeRequest { VerificationCode = i_verificationCode, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess && result.ErrorCode != ErrorCodes.InvalidVerificationCode)
                {
                    await LogError(result);
                }
                return result.IsSuccess;
            }
            catch (Exception ex)
            {
                await LogError(ex, "CheckVerificationCode()");
                return false;
            }
        }
        /// <summary>Resets the password using a verification code; true on success, false on failure.</summary>
        public async Task<bool> ResetPassword(string i_verificationCode, string i_newPassword)
        {
            try
            {
                await Initialize();
                ResponseWrapper<object> result = await InvokeHubAsync<object>("ResetPassword", new ResetPasswordRequest { VerificationCode = i_verificationCode, NewPassword = i_newPassword, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess && result.ErrorCode != ErrorCodes.InvalidVerificationCode)
                {
                    await LogError(result);
                }
                return result.IsSuccess;
            }
            catch (Exception ex)
            {
                await LogError(ex, "ResetPassword()");
                return false;
            }
        }


        public async Task<string> GetLoginGuid()
        {
            try
            {
                await Initialize();
                return _loginGuid;
            }
            catch (Exception ex)
            {
                await LogError(ex);
                return "ERROR";
            }
        }


        /// <summary>Returns the current user's uploaded images; null on failure.</summary>
        public async Task<List<UserImage>?> GetUserImagesAsync()
        {
            ResponseWrapper<List<UserImage>> result = await InvokeHubAsync<List<UserImage>>("GetUserImages", new GetUserImagesRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
            return result.IsSuccess ? result.Data ?? [] : null;
        }


        /// <summary>Returns messages the current user has ignored; empty list on failure.</summary>
        public async Task<List<UserMessage>> GetIgnoredMessagesAsync()
        {
            ResponseWrapper<List<UserMessage>> result = await InvokeHubAsync<List<UserMessage>>("GetIgnoredMessages", new GetIgnoredMessagesRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
            return result.Data ?? new List<UserMessage>();
        }


        /// <summary>Searches for companions matching the given gender, city, and age filters; null on failure.</summary>
        public async Task<List<Companion>?> FindCompanionsAsync(
            bool cisMale,
            bool cisFemale,
            bool other,
            bool transMale,
            bool transFemale,
            List<int> cities,
            int? ageFrom,
            int? ageTo,
            bool showIgnoredUsers,
            List<int>? badgeIds = null)
        {
            try
            {
                // Call SignalR method (InvokeHubRawAsync retries connection drops)
                var result = await InvokeHubAsync<List<Companion>>(
                    "FindCompanions",
                    new FindCompanionsRequest
                    {
                        LoginToken = _loginGuid,
                        CisMale = cisMale,
                        CisFemale = cisFemale,
                        Other = other,
                        TransMale = transMale,
                        TransFemale = transFemale,
                        Cities = cities,
                        BadgeIds = badgeIds,
                        AgeMin = ageFrom ?? 18,
                        AgeMax = ageTo ?? 99,
                        ShowIgnoredUsers = showIgnoredUsers,
                        ClientVersion = Util.GetCurrentVersion()
                    }
                );
return result.Data;
            }
            catch (Exception ex)
            {
                await LogError(ex, "FindCompanionsAsync");
                return null;
            }
        }

        /// <summary>Requests a password-reset email for an address; returns true regardless of account existence to avoid information leakage.</summary>
        public async Task<bool> RequestPasswordReset(string i_email)
        {
            try
            {
                await Initialize();
                // Call the hub method to request a password-reset email
                await InvokeHubVoidAsync("RequestPasswordReset", new RequestPasswordResetRequest { Email = i_email, ClientVersion = Util.GetCurrentVersion() });
                return true; // Always return true regardless of the internal success to avoid information leakage
            }
            catch (Exception ex)
            {
                await LogError(ex, "RequestPasswordReset()");
                return false; // Return false if an error occurs, without exposing specific details
            }
        }

        /// <summary>Resends the signup email-verification link to the current account.</summary>
        public async Task<bool> ResendVerificationEmail()
        {
            try
            {
                await Initialize();
                ResponseWrapper<bool> result = await InvokeHubAsync<bool>("ResendVerificationEmail", new ResendVerificationEmailRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
                return result.IsSuccess && result.Data;
            }
            catch (Exception ex)
            {
                await LogError(ex, "ResendVerificationEmail()");
                return false;
            }
        }
        /// <summary>Returns the current user's conversation list; null on failure or transient timeout.</summary>
        public async Task<List<UserConversation>?> GetUserConversationsAsync()
        {
            ResponseWrapper<List<UserConversation>> result = await InvokeHubAsync<List<UserConversation>>("GetUserConversations", new GetUserConversationsRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
            return result.Data;
        }

        /// <summary>Returns the message thread with a specific user; null on failure or transient timeout.</summary>
        public async Task<List<UserMessage>?> GetMessagesWithUserAsync(int userId)
        {
            ResponseWrapper<List<UserMessage>> result = await InvokeHubAsync<List<UserMessage>>("GetMessagesWithUser", new GetMessagesWithUserRequest { LoginToken = _loginGuid, UserId = userId, ClientVersion = Util.GetCurrentVersion() });
            return result.Data;
        }

        public async Task<int> SendMessageAsync(int userId, string messageText)
        {
            try
            {
                await Initialize();
                ResponseWrapper<int> result = await InvokeHubAsync<int>("SendMessage", new SendMessageRequest { LoginToken = _loginGuid, UserId = userId, MessageText = messageText, ClientVersion = Util.GetCurrentVersion() });
return result.Data;
            }
            catch (TimeoutException ex)
            {
                Console.WriteLine($"Transient timeout in SendMessageAsync: {ex.Message}");
                return 0;
            }
            catch (Exception ex)
            {
                await LogError(ex, "SendMessageAsync()");
                return 0;
            }
        }

        // ──── LINK Methods ────

        public async Task<string> GetLinkPayloadAsync()
        {
            try
            {
                await Initialize();
                ResponseWrapper<string> result = await InvokeHubAsync<string>("GetLinkPayload", new GetLinkPayloadRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess && result.ErrorCode == ErrorCodes.InvalidCredentials)
                {
                    return null;
                }
                return result.IsSuccess ? result.Data : null;
            }
            catch (TimeoutException ex)
            {
                // Transient: the connection dropped while the invoke was in flight (common
                // on mobile when the app is backgrounded). The QR auto-refresh will retry.
                Console.WriteLine($"Transient timeout in GetLinkPayloadAsync: {ex.Message}");
                return null;
            }
            catch (InvalidOperationException ex)
            {
                // Transient: the connection went inactive between Initialize() and the
                // invoke (it closed and started reconnecting). Not a real error.
                Console.WriteLine($"Transient connection state in GetLinkPayloadAsync: {ex.Message}");
                return null;
            }
            catch (Exception ex)
            {
                await LogError(ex, "GetLinkPayloadAsync()");
                return null;
            }
        }

        /// <summary>
        /// Redeems a QR LINK code. Returns the linked user on success (ErrorCode=0),
        /// or the error code on failure with a null Data.
        /// </summary>
        public async Task<(LinkedUser? Data, int ErrorCode)> RedeemQrLinkAsync(string code)
        {
            try
            {
                await Initialize();
                ResponseWrapper<LinkedUser> result = await InvokeHubAsync<LinkedUser>("RedeemQrLink", new RedeemQrLinkRequest { LoginToken = _loginGuid, Code = code, ClientVersion = Util.GetCurrentVersion() });
return (result.Data, result.ErrorCode);
            }
            catch (Exception ex)
            {
                await LogError(ex, "RedeemQrLinkAsync()");
                return (null, ErrorCodes.UnknownError);
            }
        }

        public async Task<int> LinkEmailAsync(string email)
        {
            try
            {
                await Initialize();
                ResponseWrapper<object> result = await InvokeHubAsync<object>("LinkEmail", new LinkEmailRequest { LoginToken = _loginGuid, Email = email, ClientVersion = Util.GetCurrentVersion() });
return result.ErrorCode;
            }
            catch (Exception ex)
            {
                await LogError(ex, "LinkEmailAsync()");
                return -1;
            }
        }

        /// <summary>Confirms an emailed LINK invitation without logging the recipient in.</summary>
        public async Task<ResponseWrapper<bool>> ConfirmEmailLinkAsync(string verificationCode)
        {
            try
            {
                await Initialize();
                return await InvokeHubAsync<bool>("ConfirmEmailLink", new ConfirmEmailLinkRequest { VerificationCode = verificationCode, ClientVersion = Util.GetCurrentVersion() });
            }
            catch (Exception ex)
            {
                await LogError(ex, "ConfirmEmailLinkAsync()");
                return ResponseWrapper<bool>.Fail(ex.HResult, ex.Message);
            }
        }

        /// <summary>Rejects an emailed LINK invitation. No login is required.</summary>
        public async Task<ResponseWrapper<string>> RejectEmailLinkAsync(string verificationCode)
        {
            try
            {
                await Initialize();
                return await InvokeHubAsync<string>("RejectEmailLink", new RejectEmailLinkRequest { VerificationCode = verificationCode, ClientVersion = Util.GetCurrentVersion() });
            }
            catch (Exception ex)
            {
                await LogError(ex, "RejectEmailLinkAsync()");
                return ResponseWrapper<string>.Fail(ex.HResult, ex.Message);
            }
        }

        public async Task<List<LinkedUser>?> GetLinkedUsersAsync()
        {
            try
            {
                await Initialize();
                ResponseWrapper<List<LinkedUser>> result = await InvokeHubAsync<List<LinkedUser>>("GetLinkedUsers", new GetLinkedUsersRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess)
                {
                    // Soft auth outcomes (unverified email, expired session, etc.) are
                    // expected user-facing state — never log/buffer/email them.
                    if (ErrorCodes.IsSoftAuthOutcome(result.ErrorCode))
                    {
                        return null;
                    }
                    await LogError($"Failed to load linked users (error {result.ErrorCode}).");
                    return null;
                }
                return result.Data ?? [];
            }
            catch (TimeoutException ex)
            {
                Console.WriteLine($"Transient timeout in GetLinkedUsersAsync: {ex.Message}");
                return null;
            }
            catch (InvalidOperationException ex)
            {
                Console.WriteLine($"Transient connection state in GetLinkedUsersAsync: {ex.Message}");
                return null;
            }
            catch (Exception ex)
            {
                await LogError(ex, "GetLinkedUsersAsync()");
                return null;
            }
        }

        public async Task<int> UploadLinkPhotoAsync(int connectionId, byte[] imageData)
        {
            try
            {
                await Initialize();
                ResponseWrapper<object> result = await InvokeHubAsync<object>("UploadLinkPhoto", new UploadLinkPhotoRequest { LoginToken = _loginGuid, ConnectionId = connectionId, ImageData = imageData, ClientVersion = Util.GetCurrentVersion() });
return result.ErrorCode;
            }
            catch (Exception ex)
            {
                await LogError(ex, "UploadLinkPhotoAsync()");
                return -1;
            }
        }

        public async Task<bool> DeleteUserPhotoAsync(int imageId)
        {
            try
            {
                await Initialize();
                ResponseWrapper<object> result = await InvokeHubAsync<object>("DeleteUserPhoto", new DeleteUserPhotoRequest { LoginToken = _loginGuid, ImageId = imageId, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess && result.ErrorCode == ErrorCodes.InvalidCredentials)
                {
                    return false;
                }
                return result.IsSuccess;
            }
            catch (Exception ex)
            {
                await LogError(ex, "DeleteUserPhotoAsync()");
                return false;
            }
        }

        public async Task<bool> SetLinkPhotoVisibilityAsync(int imageId, bool visible)
        {
            try
            {
                await Initialize();
                ResponseWrapper<object> result = await InvokeHubAsync<object>("SetLinkPhotoVisibility", new SetLinkPhotoVisibilityRequest { LoginToken = _loginGuid, ImageId = imageId, Visible = visible, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess && result.ErrorCode == ErrorCodes.InvalidCredentials)
                {
                    return false;
                }
                return result.IsSuccess;
            }
            catch (Exception ex)
            {
                await LogError(ex, "SetLinkPhotoVisibilityAsync()");
                return false;
            }
        }

        /// <summary>
        /// Confirms a LINK photo (subject confirms "yes, that's me").
        /// </summary>
        public async Task<bool> ConfirmLinkPhotoAsync(int imageId)
        {
            try
            {
                await Initialize();
                ResponseWrapper<object> result = await InvokeHubAsync<object>("ConfirmLinkPhoto", new ConfirmLinkPhotoRequest { LoginToken = _loginGuid, ImageId = imageId, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess && result.ErrorCode == ErrorCodes.InvalidCredentials)
                {
                    return false;
                }
                return result.IsSuccess;
            }
            catch (Exception ex)
            {
                await LogError(ex, "ConfirmLinkPhotoAsync()");
                return false;
            }
        }

        /// <summary>
        /// Rejects a LINK photo (subject says "that's not me"). Photo is deleted
        /// and uploader loses 1 karma.
        /// </summary>
        public async Task<bool> RejectLinkPhotoAsync(int imageId)
        {
            try
            {
                await Initialize();
                ResponseWrapper<object> result = await InvokeHubAsync<object>("RejectLinkPhoto", new RejectLinkPhotoRequest { LoginToken = _loginGuid, ImageId = imageId, ClientVersion = Util.GetCurrentVersion() });
                if (!result.IsSuccess && result.ErrorCode == ErrorCodes.InvalidCredentials)
                {
                    return false;
                }
                return result.IsSuccess;
            }
            catch (Exception ex)
            {
                await LogError(ex, "RejectLinkPhotoAsync()");
                return false;
            }
        }

        public async Task<List<KarmaDesync>> RecalculateKarmaAsync()
        {
            try
            {
                await Initialize();
                ResponseWrapper<List<KarmaDesync>> result = await InvokeHubAsync<List<KarmaDesync>>("RecalculateKarma", new RecalculateKarmaRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
return result.Data ?? [];
            }
            catch (Exception ex)
            {
                await LogError(ex, "RecalculateKarmaAsync()");
                return [];
            }
        }

        public async Task<GuarantorMigrationResult?> MigrateGuarantorDataAsync()
        {
            try
            {
                await Initialize();
                ResponseWrapper<GuarantorMigrationResult> result = await InvokeHubAsync<GuarantorMigrationResult>("MigrateGuarantorData", new MigrateGuarantorDataRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
return result.Data;
            }
            catch (Exception ex)
            {
                await LogError(ex, "MigrateGuarantorDataAsync()");
                return null;
            }
        }


        public async Task<bool> UpdateUserDetailsAsync(UserDetails userDetails)
        {
            try
            {
                await Initialize(); // Ensure the connection is initialized

                // Call the SignalR hub method to update user details by passing the
                // UserDetails object. InvokeHubRawAsync handles the
                // connection-dropped-during-call retry — a direct
                // _hubConnection.InvokeAsync can crash on an inactive connection.
                ResponseWrapper<bool> result = await InvokeHubAsync<bool>(
                    "UpdateUserDetails",
                    new UpdateUserDetailsRequest { LoginToken = _loginGuid, UserDetails = userDetails, ClientVersion = Util.GetCurrentVersion() }
                );
// Only cache the new details when the server actually accepted them.
                if (result.IsSuccess)
                {
                    _currentUser = userDetails;
                    await PersistSessionAsync();
                }

                return result.Data;
            }
            catch (Exception ex)
            {
                await LogError(ex, "Error in UpdateUserDetailsAsync()");
                return false; // Return false if an error occurs
            }
        }

        /// <summary>
        /// Stages an email address change. The confirmation code is emailed to the new
        /// address and is NEVER returned here; this returns only success/failure.
        /// </summary>
        public async Task<ResponseWrapper<bool>> RequestEmailChangeAsync(string newEmail)
        {
            try
            {
                await Initialize();
                return await InvokeHubAsync<bool>("RequestEmailChange", new RequestEmailChangeRequest { LoginToken = _loginGuid, NewEmail = newEmail, ClientVersion = Util.GetCurrentVersion() });
            }
            catch (Exception ex)
            {
                await LogError(ex, "RequestEmailChangeAsync()");
                return ResponseWrapper<bool>.Fail(ex.HResult, ex.Message);
            }
        }

        /// <summary>Confirms a staged email address change using the code sent to the new address.</summary>
        public async Task<ResponseWrapper<bool>> ConfirmEmailChangeAsync(string verificationCode)
        {
            try
            {
                await Initialize();
                return await InvokeHubAsync<bool>("ConfirmEmailChange", new ConfirmEmailChangeRequest { LoginToken = _loginGuid, VerificationCode = verificationCode, ClientVersion = Util.GetCurrentVersion() });
            }
            catch (Exception ex)
            {
                await LogError(ex, "ConfirmEmailChangeAsync()");
                return ResponseWrapper<bool>.Fail(ex.HResult, ex.Message);
            }
        }

        /// <summary>
        /// Soft-deletes the current user's profile and clears the local session.
        /// </summary>
        public async Task<bool> DeleteProfileAsync()
        {
            try
            {
                ResponseWrapper<bool> result = await InvokeHubAsync<bool>(
                    "DeleteProfile",
                    new DeleteProfileRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() }
                );

                if (result.IsSuccess && result.Data)
                {
                    // The server has scrubbed the account and cleared its push token.
                    // Clear the local session and unregister the Web Push subscription
                    // so notifications can never arrive on this device after deletion.
                    _currentUser = null;
                    _loginGuid = null;
                    await _jsRuntime.InvokeVoidAsync("localStorage.removeItem", "loginGuid");
                    await ClearLocalCachesAsync();
                    await _jsRuntime.InvokeVoidAsync("window.unregisterPush");
                    return true;
                }
return false;
            }
            catch (Exception ex)
            {
                await LogError(ex, "Error in DeleteProfileAsync()");
                return false;
            }
        }



        // Method to update the visibility of an image
        public async Task UpdateImageVisibility(int imageId, bool isVisible)
        {
            try
            {
                // Call the SignalR hub method to update image visibility
                var result = await InvokeHubAsync<bool>(
                    "UpdateImageVisibility",
                    new UpdateImageVisibilityRequest { LoginToken = _loginGuid, ImageId = imageId, IsVisible = isVisible, ClientVersion = Util.GetCurrentVersion() });
return;
            }
            catch (Exception ex)
            {
                await LogError(ex, "Error in UpdateImageVisibility()");
            }
        }


        public async Task<bool> UpdateReviewVisibility(int imageId, bool isPublic)
        {
            try
            {
                // Call the SignalR hub method to update the visibility
                var result = await InvokeHubAsync<bool>(
                    "UpdateReviewVisibility",
                    new UpdateReviewVisibilityRequest { LoginToken = _currentUser.LoginToken.ToString(), ImageId = imageId, IsPublic = isPublic, ClientVersion = Util.GetCurrentVersion() }
                );
return result.IsSuccess;
            }
            catch (Exception ex)
            {
                await LogError(ex, "Error in UpdateReviewVisibility()");
                return false;
            }
        }



        public async Task<bool> UpdateImageReview(int imageId, int rating, string review)
        {
            try
            {
                // Call the SignalR hub method to update the rating and review
                var result = await InvokeHubAsync<bool>(
                    "UpdateImageReview",
                    new UpdateImageReviewRequest { LoginToken = _loginGuid, ImageId = imageId, Rating = rating, Review = review, ClientVersion = Util.GetCurrentVersion() }
                );
return result.Data; // Return the response from the SignalR hub
            }
            catch (Exception ex)
            {
                await LogError(ex, "Error in UpdateImageReview()"); // Log any errors
                return false;
            }
        }

        /// <summary>Saves the caller's rating/review of a linked user; false on failure.</summary>
        public async Task<bool> SetConnectionReview(int connectionId, int rating, string review)
        {
            ResponseWrapper<bool> result = await InvokeHubAsync<bool>("SetConnectionReview", new SetConnectionReviewRequest { LoginToken = _loginGuid, ConnectionId = connectionId, Rating = rating, Review = review, ClientVersion = Util.GetCurrentVersion() });
            return result.IsSuccess && result.Data;
        }

        /// <summary>Toggles whether a review about the current user is publicly visible; false on failure.</summary>
        public async Task<bool> SetConnectionReviewVisibility(int connectionId, bool isVisible)
        {
            ResponseWrapper<bool> result = await InvokeHubAsync<bool>("SetConnectionReviewVisibility", new SetConnectionReviewVisibilityRequest { LoginToken = _loginGuid, ConnectionId = connectionId, IsVisible = isVisible, ClientVersion = Util.GetCurrentVersion() });
            return result.IsSuccess && result.Data;
        }



        /// <summary>
        /// Admin action: runs database housekeeping only (rating recompute + ranking clamp).
        /// Never regenerates CompanioNita advice — use AdminRegenerateDailyAdviceLanguageAsync
        /// for that. Failures are prefixed with "Error:" so the admin UI styles them as errors
        /// (previously the failure message was discarded and the UI showed nothing).
        /// </summary>
        public async Task<string> TriggerMaintenanceManually()
        {
            try
            {
                ResponseWrapper<string> result = await InvokeHubAsync<string>("TriggerMaintenanceManually", new TriggerMaintenanceManuallyRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
                return result.IsSuccess ? result.Message : "Error: " + result.Message;
            }
            catch (Exception ex)
            {
                await LogError(ex);
                return "Error: " + ex.Message;
            }
        }


        /// <summary>
        /// Admin regenerates daily advice: a language code rewrites just that column from the
        /// stored outline, while <c>DailyAdviceRecoveryTarget.Outline</c> regenerates the outline
        /// and every language. Recovers whatever the nightly report flagged as failed.
        /// </summary>
        public async Task<ResponseWrapper<string>> AdminRegenerateDailyAdviceLanguageAsync(string selection)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<string>("AdminRegenerateDailyAdviceLanguage", new AdminRegenerateDailyAdviceRequest { LoginToken = _loginGuid, LanguageCode = selection, ClientVersion = Util.GetCurrentVersion() });
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminRegenerateDailyAdviceLanguageAsync()");
                return ResponseWrapper<string>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        public async Task<string> RunTestSuite()
        {
            try
            {
                ResponseWrapper<string> result = await InvokeHubAsync<string>("RunTestSuite", new RunTestSuiteRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
return result.Data;
            }
            catch (Exception ex)
            {
                await LogError(ex);
                return "ERROR: " + ex.Message + ex.StackTrace;
            }
        }
        public async Task<bool> SendAccountCreationEmail(string email)
        {
            // Implement the logic to send the email with a link to complete the profile creation
            // Return true if the email was sent successfully, otherwise return false

            return true;
        }

        public async Task<List<Country>> GetCountries(string continent)
        {
            /*
            Continent codes :
            AF : Africa			geonameId=6255146
            AS : Asia			geonameId=6255147
            EU : Europe			geonameId=6255148
            NA : North America		geonameId=6255149
            OC : Oceania			geonameId=6255151
            SA : South America		geonameId=6255150
            AN : Antarctica			geonameId=6255152
            */

            ResponseWrapper<List<Country>> result = await InvokeHubAsync<List<Country>>("GetCountries", new GetCountriesRequest { Continent = continent, ClientVersion = Util.GetCurrentVersion() });
            return result.Data ?? new List<Country>();
        }
        public async Task<List<City>> GetNearbyCities()
        {
            ResponseWrapper<List<City>> result = await InvokeHubAsync<List<City>>("GetNearbyCities", new GetNearbyCitiesRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
            return result.Data ?? new List<City>();
        }
        public async Task<List<City>> GetCities(string country, string searchTerm)
        {
            ResponseWrapper<List<City>> result = await InvokeHubAsync<List<City>>("GetCities", new GetCitiesRequest { Country = country, SearchTerm = searchTerm, ClientVersion = Util.GetCurrentVersion() });
            return result.Data ?? new List<City>();
        }
        public async Task<City> GetCity(int geonameid)
        {
            ResponseWrapper<City> result = await InvokeHubAsync<City>("GetCity", new GetCityRequest { LoginToken = _loginGuid, Geonameid = geonameid, ClientVersion = Util.GetCurrentVersion() });
            return result.Data;
        }
        public async Task<List<City>> GetNearestCities(double latitude, double longitude)
        {
            ResponseWrapper<List<City>> result = await InvokeHubAsync<List<City>>("GetNearestCities", new GetNearestCitiesRequest { LoginToken = _loginGuid, Latitude = latitude, Longitude = longitude, ClientVersion = Util.GetCurrentVersion() });
            return result.Data ?? new List<City>();
        }
        public async Task<CheckEmailResult> CheckEmailExists(string email)
        {
            try
            {
                await Initialize();
                ResponseWrapper<CheckEmailResult> result = await InvokeHubAsync<CheckEmailResult>("CheckEmailExists", new CheckEmailExistsRequest { Email = email, ClientVersion = Util.GetCurrentVersion() });
                return result.Data;
            }
            catch (Exception ex)
            {
                await LogError(ex, "CheckEmailExists()");
                CheckEmailResult result = new CheckEmailResult();
                result.emailExists = false;
                result.oauthRequired = false;
                return result;
            }
        }

        public async Task<bool> CreateNewUser(string email, string password)
        {
            try
            {
                await Initialize();
                ResponseWrapper<bool> result = await InvokeHubAsync<bool>("CreateNewUser", new CreateNewUserRequest { Email = email, Password = password, ClientVersion = Util.GetCurrentVersion() });
                return result.Data;
            }
            catch (Exception ex)
            {
                await LogError(ex, "CreateNewUser()");
                return false;
            }
        }

        public async Task<ResponseWrapper<bool>> UnsubscribeFromEmails(string token)
        {
            try
            {
                await Initialize();
                ResponseWrapper<bool> result = await InvokeHubAsync<bool>("UnsubscribeFromEmails", new UnsubscribeFromEmailsRequest { Token = token, ClientVersion = Util.GetCurrentVersion() });
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "UnsubscribeFromEmails()");
                return ResponseWrapper<bool>.Fail(ErrorCodes.UnknownError, "Something went wrong. Please try the link in the email again.");
            }
        }


        public async Task<bool> SendFeedback(string feedbackText)
        {
            try
            {
                await Initialize(); // Ensure the connection is initialized
                string debugInfo = await BuildFeedbackDebugInfo();
                return await InvokeHubVoidAsync("ReceiveFeedback", new ReceiveFeedbackRequest { LoginToken = _loginGuid, FeedbackText = feedbackText, FeedbackDebugInfo = debugInfo, ClientVersion = Util.GetCurrentVersion() });
            }
            catch (Exception ex)
            {
                await LogError(ex, "SendFeedback");
                return false;
            }
        }

        /// <summary>
        /// Builds a diagnostics block (browser/platform/device/version/route state)
        /// that is appended to user feedback emails so issues can be triaged from the
        /// inbox without needing to ask the user for their environment.
        /// </summary>
        private async Task<string> BuildFeedbackDebugInfo()
        {
            await EnsureClientInfoAsync();

            var sb = new StringBuilder();
            sb.AppendLine("--- CLIENT DEBUG INFO ---");
            if (!string.IsNullOrWhiteSpace(_clientInfo))
            {
                sb.AppendLine(_clientInfo);
            }
            sb.AppendLine($"ClientVersion: {Util.GetCurrentVersion()}");
            sb.AppendLine($"ServerVersion: {_currentVersion ?? "unknown"}");
            sb.AppendLine($"NavigationUri: {SafeNavigationUri(_navigationManager.Uri)}");
            sb.AppendLine($"LoginGuidPresent: {!string.IsNullOrWhiteSpace(_loginGuid)}");
            sb.AppendLine($"HasUser: {_currentUser != null}");
            sb.AppendLine($"UserId: {_currentUser?.UserId.ToString() ?? "not-logged-in"}");
            sb.AppendLine($"Email: {(string.IsNullOrWhiteSpace(_currentUser?.Email) ? "not-logged-in" : _currentUser.Email)}");
            sb.AppendLine($"HubState: {_hubConnection?.State}");
            sb.AppendLine($"HubConnectionId: {_hubConnection?.ConnectionId ?? "null"}");
            sb.AppendLine($"TimestampLocal: {DateTime.Now:O}");
            sb.AppendLine($"TimestampUtc: {DateTime.UtcNow:O} (Vancouver: {Util.FormatVancouverTime(DateTime.UtcNow)})");
            return sb.ToString();
        }

        public async Task<ResponseWrapper<UserDetails>> LoginWithGoogle(string code, string code_verifier, string redirect_uri)
        {
            try
            {
                await Initialize(); // Ensure the SignalR connection is initialized

                // Call the SignalR hub method to log in with Google.
                // Like Login(), the login flows opt OUT of RequestLoginOnInvalidCredentials:
                // a failed OAuth exchange is NOT a dead session, and letting the shared path
                // raise the login popup here would silently replace the provider callback
                // page (and its error card) with the entry/login UI — the exact
                // "spinner, then poof back at the entry page, no error anywhere" failure.
                ResponseWrapper<UserDetails> result = await InvokeHubAsync<UserDetails>("LoginWithGoogle", new LoginWithGoogleRequest { Code = code, CodeVerifier = code_verifier, RedirectUri = redirect_uri, ClientVersion = Util.GetCurrentVersion() }, HubInvokeOptions.LogFailures | HubInvokeOptions.PromptUpdateOnUpgradeRequired);
                await DoLogin(result);
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "LoginWithGoogle()");
                return ResponseWrapper<UserDetails>.Fail(ex.HResult, ex.Message);
            }
        }

        public async Task<ResponseWrapper<UserDetails>> LoginWithApple(string code, string redirect_uri, string? firstName, string? lastName, string? emailHandoff)
        {
            try
            {
                await Initialize();

                // Login flows opt OUT of RequestLoginOnInvalidCredentials (see LoginWithGoogle):
                // a failed exchange must surface on the provider callback page, not eject the
                // user to the entry/login UI with the failure swallowed.
                ResponseWrapper<UserDetails> result = await InvokeHubAsync<UserDetails>(
                    "LoginWithApple",
                    new LoginWithAppleRequest { Code = code, RedirectUri = redirect_uri, FirstName = firstName, LastName = lastName, EmailHandoff = emailHandoff, ClientVersion = Util.GetCurrentVersion() },
                    HubInvokeOptions.LogFailures | HubInvokeOptions.PromptUpdateOnUpgradeRequired);
                await DoLogin(result);
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "LoginWithApple()");
                return ResponseWrapper<UserDetails>.Fail(ex.HResult, ex.Message);
            }
        }

        public async Task<ResponseWrapper<UserDetails>> LoginWithFacebook(string code, string code_verifier, string redirect_uri)
        {
            try
            {
                await Initialize();

                // Login flows opt OUT of RequestLoginOnInvalidCredentials (see LoginWithGoogle):
                // a failed exchange must surface on the provider callback page, not eject the
                // user to the entry/login UI with the failure swallowed.
                ResponseWrapper<UserDetails> result = await InvokeHubAsync<UserDetails>("LoginWithFacebook", new LoginWithFacebookRequest { Code = code, CodeVerifier = code_verifier, RedirectUri = redirect_uri, ClientVersion = Util.GetCurrentVersion() }, HubInvokeOptions.LogFailures | HubInvokeOptions.PromptUpdateOnUpgradeRequired);
                await DoLogin(result);
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "LoginWithFacebook()");
                return ResponseWrapper<UserDetails>.Fail(ex.HResult, ex.Message);
            }
        }

        public async Task<ResponseWrapper<UserDetails>> LoginWithTwitter(string code, string code_verifier, string redirect_uri)
        {
            try
            {
                await Initialize();

                // Login flows opt OUT of RequestLoginOnInvalidCredentials (see LoginWithGoogle):
                // a failed exchange must surface on the provider callback page, not eject the
                // user to the entry/login UI with the failure swallowed.
                ResponseWrapper<UserDetails> result = await InvokeHubAsync<UserDetails>("LoginWithTwitter", new LoginWithTwitterRequest { Code = code, CodeVerifier = code_verifier, RedirectUri = redirect_uri, ClientVersion = Util.GetCurrentVersion() }, HubInvokeOptions.LogFailures | HubInvokeOptions.PromptUpdateOnUpgradeRequired);
                await DoLogin(result);
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "LoginWithTwitter()");
                return ResponseWrapper<UserDetails>.Fail(ex.HResult, ex.Message);
            }
        }

        public async Task<ResponseWrapper<UserDetails>> LoginWithMicrosoft(string code, string code_verifier, string redirect_uri)
        {
            try
            {
                await Initialize();

                // Login flows opt OUT of RequestLoginOnInvalidCredentials (see LoginWithGoogle):
                // a failed exchange must surface on the provider callback page, not eject the
                // user to the entry/login UI with the failure swallowed.
                ResponseWrapper<UserDetails> result = await InvokeHubAsync<UserDetails>("LoginWithMicrosoft", new LoginWithMicrosoftRequest { Code = code, CodeVerifier = code_verifier, RedirectUri = redirect_uri, ClientVersion = Util.GetCurrentVersion() }, HubInvokeOptions.LogFailures | HubInvokeOptions.PromptUpdateOnUpgradeRequired);
                await DoLogin(result);
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "LoginWithMicrosoft()");
                return ResponseWrapper<UserDetails>.Fail(ex.HResult, ex.Message);
            }
        }

        public async Task<ResponseWrapper<OAuthConfig>> GetOAuthConfig()
        {
            // InvokeHubAsync retries connection drops and treats timeouts/network
            // failures as soft failures, so transient reconnects don't spam the log.
            return await InvokeHubAsync<OAuthConfig>("GetOAuthConfig", new GetOAuthConfigRequest { ClientVersion = Util.GetCurrentVersion() });
        }


        // =============================================
        // Admin Profile Moderation Methods
        // =============================================

        /// <summary>
        /// Retrieves a paginated list of profiles for admin triage.
        /// Sorted by unresolved report count (most first). Supports optional search by name, email, or user ID.
        /// </summary>
        public async Task<ResponseWrapper<List<UserDetails>>> AdminGetFlaggedProfilesAsync(int offset, int count, string? searchTerm = null)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<List<UserDetails>>("AdminGetFlaggedProfiles", new AdminGetFlaggedProfilesRequest { LoginToken = _loginGuid, Offset = offset, Count = count, SearchTerm = searchTerm, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminGetFlaggedProfilesAsync()");
                return ResponseWrapper<List<UserDetails>>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Retrieves full profile details and photos for admin audit.
        /// </summary>
        public async Task<ResponseWrapper<UserDetails>> AdminGetProfileForAuditAsync(int userId)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<UserDetails>("AdminGetProfileForAudit", new AdminGetProfileForAuditRequest { LoginToken = _loginGuid, UserId = userId, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminGetProfileForAuditAsync()");
                return ResponseWrapper<UserDetails>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Admin updates a user's profile fields via the existing UpdateUserDetails flow.
        /// userDetails.UserId identifies the target user.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminUpdateProfileAsync(UserDetails userDetails)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<bool>("AdminUpdateProfile", new AdminUpdateProfileRequest { LoginToken = _loginGuid, UserDetails = userDetails, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminUpdateProfileAsync()");
                return ResponseWrapper<bool>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Admin updates account-level attributes (subscription expiry, admin status,
        /// verification, mute state, optional password) for a target user.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminUpdateUserAttributesAsync(AdminUserAttributes attributes)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<bool>("AdminUpdateUserAttributes", new AdminUpdateUserAttributesRequest { LoginToken = _loginGuid, Attributes = attributes, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminUpdateUserAttributesAsync()");
                return ResponseWrapper<bool>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Retrieves aggregated site-wide statistics for the admin dashboard.
        /// </summary>
        public async Task<ResponseWrapper<SiteStats>> AdminGetSiteStatsAsync()
        {
            try
            {
                var result = await InvokeHubAsync<SiteStats>("AdminGetSiteStats", new AdminGetSiteStatsRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminGetSiteStatsAsync()");
                return ResponseWrapper<SiteStats>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Retrieves outbound email queue rows for the admin Email Queue view.
        /// </summary>
        public async Task<ResponseWrapper<List<QueuedEmailInfo>>> AdminGetEmailQueueAsync(int? kind = null, int? status = null, int limit = 50, long? beforeEmailId = null)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<List<QueuedEmailInfo>>("AdminGetEmailQueue", new AdminGetEmailQueueRequest { LoginToken = _loginGuid, Kind = kind, Status = status, Limit = limit, BeforeEmailId = beforeEmailId, ClientVersion = Util.GetCurrentVersion() });
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminGetEmailQueueAsync()");
                return ResponseWrapper<List<QueuedEmailInfo>>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Admin deletes a photo from a user's profile.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminDeletePhotoAsync(int userId, int imageId)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<bool>("AdminDeletePhoto", new AdminDeletePhotoRequest { LoginToken = _loginGuid, UserId = userId, ImageId = imageId, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminDeletePhotoAsync()");
                return ResponseWrapper<bool>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Returns the event badges awarded to a user.
        /// </summary>
        public async Task<ResponseWrapper<List<EventBadge>>> GetUserBadgesAsync(int targetUserId)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<List<EventBadge>>("GetUserBadges", new GetUserBadgesRequest { LoginToken = _loginGuid, TargetUserId = targetUserId, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "GetUserBadgesAsync()");
                return ResponseWrapper<List<EventBadge>>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Returns all event badge definitions for the admin badge editor.
        /// </summary>
        public async Task<ResponseWrapper<List<EventBadge>>> AdminListEventBadgesAsync()
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<List<EventBadge>>("AdminListEventBadges", new AdminListEventBadgesRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminListEventBadgesAsync()");
                return ResponseWrapper<List<EventBadge>>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Admin awards an event badge to a user.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminAwardEventBadgeAsync(int targetUserId, int badgeId)
        {
            return await AdminSetEventBadgeAsync(targetUserId, badgeId, award: true);
        }

        /// <summary>
        /// Admin revokes an event badge from a user.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminRevokeEventBadgeAsync(int targetUserId, int badgeId)
        {
            return await AdminSetEventBadgeAsync(targetUserId, badgeId, award: false);
        }

        private async Task<ResponseWrapper<bool>> AdminSetEventBadgeAsync(int targetUserId, int badgeId, bool award)
        {
            try
            {
                await Initialize();
                var method = award ? "AdminAwardEventBadge" : "AdminRevokeEventBadge";
                var result = award
                    ? await InvokeHubAsync<bool>(method, new AdminAwardEventBadgeRequest { LoginToken = _loginGuid, TargetUserId = targetUserId, BadgeId = badgeId, ClientVersion = Util.GetCurrentVersion() })
                    : await InvokeHubAsync<bool>(method, new AdminRevokeEventBadgeRequest { LoginToken = _loginGuid, TargetUserId = targetUserId, BadgeId = badgeId, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, award ? "AdminAwardEventBadgeAsync()" : "AdminRevokeEventBadgeAsync()");
                return ResponseWrapper<bool>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Admin creates a new event badge definition. Returns the new badge id.
        /// </summary>
        public async Task<ResponseWrapper<int>> AdminCreateEventBadgeAsync(EventBadge badge)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<int>("AdminCreateEventBadge", new AdminCreateEventBadgeRequest
                {
                    LoginToken = _loginGuid,
                    Name = badge.Name,
                    Description = badge.Description,
                    Icon = badge.Icon,
                    IconType = badge.IconType,
                    IconImageGuid = badge.IconImageGuid,
                    IsVisible = badge.IsVisible,
                    SearchWeight = badge.SearchWeight,
                    IsSearchFilter = badge.IsSearchFilter,
                    TransferMode = badge.TransferMode,
                    ClientVersion = Util.GetCurrentVersion()
                });
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminCreateEventBadgeAsync()");
                return ResponseWrapper<int>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Admin updates an event badge definition.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminUpdateEventBadgeAsync(EventBadge badge)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<bool>("AdminUpdateEventBadge", new AdminUpdateEventBadgeRequest
                {
                    LoginToken = _loginGuid,
                    BadgeId = badge.BadgeId,
                    Name = badge.Name,
                    Description = badge.Description,
                    Icon = badge.Icon,
                    IconType = badge.IconType,
                    IconImageGuid = badge.IconImageGuid,
                    IsActive = badge.IsActive,
                    IsVisible = badge.IsVisible,
                    SearchWeight = badge.SearchWeight,
                    IsSearchFilter = badge.IsSearchFilter,
                    TransferMode = badge.TransferMode,
                    ClientVersion = Util.GetCurrentVersion()
                });
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminUpdateEventBadgeAsync()");
                return ResponseWrapper<bool>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Admin hard-deletes an event badge and all of its awards.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminDeleteEventBadgeAsync(int badgeId)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<bool>("AdminDeleteEventBadge", new AdminDeleteEventBadgeRequest
                {
                    LoginToken = _loginGuid,
                    BadgeId = badgeId,
                    ClientVersion = Util.GetCurrentVersion()
                });
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminDeleteEventBadgeAsync()");
                return ResponseWrapper<bool>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Admin mints an admin-origin badge QR (redeeming it awards a fresh instance).
        /// </summary>
        public async Task<ResponseWrapper<string>> AdminCreateEventBadgeQrAsync(int badgeId)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<string>("AdminCreateEventBadgeQr", new AdminCreateEventBadgeQrRequest
                {
                    LoginToken = _loginGuid,
                    BadgeId = badgeId,
                    ClientVersion = Util.GetCurrentVersion()
                });
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminCreateEventBadgeQrAsync()");
                return ResponseWrapper<string>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Mints a propagation QR for a badge the caller currently holds.
        /// </summary>
        public async Task<ResponseWrapper<string>> CreateEventBadgeTransferQrAsync(int badgeId)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<string>("CreateEventBadgeTransferQr", new CreateEventBadgeTransferQrRequest
                {
                    LoginToken = _loginGuid,
                    BadgeId = badgeId,
                    ClientVersion = Util.GetCurrentVersion()
                });
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "CreateEventBadgeTransferQrAsync()");
                return ResponseWrapper<string>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Redeems a signed badge QR into an award, copy, or move.
        /// </summary>
        public async Task<ResponseWrapper<EventBadgeRedeemResult>> RedeemEventBadgeQrAsync(string code)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<EventBadgeRedeemResult>("RedeemEventBadgeQr", new RedeemEventBadgeQrRequest
                {
                    LoginToken = _loginGuid,
                    Code = code,
                    ClientVersion = Util.GetCurrentVersion()
                });
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "RedeemEventBadgeQrAsync()");
                return ResponseWrapper<EventBadgeRedeemResult>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Returns the badges offered as "must have" filters in find-companion search.
        /// </summary>
        public async Task<ResponseWrapper<List<EventBadge>>> GetSearchFilterBadgesAsync()
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<List<EventBadge>>("GetSearchFilterBadges", new GetSearchFilterBadgesRequest
                {
                    LoginToken = _loginGuid,
                    ClientVersion = Util.GetCurrentVersion()
                });
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "GetSearchFilterBadgesAsync()");
                return ResponseWrapper<List<EventBadge>>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Returns the propagation tree of a badge (admin only).
        /// </summary>
        public async Task<ResponseWrapper<List<BadgeTreeNode>>> GetBadgeTreeAsync(int badgeId, int? rootUserId = null)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<List<BadgeTreeNode>>("GetBadgeTree", new GetBadgeTreeRequest
                {
                    LoginToken = _loginGuid,
                    BadgeId = badgeId,
                    RootUserId = rootUserId,
                    ClientVersion = Util.GetCurrentVersion()
                });
                return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "GetBadgeTreeAsync()");
                return ResponseWrapper<List<BadgeTreeNode>>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Admin sends a broadcast notification or a targeted notification to one user.
        /// </summary>
        public async Task<ResponseWrapper<BroadcastResult>> AdminSendBroadcastNotificationAsync(string title, string body, string? url, string? targetEmail = null)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<BroadcastResult>("AdminSendBroadcastNotification", new AdminSendBroadcastNotificationRequest { LoginToken = _loginGuid, Title = title, Body = body, Url = url, TargetEmail = targetEmail, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminSendBroadcastNotificationAsync()");
                return ResponseWrapper<BroadcastResult>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Finds Azure blobs with no matching cn_images record (orphaned images).
        /// </summary>
        public async Task<ResponseWrapper<List<OrphanedImage>>> AdminFindOrphanedImagesAsync()
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<List<OrphanedImage>>("AdminFindOrphanedImages", new AdminFindOrphanedImagesRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminFindOrphanedImagesAsync()");
                return ResponseWrapper<List<OrphanedImage>>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Deletes the confirmed list of orphaned blobs from Azure storage.
        /// </summary>
        public async Task<ResponseWrapper<int>> AdminDeleteOrphanedImagesAsync(List<Guid> imageGuids)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<int>("AdminDeleteOrphanedImages", new AdminDeleteOrphanedImagesRequest { LoginToken = _loginGuid, ImageGuids = imageGuids, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminDeleteOrphanedImagesAsync()");
                return ResponseWrapper<int>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Admin dismisses a profile from the triage queue.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminDismissProfileAsync(int userId)
        {
            try
            {
                var result = await InvokeHubAsync<bool>("AdminDismissProfile", new AdminDismissProfileRequest { LoginToken = _loginGuid, UserId = userId, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminDismissProfileAsync()");
                return ResponseWrapper<bool>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Admin soft-deletes a target user's account.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminDeleteProfileAsync(int userId)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<bool>("AdminDeleteProfile", new AdminDeleteProfileRequest { LoginToken = _loginGuid, UserId = userId, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminDeleteProfileAsync()");
                return ResponseWrapper<bool>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Admin checks a single photo for compliance without deleting it.
        /// </summary>
        public async Task<ResponseWrapper<string>> AdminCheckPhotoAsync(Guid imageGuid)
        {
            try
            {
                var result = await InvokeHubAsync<string>("AdminCheckPhoto", new AdminCheckPhotoRequest { LoginToken = _loginGuid, ImageGuid = imageGuid, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminCheckPhotoAsync()");
                return ResponseWrapper<string>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Streams progress of a bulk photo compliance scan. Calls onProgress with JSON status updates.
        /// Returns when the stream completes or is cancelled.
        /// </summary>
        public async Task AdminCheckAllPhotosAsync(Action<string> onProgress, CancellationToken cancellationToken)
        {
            try
            {
                await Initialize();
                await foreach (string update in _hubConnection.StreamAsync<string>(
                    "AdminCheckAllPhotos", new AdminCheckAllPhotosRequest { LoginToken = _loginGuid, ClientVersion = Util.GetCurrentVersion() }, cancellationToken))
                {
                    onProgress(update);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when user cancels
            }
            catch (Exception ex)
            {
                // Backgrounding the PWA (or a network blip) mid-scan drops the transport;
                // the stream cannot resume and automatic reconnect handles the connection
                // itself. That is expected user behavior, not an error — keep the UI
                // informed but don't report it to the server error pipeline.
                if (!IsExpectedConnectionDrop(ex))
                {
                    await LogError(ex, "AdminCheckAllPhotosAsync()");
                }
                onProgress($"{{\"error\":\"{ex.Message}\"}}");
            }
        }

        /// <summary>
        /// Classifies a single user on the 0-5 scam/spam/fake scale (admin only).
        /// Honors the once-per-24h cap server-side.
        /// </summary>
        public async Task<ResponseWrapper<ScamClassification>> AdminClassifyUserAsync(int? userId, string? email = null)
        {
            try
            {
                await Initialize();
                var result = await InvokeHubAsync<ScamClassification>("AdminClassifyUser", new AdminClassifyUserRequest { LoginToken = _loginGuid, UserId = userId, Email = email, ClientVersion = Util.GetCurrentVersion() });
return result;
            }
            catch (Exception ex)
            {
                await LogError(ex, "AdminClassifyUserAsync()");
                return ResponseWrapper<ScamClassification>.Fail(ErrorCodes.UnknownError, ex.Message);
            }
        }

        /// <summary>
        /// Streams a bulk scam-classification scan (admin only). Calls onProgress with JSON status
        /// updates and returns when the stream completes or is cancelled. Mirrors AdminCheckAllPhotosAsync.
        /// </summary>
        public async Task AdminClassifyUsersAsync(Action<string> onProgress, List<int>? userIds = null, string? email = null, string? searchTerm = null, int maxCount = 50, CancellationToken cancellationToken = default)
        {
            try
            {
                await Initialize();
                await foreach (string update in _hubConnection.StreamAsync<string>(
                    "AdminClassifyUsers", new AdminClassifyUsersRequest { LoginToken = _loginGuid, UserIds = userIds, Email = email, SearchTerm = searchTerm, MaxCount = maxCount, ClientVersion = Util.GetCurrentVersion() }, cancellationToken))
                {
                    onProgress(update);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when the user cancels
            }
            catch (Exception ex)
            {
                // Backgrounding the PWA (or a network blip) mid-scan drops the transport;
                // the stream cannot resume and automatic reconnect handles the connection
                // itself. That is expected user behavior, not an error — keep the UI
                // informed but don't report it to the server error pipeline.
                if (!IsExpectedConnectionDrop(ex))
                {
                    await LogError(ex, "AdminClassifyUsersAsync()");
                }
                onProgress($"{{\"error\":\"{ex.Message}\"}}");
            }
        }

    }
}
