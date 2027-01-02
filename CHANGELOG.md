# CompanioNation — Core changelog

Client (`CompanioNationPWA`), shared library (`CompanioNation.Shared`), and the open-source
pieces of the product. Server/database/infrastructure changes are recorded in
`Services\CHANGELOG.md`.

**Why this file exists:** when something breaks, the first question is "what changed
recently?" — and the second is "how do I check that it still works?". A commit subject
answers neither. Every entry here answers both, so a regression can be narrowed to a few
candidates instead of a whole release.

## How to add an entry

Write the entry **in the same change that makes it**, before you commit. Add it under
`## Unreleased`, newest first, using one of these headings:

- `Added` — new feature
- `Changed` — behaviour change to something that already worked
- `Fixed` — a bug fix
- `Removed` — something deliberately taken out (say why, and what replaces it)
- `Security` — auth, tokens, permissions, CSP, secrets

Every entry carries the fields that make it actionable:

| Field | Why it matters |
|---|---|
| `Verify:` | exactly how to confirm it works — test name, URL, or click path. This is what makes a change testable instead of "it seemed fine". |
| `Risk:` | what else shares the code path, so you know what to re-check if it breaks |
| `Files:` | the paths touched, so a bisect or revert is obvious |
| `Commit:` | short hash, filled in when committed (write `pending` if not yet committed) |

Rules:

- **A behaviour change with no `Verify:` line is not finished.** If it cannot be verified,
  say so explicitly and why.
- **Never delete or rewrite history.** Corrections get a new entry that points at the old one.
- **Never record secrets, tokens, connection strings, or customer data** — describe the change.
- On release, `## Unreleased` is retitled to the deployed build stamp (`yy.M.d.H`, UTC) and a
  fresh empty `## Unreleased` is added on top. The stamp is the same literal baked into the
  `cn_db_version` view and returned by `GetCurrentVersion`, so a changelog section can be
  matched to a deployed build.

---

## Unreleased

### Fixed - "Open notification settings" can no longer silently do nothing

The Android TWA branch of `window.cnOpenNotificationSettings` navigated to an `intent://` URL, which a Trusted Web Activity blocks ("Navigation is blocked"), so the button silently did nothing. The hand-off now uses the wrapper's own custom scheme (`companionation://open-notification-settings`), handled by the new `OpenNotificationSettingsActivity` in the Bubblewrap app (declared in the Android manifest and re-applied on every build by `Ensure-NotificationSettingsHandler` in both Bubblewrap build scripts so it survives project regeneration). The hand-off runs synchronously in the button `onclick` so the TWA custom-scheme navigation keeps its user activation (an async Blazor round-trip can drop the gesture). The TWA referrer is remembered in `sessionStorage` so a reload inside the TWA keeps the TWA detection. `window.cnOpenNotificationSettings` always returns `{ ok, platform, reason? }` and reports a failure back through `cnSettingsDotNet` to a `[JSInvokable]` handler that shows the localized fallback instructions (`Settings_NotificationsOpenSettingsFailed`, all six cultures) and logs a client error through `SignalRClient.LogError` — a click never silently does nothing. The web shell keeps showing the browser instructions instead of a dead button. Supersedes the TWA intent part of "notification settings link on web, Android TWA and iOS" below. The Bubblewrap version was bumped to 16 (a new Play upload is required for the custom-scheme handler to exist on devices).

- **Verify:** `node CompanioNationPWA.Tests/Js/notification-settings.test.js` (22 checks); Services UI test `settings.spec.ts` "denied notifications on the web show browser instructions instead of a dead button"; `gradlew :app:assembleRelease` produces a version-16 APK whose binary manifest and dex contain `OpenNotificationSettingsActivity` with the `companionation://open-notification-settings` VIEW/BROWSABLE filter; on a rebuilt Android app, Settings -> Open notification settings opens the app's notification settings.
- **Risk:** the Settings notifications section and the Bubblewrap Android manifest/activity. The TWA hand-off needs a new Android build installed; until then the old app has no handler for the custom scheme.
- **Files:** `CompanioNationPWA\wwwroot\pwa-install.js`, `CompanioNationPWA\Pages\Settings.razor`, `CompanioNationPWA\Resources\Pages\Settings*.resx`, `CompanioNationPWA.Tests\Js\notification-settings.test.js`, `Bubblewrap\app\src\main\java\com\companionation\app\OpenNotificationSettingsActivity.java`, `Bubblewrap\app\src\main\AndroidManifest.xml`, `Bubblewrap\Staging\app\src\main\...`, `Bubblewrap\BUILD-ANDROID-APP.ps1`, `Bubblewrap\BUILD-ANDROID-APP-STAGING.ps1`; Services `UiTests\app-tests\settings.spec.ts`.
- **Commit:** pending

### Database - browse lists include places with no companions (DACPAC changed)

`cn_browse_countries`, `cn_browse_provinces` and `cn_browse_cities` now list every country, region and city from `cn_geonames_*` with a `profile_count` (0 when nobody is there) instead of only places that already have a searchable profile. Without this the browse hierarchy never linked to an empty city, so the nearby-companions fallback on `/s/browse/{country}/{admin1}/{geonameid}` was unreachable from browsing. Cities are ordered by companion count desc, then population desc, then name; regions and countries stay alphabetical. The result shape is unchanged, so an older schema simply keeps the old behaviour during the swap window (no version gate needed). Expand-only: no existing object changed. DACPAC changed; staging must be republished before the empty-city links appear. See the Services changelog entry for the UI test changes.

- `Verify:` build `Core\CompanioNationDB\CompanioNationDB.csproj` (publishes to LocalDB); `EXEC cn_browse_cities 'NL', '07'` returns all 167 North Holland cities (Amsterdam with `profile_count = 1` first, then cities with 0); Services UI test `public-pages.spec.ts` "an empty city page falls back to companions nearby" (asserts `/s/browse/US/AZ/` lists Phoenix with 0 companions) and "browse country, province, city and profile pages render server-side and missing pages are handled" (asserts Los Angeles is listed with 0 companions).
- `Risk:` the browse list pages and their 15-minute in-memory cache; large regions (e.g. England, 4,622 cities) now render a much longer city list. Profile eligibility is unchanged.
- `Files:` `CompanioNationDB\dbo\Stored Procedures\cn_browse_countries.sql`, `CompanioNationDB\dbo\Stored Procedures\cn_browse_provinces.sql`, `CompanioNationDB\dbo\Stored Procedures\cn_browse_cities.sql`.
- `Commit:` pending

### Changed - service worker serves the cached build until the user taps Refresh

`service-worker.published.js` served framework boot files (`blazor.web.js` / `blazor.boot.json`)
and root behavioral scripts (`pwa-install.js`, `/js/*.js`) NETWORK-FIRST, so after a deploy a
returning user's first load fetched the NEW boot manifest, cache-missed every new fingerprinted
`.wasm`/`.dll`, and re-downloaded the whole build — the "loads forever, then shows the refresh
toast" behaviour. They are now CACHE-FIRST: a returning user boots the previous build instantly
from the offline cache, the app detects the new version (via the per-build
`/* Manifest version: … */` stamp in `service-worker.js` → waiting worker → toast), and the new
build downloads only after the user taps Refresh (which `skipWaiting`s the worker). A partial
cache is covered by the existing stale-boot guard in `wwwroot/index.html` (clears caches and
reloads once). Fingerprinted `.wasm`/`.dll` were already cache-first and are unchanged.

- **Verify:** `node CompanioNationPWA.Tests/Js/pwa-update-flow.test.js` (23 checks, incl. "cache-first serves the cached copy of a stable-named script"). Manually: deploy a new build, reopen the app in an already-visited browser — it loads fast (cached), shows the toast, and downloads the new build only after Refresh.
- **Risk:** the whole PWA update path. Boot files and stable scripts are now served from the offline cache, so a new build reaches users only after they tap Refresh; the `index.html` stale-boot guard is the safety net for a partial cache.
- **Files:** `CompanioNationPWA\wwwroot\service-worker.published.js`, `CompanioNationPWA.Tests\Js\pwa-update-flow.test.js`.
- **Commit:** pending

### Fixed - collocated module fetches retry once, and iOS/Firefox wording is version-skew, not an error email

Two things changed for failed collocated JS module imports:

1. **Retry before reporting.** `JsInteropExtensions.ImportModuleAsync` now retries the
   `import()` once with a cache-busting specifier (`?_importretry=<unix-ms>`) before it reports
   anything. WebKit (every iOS browser) caches a REJECTED `import()` promise for the exact URL,
   so a same-URL retry fails instantly even after the network recovered; the cache-busted
   retry re-attempts the fetch and recovers a transient blip with no toast and no report.
   Bounded to a single retry, so a real 404 / deploy-skew still surfaces and raises the update
   prompt.
2. **Classify the remaining failures as skew, not errors.** `IsStaleAssetJsMessage` recognised
   only Chromium's wording for a failed module import (`"Failed to fetch dynamically imported
   module"`). Every iOS browser (all WebKit) words the same failure as
   `"Importing a module script failed."` and Firefox as `"error loading dynamically imported
   module"`. The classifier now matches all three — the same set `wwwroot/index.html`'s
   stale-boot guard already uses — so a failure that survives the retry raises the
   update-available prompt and writes one `LogInfo` breadcrumb instead of emailing the
   developer.

Motivated by the 2026-12-31 production report from an iPhone (iOS Chrome/WebKit) whose
`/Components/ShadowDomElement.razor.js` import failed; App Insights shows the server served
that module with HTTP 200 (62× 200 / 3× 304 / 0× 404 over 7 days, and a `200` ~180 ms after
the client reported the failure), so the fetch failed client-side on a flaky mobile network.
The same entry was also re-sent at 01:26:31 by the next connect's flush (at-least-once ack
after a lost completion), which is expected buffering behaviour, not a second failure.

- **Verify:** `VersionSkewReportingTests.WhenDynamicModuleImportFailsInWebKitOrFirefoxThenItIsVersionSkew`, `VersionSkewReportingTests.WhenWebKitModuleImportFailureIsOnlyInAdditionalInfoThenItIsVersionSkew` (plus the existing `VersionSkewReportingTests` cases). The retry path is exercised in a running app by forcing a dropped network and watching the module load on the cache-busted second attempt (no toast).
- **Risk:** the retry adds one extra `import()` only in the failure case (rare) and a query-string variant of the same static file, which the service worker/static handler serves normally. Every `LogError` report whose message/exception/additional info contains any of the three engine wordings is downgraded to a breadcrumb + toast; other JS interop failures are unchanged, and `ImportModuleAsync` still returns `null` (after one retry) so components degrade as before.
- **Files:** `CompanioNationPWA\JsInteropExtensions.cs`, `CompanioNationPWA\CompanioNationSignalRClient.cs`, `CompanioNationPWA.Tests\VersionSkewReportingTests.cs`.
- **Commit:** pending

### Fixed - first load of a new build no longer shows a pointless refresh toast

The connect handshake raised the "new version available — refresh" toast whenever the
server's version differed from the value stored in `localStorage["_currentVersion"]` by the
previous visit. The first load after a deploy has already downloaded and booted the new build
(framework boot files and fingerprinted `_framework` assets are network-first), so that
stored value is merely older: the toast fired immediately after the slow first load of the
new version, and again after a refresh prompted by a `ClientUpgradeRequired` result, which
never ran the handshake that updates the stored value. The prompt is now driven only by
`IsClientStaleForServerVersion` — the running client bundle's version vs. the server's — the
one condition a refresh can actually fix.

The service worker's same-origin cache-miss fetch now uses `cache: 'default'` instead of
forcing `no-cache`, so the reloaded build after an update is served from the browser's HTTP
cache for `immutable` fingerprinted assets instead of one revalidation round trip per asset.
Stable-named assets are served `Cache-Control: no-cache` by the host and still revalidate.

- `Verify:` `dotnet test --filter-class "*VersionSkewReportingTests*"` (new cases
  `WhenTheRunningClientIsAlreadyTheServerVersionThenItIsNotStale`,
  `WhenServerVersionDiffersFromTheRunningClientVersionThenTheClientIsStale`,
  `WhenTheServerVersionIsUnknownThenTheClientIsNotStale`); `node
  CompanioNationPWA.Tests/Js/pwa-update-flow.test.js` and `pwa-update-browser.test.js`;
  manually, deploy a new build, load the app once — it boots the new build with no update toast.
- `Risk:` the handshake's version bookkeeping and the service worker's cache-miss network
  path; `ClientUpgradeRequired` / `_versionMismatch` skew handling and the update toast for a
  genuinely stale tab are unchanged.
- `Files:` `CompanioNationPWA/CompanioNationSignalRClient.cs`,
  `CompanioNationPWA/wwwroot/service-worker.published.js`,
  `CompanioNationPWA.Tests/VersionSkewReportingTests.cs`.
- `Commit:` pending

### Added - Contest page and Admin Reports resolution view

The existing `ContestLeaderBoard` component is now routed at `/Contest` (public allowlist), with profile links on each row and a Web Share action. The Admin panel gains a Reports view that lists pending reports from `GetPendingReports` and resolves them as Reviewed, Action Taken or Dismissed via `ResolveReport`, including an explicit empty-queue state.

- `Verify:` UI tests `contest.spec.ts` (empty state, ranked referral rows, profile links, share action) and `admin.spec.ts` "admin views and resolves pending reports, including empty queues and competing updates".
- `Risk:` public `/Contest` route and Admin navigation; the hub methods and stored procedures were unchanged.
- `Files:` `CompanioNationPWA/Pages/Contest.razor`, `CompanioNationPWA/Components/ContestLeaderBoard.razor`, `CompanioNationPWA/Layout/MainLayout.razor`, `CompanioNationPWA/Pages/Admin.razor`.
- `Commit:` pending

### Fixed - CompanioNita streaming failures surface in the chat

The streaming catch paths (`StreamAskCompanioNitaAsync` and `StreamAskCompanioNitaAboutConversationAsync`) now prefix the friendly failure text with the `⚠️` marker, so `Home.razor` renders it in the assistant bubble and `Messages.razor` renders it in the insight bubble instead of treating it as a successful empty answer during the re-sync. The saved prompt remains in the thread and in the database.

- `Verify:` UI test `companionita.spec.ts` "provider failure surfaces an error, keeps the saved prompt, and a retry succeeds"; "cancellation and disconnect mid-stream keep the prompt and allow a retry".
- `Risk:` all CompanioNita streaming failure paths; the non-streaming `AskCompanioNita` wording is unchanged.
- `Files:` `CompanioNationPWA/CompanioNationSignalRClient.cs`.
- `Commit:` pending

### Database - web subscription expiry no longer moves backwards on delayed callbacks

`cn_set_subscription_expiry` now only advances `subscription_expiry` (the previous expiry is retained when a delayed/out-of-order callback carries an older date). The DACPAC changed; staging has not been republished yet. See the Services `Database` entry for the deployment note.

- `Verify:` Services UI test `billing.spec.ts` "duplicate and delayed payment callbacks do not duplicate outcomes or shorten entitlement".
- `Risk:` Buy Me a Coffee and Square webhook expiry writes; revocation paths use separate stored procedures and are unchanged.
- `Files:` `CompanioNationDB/dbo/Stored Procedures/cn_set_subscription_expiry.sql`.
- `Commit:` pending

### Fixed - public email-event webhooks no longer email on junk input

The anonymous `/api/email/ses-events` and `/api/email/events` endpoints logged malformed JSON, an invalid ACS token, and an invalid/unverifiable SNS signature through `ErrorLog.LogErrorException` / `ErrorLog.LogErrorMessage`, so any bot (or an empty-body probe) could burn the budgeted error-email quota (6 per 30 minutes). Those junk-input rejections are now Info breadcrumbs carrying the real detail (`ErrorLog.LogInfo`); the missing-configuration and database-write failures stay loud. Response codes are unchanged (400 / 401).

- `Verify:` `POST /api/email/ses-events` with an empty body returns 400 and writes an Info trace (no error email); the next SES delivery event still records `email_delivery_state`.
- `Risk:` only the logging level of rejected webhook requests; signature/topic validation and delivery recording are unchanged.
- `Files:` `CompanioNationAPI\CoreServiceExtensions.cs`.
- `Commit:` pending

### Fixed - notification settings link on web, Android TWA and iOS

`window.cnOpenNotificationSettings` no longer navigates to `chrome://settings/content/notifications` (browsers block it) and the Android TWA intent is fixed: `android.settings.APP_NOTIFICATION_SETTINGS` is handled by the system Settings app, so the app package is now passed as the `S.android.provider.extra.APP_PACKAGE` string extra instead of a `package=` target that silently resolved to nothing. Added `window.cnNotificationSettingsPlatform()` (`web` / `android_twa` / `ios`). Settings hides the button on the web and shows browser instructions instead, keeps the button on the native shells, and re-reads push state when the app returns to the foreground (`OnSettingsVisible` via `visibilitychange`). The iOS wrapper registers the `open-notification-settings` message handler and opens the app's notification settings (iOS 16+ `openNotificationSettingsURLString`, otherwise `openSettingsURLString`).

- `Verify:` `CompanioNationPWA.Tests/Js/notification-settings.test.js`; UI test `settings.spec.ts` "notification settings section renders with a usable or explained state".
- `Risk:` push notification Settings rendering and the shared `pwa-install.js` script; other push helpers are untouched.
- `Files:` `CompanioNationPWA/wwwroot/pwa-install.js`, `CompanioNationPWA/Pages/Settings.razor`, `CompanioNationPWA/Resources/Pages/Settings.*.resx`, `CompanioNationPWA.Tests/Js/notification-settings.test.js`, `ios-app/pwa-shell/WebView.swift`, `ios-app/pwa-shell/ViewController.swift`.
- `Commit:` pending

### Fixed - new-version refresh toast no longer wraps on mobile

The update toast's message span now wraps internally and shrinks beside the Refresh button instead of forcing the button onto its own left-aligned line on narrow screens. Wider layouts are unchanged.

- `Verify:` `resilience.spec.ts` "update prompt appears on a version-skew hub response and can be dismissed" now checks at a 360px viewport that the Refresh button overlaps the message vertically (same row) and the toast stays on screen.
- `Risk:` only the update-toast prompt styling; the progress/failure states keep their own rules.
- `Files:` `CompanioNationPWA/Layout/MainLayout.razor.css`.
- `Commit:` pending

### Changed - SEO browse nearby fallback data (shared DTO + DB method)

Added the optional `BrowseProfilesResult.OriginCityName` and `Database.BrowseNearbyProfilesAsync` (shared result-set reader with `BrowseProfilesAsync`, gated on `DatabaseUpdateState.BrowseNearbyMinimumSchemaVersion` so an older schema skips the fallback). The Services browse page uses it when a city has no profiles; see the Services entry.

- `Verify:` `DatabaseVersionContractTests` (new `BrowseNearbyFloorIsAtLeastAsNewAsTheAdminPhotoScanFloor`); Services UI test "an empty city page falls back to companions nearby".
- `Risk:` the existing city browse query shares the extracted reader; behavior is unchanged when the city has profiles.
- `Files:` `CompanioNation.Shared/SharedTypes.cs`, `CompanioNationAPI/Database.cs`, `CompanioNationAPI/DatabaseUpdateState.cs`, `CompanioNation.Shared.Tests/DatabaseVersionContractTests.cs`.
- `Commit:` pending

### Added - Amazon SES delivery event parser and SNS webhook

Added `SesDeliveryEventParser` (maps SES `Bounce`/`Delivery` events to `EmailDeliveryState`) and `SnsNotificationVerifier` (verifies SNS signatures — SignatureVersion 1 SHA1 and 2 SHA256 — against AWS's signing certificate). New `POST /api/email/ses-events` endpoint (`MapSesEmailEvents`) verifies the SNS signature for every message type, requires `TopicArn` to match `COMPANIONATION_SES_EVENTS_TOPIC_ARN` (cross-topic spoofing guard), confirms SNS subscriptions after validating the AWS `SubscribeURL` host, rejects unverifiable messages, and records delivery outcomes the same way the ACS Event Grid endpoint does. The SES transport in Services routes sends through a configuration set so these events are published.

- `Verify:` `SesDeliveryEventParserTests` (9 tests) and `SnsNotificationVerifierTests` (18 tests); after deployment, a bounce from a SES send appears in `email_delivery_state`.
- `Risk:` the ACS Event Grid endpoint is untouched; the new endpoint only handles SNS notifications.
- `Files:` `CompanioNationAPI\SesDeliveryEvents.cs`, `CompanioNationAPI\SnsNotification.cs`, `CompanioNationAPI\CoreServiceExtensions.cs`, `CompanioNation.Shared.Tests\SesDeliveryEventParserTests.cs`, `CompanioNation.Shared.Tests\SnsNotificationVerifierTests.cs`.
- `Commit:` pending

### Changed - document SES email provider settings

Updated `Core\CompanioNationAPI\myapp.env.sample` with `COMPANIONATION_EMAIL_PROVIDER`, AWS SES credential/region settings, and the optional SES From-address override. The SES transport and setup script live in the Services repo; see its changelog entry.

- `Verify:` sample file documents the new settings; no runtime behavior changes in Core.
- `Risk:` none.
- `Files:` `CompanioNationAPI\myapp.env.sample`.
- `Commit:` pending

### Changed - standard user-facing email footers

Mandatory and optional emails now share site, privacy, contact and published mailing-address details in HTML and text. Mandatory notices explain their service purpose; optional messages retain unsubscribe links and headers and are not sent without a token. Account action links broken by `e589c29d` are clickable again. Welcome emails keep their referral/word-of-mouth section. Subscription emails use the same policy; see the Services entry.

- `Verify:` `EmailFacadeKindTests` and `LinkEmailTemplateTests`.
- `Risk:` account and LINK email rendering and optional email delivery.
- `Files:` `CompanioNationAPI\Stubs\Email.cs`, account and LINK HTML email templates, welcome templates, `CompanioNation.Shared.Tests\LinkEmailTemplateTests.cs`.
- `Commit:` pending

### Removed - empty placeholder stored-procedure files deleted

`cn_ensure_deleted_user.sql`, `cn_ensure_user_id_seed.sql` and `cn_tombstone_user.sql` had been committed as 0-byte husks and were never referenced by any code or SQL. Tombstoning is implemented by `cn_delete_profile` and the identity reseed by `Post-Deployment/Script.PostDeployment.sql`, so the empty files contributed nothing to the DACPAC and were only confusion (an empty `.sql` still globs into the build). Deleted rather than left empty, per the zero-byte guard.

- `Verify:` `dotnet build CompanioNationDB.csproj` succeeds; `git status --porcelain -uall` shows the three files as deleted and no new untracked husks; the zero-byte sweep reports nothing unexpected.
- `Risk:` none — the names never appear in any deploy report or database; the DACPAC output is unchanged.
- `Files:` `CompanioNationDB\dbo\Stored Procedures\cn_ensure_deleted_user.sql`, `cn_ensure_user_id_seed.sql`, `cn_tombstone_user.sql`.
- `Commit:` pending

### Fixed - photo upload classifies files by content, not extension

`ImageFileKinds` now sniffs the file's magic bytes (JPEG, PNG, GIF, WebP, BMP, AVIF, HEIC/HEIF) before deciding how to process an upload. Previously a JPEG saved with a `.heic` extension was routed to the HEIC decoder, which rejected the JPEG bytes and surfaced "not a valid photo"; a HEIC saved as `.jpg` would take the native path and fail. Content now decides the decode path, with the browser-reported content type/extension used only as a fallback for unrecognized content (e.g. SVG). `ProcessImageFileAsync` also rejects zero-byte files before reading.

- `Verify:` `ImageFileKindsTests` (29 tests, incl. `WhenJpegBytesHaveHeicExtensionThenClassifiedAsJpegNotHeic` and `WhenHeicBytesHaveJpegExtensionThenClassifiedAsHeic`); upload a JPEG renamed to `.heic` on `/Settings` or `/EnterBasicInfo` — the photo uploads and appears in the gallery.
- `Risk:` `ProcessImageFileAsync` is shared by profile-photo and admin badge-icon uploads; the metadata overloads of `IsImage`/`IsHeic` remain the fallback for formats the sniffer does not recognize.
- `Files:` `CompanioNation.Shared\ImageFileKinds.cs`, `CompanioNationPWA\CompanioNationSignalRClient.cs`, `CompanioNation.Shared.Tests\ImageFileKindsTests.cs`.
- `Commit:` pending

### Fixed - admin image scans use stored procedures (no inline SQL)

`AdminGetAllPhotosAsync` and `AdminFindOrphanedImagesAsync` ran inline `SELECT ... FROM cn_images` SQL, violating the "no inline SQL — all queries through stored procedures" rule. They now call two new admin-gated procs (`cn_admin_get_all_photos`, `cn_admin_get_all_image_guids`), and both methods are database-version-gated (`AdminPhotoScanMinimumSchemaVersion`) so they answer the soft `DatabaseUpdateInProgress` result during the promotion swap window instead of throwing.

- `Verify:` build `Core\CompanioNationDB\CompanioNationDB.csproj` and `Core\CompanioNationAPI\CompanioNationAPI.csproj`; `DatabaseVersionContractTests` (8 checks, incl. `AdminPhotoScanFloorIsAtLeastAsNewAsTheAccountSafetyFloor`); the admin photo scan and orphan-image scan return the same rows as before.
- `Risk:` both methods are admin-only; the procs self-gate on `is_administrator = 1` in addition to the C# admin check. The DACPAC changes (two new procs) — see the Services Database entry.
- `Files:` `CompanioNationAPI\Database.cs`, `CompanioNationAPI\DatabaseUpdateState.cs`, `CompanioNationDB\dbo\Stored Procedures\cn_admin_get_all_photos.sql`, `CompanioNationDB\dbo\Stored Procedures\cn_admin_get_all_image_guids.sql`, `CompanioNation.Shared.Tests\DatabaseVersionContractTests.cs`.
- `Commit:` pending

### Added - HEIC/HEIF photo uploads supported

Photos in HEIC/HEIF (the iPhone / Apple Photos default, also produced by some Android cameras) now upload on every shell. The picker already accepted them, but browsers other than Safari cannot decode HEIC, so the upload failed with "Image load failed". `ImageFileKinds` (shared) classifies the picked file; HEIC files are decoded in the browser by a self-hosted `heic-to` (libheif) bundle at `wwwroot/js/vendor/heic-to.min.js`, imported on demand the first time a HEIC is picked and excluded from the service-worker precache so other users never download its ~3 MB. The decoder runs in a Web Worker spawned from a blob, so the host must allow `worker-src 'self' blob:` (see the Services entry); the CSP build of libheif is used so the worker needs no `unsafe-eval`. The decoded JPEG then runs through the existing crop/downscale pipeline. Only a corrupt/unsupported file (libheif's own decode rejection, returned as an empty result) is logged as an Info breadcrumb instead of LogError, and that breadcrumb includes libheif's actual decode message so the cause stays diagnosable; any infrastructure failure (decoder module failing to load, the browser blocking the worker, a missing function, a pipeline error) still throws and goes through LogError and the error email.

- `Verify:` `ImageFileKindsTests`; upload a real iPhone HEIC on Android Chrome / Samsung Internet and desktop Chrome — the photo uploads with correct orientation; `pwa-cache-progress.test.js` still passes; confirm no error email is sent for a corrupt HEIC.
- `Risk:` the HEIC path is shared by profile photo and badge-icon uploads (`ProcessImageFileAsync`); the vendor bundle is LGPL-3.0 (libheif) with its licence text shipped beside it; the first HEIC upload on a device downloads ~786 KB gzipped; requires the Services `worker-src 'self' blob:` CSP change — without it the decode worker is blocked in production.
- `Files:` `CompanioNation.Shared\ImageFileKinds.cs`, `CompanioNationPWA\CompanioNationSignalRClient.cs`, `CompanioNationPWA\wwwroot\js\imageProcessing.js`, `CompanioNationPWA\wwwroot\js\vendor\heic-to.min.js`, `CompanioNationPWA\wwwroot\js\vendor\heic-to.LICENSE.txt`, `CompanioNationPWA\wwwroot\service-worker.published.js`, `CompanioNation.Shared.Tests\ImageFileKindsTests.cs`.
- `Commit:` pending

### Security - email events webhook token only accepted in the header

`/api/email/events` no longer accepts the shared token as a `?token=` query parameter; it is read only from the `X-Email-Events-Token` header, which Event Grid sends as a static delivery attribute. Request URLs are recorded in App Insights telemetry, so the query form leaked the secret into logs. The Event Grid subscription was switched to the header before this change, so the deployed code (which accepts both) kept working through the transition.

- `Verify:` `az eventgrid system-topic event-subscription show` for `cn-email-delivery-reports` lists the `X-Email-Events-Token` static mapping and an endpoint URL with no query string; App Insights shows the Event Grid validation handshake at `/api/email/events` returning 200; a request with `?token=` but no header returns 401 after deploy.
- `Risk:` only the Event Grid subscription calls this endpoint; if its delivery attribute mapping is ever removed, delivery reports are rejected with 401 and Event Grid retries them.
- `Files:` `CompanioNationAPI\CoreServiceExtensions.cs`
- `Commit:` pending

### Database - webhook audit records every event and subscription writes never create accounts (DACPAC changed)

`cn_webhook_events` now records event type, provider event id, email, transaction id, expiry, user id, outcome and raw payload. `cn_log_webhook_event` accepts those fields. `cn_set_subscription_expiry` no longer creates an account for an unknown email; it records the unmatched event and returns `rows_affected = 0` (row count captured before the audit call). Apple/Google/Microsoft subscription procedures also stop creating accounts and record an outcome. The billing webhook entry points append every verified inbound webhook, including unmatched ones, before processing.

- `Verify:` build `Core\CompanioNationDB\CompanioNationDB.csproj` Release without auto-publish; build Services; exercise a webhook with an unknown email and confirm a `cn_webhook_events` row is written and no `cn_users` row is created.
- `Risk:` schema publish required before the new audit columns/proc are used; the new build gates subscription-by-email writes during the swap window. Cross-reference `Services\CHANGELOG.md`.
- `Files:` `CompanioNationDB\dbo\Tables\cn_webhook_events.sql`, `CompanioNationDB\dbo\Stored Procedures\cn_log_webhook_event.sql`, `cn_set_subscription_expiry.sql`, `cn_set_apple_subscription.sql`, `cn_set_google_subscription.sql`, `cn_set_microsoft_subscription.sql`, `CompanioNationAPI\Database.cs` (Services controller changes listed in Services).
- `Commit:` pending

### Security - mandatory emails never carry unsubscribe links

`SendMandatoryEmailAsync` now sends directly with no unsubscribe footer and no `List-Unsubscribe` headers. Welcome, password-reset, email-change, LINK invite and LINK photo mail are mandatory account mail and cannot be unsubscribed from. Only the optional `SendEmailAsync` path attaches unsubscribe machinery, and it now requires the recipient's account id.

- `Verify:` `Services\UiTests` `account.spec.ts` "mandatory email has no unsubscribe link and unsubscribe requires matching account id and email"; `EmailUnsubscribeTests`; build Core API/PWA.
- `Risk:` existing inbox links from mandatory mail (sent before this change) are no longer minted/valid; there are no optional marketing emails yet, so no backfill was needed.
- `Files:` `CompanioNationAPI\Stubs\Email.cs`, `CompanioNationAPI\CompanioNationHub.cs`, `CompanioNation.Shared\EmailUnsubscribe.cs`.
- `Commit:` pending

### Security - optional unsubscribe is bound to both account id and email

`EmailUnsubscribe` now requires a positive account id and an address; email-only tokens are rejected. `cn_set_email_enabled` requires both `@user_id` and `@email` to match the same active account, and `Database.SetEmailEnabledAsync` requires both. There is no email-only fallback.

- `Verify:` `EmailUnsubscribeTests`; `Services\UiTests` `account.spec.ts` mismatch/correct-pair checks; build Core API.
- `Risk:` any future optional mail caller must pass the account id; mandatory mail does not use unsubscribe at all.
- `Files:` `CompanioNation.Shared\EmailUnsubscribe.cs`, `CompanioNationAPI\Database.cs`, `CompanioNationAPI\CompanioNationHub.cs`, `CompanioNationAPI\CoreServiceExtensions.cs`, `CompanioNationDB\dbo\Stored Procedures\cn_set_email_enabled.sql`.
- `Commit:` pending

### Security - database version gates now cover every schema-dependent path

Added the required `RequiresDatabaseUpdate`/`IsSchemaOlderThanAsync` gates to password and OAuth login, signup, unsubscribe hub + REST endpoint, LINK confirmation, deletion and subscription-by-email writes. `cn_create_new_user` keeps `verification_code` as its first result column for old callers and adds `user_id` second.

- `Verify:` build Core API/PWA/Services/DB; existing UI journeys exercise the gated paths on the current schema.
- `Risk:` during the short promotion swap window these paths return the soft `DatabaseUpdateInProgress` result instead of touching the old schema; that is the intended behavior.
- `Files:` `CompanioNationAPI\DatabaseUpdateState.cs`, `CompanioNationAPI\Database.cs`, `CompanioNationAPI\CompanioNationHub.cs`, `CompanioNationAPI\CoreServiceExtensions.cs`, `CompanioNationDB\dbo\Stored Procedures\cn_create_new_user.sql`.
- `Commit:` pending

### Changed - LINK confirmation never creates a login token or session

`cn_confirm_link` confirms using only the code and returns no login token. It locks both users and rejects deleted accounts. `cn_validate_login_token` now requires `is_deleted = 0`. The hub/client return a boolean success and the confirmation page shows a success message instead of logging the recipient in.

- `Verify:` `Services\UiTests` `discovery.spec.ts` "LINK email invite confirms, shows linked user, confirms and rejects pending photos" (anonymous confirmation, no `loginGuid`, no `login_token`).
- `Risk:` non-members can validate a LINK but must log in or create an account to view it; existing LINK tests updated.
- `Files:` `CompanioNationDB\dbo\Stored Procedures\cn_confirm_link.sql`, `cn_validate_login_token.sql`, `CompanioNationAPI\Database.cs`, `CompanioNationAPI\CompanioNationHub.cs`, `CompanioNationPWA\ICompanioNationSignalRClient.cs`, `CompanioNationPWA\CompanioNationSignalRClient.cs`, `CompanioNationPWA\Pages\Auth\LinkConfirm.razor`, `CompanioNationPWA\Resources\SharedStrings*.resx`, `CompanioNationPWA.Tests\Fakes\FakeCompanioNationSignalRClient.cs`.
- `Commit:` pending

### Fixed - password login is bound to the verified account id

`cn_login` accepts an optional `@user_id`; password login passes the id whose password was verified and fails if that row no longer matches the email and is active. This closes the delete-and-recreate race that could issue a session for a different account.

- `Verify:` `Services\UiTests` `account.spec.ts` "password login rejects a verified account id that no longer matches the email"; build Core API.
- `Risk:` login is gated on the account-safety schema version during the swap window; old callers that omit `@user_id` remain compatible.
- `Files:` `CompanioNationDB\dbo\Stored Procedures\cn_login.sql`, `CompanioNationAPI\Database.cs`, `CompanioNationAPI\CompanioNationHub.cs`.
- `Commit:` pending

### Changed - account deletion warns about an active subscription

The delete-account warning now tells a subscribed user that the subscription must be cancelled separately, with a link to the subscription management control. Strings are localized in all six cultures.

- `Verify:` `Services\UiTests` `account.spec.ts` delete/recreate journey asserts the warning and link; build PWA.
- `Risk:` deleting still clears the account; the warning does not cancel billing for store-managed subscriptions.
- `Files:` `CompanioNationPWA\Pages\Settings.razor`, `CompanioNationPWA\Resources\Pages\Settings*.resx`.
- `Commit:` pending

### Security - unsubscribe links are account-scoped

The emailed unsubscribe token now carries the recipient's account id in addition to the email
(packed into the same AES-GCM payload). `cn_set_email_enabled` opts out by user_id when present,
falling back to email only for non-account mail (LINK invites). A stale token from a deleted
account can no longer opt out a later account that reuses the same email — closing a
denial-of-service vector against email marketing. The `Email` facade and the signup/resend/
email-change welcome paths now pass the account id where it is known.

- `Verify:` `Services\UiTests` `account.spec.ts` "unsubscribe link from a queued email opts out and a replayed token is rejected softly"; `dotnet build Core\CompanioNationAPI\CompanioNationAPI.csproj`.
- `Risk:` any user-facing email sent without a known account id (password reset, LINK invite, photo) still falls back to email matching. Pre-existing 30-day tokens (email-only payload) are rejected as invalid after this change.
- `Files:` `CompanioNation.Shared\EmailUnsubscribe.cs`, `CompanioNationAPI\Stubs\Email.cs`, `CompanioNationAPI\Database.cs`, `CompanioNationAPI\CoreServiceExtensions.cs`, `CompanioNationAPI\CompanioNationHub.cs`, `CompanioNationDB\dbo\Stored Procedures\cn_set_email_enabled.sql`.
- `Commit:` pending

### Changed - legacy soft-deleted rows are no longer retired in-line

The lazy tombstoning of legacy soft-deleted rows (is_deleted = 1, original email) was removed
from `cn_create_new_user`, `cn_login`, `cn_login_apple`, and `cn_link_email`. Those paths now
simply look up active rows (`is_deleted = 0`) and let the email UNIQUE constraint block reuse,
so a legacy row's email stays blocked (clean `100005`) until a one-time migration tombstones it.
The migration is a separate operator step — see the master instructions "Pending Post-Promotion
Migration".

- `Verify:` `Services\UiTests` `account.spec.ts` "reserved .invalid suffix is rejected and legacy deleted rows are never reactivated"; `dotnet build Core\CompanioNationDB\CompanioNationDB.csproj -c Release -p:AutoPublishDatabaseOnBuild=false`.
- `Risk:` until the migration runs, a legacy soft-deleted address cannot be re-registered (it is reported as already taken). The email UNIQUE constraint is the enforcement point.
- `Files:` `CompanioNationDB\dbo\Stored Procedures\cn_create_new_user.sql`, `cn_login.sql`, `cn_login_apple.sql`, `cn_link_email.sql`, `UiTests\app-tests\account.spec.ts` (Services).
- `Commit:` pending

### Database - subscription/payment audit ledger (DACPAC changed)

New append-only `cn_webhook_events` table plus `cn_log_webhook_event` procedure record every
subscription/payment state change (provider, email, transaction id, expiry) from the four
subscription procedures. The ledger is never touched by account deletion, so a "I paid, where's
my subscription?" dispute is answerable after the account is tombstoned.

- `Verify:` `dotnet build Core\CompanioNationDB\CompanioNationDB.csproj -c Release -p:AutoPublishDatabaseOnBuild=false`; confirm a row lands in `cn_webhook_events` after any subscription write.
- `Risk:` additive only; writes the new table via `cn_log_webhook_event`. DACPAC changed; staging republish required (schema skew stops the app if it does not match).
- `Files:` `CompanioNationDB\dbo\Tables\cn_webhook_events.sql`, `CompanioNationDB\dbo\Stored Procedures\cn_log_webhook_event.sql`, `cn_set_apple_subscription.sql`, `cn_set_google_subscription.sql`, `cn_set_microsoft_subscription.sql`, `cn_set_subscription_expiry.sql`.
- `Commit:` pending

### Security - LINK confirmation can no longer re-authenticate a deleted account

`cn_confirm_link` mints a fresh login token for the invitee: this is the intentional
"magic link" that lets a non-member accept an emailed LINK invite using only the code. A stale
invite confirmed after the invitee had deleted their account wrote a token onto the deleted
`cn_users` row and handed the "Deleted User" ghost a live session. The procedure now refuses to
confirm (and never issues a token) when the invitee's row has `is_deleted = 1`.

- `Verify:` `dotnet build Core\CompanioNationDB\CompanioNationDB.csproj -c Release -p:AutoPublishDatabaseOnBuild=false`. Runtime: `Services\UiTests` `discovery.spec.ts` "LINK email invite confirms, shows linked user..." still passes (the non-member magic-link path is unchanged). A future case should delete the invitee before confirming and assert the confirm errors and no `login_token` is issued.
- `Risk:` shared by the whole email-invite accept path. The magic-link token issued to non-member placeholders is intentional and unchanged; only the `is_deleted = 1` invitee is blocked.
- `Files:` `CompanioNationDB\dbo\Stored Procedures\cn_confirm_link.sql`.
- `Commit:` pending

### Fixed - deletion no longer docks the survivor's ranking; identity floor and promotion-window gate corrected

Three corrections to the permanent-deletion change:

- `cn_delete_profile` no longer reverses confirmed-photo karma. The old loop subtracted 2
  from BOTH users for each confirmed photo of the deleted subject, so deleting a user also
  reduced the surviving linked user's ranking. Photos are still deleted (privacy cleanup)
  and their blob guids returned for Azure cleanup, but no ranking changes.
- The identity reseed floor is now `RESEED 1001` (was 1000), so a fresh database's first
  generated ID is 1001 — outside the reserved 0-1000 range — instead of 1000.
- `DeleteProfile` and `AdminDeleteProfile` are gated on
  `RequiresDatabaseUpdate("26.12.20.0")`. During the promotion swap window (new build
  running against the old soft-delete proc) deletion returns the soft
  `DatabaseUpdateInProgress` (600001) result instead of soft-deleting, closing the window
  where a delete could be reactivated.

- `Verify:` `dotnet build Core\CompanioNationDB\CompanioNationDB.csproj -c Release -p:AutoPublishDatabaseOnBuild=false` and `dotnet build Core\CompanioNationAPI\CompanioNationAPI.csproj`. Runtime: delete a LINKed user and confirm the survivor's `ranking` is unchanged; confirm a fresh empty DB's first `cn_users` id is 1001. The gate is exercised when `cn_db_version` < 26.12.20.0 (a slot on the old schema).
- `Risk:` removing karma reversal means survivors keep +2 per confirmed photo after their partner deletes; the single-photo path (`cn_delete_user_photo`) still reverses karma, so the two paths now differ by design (profile deletion is permanent, photo deletion is not). Gating deletion makes it briefly unavailable (soft banner) during a promotion swap.
- `Files:` `CompanioNationDB\dbo\Stored Procedures\cn_delete_profile.sql`, `CompanioNationDB\Post-Deployment\Script.PostDeployment.sql`, `CompanioNationAPI\CompanioNationHub.cs`. Services counterpart (promotion seed) in `Services\CHANGELOG.md`.
- `Commit:` pending

### Fixed - deleting a profile permanently retires it instead of allowing a recreated account to inherit it

Account deletion previously soft-deleted and scrubbed the `cn_users` row, but re-registration and
login reactivated that same row, so the new account inherited the old `user_id`'s badges,
messages, LINK reviews, ranking and CompanioNita history. Deletion now permanently retires the
row inside `cn_delete_profile`: it sets the name to `Deleted User`, appends
`.<user_id>.invalid` to the email, clears credentials/OAuth/payment identifiers and active
profile fields, deletes the user's photos, and marks the row deleted. Messages, connections,
reviews, ratings, rankings, badges and CompanioNita records stay on the original `user_id`, and
existing history views show `Deleted User` and the existing generic-profile photo fallback.

`cn_create_new_user`, `cn_login` and `cn_login_apple` no longer reactivate deleted rows. Reusing
an email creates a fresh `user_id` with no inherited state; legacy soft-deleted rows still
holding the original address are tombstoned on first signup/OAuth/Apple sign-in. Real account
emails ending in `.invalid` are rejected by API validation, the login UI and the SQL
creation/email-change procedures. `cn_users.email` is widened to `NVARCHAR(512)` for tombstones,
and the post-deployment/promotion SQL lifts the next generated ID above
the reserved 0-1000 range without changing existing legacy IDs. DACPAC changed; staging not yet
republished.

- `Verify:` `Services\UiTests` — `account.spec.ts` "deleting a profile and recreating the account preserves history under Deleted User without inheriting it", "reserved .invalid suffix is rejected and legacy deleted rows are retired instead of reactivated", and the updated deletion/admin tests. `dotnet build Core\CompanioNationDB\CompanioNationDB.csproj -c Release -p:AutoPublishDatabaseOnBuild=false`.
- `Risk:` shared by self-delete (`DeleteProfile`) and admin delete (`AdminDeleteProfile`). Existing active accounts whose email already ends in `.invalid` would be blocked by the new validation; run a read-only preflight on staging and production before rollout. Subscription/webhook behavior for deleted accounts was not changed and still needs a product decision. Tombstone conversion is lazy for already soft-deleted rows.
- `Files:` `CompanioNationDB\dbo\Stored Procedures\cn_delete_profile.sql`, `cn_create_new_user.sql`, `cn_login.sql`, `cn_login_apple.sql`, `cn_link_email.sql`, `cn_request_email_change.sql`, `cn_confirm_email_change.sql`, `cn_get_user.sql`, `CompanioNationDB\dbo\Tables\cn_users.sql`, `CompanioNationDB\CompanioNationDB.csproj`, `CompanioNationDB\Post-Deployment\Script.PostDeployment.sql`, `CompanioNationAPI\Database.cs`, `CompanioNationPWA\Layout\Login.razor`, `CompanioNationAPI\CompanioNationHub.cs`, `CompanioNation.Shared\SharedTypes.cs`.
- `Commit:` pending

### Changed - OAuth wait popup uses the official logo image

The OAuth callback wait popup (all provider callbacks plus LINK confirm) showed the plain
text wordmark `CompanioNation™`. It now renders the official logo image
(`images/companionation_rounded_background.png`) sized to 12rem wide (height auto,
`max-width: 100%`, centered) so it scales cleanly on narrow screens.

- **Verify:** Start any OAuth sign-in (or open `/auth/google/callback?code=x&state=y` with no stored state to hit the error state) and confirm the popup card shows the logo image, not the text wordmark, at a proportional size on desktop and mobile widths.
- **Risk:** shared `.oauth-overlay`/`.oauth-card`/`.oauth-logo` styles in `app.css` are used by all six callback/confirm pages; the `.oauth-logo` text styles were replaced by image sizing rules.
- **Files:** `CompanioNationPWA\Pages\Auth\{Apple,Facebook,Google,Microsoft,Twitter}Callback.razor`, `CompanioNationPWA\Pages\Auth\LinkConfirm.razor`, `CompanioNationPWA\wwwroot\css\app.css`.
- **Commit:** pending

### Changed - failed dynamic JS module imports are version-skew breadcrumbs, not error emails

`JsInteropExtensions.ImportModuleAsync` already degrades gracefully when a collocated JS
module cannot be fetched (stale service-worker cache after a deploy, connectivity blip), but
it reported the `JSException` through `SignalRClient.LogError`, which emailed the developer.
The `"Failed to fetch dynamically imported module"` text is now recognised by
`IsStaleAssetJsMessage`, so `LogError` raises the update-available prompt and writes one
`LogInfo` breadcrumb instead of buffering/emailing. Motivated by the 2026-12-17 production
report from an Android Chrome PWA at the deployed version whose
`/Components/FeedbackButton.razor.js` import failed.

- **Verify:** `VersionSkewReportingTests.WhenDynamicModuleImportFailsThenItIsVersionSkew`, `VersionSkewReportingTests.WhenDynamicModuleImportFailureIsOnlyInAdditionalInfoThenItIsVersionSkew` (14 passed in the class).
- **Risk:** every `LogError` report whose message/exception/additional info contains that exact browser text is downgraded to a breadcrumb + toast; other JS interop failures are unchanged. The module still returns `null` so components degrade as before.
- **Files:** `CompanioNationPWA\CompanioNationSignalRClient.cs`, `CompanioNationPWA.Tests\VersionSkewReportingTests.cs`.
- **Commit:** pending

### Changed - browser push-service failures are breadcrumbs, not error emails

A Web Push subscription that fails with the browser's own push-service error
(`AbortError: Registration failed - push service error`, or the permanent
`... push service not available`) is a device/network condition — no Google Play
Services, a blocked push service, or a broken push registration — that no app code can
fix. `pwa-install.js` now records a structured `kind` (`push-service-unavailable`) for
those failures and the client records one `LogInfo` breadcrumb instead of emailing the
developer, in the connect-time validation and both "Enable notifications" paths.
Genuine registration failures (invalid VAPID key, storage error, dead service worker,
unexpected exceptions) still alert. Motivated by the 2026-12-17 production report from an
Android Chrome 133 PWA whose FCM registration failed on every retry.

- **Verify:** `node CompanioNationPWA.Tests\Js\push-subscription.test.js` ("persistent AbortError classified as push-service-unavailable", "push service not available classified as push-service-unavailable", "unexpected error classified as other", "opt-out classified as other", "kind cleared after success"); `CompanioNationPWA.Tests` (92 passed).
- **Risk:** push registration failure reporting only; the retry/recovery paths and the successful-subscription path are unchanged. A stale cached `pwa-install.js` without `getPushSubscriptionFailureKind` falls back to the old alerting behaviour (the interop call is caught).
- **Files:** `CompanioNationPWA\wwwroot\pwa-install.js`, `CompanioNationPWA\CompanioNationSignalRClient.cs`, `CompanioNationPWA\Layout\MainLayout.razor`, `CompanioNationPWA.Tests\Js\push-subscription.test.js`.
- **Commit:** pending

### Fixed - named DEFAULT constraints on `cn_email_queue` (database DDL)

`cn_email_queue`'s `status`, `attempt_count`, `next_attempt_at` and `date_created` default constraints are now explicitly named (`DF_cn_email_queue_*`), matching `DF_cn_email_queue_message_kind`. Unnamed defaults receive system-generated names that differ between databases, so the 2026-12-17 promotion's DeployReport saw them as `Drop` while DacFx rebuilt the table to add `message_kind`. The promotion guard now treats a default-constraint drop on a rebuilt table as benign (see `Services\CHANGELOG.md`).

- `Verify:` build `Core\CompanioNationDB\CompanioNationDB.csproj`; after the next CI staging publish, `sys.default_constraints` on `cn_email_queue` reads `DF_cn_email_queue_*`.
- `Risk:` constraint rename only; column defaults and behaviour are unchanged. The schema promoted to production on 2026-12-17 (`26.12.17.1627`) still carries the system-generated names and converges on the next promotion.
- `Files:` `CompanioNationDB\dbo\Tables\cn_email_queue.sql`.
- `Commit:` pending

### Added - background tab-cache preloading and in-flight cache writes

Two mechanisms keep every tab's cache warm without requiring the user to sit on the tab:

- `TabCachePreloader` runs once at startup (after the SignalR handshake resolves) and preloads Home threads, Find filter badges, Messages conversations, Link users, CompanioNitasCorner page 0, and Settings images/linked-users/badges in parallel. Best-effort; every failure is swallowed.
- `InFlightCacheWriter` guarantees a cache write completes even when the user navigates away before the hub call finishes. The fetch + write run as a standalone async operation that is not tied to the component lifecycle, so a mid-search navigation still populates the cache. Wired into `FindCompanion`, `Messages`, `Home`, `Link`, `CompanioNitasCorner` (public scope), and `Settings`.

- `Verify:` `CompanioNationPWA.Tests` (92 passed). Manually: log in and open each tab immediately — cached data renders before the live call completes; start a `FindCompanion` search, navigate away before it finishes, then return — the results are cached.
- `Risk:` every `TabDataCache` consumer's fetch path now routes through `InFlightCacheWriter.WriteAsync`, so a fetch that used to throw at the call site is now swallowed and returns `null`. The startup preloader fires six parallel preload tasks (seven distinct hub reads total) right after the handshake, adding read load on startup; `GetLinkedUsersAsync` is fetched once and written to both the Link and Settings cache keys so no endpoint is hit twice.
- `Files:` `CompanioNationPWA/Services/TabCachePreloader.cs` (new), `CompanioNationPWA/Services/InFlightCacheWriter.cs` (new), `CompanioNationPWA/Program.cs`, `CompanioNationPWA/Layout/MainLayout.razor`, `CompanioNationPWA/Pages/{FindCompanion,Messages,Home,Link,CompanioNitasCorner,Settings}.razor`, `CompanioNationPWA.Tests/UiTestBase.cs`, `CompanioNationAPI/Program.cs` (SSR host DI registration).
- `Commit:` pending

### Fixed - offline cache review issues (SSR DI, selection races, storage fallback, language scope, cache scoping)

Fixed the issues found in the tab-cache review:

- `TabDataCache` is now registered in both server hosts so prerendering `/CompanioNitasCorner` can inject it.
- Private cache keys use a SHA-256 hash of the persisted login token (never the raw token) and fail closed when the token cannot be read; public pages use explicit `GetPublicAsync` / `SetPublicAsync` methods with the shared `public` scope. `CompanioNitasCorner` uses the public methods and includes the current language in its cache keys.
- `Messages` discards late conversation responses after a newer selection, the initial route load no longer jumps back to the route user after the user picks another conversation, and switching to a conversation with no cache no longer shows the previous conversation's messages when the live load fails.
- `Home` discards a late advice-thread response after a newer thread is selected, so an older thread can no longer overwrite the newly selected thread's exchanges.
- `tab-cache.js` falls back to localStorage when an IndexedDB read misses, a successful IndexedDB write removes the stale localStorage fallback, and a failed IndexedDB write removes the older IndexedDB value so it cannot shadow the fresh localStorage copy.

Known limitation (accepted, not fixed): the cache scope is derived from the persisted login token at read/write time, so a cross-tab account switch mid-request could in principle write one account's data under another account's cache key. This requires two tabs with different accounts plus an in-flight request and is documented rather than engineered around.

- `Verify:` `TabCacheTests` (92 PWA tests passed, including fail-closed scope, hashed-key, language-scoped corner, conversation race, offline no-cache switch, and thread race), `node CompanioNationPWA.Tests\Js\tab-cache.test.js` (IndexedDB-miss/localStorage-fallback and failed-update coverage), and both server hosts build with 0 errors.
- `Risk:` `TabDataCache` callers (private pages and `CompanioNitasCorner`), `Messages`/`Home` selection flows, and `wwwroot/js/tab-cache.js` storage behavior.
- `Files:` `Core\CompanioNationPWA\Services\TabDataCache.cs`, `Core\CompanioNationPWA\Pages\CompanioNitasCorner.razor`, `Core\CompanioNationPWA\Pages\Messages.razor`, `Core\CompanioNationPWA\Pages\Home.razor`, `Core\CompanioNationPWA\wwwroot\js\tab-cache.js`, `Core\CompanioNationAPI\Program.cs`, `Core\CompanioNationPWA.Tests\TabCacheTests.cs`, `Core\CompanioNationPWA.Tests\Fakes\FakeCompanioNationSignalRClient.cs`, `Core\CompanioNationPWA.Tests\Js\tab-cache.test.js`; Services counterpart `Services\CompanioNationServices\Program.cs`.
- `Commit:` pending

### Added - per-tab offline cache (stale-while-revalidate) + offline session restore

Each app tab (Home, Messages, FindCompanion, Link, Settings) plus CompanioNitasCorner now
renders its last successful payload immediately from a per-user IndexedDB cache
(`wwwroot/js/tab-cache.js`, C# facade `Services/TabDataCache.cs`, keys scoped by app version +
persisted login token) and refreshes from the hub in the background. A failed/offline live call
keeps the cached view instead of showing a spinner/empty/error state. Live-call failure is now
distinguishable from an empty result because the tab read methods return `null` on failure.
The resolved profile is also mirrored to localStorage (keyed to the persisted login token) so
an offline cold boot restores the logged-in shell instead of the entry page; the connect loop
short-circuits on `navigator.onLine === false` and reconnection happens on the next hub call.
Logout, invalid credentials and account deletion clear both caches.

- `Verify:` `TabCacheTests` (bUnit: cached data renders before the live call completes / while offline, live success writes cache), `OfflineSessionTests` (offline `Initialize` restores the cached profile only for the matching login token), `node CompanioNationPWA.Tests\Js\tab-cache.test.js`, and `RenderSmokeTests` remain green (87 tests passed).
- `Risk:` login/session restore (offline fallback only runs after a failed connect; online handshake path unchanged), every page that calls the changed nullable read methods, and logout/cache clearing. `wwwroot/js/tab-cache.js` is loaded by both shells (`App.razor`, `index.html`).
- `Files:` `Core\CompanioNationPWA\wwwroot\js\tab-cache.js`, `Core\CompanioNationPWA\Services\TabDataCache.cs`, `Core\CompanioNationPWA\Program.cs`, `Core\CompanioNationPWA\App.razor`, `Core\CompanioNationPWA\wwwroot\index.html`, `Core\CompanioNationPWA\CompanioNationSignalRClient.cs`, `Core\CompanioNationPWA\ICompanioNationSignalRClient.cs`, `Core\CompanioNationPWA\Pages\Home.razor`, `Core\CompanioNationPWA\Pages\Messages.razor`, `Core\CompanioNationPWA\Pages\FindCompanion.razor`, `Core\CompanioNationPWA\Pages\Link.razor`, `Core\CompanioNationPWA\Pages\Settings.razor`, `Core\CompanioNationPWA\Pages\CompanioNitasCorner.razor`, `Core\CompanioNationPWA\Components\AdviceOfTheDay.razor`, `Core\CompanioNationPWA.Tests\TabCacheTests.cs`, `Core\CompanioNationPWA.Tests\OfflineSessionTests.cs`, `Core\CompanioNationPWA.Tests\UiTestBase.cs`, `Core\CompanioNationPWA.Tests\Fakes\FakeCompanioNationSignalRClient.cs`, `Core\CompanioNationPWA.Tests\Js\tab-cache.test.js`
- `Commit:` pending

### Added - Email message kinds (system vs user-facing) + admin Email Queue view

`cn_email_queue` rows now carry a `message_kind` tag (0 = UserFacing, 1 = System). The
`Email` facade tags `SendAdminEmailAsync` and `SendTextEmailAsync` as System, and
`SendMandatoryEmailAsync` / `SendEmailAsync` as UserFacing, carried through `IEmailSender`
and `QueuedEmailSender`. Added the `AdminGetEmailQueue` hub method + SignalR client method
and an Admin -> Email Queue view (filter by kind/status, expand a row to read its full body,
paginate with Load older) so every individual system email remains inspectable even when
the daemon combines several into one summary message.

- `Verify:` `EmailSummaryTests` and `EmailFacadeKindTests` (Services tests); open `/Admin` -> Email Queue as an admin and filter/expand rows; `WhenAdminRenderedAsAdministratorThenShowsPanel` passes.
- `Risk:` `IEmailSender` implementations (`QueuedEmailSender`, test fakes); Admin page navigation; hub contract additive (new request DTO + method).
- `Files:` `Core\CompanioNation.Shared\SharedTypes.cs`, `Core\CompanioNation.Shared\HubRequests.cs`, `Core\CompanioNationAPI\Stubs\Email.cs`, `Core\CompanioNationAPI\Database.EmailQueue.cs`, `Core\CompanioNationAPI\CompanioNationHub.cs`, `Core\CompanioNationPWA\ICompanioNationSignalRClient.cs`, `Core\CompanioNationPWA\CompanioNationSignalRClient.cs`, `Core\CompanioNationPWA\Pages\Admin.razor`, `Core\CompanioNationPWA.Tests\Fakes\FakeCompanioNationSignalRClient.cs`
- `Commit:` pending

### Fixed - logout hangs when service-worker registration never completes

`window.unregisterPush` awaited `navigator.serviceWorker.ready`, which never resolves when
service-worker registration is blocked or has failed (for example Playwright with service
workers blocked). `SignalRClient.Logout()` therefore never returned and the UI never
navigated back to the landing page. It now uses `navigator.serviceWorker.getRegistration()`,
which resolves immediately (undefined when nothing is registered).

- **Verify:** `node CompanioNationPWA.Tests\Js\push-subscription.test.js` ("unregisterPush does not wait for serviceWorker.ready", "unregisterPush unsubscribes existing subscription"); `Services\UiTests` real-app `app-tests\login.spec.ts` (logout in `beforeAll`, plus the session-restore test) via `npm run test:app` in `Services\UiTests`. See Services Unreleased.
- **Risk:** push unsubscription on logout/delete-account in every browser; the success path (unsubscribe an existing subscription) is unchanged.
- **Files:** `CompanioNationPWA\wwwroot\pwa-install.js`, `CompanioNationPWA.Tests\Js\push-subscription.test.js`.
- **Commit:** pending.

### Added - local-directory blob fallback for isolated UI tests

When `COMPANIONATION_LOCAL_BLOB_DIR` is set, photo upload, download and delete operate on
files in that directory instead of Azure Blob Storage. The UI test runner points it at a
throwaway folder so profile-photo journeys never touch a live storage account. When the
variable is unset, behavior is unchanged.

- **Verify:** `Services\UiTests` real-app `app-tests\onboarding.spec.ts` (profile picture upload) via `npm run test:app` in `Services\UiTests`. See Services Unreleased.
- **Risk:** photo upload/download/delete paths in `Database`; production never sets the variable.
- **Files:** `CompanioNationAPI\Database.cs`.
- **Commit:** pending.

### Security - update validation, cryptography and application dependencies

Update the .NET 10 component packages to 10.0.16 and promote patched
`Microsoft.Bcl.Cryptography` 10.0.16 to address GHSA-rqwp-67g9-2w53 and
GHSA-jhxf-6qff-p2jg. Update SQL client, storage and test dependencies while
preserving the floating Components reference. See Services Unreleased for the
corresponding full component and host package updates.

- **Verify:** restore and audit the Core projects with `dotnet list package --vulnerable --include-transitive`; run the PWA, Shared and Services tests.
- **Risk:** SqlClient 8 changes connection and pooling defaults; application startup, database access, rendering, SignalR and test discovery share these dependencies. Validate against staging before promotion.
- **Files:** `CompanioNation.Shared\CompanioNation.Shared.csproj`, `CompanioNation.Components.Stub\CompanioNation.Components.Stub.csproj`, `CompanioNationPWA\CompanioNationPWA.csproj`, `CompanioNationAPI\CompanioNationAPI.csproj`, `CompanioNation.Shared.Tests\CompanioNation.Shared.Tests.csproj`, `CompanioNationPWA.Tests\CompanioNationPWA.Tests.csproj`, `CHANGELOG.md`.
- **Commit:** pending.

### Fixed - update toast never strands the user on a stale build

Clicking the "new version available" toast's Refresh button ran the service-worker
activation flow, and if that flow failed (unavailable registration, a rejected
`registration.update()`, or an install/activation timeout) the catch block showed a
"couldn't update" message and did NOT reload — leaving the user on the stale build with
no way forward and no error log. The refresh path now falls back to clearing the offline
caches and reloading unconditionally, so a failed activation degrades to a plain reload
instead of a dead end.

- **Verify:** `Core\CompanioNationPWA.Tests\Js\pwa-update-flow.test.js` — "failed activation still reloads via the cache-clear fallback" and "successful activation reloads" (23 checks).
- **Risk:** the PWA update/activation path (`refreshForUpdate` in `MainLayout.razor`, `cnActivateUpdate` in `pwa-install.js`); the success path is unchanged.
- **Files:** `CompanioNationPWA\Layout\MainLayout.razor`, `CompanioNationPWA.Tests\Js\pwa-update-flow.test.js`.
- **Commit:** pending.

### Fixed - database gate with no declared floor

A method declaring no schema floor no longer blocks or reads the database when its cached stamp is unknown. This corrects the uncommitted database-gate implementation, not a released commit. See Services Unreleased for related staging safeguards.

- **Verify:** `DatabaseVersionContractTests.NoDatabaseFloorDoesNotRequireAReadableSchema`.
- **Risk:** Per-method schema gate; methods declaring a floor remain fail-closed.
- **Files:** `CompanioNationAPI\CompanioNationHub.cs`, `CompanioNation.Shared.Tests\DatabaseVersionContractTests.cs`.
- **Commit:** pending.

### Fixed - SQL project builds with the installed .NET 11 SDK

Updated `MSBuild.Sdk.SqlProj` from 4.3.0 to 5.0.0; the previous version rejected .NET 11 even
though the project still targets .NET 10. The Azure SQL target remains unchanged. See Services
Unreleased for the related rollback decision work.

- **Verify:** Build `CompanioNationDB.csproj` in Release with .NET 10 and .NET 11; neither build publishes the database.
- **Risk:** DACPAC build and publish tooling; staging and production have not been changed.
- **Files:** `CompanioNationDB\CompanioNationDB.csproj`.
- **Commit:** pending.

### Fixed - surface FCM third-party authentication failures

Third-party push authentication errors now use the durable error pipeline and preserve the device
registration; ordinary per-notification errors remain informational. This corrects the uncommitted
logging-standardization change below. See the Services Unreleased promotion-safety entry.

- **Verify:** Build `CompanioNationAPI`; inspect the `ThirdPartyAuthError` branch in `FcmPushService`.
- **Risk:** FCM push reporting and device-token retention.
- **Files:** `CompanioNationAPI\FcmPushService.cs`.
- **Commit:** pending.

### Changed - standardize server logging on the durable `ErrorLog` facade

Business-code logging in `Core\CompanioNationAPI` mixed `Console.WriteLine` calls that Azure never
captures with the `ErrorLog` facade that reaches blob logs / App Insights through the host
`ILogger`. The remaining stragglers now go through the facade at `Info` level (a breadcrumb, never
an error email), so every server-side message has one path and one level policy:

- `Database.WarmupAsync` failure -> `ErrorLog.LogInfo`. Deliberately not loud: the schema check
  that runs immediately after reports the same underlying failure as a real error, so emailing here
  would spend budgeted error-mail quota twice for one fault.
- `FcmPushService` invalid/unregistered tokens and transient FCM errors -> `ErrorLog.LogInfo`.
- `PushService` null / `ArgumentNullException` / `JsonException` deserialization failures and
  `WebPushException` outcomes -> `ErrorLog.LogInfo`.

These are all soft, per-notification outcomes (an invalid token is normal device churn; a transient
push failure is retryable), so the error-reporting policy makes them `Info`, never emailed. The
intentional `Console`/`Trace` sites are left alone: the `ErrorLog` facade's null-logger fallback,
the `ErrorLogImplementation` fail-safe, the startup-crash last resort in
`Services\CompanioNationServices\Program.cs`, and the open-source `DefaultErrorLogger` /
`DefaultEmailSender` stubs.

- `Verify:` `CompanioNationAPI.csproj` builds clean; on a local F5 with the host logger attached,
  send a push to a dead subscription (or let warmup hit a stopped LocalDB) and confirm the
  breadcrumb lands in the App Service blob log / App Insights trace instead of only stdout.
- `Risk:` these call sites previously produced zero durable output; the only behavioural risk is
  volume, and each is `Info` so none consumes the 6-per-30-minutes error-email budget.
- `Files:` `Core\CompanioNationAPI\Database.cs`, `Core\CompanioNationAPI\FcmPushService.cs`,
  `Core\CompanioNationAPI\PushService.cs`.
- `Commit:` pending

### Fixed - audit pass over the new version-contract tooling (found by review, before any deployment)

- **The startup schema read could still crash the host.** `CheckSchemaVersionAsync` documented
itself as "never throws", but only caught `SqlException`. A missing or malformed
`COMPANIONATION_DATABASE` connection string throws `ArgumentException` / `InvalidOperationException`
/ `FormatException` out of `SqlConnection`/`OpenAsync` before any SQL runs, so the awaited call in
`Program.cs` could still refuse to boot - the exact showstopper this pass set out to remove. It now
catches `Exception`; an unreadable stamp logs loudly through the error pipeline and the host starts.
- **A hand-bumped global database floor was removed** (`HubContract.MinimumDatabaseVersion`). It had
to be advanced on every schema-promoting release, and it rejected the legitimate rollback state
(old build, newer schema). The *Added* entry above is corrected accordingly;
`DatabaseVersionContractTests` now fails if the constant is ever reintroduced.
- **A schema mismatch no longer emails anyone.** Build-newer-than-schema (the minutes between the
slot swap and the DACPAC publish) and schema-newer-than-build (after a rollback swap) are designed
states, so `Database.CheckSchemaVersionAsync` reports them as a `LogInfo` breadcrumb; only an
unreadable stamp is a loud error. The one real page remains the gate's own sanity check,
de-duplicated by `DatabaseUpdateState.TryClaimGateAlert` (one alert per process lifetime) so a
single stuck gate cannot eat the 6-per-30-minutes error-mail quota.
- **The gate's cached stamp self-heals.** `RequiresDatabaseUpdate` re-reads `cn_db_version` on its
slow path when the cached value looks too old, so an instance that never received
`POST /api/db-update/set-active` still opens after a promotion.
- **The update banner cannot crash the client.** `MainLayout.OnDatabaseUpdate` is an `async void`
handler that waits 90 seconds; it now checks a `_disposed` flag set first in `Dispose()` and
swallows its own exceptions, so navigating away mid-wait cannot throw into the WASM runtime.
- **The diagnostic wording helper was removed.** `SchemaCompatibility.Problem` existed only to
phrase the startup breadcrumb's log line; it is inlined into `CheckSchemaVersionAsync`, and its
numeric-ordering tests already live in `ClientVersionTests`.
- `Verify:` `DatabaseVersionContractTests` (4, all passing) plus `ClientVersionTests`. The banner
path needs a live call to a method that declares a newer required schema while
`POST /api/db-update/set-active { "active": true }` is set.
- `Risk:` every gated method now depends on the shared helper; the boot path is diagnostic-only, so
a genuinely wrong schema is caught by the gate and by the CI pre/post DACPAC tests rather than by a
refused startup.
- `Files:` `Core\CompanioNation.Shared\HubRequests.cs` (removed `SchemaCompatibility.cs`),
`Core\CompanioNation.Shared.Tests\DatabaseVersionContractTests.cs` (renamed from
`SchemaCompatibilityTests.cs`), `Core\CompanioNationAPI\Database.cs`,
`Core\CompanioNationAPI\DatabaseUpdateState.cs`, `Core\CompanioNationAPI\CompanioNationHub.cs`,
`Core\CompanioNationPWA\Layout\MainLayout.razor`.
- `Commit:` pending

### Added - version contracts on both sides of the hub, so a version gap is a soft result instead of a broken app

Both sides of the hub answer a version gap with a soft result the UI can render rather than an error
the user cannot act on, but they are declared in different places on purpose:

- **server vs database — per method, never global.** A hub method that genuinely needs a newer
  schema names the `cn_db_version` it requires; until production reaches it, the call returns
  `DatabaseUpdateInProgress` (600001) and the client shows "database maintenance is in progress, the
  new feature will be available in a few minutes". There is deliberately **no** global
  `HubContract.MinimumDatabaseVersion` constant: an absolute floor has to be hand-bumped on every
  schema-promoting release, and it also rejects the *legitimate* rollback state (old build, newer
  schema). A database newer than the build is therefore not a fault — only a method that actually
  needs a specific schema has a contract, and it states that contract itself.
- **server vs client — one global floor.** `HubContract.MinimumClientVersion` (600000
  `ClientUpgradeRequired`), because an old client bundle is a single fact about the whole app
  rather than a per-method need.

`SchemaCompatibility.Problem(databaseVersion, buildVersion)` is the shared *diagnostic*: it returns
`$null` on an exact match and otherwise reports which side is ahead ("older than"/"newer than") for
a log line. `ClientVersion.IsOlderThan` stays the one comparer both contracts use.

That verdict is **not** a startup gate. `Database.CheckSchemaVersionAsync` (renamed from
`ValidateSchemaVersionOrThrowAsync`; the `throwOnMismatch` parameter is gone) caches the stamp for
the per-method checks, reports an unusable one loudly through the durable error pipeline, and lets
the host start anyway. A build that refuses to boot is a full outage, and during a promotion the
schema legitimately trails the build (between the slot swap and the DACPAC publish) and
legitimately leads it (after a rollback swap), so neither direction may block startup. Combined
with the removal of the production-only throw, the app no longer has a dev/prod split on this path.

`DatabaseUpdateState` holds the database version and the update-in-progress flag in memory, so the
check costs nothing per call and is refreshed by the promotion script through
`POST /api/db-update/set-active`.

**No existing hub method calls the check.** Everything deployed today is compatible with the
current schema, so the tooling ships installed and unused; a future method that needs a newer
schema adds one line (`RequiresDatabaseUpdate`). A method that is refused while no update is in
progress logs an error, because that combination means someone must intervene by hand.

- `Verify:` `SchemaCompatibilityTests` (11 tests) in `Core\CompanioNation.Shared.Tests` — including
  one that fails if a global database floor constant is ever reintroduced. Runtime:
  `POST /api/db-update/set-active { "active": true }`, call a method that declares a newer required
  schema, see 600001 and the banner in `MainLayout`; clear it and the same call succeeds. Startup:
  point the host at a database whose `cn_db_version` differs from the build and confirm it still
  starts and logs one breadcrumb, never an error email — build-newer and build-older are both
  designed states during a promotion.
- `Risk:` Any gated method must use `RequiresDatabaseUpdate`; hand-rolling the comparison returns
  the wrong code and the client will log it as a real error. The comparer is shared, so a change to
  `ClientVersion.IsOlderThan` moves both contracts at once.
- `Files:` `Core\CompanioNation.Shared\SchemaCompatibility.cs` (new),
  `Core\CompanioNation.Shared.Tests\SchemaCompatibilityTests.cs` (new),
  `Core\CompanioNation.Shared\SharedTypes.cs`, `Core\CompanioNation.Shared\HubRequests.cs`,
  `Core\CompanioNationAPI\DatabaseUpdateState.cs` (new), `Core\CompanioNationAPI\Database.cs`,
  `Core\CompanioNationAPI\CompanioNationHub.cs`,
  `Core\CompanioNationPWA\CompanioNationSignalRClient.cs`,
  `Core\CompanioNationPWA\ICompanioNationSignalRClient.cs`,
  `Core\CompanioNationPWA\Layout\MainLayout.razor`,
  `Core\CompanioNationPWA\Resources\Layout\MainLayout{.es,.fr,.ja,.pt,.zh}.resx`
- `Commit:` pending

Server-side counterpart (the promotion order, the operator endpoint, the schema store):
`Services\CHANGELOG.md`, "Promotion is now zero-downtime".
### Fixed - the CompanioNita glyph on CompanioNitasCorner was squashed out of shape

The icon rendered as an 80x140 box around a 128x128 (square) PNG, so it looked horizontally
compressed and vertically stretched. Two independent causes stacked:

- The markup carries `width="80" height="80"` presentational attributes, and the component's
  scoped CSS only overrode the height, so the width stayed pinned at **80px**.
- `height: 5em` on an `<img>` resolves `em` against the **inherited font-size of the parent
  `<h3>`** (~28px), not against 16px, so 5em is **~140px**, not 80px.

The fix adds `width: auto` and `object-fit: contain` to `Pages/CompanioNitasCorner.razor.css`,
which is what the other three copies of this class (`Home`, `AdviceOfTheDay`, `Contact`) already
do. The glyph now renders square at its intended 5em.

**Verify:** open `/CompanioNitasCorner` (and `/CompanioNitasCorner/1`) and confirm the glyph is
round rather than egg-shaped; in DevTools the computed `width` and `height` are equal. The image
file itself is 128x128, so any non-square rendered box is the bug.
**Risk:** scoped CSS for one page only; no other `.companionita-icon` copy changed. `Contact`'s
copy still lacks `width: auto` but is correct today because its parent is a plain `<div>` (16px
font-size), so 5em is 80px and matches the attribute; it would distort if that container ever
gained a larger font-size.
**Files:** `Core\CompanioNationPWA\Pages\CompanioNitasCorner.razor.css`, `Core\CHANGELOG.md`
**Commit:** pending

### Changed

The entry below had the job watch `CutoverState` (the promotion's user-facing gate). That made two
independent ideas of "busy" and forced the job to infer a promotion's intent from a UI flag. Both
sides now share **one** handshake: `MaintenanceState`, claimed by whoever is writing.

- `MaintenanceState.TryAcquire()` is a single atomic test-and-set, so "check the flag" and "take the
  flag" are one operation and cannot race. It returns false only if *something else* already holds
  it; it does not set-then-check-and-throw.
- `RunDailyMaintenanceWhenIdleAsync` claims the flag, and on a conflict reports once, waits
  `PromotionConflictRetryDelay` (10 minutes) and retries, up to `MaxPromotionConflictRetries` (12).
  The flag is released in a `finally`, so a failed run does not leave it held.
- **Only the first conflict and the final give-up are emailed.** Every retry used to email, so a
  single overlap could emit 13 messages into a budget of 6 per 30 minutes, crowding out real
  failures. Retries now log at info level and stay silent.
- The conflict message states what is actually known — this slot's flag is held by *something else*
  (a promotion tonight, or a stuck process) — and, because an in-process promotion is not the only
  explanation, tells the operator the process may be dead or wedged and should be checked and
  restarted if needed. The give-up message says plainly that nothing was written and that a hung
  promotion looks identical from here.
- `MaintenanceState`'s remarks no longer claim ownership is enforced on release: acquiring is
  atomic, releasing is not ownership-checked, and each caller releases only the claim it made in
  its own process. A restart is the cure for a stranded flag.

Verify: `CompanioNationServices.Tests.CutoverGateTests` —
`Maintenance_WhenFlagFree_RunsAndReleases`, `Maintenance_WhenPromotionHoldsFlag_DoesNotRun_ReportsAndGivesUp`,
`Maintenance_WhenPromotionReleasesWhileWaiting_ThenRuns`.
Risk: the flag is per-process, so this assumes one instance per slot — the same assumption the gate
already makes. A process that dies while holding the flag leaves it held only until the host
recycles it.
Files: `CompanioNationAPI\MaintenanceEventService.cs`, `CompanioNationAPI\MaintenanceState.cs`
Commit: pending

### Changed — the nightly maintenance job will not run while a promotion is in progress

> **Superseded in part** by the entry above: the job now waits on `MaintenanceState`, not
> `CutoverState`, and the conflict is emailed only once per attempt-burst. The test names quoted
> below are the old ones — use the entry above.

The scheduled AI-advice job and the promotion script both write to the database, and nothing stopped
them overlapping: `MaintenanceEventService` had no awareness of the cutover gate at all. On a
promotion night the job could start mid-copy, write into the staging database that was being
assembled, and have that write silently replaced (or become the only surviving copy) depending on
which side of the copy it landed. Companion to the Services entry of the same name, which adds the
script-side refusal.

- `MaintenanceState` is a new in-memory, per-process flag ("the nightly job is writing right now"),
  deliberately modelled on `CutoverState`: one writer, no persistence, no lease, no heartbeat. It
  exists so the running process can report what it is doing; it is not a lock and must never be
  used as one.
- Both entry paths (the >24 h catch-up run at start-up and the scheduled run) now go through
  `RunDailyMaintenanceWhenIdleAsync`. It sets `MaintenanceState` **first**, then waits while
  `CutoverState.Active`, reporting each conflict through the standard error pipeline and retrying
  every 10 minutes. It gives up after 12 attempts (2 h), logging an explicit "SKIPPED — nothing was
  written" rather than running late into an unknown state. The flag is cleared in a `finally`.
- `RunDailyMaintenanceAsync` is now `public virtual` so tests can observe "did it run" without
  executing the real AI work.

Verify: `CompanioNationServices.Tests.CutoverGateTests` — `Maintenance_WhenGateClosed_DoesNotRun_ReportsAndGivesUp`,
`Maintenance_WhenGateOpen_RunsAndClearsFlag`, `Maintenance_WhenPromotionFinishesWhileWaiting_ThenRuns`
(the third waits a few milliseconds, not 10 minutes, via `PromotionConflictRetryDelay`).
Risk: the nightly job now depends on `CutoverState`, so a bug there delays or skips maintenance (it
fails towards *not writing*, which is the safe direction); the catch-up guard only sees this
process's in-memory gate, so a promotion running against the other slot is invisible to it.
Files: `CompanioNationAPI\MaintenanceEventService.cs`, `CompanioNationAPI\MaintenanceState.cs`
Commit: pending

### Fixed — the hub filters were never in SignalR's pipeline, and the client dismissed the freeze on any completed call

On the 2026-11-26 promotion the production overlay showed for about a second and then vanished
while data was still being copied, and a real user message was written through the hub and then
overwritten by the copy. **This entry supersedes the earlier reading that blamed the client alone;
the server hole was the primary defect.** Companion to the Services entry of the same name.

**1. `CutoverGateHubFilter` had never executed.** `AddCompanioNationCore` only registered the
filters in DI (`services.AddSingleton<IHubFilter, CutoverGateHubFilter>()`). SignalR builds its
invocation chain solely from the `HubOptions.HubFilters` list that `options.AddFilter<T>()`
populates, and `AddFilter` appeared nowhere in the repo — so the gate filter's `InvokeMethodAsync`
never ran and every hub method executed normally while the HTTP middleware correctly returned 503.
`ErrorLoggingHubFilter` was dead in the same way, which is why hub-invocation exceptions could
escape unlogged. Both are now added inside `services.AddSignalR(options => { options.AddFilter<…>(); })`
with the gate first (a refused call never reaches the logging filter or the method body), the
concrete types registered so `AddFilter<T>` can resolve them, and the `IHubFilter` registrations
forwarding to those same instances so exactly one of each exists.

**2. That hole is also the one-second overlay flash.** Because hub calls were not gated, an
ordinary call that started just before the freeze completed normally during it, and the old client
dismissed the overlay on any completed non-refusal response. With the gate wired, such a call is
refused instead; the blanket dismissal is removed regardless, so the overlay now only clears when
the client has positive evidence the freeze ended.

- Client: completed hub calls no longer call `RaiseCutoverChanged(false)`. Only the server's
  `CutoverChanged(false)` broadcast or a status poll returning 200 clears the overlay.
- Client: the status poll no longer fails open (a timeout/5xx/dropped network used to dismiss the
  overlay); only 200 dismisses and only 503 asserts. Poll interval while the overlay is visible is
  10 s (was 90 s). The overlay is still never shown to an idle client.
- Client: a gated stream (`\u0001<ServiceUnavailable>:message`) now shows the overlay like a gated
  wrapper call.
- Server: the four streaming hub methods (`StreamAskCompanioNita`,
  `StreamAskCompanioNitaAboutConversation`, `AdminCheckAllPhotos`, `AdminClassifyUsers`) cannot be
  covered by the filter — it sees the stream object before it is enumerated — so they now gate
  themselves with `CutoverState.TryBeginWork()` and `yield break` with a ServiceUnavailable marker.
  Any new streaming hub method must do the same.
- Server: every non-streaming hub call is counted in `CutoverState.InFlight` for its duration so the
  promotion script can wait for running work to finish before exporting.

Verify: `CompanioNationServices.Tests.CutoverGateTests` (9 tests). `HubOptions_ContainsBothFilters_GateFirst`
is the one that pins the real pipeline: it builds the container, resolves `IOptions<HubOptions>` and
asserts the configured filter types are exactly `[CutoverGateHubFilter, ErrorLoggingHubFilter]` in
that order. Manual: during a promotion freeze, use the app and confirm every action returns the
overlay message, a CompanioNita question shows the overlay, and the overlay only clears after the
gate is released.
Risk: every hub call now passes through the gate filter, so a regression there affects all hub
traffic (the wiring test exists for exactly that reason); the client overlay lifecycle is shared with
the update-available and reconnect flows; a gate that is never released leaves the overlay up until a
200 or the broadcast, by design.
Files: `CompanioNationAPI\CoreServiceExtensions.cs`, `CompanioNationAPI\CutoverState.cs`,
`CompanioNationAPI\CutoverGateHubFilter.cs`, `CompanioNationAPI\CompanioNationHub.cs`,
`CompanioNationPWA\CompanioNationSignalRClient.cs`, `CompanioNationPWA\Layout\MainLayout.razor`
Commit: pending

### Fixed — the cold-boot loading counter stays inside its button

The landing page's pre-boot login CTA appends the cache progress ("1.4/2.9 MB · 48%") to its
"Loading…" busy label. That label was an absolutely-centered overlay sized to its text, so the
long busy text spilled out of both sides of the button. While a button with a custom busy label
is loading, the idle label is now removed from layout (`display: none`) and the busy content is
laid out in the button's normal flow, wrapping as needed, so the button grows to contain it
instead of the text escaping the button. Spinner-only buttons are unchanged.

- **Verify:** open `/`, throttle the network (DevTools → Network → Slow 4G) so the pre-boot
  reveal fires, then reload: the "Loading… x/y MB · z%" label must stay within the green CTA's
  rounded border at desktop and mobile widths.
- **Risk:** `ActionButton` is shared, but only `LandingPage` supplies `BusyContent`; the new
  rules are gated on the `has-busy-content` class so every other button renders as before.
- **Files:** `Core\CompanioNationPWA\Components\ActionButton.razor`,
  `Core\CompanioNationPWA\Components\ActionButton.razor.css`,
  `Core\CompanioNationPWA\Pages\LandingPage.razor.css`
- **Commit:** pending

### Fixed — soft bounces and spam holds are recorded and shown to the account owner

The email delivery webhook (`/api/email/events`) used to drop every transient report, so a
soft bounce such as a full mailbox (ACS `Failed`) was invisible. It is now written to the
account (`email_delivery_state = 2` plus the error text), and the existing banner and Settings
warning tell the owner to fix the address; a later `Delivered` clears it and a permanent
bounce is never downgraded. Mail the provider quarantined or filtered as spam (`Quarantined`,
`FilteredSpam`) gets its own state, `HeldAsSpam` (4), because the address is fine: the gate
and Settings ask the owner to check their spam folder and add `Info@companionation.com` to
their contacts, and never to change the address. The new strings exist in all six cultures.

- **Verify:** `EmailDeliveryEventParserTests` (Services test project) and `AuthGateTests`.
- **Risk:** affected users now see a delivery prompt. Old clients treat the unknown state 4 as
  "no warning", so they are unaffected. Not deployed until promoted.
- **Files:** `Core\CompanioNationAPI\EmailDeliveryEvents.cs`, `Core\CompanioNationAPI\CoreServiceExtensions.cs`,
  `Core\CompanioNation.Shared\SharedTypes.cs`, `Core\CompanioNationDB\dbo\Stored Procedures\cn_record_email_delivery.sql`,
  `Core\CompanioNationPWA\Layout\MainLayout.razor`, `Core\CompanioNationPWA\Pages\Settings.razor`,
  `Core\CompanioNationPWA\Resources\Layout\MainLayout*.resx`, `Core\CompanioNationPWA\Resources\Pages\Settings*.resx`,
  `Core\CompanioNationPWA.Tests\AuthGateTests.cs`
- **Commit:** pending

### Fixed — Facebook login diagnostics protect credentials

Facebook provider responses are no longer logged. A missing profile email is a localized,
soft sign-in outcome; provider failures are reported without credential-bearing payloads.
Client diagnostics omit navigation queries and fragments. See the Services test entry.

- **Verify:** `FacebookLoginTests` and `FacebookDiagnosticsTests`.
- **Risk:** OAuth login and client error diagnostics; existing login and session handling remain in place.
- **Files:** `Core\CompanioNationAPI\Database.cs`,
  `Core\CompanioNationPWA\CompanioNationSignalRClient.cs`,
  `Core\CompanioNationPWA\Pages\Auth\FacebookCallback.razor`,
  `Core\CompanioNationPWA\Resources\SharedStrings*.resx`,
  `Core\CompanioNationPWA.Tests\FacebookDiagnosticsTests.cs`
- **Commit:** pending

### Changed — message pushes summarize server-side unread messages

The existing message-send stored procedure returns the recipient's unread texts, excluding
ignored senders, as the last `@push_body_length` (300) characters of each message — `RIGHT()`
clips inside SQL, so a single enormous body is never materialized or shipped to the app. Only
the newest 20 unread rows are read (`TOP (20)` over `message_id DESC`): a banner cannot show
more, and a flood of one-character messages must not become a large read. The
server joins those texts oldest-first, so a collapsed notification reads top-down and ends
with the newest text, then keeps only the final 300 code points of that summary behind a
leading ellipsis. The same bounded body is sent through both Web Push and FCM, and the workers
display it unchanged; this supersedes the earlier client-side accumulation entries below.
Because the retained part is the tail, a summary that does not fit is cut at the front rather
than the end, and a long message contributes its ending. The shared payload builder may clip
further to leave room for Web Push encryption and metadata. If nothing remains unread by the
snapshot, no message push is sent. See the Services database entry.

- **Verify:** `PushNotificationTextTests`, `node Core\CompanioNationPWA.Tests\Js\push-notification-body.test.js`,
  and the isolated LocalDB stored-procedure check.
- **Risk:** the body is a snapshot at send time; notification delivery may be delayed or reordered.
  The procedure gained a parameter, so the database must be published before (or together with)
  the app, or message pushes stay silent until it is.
- **Files:** `Core\CompanioNationDB\dbo\Stored Procedures\cn_send_message.sql`,
  `Core\CompanioNation.Shared\SharedTypes.cs`, `Core\CompanioNationAPI\Database.cs`,
  `Core\CompanioNationAPI\CompanioNationHub.cs`, `Core\CompanioNationAPI\PushNotificationText.cs`,
  `Core\CompanioNationAPI\PushService.cs`, `Core\CompanioNationAPI\FcmPushService.cs`,
  `Core\CompanioNationPWA\wwwroot\service-worker.js`, `Core\CompanioNationPWA\wwwroot\service-worker.published.js`,
  `Core\CompanioNation.Shared.Tests\PushNotificationTextTests.cs`,
  `Core\CompanioNationPWA.Tests\Js\push-notification-body.test.js`
- **Commit:** pending

### Fixed — push body truncation preserves emoji

Server-side truncation keeps the existing 300 UTF-16-unit limit and leading text, but does
not cut through a surrogate pair at the boundary. This applies to Web Push and FCM.

- **Verify:** `CompanioNation.Shared.Tests.PushNotificationTextTests`.
- **Risk:** only a boundary-straddling character is omitted; the existing ellipsis remains.
- **Files:** `Core\CompanioNationAPI\PushNotificationText.cs`,
  `Core\CompanioNation.Shared.Tests\PushNotificationTextTests.cs`
- **Commit:** pending

### Removed — empty SQL placeholders

Removed the two already-empty `cn_email_apply_delivery_report.sql` and
`cn_email_worker_beat.sql` files. They contained no schema definitions; see the Services
changelog for the database note.

- **Verify:** build `Core\CompanioNationDB\CompanioNationDB.csproj`.
- **Risk:** no database object definition was present in either file.
- **Files:** `Core\CompanioNationDB\dbo\Stored Procedures\cn_email_apply_delivery_report.sql`,
  `Core\CompanioNationDB\dbo\Stored Procedures\cn_email_worker_beat.sql`
- **Commit:** pending

### Fixed — overlapping message notifications retain their history

Message pushes in the same service worker now serialize their read-and-replace operations.
The notification also remembers when older messages were pruned, including across body-less
pushes. Removed the unused `SHOW_NOTIFICATION` message handler and its test; the live push
path is unchanged. This corrects the verification details in the accumulation entry below.

- **Verify:** `node Core\CompanioNationPWA.Tests\Js\push-notification-body.test.js` (86 checks),
  including overlapping pushes, display failure recovery, and a body-less push after pruning.
- **Risk:** serialization applies only within one running worker; the stored history represents
  the visible notification, not a database query of unread messages. Native iOS FCM pushes
  do not pass through this service worker.
- **Files:** `Core\CompanioNationPWA\wwwroot\service-worker.published.js`,
  `Core\CompanioNationPWA\wwwroot\service-worker.js`,
  `Core\CompanioNationPWA.Tests\Js\push-notification-body.test.js`
- **Commit:** pending

### Changed — a collapsed message notification keeps every unread message

Every message push uses the same notification tag (`new_message`), so the platform REPLACES
the visible notification instead of stacking them — a burst of messages left only the last
text readable. The service workers now accumulate:

- Each shown notification stores the texts it displays in `data.messages`; the next push reads
the visible notification with `self.registration.getNotifications({ tag })`, appends the new
body, and re-shows one notification with a multi-line body.
- The body is clipped to **300** code points and keeps the **newest** text with a leading `…`,
because the older messages are the ones most likely already read.
- Clipping slices by code point (`Array.from`), so an emoji is never split into half a
surrogate pair; pruning measures by code point too, so an emoji-dense history is not
clipped until its visible length genuinely exceeds 300.
- Stored history is bounded by *what the body can display*, not by a message count: only the
newest 300 characters are ever shown, so `pruneMessages` drops the oldest messages while the
remaining suffix still fills the body. The rendered body is byte-identical to keeping the whole
history (a test pins this), and `data.messages` stays around 600 characters instead of growing
without bound. An arbitrary count cap was rejected on purpose: it discarded short messages that
all fitted on screen (100 unread `hi` messages are 300 characters) while storing 6 KB of long
ones that could never be displayed.
- `data.messages` is a plain array of strings so it survives the structured clone into
`Notification.data`.
- Only `tag === 'new_message'` accumulates. Promotional/admin pushes keep their own tag and
are untouched.
- `getNotifications` is unavailable in older browsers; the failure is caught and degrades to a
single-message body rather than dropping the notification. A notification left by an older
build has no `data.messages`, so it simply restarts the list.

- **Verify:** `node Core\CompanioNationPWA.Tests\Js\push-notification-body.test.js` (74 checks)
  runs both workers and pins the first message, the append, the sender/title change, the
  promotional bypass, the 300-code-point clip, the surrogate-pair safety, the emoji-under-cap
  retention, the legacy-notification reset, the missing-`getNotifications` fallback, the
  prune-is-invisible guarantee, bounded history, short-message retention, an oversized single
  message, a body-less push, and the in-page `SHOW_NOTIFICATION` path (same tag, same accumulation).
  Manually: send two messages from another account while the app is closed — one notification
  shows both texts.
- **Risk:** the push path is the only code touched; `notificationclick` navigation and the
  `message_received` postMessage to open windows are unchanged and still asserted. The body is
  capped at 300 characters because a Web Push payload is limited to ~4 KB.
- **Files:** `Core\CompanioNationPWA\wwwroot\service-worker.published.js`,
  `Core\CompanioNationPWA\wwwroot\service-worker.js`,
  `Core\CompanioNationPWA.Tests\Js\push-notification-body.test.js`
- **Commit:** pending

### Changed — the cache counter is byte-proportional (`Loading… 1.4/2.9 MB · 48%`)

The counter advanced one step per file, so it read `150/312` while a single 8 MB
`dotnet.native.wasm` was still downloading — file counts are a poor proxy for time. Progress
is now measured in bytes: `Loading… 1.4/2.9 MB · 48%`.

The precache manifest carries only `url` + `hash`, so the byte sizes are measured at build
time and emitted as a sidecar next to it:

- `CompanioNationPWA.csproj` runs an inline Roslyn task that stats every manifest asset and
  writes `service-worker-asset-sizes.js` (`self.cnAssetSizes = {"url": bytes, …}`). It runs
  right after the manifest is generated so the URLs match exactly, and the file is registered
  as a static web asset so it is served in dev and published with the app.
- The file is tagged `AssetTraitName=BlazorServiceWorker`, which keeps it OUT of the precache
  manifest — otherwise the client would need a size for the size file itself.
- A publish-side target re-measures against the *published* manifest, which lists a different
  (smaller, AOT/trimmed) asset set than the build manifest. Verified with a real Release
  publish: 165 assets / 38,968,887 bytes, and the published manifest cross-checks with **0**
  missing sizes.
- The asset is registered with `AssetKind=All`. This is load-bearing: a `Build`-only asset is
  dropped by the publish pipeline, so production would 404 the size list and silently fall
  back to per-file counts. Do not "tidy" it back to `Build`.
- The counter is **all-or-nothing**: if the size list is missing, stale, or does not cover
  every precached asset, it falls back to the file count instead of claiming 100% early.
- It is **invisible on localhost dev, by design**: dev serves `wwwroot\service-worker.js`, the
  deliberate no-op stub (no `fetch` handler, no `caches.open`, no precache), so no
  `offline-cache-*` ever exists and the counter has nothing to count. See it on a published
  build — staging, or `dotnet publish` + any static server on `wwwroot`.
- Units are shared when they match, so it reads `1.4/2.9 MB`, never `1.4 MB/2.9 MB`.

- **Verify:** `node Core\CompanioNationPWA.Tests\Js\pwa-cache-progress.test.js` (12 checks)
  covers byte rendering, growth, the incomplete-size fallback and KB formatting. A build logs
  `Service worker asset sizes: 316 assets, 34,733,482 bytes`; a Release publish logs
  `165 assets, 38,968,887 bytes` and writes `wwwroot\service-worker-asset-sizes.js` (+ `.br`/
  `.gz`) to the publish output.
- **Risk:** the inline task sits in the static-web-asset pipeline, so a failure fails the
  build loudly. The counter still degrades to file counts if the sidecar is unavailable.
- **Files:** `Core\CompanioNationPWA\CompanioNationPWA.csproj`,
  `Core\CompanioNationPWA\wwwroot\pwa-install.js`,
  `Core\CompanioNationPWA.Tests\Js\pwa-cache-progress.test.js`
- **Commit:** pending

### Fixed — "Loading…" button no longer showed the cache counter (`Loading… 145/307`)

The cold-boot cache progress counter disappeared from the sign-in button's busy label.
It was deleted wholesale by `5b6d35f` ("Improve PWA update activation and caching"), which
rewrote the precache flow around `CN_PRECACHE` / `window.cnActivateUpdate` and dropped the
counter block as collateral. Nothing else replaced it, so users saw only a spinner.

The counter is restored with the original semantics plus two hardening fixes:

- counts **only** assets the worker actually precaches (from `service-worker-assets.js`),
  so runtime-cached extras can no longer push the numerator past the total (`183/165`)
- reads the cache belonging to **this** build (`offline-cache-<version>`), never an older
  tab's cache
- degrades to a bare count if the manifest is blocked, instead of rendering `0/0`
- is removed once `cnBlazorReady` is set, so a later busy state cannot read a stale
  `159/159`
- still renders if the busy label appears *after* caching has settled (the counter no longer
  depends on the cached count changing to draw itself)
- `aria-hidden`, because the button's `aria-label` already announces "Loading…"

It is read-only (Cache API + DOM text) and sends no messages, so it adds no console noise.

- **Verify:** `node Core\CompanioNationPWA.Tests\Js\pwa-cache-progress.test.js`;
  manually, throttle to Slow 3G, load the site cold and watch the sign-in button after ~1s.
- **Risk:** `pwa-install.js` is also the PWA update/install flow — after touching it, re-run
  `pwa-update-flow.test.js` and check the update toast and install prompt still work.
- **Files:** `Core\CompanioNationPWA\wwwroot\pwa-install.js`,
  `Core\CompanioNationPWA.Tests\Js\pwa-cache-progress.test.js` (new)
- **Commit:** pending

### Added — regression test for the cache counter

`pwa-cache-progress.test.js` runs the real counter block from `pwa-install.js` in a `vm`
sandbox with a stubbed Cache API. It pins the properties above, so the counter cannot
be silently deleted again.

- **Verify:** the test above, wired into CI in `Services\.github\workflows\build-and-test.yml`.
- **Risk:** none at runtime — test-only.
- **Files:** `Core\CompanioNationPWA.Tests\Js\pwa-cache-progress.test.js`
- **Commit:** pending

### Added — this changelog

- **Verify:** n/a (documentation).
- **Files:** `Core\CHANGELOG.md`
- **Commit:** pending

---

## History (seeded from git, before this changelog existed)

Entries below are reconstructed from commit subjects only — they have no `Verify:` detail
because it was never recorded. Treat them as "what changed when", not as test instructions.

| Date | Commit | Change |
|---|---|---|
| 2026-11-23 | `5b6d35f` | Improve PWA update activation and caching — new precache/activation flow; **removed** the cold-boot cache counter (see Unreleased) |
| 2026-11-23 | `51344f3` | Replace Guarantee with LINK; queue email delivery |
| 2026-11-21 | `d73dfb4` | Optimize service worker precaching |
| 2026-11-20 | `5e0d156` | Fix localized validation resource access |
| 2026-11-19 | `1e2462d` | Bound yesterday stats to complete days |
| 2026-11-19 | `cfd8dea` | Guard against cleared `CurrentUser` (login/session-restore path — high risk) |
| 2026-11-19 | `9ac3635` | Fix PWA install cache progress (the counter's last working version) |
| 2026-11-19 | `27f2e91` | Fix events opt-in switch flex layout |
| 2026-11-19 | `f155a27` | Add local event notification preferences |
| 2026-11-19 | `66f2fac` | Harden push registration diagnostics |
| 2026-11-15 | `417c40e` | Add daily CompanioNita query cap for paid users |
| 2026-11-02 | `ae62dbe` | Harden DOB validation and request diagnostics |
