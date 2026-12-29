namespace CompanioNationAPI;

/// <summary>
/// In-memory, per-instance view of the deployed schema: the cached <c>cn_db_version</c>
/// stamp used by the per-method database-version gate, plus the "a database update is
/// running" flag. Invariant: <see cref="CurrentVersion"/> is refreshed at startup, when an
/// update completes, and by the gate itself — but ONLY when the cached value already looks
/// too old for the requirement, so the steady state costs no database round trip.
/// </summary>
/// <remarks>
/// Mirrors <see cref="CutoverState"/>: in-memory and per-process, never persisted, so it
/// dies with the process and a restart silently clears the flag. That is deliberate — the
/// flag only exists to distinguish "the schema is behind because a promotion is running
/// (expected, soft)" from "the schema is behind with nothing running (a real fault)".
/// Lives in the API assembly so the SignalR hub and the host share one static.
/// </remarks>
public static class DatabaseUpdateState
{
    /// <summary>
    /// Schema release that introduced permanent account deletion, account-scoped
    /// unsubscribe, no-token LINK confirmation, login user-id binding, webhook auditing
    /// and webhook no-account-creation. Every method that depends on any of these must
    /// call the database-version gate before touching the database.
    /// </summary>
    public const string AccountSafetyMinimumSchemaVersion = "26.12.20.0";

    /// <summary>
    /// Schema release that introduced the admin image-scan stored procedures
    /// (cn_admin_get_all_photos, cn_admin_get_all_image_guids), which replaced inline SQL
    /// in the admin bulk-compliance and orphan-image scans.
    /// </summary>
    public const string AdminPhotoScanMinimumSchemaVersion = "26.12.25.0";

    /// <summary>
    /// Schema release that introduced the SEO browse nearby-fallback stored procedure
    /// (cn_browse_nearby_profiles). An older schema simply skips the fallback instead of
    /// failing the city page.
    /// </summary>
    public const string BrowseNearbyMinimumSchemaVersion = "26.12.29.0";

    private static volatile string? _currentVersion;
    private static volatile bool _inProgress;

    /// <summary>The cached deployed schema version, or null when it could not be read.</summary>
    public static string? CurrentVersion => _currentVersion;

    /// <summary>True while a schema update (DACPAC publish) is running against this instance.</summary>
    public static bool InProgress => _inProgress;

    /// <summary>Caches the deployed schema version (startup read, or after an update completes).</summary>
    public static void SetCurrentVersion(string? version) => _currentVersion = version;

    /// <summary>Sets the in-memory "database update in progress" flag for this process instance.</summary>
    public static void SetInProgress(bool inProgress)
    {
        _inProgress = inProgress;
        // Full fence: a caller that clears the flag has already refreshed CurrentVersion
        // above, so a hub call that observes !InProgress is guaranteed to see the new
        // version and stop returning DatabaseUpdateInProgress.
        Interlocked.MemoryBarrier();
    }

    /// <summary>
    /// Claims the one-time "the schema is too old but nothing is updating" alert for this
    /// process. Returns true only for the first claim, so a gated method that is called in a
    /// loop raises ONE alert instead of one per call (the error-email pipeline is budgeted and
    /// must never be flooded). One alert per process lifetime is enough: every subsequent
    /// occurrence during the same run is the same underlying fault, and the single message
    /// already carries the specific requirement that tripped it.
    /// </summary>
    public static bool TryClaimGateAlert() => Interlocked.Exchange(ref _gateAlerted, 1) == 0;

    private static int _gateAlerted;
}

/// <summary>Body contract for POST /api/db-update/set-active.</summary>
/// <param name="Active">
/// True to declare a database update in progress; false to declare it finished, which also
/// re-reads <c>cn_db_version</c> and refreshes <see cref="DatabaseUpdateState.CurrentVersion"/>.
/// </param>
public sealed record DatabaseUpdateSetActiveRequest(bool Active);
