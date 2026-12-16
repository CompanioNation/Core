using CompanioNation.Shared;
using Microsoft.AspNetCore.Components.Forms;

namespace CompanioNationPWA;

/// <summary>
/// Abstraction over the long-lived SignalR client so Blazor components can be
/// exercised in tests without a live hub connection.
/// </summary>
public interface ICompanioNationSignalRClient
{
    event Action OnLoginRequested;
    event Action OnSubscriptionRequested;
    event Action OnHubConnecting;
    event Action OnHubConnected;
    event Action OnHubDisconnected;
    event Action OnStateHasChanged;
    event Action OnUpdateAvailable;
    event Action OnEmailVerificationRequired;

    /// <summary>
    /// Raised when a hub call reports the server is in cutover (maintenance) mode, and
    /// again (with <c>false</c>) once a hub call succeeds normally. This is the fast
    /// path for showing/dismissing the branded maintenance overlay: it fires the moment
    /// any hub traffic crosses the gate, without waiting for the status poll.
    /// </summary>
    event Action<bool, string> OnCutoverChanged;

    /// <summary>
    /// Raised when a hub call reports that the database schema it needs has not been
    /// deployed yet (<c>ErrorCodes.DatabaseUpdateInProgress</c>) — a DACPAC publish is in
    /// flight. The message is shown to the user; it is never logged.
    /// </summary>
    event Action<string> OnDatabaseUpdate;

    bool IsPrerendering { get; }
    UserDetails? CurrentUser { get; }

    Task RequestLogin();
    void RequestSubscription();
    Task Initialize();
    Task<string> GetPWAVersion();
    Task<string> GetCurrentVersion();

    Task LogError<T>(ResponseWrapper<T> error);
    Task LogError(Exception i_ex);
    Task LogError(Exception i_ex, string? i_additionalInfo);
    Task LogError(string i_message);
    Task LogError(string i_message, Exception? i_ex, string? i_additionalInfo);
    Task LogClientError(ClientErrorReport errorReport);
    Task LogErrorPassive(string i_message);

    /// <summary>
    /// Sends an informational (non-error, non-emailing) message to the server's log.
    /// Best-effort; failures are swallowed so a benign event can never become an error.
    /// Use for expected user-flow events (e.g. expired OAuth state) that should not
    /// page the developer or consume the error-email budget.
    /// </summary>
    Task LogInfo(string i_message);

    Task SetMessageCount(int messageCount);
    Task UpdatePushToken(string pushToken);

    /// <summary>
    /// Turns push notifications off for the current device: clears the server-side push token,
    /// records the client-side opt-out, and unsubscribes the Web Push subscription. Returns true
    /// only when the server token was actually cleared; on failure nothing is torn down.
    /// </summary>
    Task<bool> DisablePushNotificationsAsync();

    Task Logout();
    Task RefreshCurrentUserAsync();
    Task<ResponseWrapper<UserDetails>> GetUserDetailsAsync();

    Task<ResponseWrapper<UserDetails>> Login(string i_email, string i_password);
    Task<ResponseWrapper<UserDetails>> LoginWithGoogle(string code, string code_verifier, string redirect_uri);
    Task<ResponseWrapper<UserDetails>> LoginWithApple(string code, string redirect_uri, string? firstName, string? lastName, string? emailHandoff);
    Task<ResponseWrapper<UserDetails>> LoginWithFacebook(string code, string code_verifier, string redirect_uri);
    Task<ResponseWrapper<UserDetails>> LoginWithTwitter(string code, string code_verifier, string redirect_uri);
    Task<ResponseWrapper<UserDetails>> LoginWithMicrosoft(string code, string code_verifier, string redirect_uri);
    Task<ResponseWrapper<OAuthConfig>> GetOAuthConfig();
    Task<CheckEmailResult> CheckEmailExists(string email);
    Task<bool> CreateNewUser(string email, string password);
    Task<ResponseWrapper<bool>> UnsubscribeFromEmails(string token);
    Task<bool> RequestPasswordReset(string i_email);
    Task<bool> ResendVerificationEmail();
    Task<bool> CheckVerificationCode(string i_verificationCode);
    Task<bool> ResetPassword(string i_verificationCode, string i_newPassword);
    Task<string> GetLoginGuid();
    Task<bool> IsLoggedIn();

    Task<ResponseWrapper<bool>> AcceptTermsAsync(int version);
    Task<bool> UpdateUserDetailsAsync(UserDetails userDetails);
    Task<(int, Guid)> UploadPhotoAsync(IBrowserFile file);
    Task<bool> DeleteProfileAsync();
    Task<Settings?> GetSettingsAsync();
    Task<List<UserImage>?> GetUserImagesAsync();
    Task UpdateImageVisibility(int imageId, bool isVisible);
    Task<bool> DeleteUserPhotoAsync(int imageId);
    Task<ResponseWrapper<bool>> RequestEmailChangeAsync(string newEmail);
    Task<ResponseWrapper<bool>> ConfirmEmailChangeAsync(string verificationCode);

    Task<List<Country>> GetCountries(string continent);
    Task<List<City>> GetNearbyCities();
    Task<List<City>> GetCities(string country, string searchTerm);
    Task<City> GetCity(int geonameid);
    Task<List<City>> GetNearestCities(double latitude, double longitude);

    Task<List<Companion>> GetContestLeaderBoard();
    Task<CompanioNitaAdvice?> GetCompanionitaAdviceById(int adviceId);
    Task<List<CompanioNitaAdvice>?> GetCompanionitaAdvice(int start, int count);
    Task<string> AskCompanioNita(int threadId, string i_message);
    Task<string> StreamAskCompanioNitaAsync(int threadId, string i_message, Action<string> onChunkReceived, Action<string>? onReasoningReceived = null);
    Task<string> StreamAskCompanioNitaAboutConversationAsync(int userId, Action<string> onChunkReceived, Action<string>? onReasoningReceived = null);
    Task<int> StartAdviceThreadAsync();
    Task<List<AdviceThread>?> GetAdviceThreadsAsync();
    Task<List<AdviceExchange>?> GetAdviceExchangesAsync(int threadId);
    Task SaveActiveThreadIdAsync(int threadId);
    Task<int> GetActiveThreadIdAsync();
    Task<List<Advice>> GetAdvice();

    Task<List<UserConversation>?> GetUserConversationsAsync();
    Task<UserConversation> StartUserConversationAsync(int userId);
    Task<List<UserMessage>?> GetMessagesWithUserAsync(int userId);
    Task<List<UserMessage>> GetIgnoredMessagesAsync();
    Task<int> SendMessageAsync(int userId, string messageText);
    Task<bool> AddIgnore(int userId);
    Task<bool> RemoveIgnore(int userId);
    Task<ReportResult?> ReportUserAsync(ReportRequest request);

    Task<List<Companion>?> FindCompanionsAsync(
        bool cisMale,
        bool cisFemale,
        bool other,
        bool transMale,
        bool transFemale,
        List<int> cities,
        int? ageFrom,
        int? ageTo,
        bool showIgnoredUsers,
        List<int>? badgeIds = null);

    Task<bool> UpdateImageReview(int imageId, int rating, string review);
    Task<bool> UpdateReviewVisibility(int imageId, bool isPublic);

    Task<string> GetLinkPayloadAsync();
    Task<(LinkedUser? Data, int ErrorCode)> RedeemQrLinkAsync(string code);
    Task<int> LinkEmailAsync(string email);
    Task<ResponseWrapper<UserDetails>> ConfirmEmailLinkAsync(string verificationCode);
    Task<ResponseWrapper<string>> RejectEmailLinkAsync(string verificationCode);
    Task<List<LinkedUser>?> GetLinkedUsersAsync();
    Task<int> UploadLinkPhotoAsync(int connectionId, byte[] imageData);
    Task<bool> SetLinkPhotoVisibilityAsync(int imageId, bool visible);
    Task<bool> ConfirmLinkPhotoAsync(int imageId);
    Task<bool> RejectLinkPhotoAsync(int imageId);
    Task<bool> SetConnectionReview(int connectionId, int rating, string review);
    Task<bool> SetConnectionReviewVisibility(int connectionId, bool isVisible);

    Task<List<KarmaDesync>> RecalculateKarmaAsync();
    Task<GuarantorMigrationResult?> MigrateGuarantorDataAsync();
    /// <summary>
    /// Admin action: runs database housekeeping only (rating recompute + ranking clamp). It does
    /// NOT regenerate CompanioNita advice — use
    /// <see cref="AdminRegenerateDailyAdviceLanguageAsync"/> for that.
    /// </summary>
    Task<string> TriggerMaintenanceManually();
    Task<string> RunTestSuite();
    Task<bool> SendFeedback(string feedbackText);

    Task<ResponseWrapper<SiteStats>> AdminGetSiteStatsAsync();
    Task<ResponseWrapper<List<QueuedEmailInfo>>> AdminGetEmailQueueAsync(int? kind = null, int? status = null, int limit = 50, long? beforeEmailId = null);
    Task<ResponseWrapper<List<UserDetails>>> AdminGetFlaggedProfilesAsync(int offset, int count, string? searchTerm = null);
    Task<ResponseWrapper<UserDetails>> AdminGetProfileForAuditAsync(int userId);
    Task<ResponseWrapper<bool>> AdminUpdateProfileAsync(UserDetails userDetails);
    Task<ResponseWrapper<bool>> AdminUpdateUserAttributesAsync(AdminUserAttributes attributes);
    Task<ResponseWrapper<bool>> AdminDeletePhotoAsync(int userId, int imageId);
    Task<ResponseWrapper<List<EventBadge>>> GetUserBadgesAsync(int targetUserId);
    Task<ResponseWrapper<List<EventBadge>>> AdminListEventBadgesAsync();
    Task<ResponseWrapper<bool>> AdminAwardEventBadgeAsync(int targetUserId, int badgeId);
    Task<ResponseWrapper<bool>> AdminRevokeEventBadgeAsync(int targetUserId, int badgeId);
    Task<ResponseWrapper<int>> AdminCreateEventBadgeAsync(EventBadge badge);
    Task<ResponseWrapper<bool>> AdminUpdateEventBadgeAsync(EventBadge badge);
    Task<ResponseWrapper<bool>> AdminDeleteEventBadgeAsync(int badgeId);

    /// <summary>
    /// Client-side processing of a badge icon (square crop + downscale). Nothing is uploaded;
    /// the caller holds the bytes until it decides to persist the badge.
    /// </summary>
    Task<(int ErrorCode, byte[]? Data)> ProcessBadgeIconAsync(IBrowserFile file);

    /// <summary>Uploads already-processed badge icon bytes to the badge-icon container (admin only).</summary>
    Task<ResponseWrapper<Guid>> AdminUploadBadgeIconAsync(byte[] imageData);
    Task<ResponseWrapper<string>> AdminCreateEventBadgeQrAsync(int badgeId);
    Task<ResponseWrapper<string>> CreateEventBadgeTransferQrAsync(int badgeId);
    Task<ResponseWrapper<EventBadgeRedeemResult>> RedeemEventBadgeQrAsync(string code);
    Task<ResponseWrapper<List<EventBadge>>> GetSearchFilterBadgesAsync();
    Task<ResponseWrapper<List<BadgeTreeNode>>> GetBadgeTreeAsync(int badgeId, int? rootUserId = null);
    Task<ResponseWrapper<BroadcastResult>> AdminSendBroadcastNotificationAsync(string title, string body, string? url, string? targetEmail = null);
    Task<ResponseWrapper<List<OrphanedImage>>> AdminFindOrphanedImagesAsync();
    Task<ResponseWrapper<int>> AdminDeleteOrphanedImagesAsync(List<Guid> imageGuids);
    Task<ResponseWrapper<bool>> AdminDismissProfileAsync(int userId);

    /// <summary>
    /// Regenerates daily advice (admin only): pass a language code to rewrite just that column
    /// from the stored outline, or <c>DailyAdviceRecoveryTarget.Outline</c> to regenerate the
    /// outline and every language.
    /// </summary>
    Task<ResponseWrapper<string>> AdminRegenerateDailyAdviceLanguageAsync(string selection);
    Task<ResponseWrapper<bool>> AdminDeleteProfileAsync(int userId);
    Task<ResponseWrapper<string>> AdminCheckPhotoAsync(Guid imageGuid);
    Task AdminCheckAllPhotosAsync(Action<string> onProgress, CancellationToken cancellationToken);

    /// <summary>
    /// Classifies one user on the 0-5 scam/spam/fake scale (admin). Honors the once-per-24h cap.
    /// </summary>
    Task<ResponseWrapper<ScamClassification>> AdminClassifyUserAsync(int? userId, string? email = null);

    /// <summary>
    /// Streams a bulk scam-classification scan (admin). Calls onProgress with JSON status
    /// updates and returns when the stream completes or is cancelled. Honors the once-per-24h
    /// cap per user server-side.
    /// </summary>
    Task AdminClassifyUsersAsync(Action<string> onProgress, List<int>? userIds = null, string? email = null, string? searchTerm = null, int maxCount = 50, CancellationToken cancellationToken = default);

    Task<bool> SetMuteStatusAsync(int targetUserId, bool isMuted);
    Task<bool> ResolveReportAsync(int reportId, int status);
    Task<List<PendingReport>> GetPendingReportsAsync();
}
