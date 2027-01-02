using Microsoft.Data.SqlClient;
using CompanioNation.Shared;
using System.Data;
using System.Text.Json;
using System.Net.Mail;
using System.Text.RegularExpressions;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using System.Security.Cryptography;
using System.Formats.Asn1;

namespace CompanioNationAPI
{
    public partial class Database
    {
        private readonly string _connectionString;

        public Database()
        {
            _connectionString = Environment.GetEnvironmentVariable("COMPANIONATION_DATABASE") ?? string.Empty;
        }

        /// <summary>
        /// Opens a connection and executes a trivial query to force LocalDB to spin up
        /// before any real queries arrive. No-ops quickly on Azure SQL / always-on instances.
        /// </summary>
        public async Task WarmupAsync()
        {
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = new SqlCommand("SELECT 1", conn);
                await cmd.ExecuteScalarAsync();
            }
            catch (Exception ex)
            {
                // Breadcrumb only — the schema check that follows logs the same failure
                // loudly, so don't spend budgeted error-email quota here. Never throw:
                // startup must not fail because of a warmup hiccup.
                ErrorLog.LogInfo($"Database warmup failed: {ex.Message}");
            }
        }

        public virtual async Task<ResponseWrapper<UserDetails>> GetUserAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<UserDetails>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_validate_login_token", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                var user = ReadUserDetails(reader);
                                RequestContext.SetUser(user.UserId, user.Email);
                                return ResponseWrapper<UserDetails>.Success(user);
                            }
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Propagate the specific error code for token timeout
                return ResponseWrapper<UserDetails>.Fail(100000, "Token has expired or is invalid.");
            }
            catch (Exception ex)
            {
                // Log the error for general exceptions. Never pass the login token as
                // context — it is a session credential and must not reach logs/email.
                ErrorLog.LogErrorException(ex, "Error resolving user from login token.");
                return ResponseWrapper<UserDetails>.Fail(ex.HResult, "Unknown error occurred.");
            }

            // Return the specific error if no rows were read or an error occurred.
            return ResponseWrapper<UserDetails>.Fail(100000, "Token has expired or is invalid.");
        }


        private UserDetails ReadUserDetails(SqlDataReader reader)
        {
            // Create the LoginResult with user details from the database
            return
                new UserDetails
                {
                    LoginToken = reader.IsDBNull(reader.GetOrdinal("login_token")) ? null : reader.GetGuid(reader.GetOrdinal("login_token")),
                    UserId = reader.GetInt32(reader.GetOrdinal("user_id")),
                    Email = reader.GetString(reader.GetOrdinal("email")),
                    NewEmail = reader.IsDBNull(reader.GetOrdinal("new_email")) ? null : reader.GetString(reader.GetOrdinal("new_email")),
                    OldEmail = reader.IsDBNull(reader.GetOrdinal("old_email")) ? null : reader.GetString(reader.GetOrdinal("old_email")),
                    IsAdministrator = reader.GetBoolean(reader.GetOrdinal("is_administrator")),
                    DateCreated = reader.GetDateTime(reader.GetOrdinal("date_created")),
                    LastLogin = reader.IsDBNull(reader.GetOrdinal("last_login")) ? (DateTime?)null : reader.GetDateTime(reader.GetOrdinal("last_login")),
                    SubscriptionExpiry = reader.IsDBNull(reader.GetOrdinal("subscription_expiry")) ? (DateTime?)null : reader.GetDateTime(reader.GetOrdinal("subscription_expiry")),
                    PaymentSystem = reader.IsDBNull(reader.GetOrdinal("payment_system")) ? null : reader.GetString(reader.GetOrdinal("payment_system")),
                    Description = reader.GetString(reader.GetOrdinal("description")),
                    Gender = reader.IsDBNull(reader.GetOrdinal("gender")) ? (int?)null : reader.GetInt32(reader.GetOrdinal("gender")),
                    Searchable = reader.GetBoolean(reader.GetOrdinal("searchable")),
                    VerificationCode = reader.IsDBNull(reader.GetOrdinal("verification_code")) ? Guid.Empty : reader.GetGuid(reader.GetOrdinal("verification_code")),
                    Verified = reader.GetBoolean(reader.GetOrdinal("verified")),
                    OAuthLogin = reader.GetBoolean(reader.GetOrdinal("oauth_login")),
                    VerificationCodeTimestamp = reader.IsDBNull(reader.GetOrdinal("verification_code_timestamp")) ? (DateTime?)null : reader.GetDateTime(reader.GetOrdinal("verification_code_timestamp")),
                    Ranking = reader.GetInt32(reader.GetOrdinal("ranking")),
                    IpAddress = reader.IsDBNull(reader.GetOrdinal("ip_address")) ? string.Empty : reader.GetString(reader.GetOrdinal("ip_address")),
                    FailedLogins = reader.GetInt32(reader.GetOrdinal("failed_logins")),
                    Name = reader.GetString(reader.GetOrdinal("name")),
                    DateOfBirth = reader.IsDBNull(reader.GetOrdinal("bday")) ? null : reader.GetDateTime(reader.GetOrdinal("bday")),
                    UnreadMessagesCount = reader.GetInt32(reader.GetOrdinal("unread_messages_count")),
                    Thumbnail = reader.IsDBNull("thumbnail") ? Guid.Empty : reader.GetGuid("thumbnail"),
                    Geonameid = reader.IsDBNull("geonameid") ? 0 : reader.GetInt32("geonameid"),
                    CityDisplayName = (reader.IsDBNull(reader.GetOrdinal("city_name")) ? string.Empty : reader.GetString("city_name")) +
                                     ", " +
                                     (reader.IsDBNull(reader.GetOrdinal("admin1_name")) ? string.Empty : reader.GetString("admin1_name")) +
                                     ", " +
                                     (reader.IsDBNull(reader.GetOrdinal("country_name")) ? string.Empty : reader.GetString("country_name")),
                    AcceptedTermsVersion = reader.IsDBNull(reader.GetOrdinal("accepted_terms_version")) ? null : reader.GetInt32(reader.GetOrdinal("accepted_terms_version")),
                    IsMuted = reader.GetBoolean(reader.GetOrdinal("is_muted")),
                    IsDeleted = reader.GetBoolean(reader.GetOrdinal("is_deleted")),
                    ScamRating = reader.IsDBNull(reader.GetOrdinal("scam_rating")) ? (int?)null : reader.GetInt32(reader.GetOrdinal("scam_rating")),
                    ScamRatingRationale = reader.IsDBNull(reader.GetOrdinal("scam_rating_rationale")) ? null : reader.GetString(reader.GetOrdinal("scam_rating_rationale")),
                    ScamRatingTimestamp = reader.IsDBNull(reader.GetOrdinal("scam_rating_timestamp")) ? (DateTime?)null : reader.GetDateTime(reader.GetOrdinal("scam_rating_timestamp")),
                    EmailDeliveryState = reader.IsDBNull(reader.GetOrdinal("email_delivery_state")) ? EmailDeliveryState.Unknown : (EmailDeliveryState)reader.GetInt32(reader.GetOrdinal("email_delivery_state")),
                    EmailDeliveryError = reader.IsDBNull(reader.GetOrdinal("email_delivery_error")) ? null : reader.GetString(reader.GetOrdinal("email_delivery_error")),
                    EmailDeliveryTimestamp = reader.IsDBNull(reader.GetOrdinal("email_delivery_timestamp")) ? (DateTime?)null : reader.GetDateTime(reader.GetOrdinal("email_delivery_timestamp")),
                    EmailsEnabled = reader.IsDBNull(reader.GetOrdinal("emails_enabled")) ? true : reader.GetBoolean(reader.GetOrdinal("emails_enabled")),
                    NotifyLocalEvents = reader.IsDBNull(reader.GetOrdinal("notify_local_events")) ? true : reader.GetBoolean(reader.GetOrdinal("notify_local_events"))
                };
        }

        /// <summary>
        /// Records the delivery outcome of an email send for the user matching the address.
        /// Ignores empty/unmatched addresses and never throws (a delivery-result write must
        /// never affect the send itself). Returns FALSE only when the write genuinely failed,
        /// so the provider webhook can ask for a retry instead of losing the report.
        /// Two writers call this directly: the Services email transport (submit-time rejection)
        /// and the provider webhook (bounce).
        /// </summary>
        public async Task<bool> RecordEmailDeliveryStatusAsync(string email, EmailDeliveryState state, string? error)
        {
            if (string.IsNullOrWhiteSpace(email)) return true;

            // Keep the stored reason within the column width.
            if (error is not null && error.Length > 512) error = error.Substring(0, 512);

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_record_email_delivery", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@email", email.Trim());
                        cmd.Parameters.AddWithValue("@state", (int)state);
                        cmd.Parameters.AddWithValue("@error", (object?)error ?? DBNull.Value);
                        await cmd.ExecuteNonQueryAsync();
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error recording email delivery status.");
                return false;
            }
        }

        /// <summary>
        /// Persists the opt-in/opt-out flag for the account matching both the id and the
        /// address. Both are required so a stale token cannot affect a different account
        /// that later reuses the email. No-op for unknown accounts. Returns false only when
        /// the write genuinely fails, so the caller does not tell the user they unsubscribed
        /// when the flag did not change.
        /// </summary>
        public async Task<bool> SetEmailEnabledAsync(int userId, string email, bool enabled)
        {
            if (userId <= 0 || string.IsNullOrWhiteSpace(email)) return false;

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_set_email_enabled", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@user_id", userId);
                        cmd.Parameters.AddWithValue("@email", email.Trim());
                        cmd.Parameters.AddWithValue("@emails_enabled", enabled);
                        await cmd.ExecuteNonQueryAsync();
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error setting email-enabled flag.");
                return false;
            }
        }
        public async Task<ResponseWrapper<UserDetails>> LoginAsync(string email, string password, string ipAddress, bool oauthLogin)
        {
            try
            {
                if (string.IsNullOrEmpty(email) || (string.IsNullOrEmpty(password) && !oauthLogin)) return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Credentials");

                // OAuth uses the single cn_login path, which creates the account on first use.
                if (oauthLogin) return await LoginOAuthAsync(email, ipAddress);

                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    int userId;
                    int failedLogins;
                    bool isOAuthUser;
                    bool isDeleted;
                    string? storedPassword;
                    string? storedHash;
                    int? hashVersion;

                    // Fetch the user by email via the single cn_get_user path. The row
                    // includes secret columns, but they are consumed here and never
                    // enter UserDetails.
                    using (var cmd = new SqlCommand("cn_get_user", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@email", email));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!await reader.ReadAsync())
                                return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Credentials");

                            userId = reader.GetInt32(reader.GetOrdinal("user_id"));
                            failedLogins = reader.GetInt32(reader.GetOrdinal("failed_logins"));
                            isOAuthUser = reader.GetBoolean(reader.GetOrdinal("oauth_login"));
                            isDeleted = reader.GetBoolean(reader.GetOrdinal("is_deleted"));
                            storedPassword = reader.IsDBNull(reader.GetOrdinal("password")) ? null : reader.GetString(reader.GetOrdinal("password"));
                            storedHash = reader.IsDBNull(reader.GetOrdinal("password_hash")) ? null : reader.GetString(reader.GetOrdinal("password_hash"));
                            hashVersion = reader.IsDBNull(reader.GetOrdinal("password_hash_version")) ? null : reader.GetInt32(reader.GetOrdinal("password_hash_version"));
                        }
                    }

                    // Deleted accounts are permanently retired; never authenticate them.
                    if (isDeleted)
                        return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Credentials");

                    // OAuth-only accounts have no usable password.
                    if (isOAuthUser)
                        return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Credentials");

                    bool passwordValid = false;
                    bool needsMigration = false;

                    if (!string.IsNullOrEmpty(storedHash) && hashVersion.HasValue)
                    {
                        passwordValid = PasswordHasher.VerifyPassword(password, storedHash, hashVersion.Value);
                    }
                    else if (!string.IsNullOrEmpty(storedPassword))
                    {
                        // Legacy plaintext comparison — migrate to hash on success.
                        passwordValid = storedPassword == password;
                        needsMigration = passwordValid;
                    }

                    if (!passwordValid)
                    {
                        // Lockout only throttles FAILED attempts. A correct password must
                        // always succeed, otherwise a legitimate user who mistyped their
                        // password would be locked out with no recovery path (the counter
                        // only resets on success via cn_login).
                        if (LoginPolicy.IsLockedOut(failedLogins))
                            return ResponseWrapper<UserDetails>.Fail(ErrorCodes.AccountLocked,
                                "Too many failed login attempts. Please try again later.");

                        using (var failCmd = new SqlCommand("cn_login_failed", conn))
                        {
                            failCmd.CommandType = CommandType.StoredProcedure;
                            failCmd.Parameters.Add(new SqlParameter("@user_id", userId));
                            await failCmd.ExecuteNonQueryAsync();
                        }
                        return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Credentials");
                    }

                    // Complete login via the single universal path.
                    UserDetails details;
                    bool isNewAccount;
                    using (var loginCmd = new SqlCommand("cn_login", conn))
                    {
                        loginCmd.CommandType = CommandType.StoredProcedure;
                        loginCmd.Parameters.Add(new SqlParameter("@email", email));
                        loginCmd.Parameters.Add(new SqlParameter("@ip_address", ipAddress));
                        loginCmd.Parameters.Add(new SqlParameter("@oauth_login", false));
                        loginCmd.Parameters.Add(new SqlParameter("@user_id", userId));
                        var isNewParam = new SqlParameter("@is_new_account", SqlDbType.Bit) { Direction = ParameterDirection.Output };
                        loginCmd.Parameters.Add(isNewParam);

                        using (var reader = await loginCmd.ExecuteReaderAsync())
                        {
                            if (!await reader.ReadAsync())
                                return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Credentials");
                            details = ReadUserDetails(reader);
                            // Output parameters are populated once the reader is closed, so
                            // close it before reading the flag.
                            await reader.CloseAsync();
                        }

                        isNewAccount = isNewParam.Value is bool b && b;
                    }

                    details.IsNewAccount = isNewAccount;

                    // Migrate plaintext password to hash (fire-and-forget, uses its own connection).
                    if (needsMigration)
                    {
                        _ = MigratePasswordHashAsync(details.UserId, password);
                    }

                    return ResponseWrapper<UserDetails>.Success(details);
                }
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex);
                return ResponseWrapper<UserDetails>.Fail(ex.Number, "Unknown SQL Error");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex);
                return ResponseWrapper<UserDetails>.Fail(ex.HResult, "Unexpected Error");
            }
        }

        /// <summary>
        /// OAuth login uses the single cn_login SP, which creates the account on first use.
        /// </summary>
        private async Task<ResponseWrapper<UserDetails>> LoginOAuthAsync(string email, string ipAddress)
        {
            using (var conn = new SqlConnection(_connectionString))
            {
                await conn.OpenAsync();

                using (var cmd = new SqlCommand("cn_login", conn))
                {
                    cmd.CommandType = CommandType.StoredProcedure;
                    cmd.Parameters.Add(new SqlParameter("@email", email));
                    cmd.Parameters.Add(new SqlParameter("@ip_address", ipAddress));
                    cmd.Parameters.Add(new SqlParameter("@oauth_login", true));
                    var isNewParam = new SqlParameter("@is_new_account", SqlDbType.Bit) { Direction = ParameterDirection.Output };
                    cmd.Parameters.Add(isNewParam);

                    UserDetails details;
                    using (var reader = await cmd.ExecuteReaderAsync())
                    {
                        if (!await reader.ReadAsync())
                            return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Credentials");
                        details = ReadUserDetails(reader);
                        await reader.CloseAsync();
                    }

                    details.IsNewAccount = isNewParam.Value is bool b && b;
                    return ResponseWrapper<UserDetails>.Success(details);
                }
            }
        }

        /// <summary>
        /// Migrates a user's plaintext password to a hash on successful login (fire-and-forget).
        /// </summary>
        private async Task MigratePasswordHashAsync(int userId, string password)
        {
            try
            {
                var (hash, version) = PasswordHasher.HashPassword(password);
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_update_password_hash", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@user_id", userId));
                        cmd.Parameters.Add(new SqlParameter("@password_hash", hash));
                        cmd.Parameters.Add(new SqlParameter("@password_hash_version", version));
                        await cmd.ExecuteNonQueryAsync();
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, $"Error migrating password hash for user {userId}");
            }
        }


        // Guards against redeeming the same Google authorization code more than once.
        // Google invalidates a code the instant it is first redeemed, so a duplicate
        // exchange (e.g. a SignalR reconnect/retry re-invoking LoginWithGoogle, or a
        // double component render) returns HTTP 400 invalid_grant. We short-circuit the
        // second attempt with a clear message instead of hammering Google's token endpoint.
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _redeemedGoogleAuthCodes
            = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);

        static void PruneRedeemedGoogleAuthCodes()
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-10);
            foreach (var kvp in _redeemedGoogleAuthCodes)
            {
                if (kvp.Value < cutoff)
                    _redeemedGoogleAuthCodes.TryRemove(kvp.Key, out _);
            }
        }

        sealed class GoogleTokenErrorResponse
        {
            [System.Text.Json.Serialization.JsonPropertyName("error")]
            public string? Error { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("error_description")]
            public string? ErrorDescription { get; set; }
        }

        sealed class GoogleTokenResponse
        {
            [System.Text.Json.Serialization.JsonPropertyName("access_token")]
            public string AccessToken { get; set; } // access_token

            [System.Text.Json.Serialization.JsonPropertyName("id_token")]
            public string IdToken { get; set; }     // id_token

            [System.Text.Json.Serialization.JsonPropertyName("token_type")]
            public string TokenType { get; set; }   // token_type

            [System.Text.Json.Serialization.JsonPropertyName("expires_in")]
            public int ExpiresIn { get; set; }      // expires_in

            [System.Text.Json.Serialization.JsonPropertyName("scope")]
            public string Scope { get; set; }       // scope

            [System.Text.Json.Serialization.JsonPropertyName("refresh_token")]
            public string RefreshToken { get; set; } // refresh_token (optional)
        }

        sealed class GoogleUserInfo
        {
            [System.Text.Json.Serialization.JsonPropertyName("email")]
            public string Email { get; set; }                 // email

            // v2 userinfo (deprecated) returns "verified_email"
            [System.Text.Json.Serialization.JsonPropertyName("verified_email")]
            public bool VerifiedEmail { get; set; }           // verified_email (v1)

            // OIDC userinfo returns "email_verified"
            [System.Text.Json.Serialization.JsonPropertyName("email_verified")]
            public bool EmailVerified { get; set; }           // email_verified (OIDC)

            [System.Text.Json.Serialization.JsonPropertyName("name")]
            public string Name { get; set; }                  // name (optional)

            [System.Text.Json.Serialization.JsonPropertyName("picture")]
            public string Picture { get; set; }               // picture (optional)

            [System.Text.Json.Serialization.JsonPropertyName("given_name")]
            public string GivenName { get; set; }             // given_name (optional)

            [System.Text.Json.Serialization.JsonPropertyName("family_name")]
            public string FamilyName { get; set; }            // family_name (optional)

            [System.Text.Json.Serialization.JsonPropertyName("sub")]
            public string Sub { get; set; }                   // sub (subject)
        }
        public async Task<ResponseWrapper<UserDetails>> LoginWithGoogleAsync(string code, string code_verifier, string redirect_uri, string ipAddress, CompanioNita? companioNita = null)
        {
            try
            {
                if (string.IsNullOrEmpty(code) 
                    || string.IsNullOrEmpty(code_verifier) 
                    || string.IsNullOrEmpty(redirect_uri)) 
                    return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Google ID token.");

                // Idempotency guard: reject a second redemption of the same authorization code.
                // This prevents the HTTP 400 invalid_grant that Google returns when a code is
                // reused (a common cause of "works on the second try" login failures).
                PruneRedeemedGoogleAuthCodes();
                if (!_redeemedGoogleAuthCodes.TryAdd(code, DateTime.UtcNow))
                {
                    return ResponseWrapper<UserDetails>.Fail(100000, "This Google sign-in was already processed. Please try signing in again.");
                }

                // Read Google OAuth settings from environment (fallbacks to sensible defaults for endpoints)
                var tokenEndpoint = "https://oauth2.googleapis.com/token";
                var userInfoEndpoint = "https://openidconnect.googleapis.com/v1/userinfo";
                var clientId = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID");
                var clientSecret = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_SECRET");

                // Native iOS uses a DEDICATED Google OAuth client (redirect_uri is the reversed-client-ID
                // custom scheme, e.g. "com.googleusercontent.apps.XXX:/oauth2redirect"). iOS OAuth clients
                // use PKCE and DO NOT have a client_secret, so we must exchange the code against the iOS
                // client_id with NO secret. Web/Android continue using the web client_id + secret.
                bool isNativeIosExchange = !string.IsNullOrWhiteSpace(redirect_uri)
                    && redirect_uri.StartsWith("com.googleusercontent.apps.", StringComparison.OrdinalIgnoreCase);
                if (isNativeIosExchange)
                {
                    var iosClientId = Environment.GetEnvironmentVariable("GOOGLE_IOS_CLIENT_ID");
                    if (!string.IsNullOrWhiteSpace(iosClientId))
                    {
                        clientId = iosClientId;
                    }
                    clientSecret = null; // iOS OAuth clients have no secret (PKCE only)
                }

                if (string.IsNullOrWhiteSpace(clientId))
                {
                    ErrorLog.LogErrorMessage("Google OAuth client configuration is missing. Please make sure the GOOGLE_CLIENT_ID and GOOGLE_CLIENT_SECRET environment variables are defined.");
                    return ResponseWrapper<UserDetails>.Fail(100000, "Google OAuth client configuration is missing.");
                }

                // 1) Exchange authorization code + PKCE verifier for tokens
                using var http = new HttpClient();

                var tokenParams = new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = redirect_uri,
                    ["client_id"] = clientId,
                    ["code_verifier"] = code_verifier
                };
                // Only web/Android (confidential web client) send a client_secret; iOS omits it.
                if (!string.IsNullOrWhiteSpace(clientSecret))
                {
                    tokenParams["client_secret"] = clientSecret;
                }

                var tokenRequest = new FormUrlEncodedContent(tokenParams);

                var tokenResponse = await http.PostAsync(tokenEndpoint, tokenRequest);
                var tokenPayload = await tokenResponse.Content.ReadAsStringAsync();

                if (!tokenResponse.IsSuccessStatusCode || string.IsNullOrWhiteSpace(tokenPayload))
                {
                    // Surface Google's structured error so the emailed alert is actionable:
                    // e.g. "invalid_grant" (code reused/expired), "redirect_uri_mismatch",
                    // "invalid_client" (wrong client_secret). This lets us diagnose the exact
                    // token-exchange failure without guessing.
                    string googleError = null, googleErrorDescription = null;
                    try
                    {
                        var errObj = JsonSerializer.Deserialize<GoogleTokenErrorResponse>(
                            tokenPayload, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        googleError = errObj?.Error;
                        googleErrorDescription = errObj?.ErrorDescription;
                    }
                    catch { /* payload was not JSON; fall back to raw text below */ }

                    // A failed exchange never consumed the code successfully, so allow a genuine retry.
                    _redeemedGoogleAuthCodes.TryRemove(code, out _);

                    ErrorLog.LogErrorMessage(
                        $"[Google OAuth] Token exchange FAILED (HTTP {(int)tokenResponse.StatusCode}) " +
                        (string.IsNullOrWhiteSpace(googleError)
                            ? $"— raw payload: {tokenPayload}"
                            : $"— error='{googleError}'{(string.IsNullOrWhiteSpace(googleErrorDescription) ? "" : $", description='{googleErrorDescription}'")}. " +
                              "invalid_grant => code reused/expired; redirect_uri_mismatch => registered URI differs; invalid_client => wrong client_secret."));
                    return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Google ID token.");
                }

                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var tokenObj = JsonSerializer.Deserialize<GoogleTokenResponse>(tokenPayload, jsonOptions);

                if (tokenObj == null || string.IsNullOrWhiteSpace(tokenObj.AccessToken))
                {
                    ErrorLog.LogErrorMessage("Google Login Error: " + tokenPayload);
                    return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Google ID token.");
                }

                // 2) Retrieve user info (email, name, picture)
                string email = string.Empty;
                string? googleName = null;
                string? googlePictureUrl = null;
                GoogleUserInfo? userInfo = null;

                using (var userInfoRequest = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, userInfoEndpoint))
                {
                    userInfoRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", tokenObj.AccessToken);
                    userInfoRequest.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

                    var userInfoResponse = await http.SendAsync(userInfoRequest);
                    var userInfoJson = await userInfoResponse.Content.ReadAsStringAsync();

                    if (userInfoResponse.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(userInfoJson))
                    {
                        userInfo = JsonSerializer.Deserialize<GoogleUserInfo>(userInfoJson, jsonOptions);
                        email = userInfo?.Email ?? string.Empty;
                        googleName = userInfo?.Name;
                        googlePictureUrl = userInfo?.Picture;
                    }
                }

                // 3) Fallback: parse fields from ID token if needed
                if (string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(tokenObj.IdToken))
                {
                    email = TryGetEmailFromIdToken(tokenObj.IdToken) ?? string.Empty;
                }
                if (string.IsNullOrWhiteSpace(googleName) && !string.IsNullOrWhiteSpace(tokenObj.IdToken))
                {
                    googleName = TryGetClaimFromIdToken(tokenObj.IdToken, "name");
                }
                if (string.IsNullOrWhiteSpace(googlePictureUrl) && !string.IsNullOrWhiteSpace(tokenObj.IdToken))
                {
                    googlePictureUrl = TryGetClaimFromIdToken(tokenObj.IdToken, "picture");
                }

                if (string.IsNullOrWhiteSpace(email) || !IsValidEmail(email)) {
                    ErrorLog.LogErrorMessage("Google Login Error: " + tokenPayload);
                    return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Google ID token.");
                }

                // 4) Log in (or create session) using email.
                var loginResult = await LoginAsync(email, null, ipAddress, true);
                if (!loginResult.IsSuccess || loginResult.Data == null) return loginResult;

                var details = loginResult.Data;

                // 5) If name is empty, update it from Google profile
                try
                {
                    if (!string.IsNullOrWhiteSpace(googleName) && string.IsNullOrWhiteSpace(details.Name) && details.LoginToken.HasValue)
                    {
                        var trimmed = googleName.Trim();
                        if (trimmed.Length > 15) trimmed = trimmed.Substring(0, 15);

                        details.Name = trimmed;
                        var updateRes = await UpdateUserDetailsAsync(details.LoginToken.Value.ToString(), details);
                        if (!updateRes.IsSuccess)
                        {
                            ErrorLog.LogErrorMessage($"Failed to update user name from Google profile for user {details.UserId}. Error: {updateRes.Message}");
                            details.Name = string.Empty; // revert in-memory if DB update failed
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLog.LogErrorException(ex, "Error updating user name from Google profile.");
                }

                // 6) If no thumbnail yet, try to pull Google profile picture and save as a photo
                try
                {
                    if (details.Thumbnail == Guid.Empty && !string.IsNullOrWhiteSpace(googlePictureUrl) && details.LoginToken.HasValue)
                    {
                        // Local function to download an image safely
                        static async Task<byte[]?> DownloadAsync(HttpClient client, string url)
                        {
                            try
                            {
                                using var resp = await client.GetAsync(url);
                                if (!resp.IsSuccessStatusCode) return null;
                                var contentType = resp.Content.Headers.ContentType?.MediaType ?? "";
                                // Basic check to ensure it's an image
                                if (!contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                                {
                                    // Some Google URLs may not return content-type; allow empty but keep it safe
                                }
                                var bytes = await resp.Content.ReadAsByteArrayAsync();
                                return (bytes != null && bytes.Length > 0) ? bytes : null;
                            }
                            catch
                            {
                                return null;
                            }
                        }

                        var imageBytes = await DownloadAsync(http, googlePictureUrl);
                        if (imageBytes != null)
                        {
                            // Run face detection if CompanioNita is available; silently skip photo on failure
                            bool passedCheck = true;
                            if (companioNita != null)
                            {
                                try
                                {
                                    var faceResult = await companioNita.DetectFaceAsync(imageBytes);
                                    passedCheck = faceResult.IsSuccess && faceResult.Data;
                                }
                                catch
                                {
                                    passedCheck = false;
                                }
                            }

                            if (passedCheck)
                            {
                                var uploadRes = await UploadPhotoAsync(details.LoginToken.Value.ToString(), imageBytes, ipAddress);
                                if (!uploadRes.IsSuccess)
                                {
                                    ErrorLog.LogErrorMessage($"Failed to save Google profile picture for user {details.UserId}. Error: {uploadRes.Message}");
                                }
                                else
                                {
                                    details.Thumbnail = uploadRes.Data;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLog.LogErrorException(ex, "Error saving Google profile picture.");
                }

                return loginResult;
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                ErrorLog.LogErrorException(ex, "SQL Error in LoginWithGoogleAsync method.");
                return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Google ID token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error in LoginWithGoogleAsync method.");
                return ResponseWrapper<UserDetails>.Fail(ex.HResult, "Unexpected error occurred.");
            }
        }

        // Local DTOs and helpers
        static string? TryGetEmailFromIdToken(string idToken)
        {
            try
            {
                var parts = idToken.Split('.');
                if (parts.Length < 2) return null;

                var payloadJson = System.Text.Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));
                using var doc = JsonDocument.Parse(payloadJson);
                if (doc.RootElement.TryGetProperty("email", out var emailProp) && emailProp.ValueKind == JsonValueKind.String)
                    return emailProp.GetString();

                return null;
            }
            catch
            {
                return null;
            }
        }

        static string? TryGetClaimFromIdToken(string idToken, string claimName)
        {
            try
            {
                var parts = idToken.Split('.');
                if (parts.Length < 2) return null;

                var payloadJson = System.Text.Encoding.UTF8.GetString(Base64UrlDecode(parts[1]));
                using var doc = JsonDocument.Parse(payloadJson);
                if (doc.RootElement.TryGetProperty(claimName, out var prop) && prop.ValueKind == JsonValueKind.String)
                    return prop.GetString();

                return null;
            }
            catch
            {
                return null;
            }
        }

        static byte[] Base64UrlDecode(string input)
        {
            string s = input.Replace('-', '+').Replace('_', '/');
            switch (s.Length % 4)
            {
                case 0: break;
                case 2: s += "=="; break;
                case 3: s += "="; break;
                default: throw new FormatException("Illegal base64url string!");
            }
            return Convert.FromBase64String(s);
        }

        /// <summary>
        /// Records that a user has accepted the given terms version.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AcceptTermsAsync(string loginToken, int version)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Invalid Credentials");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_accept_terms", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", Guid.Parse(loginToken)));
                        cmd.Parameters.Add(new SqlParameter("@version", version));
                        await cmd.ExecuteNonQueryAsync();
                    }
                }
                return ResponseWrapper<bool>.Success(true);
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<bool>.Fail(100000, "Invalid Credentials");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error in AcceptTermsAsync");
                return ResponseWrapper<bool>.Fail(50000, "An error occurred while accepting terms.");
            }
        }



        sealed class AppleTokenResponse
        {
            [System.Text.Json.Serialization.JsonPropertyName("access_token")]
            public string AccessToken { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("id_token")]
            public string IdToken { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("token_type")]
            public string TokenType { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("expires_in")]
            public int ExpiresIn { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("refresh_token")]
            public string RefreshToken { get; set; }
        }

        sealed class FacebookTokenResponse
        {
            [System.Text.Json.Serialization.JsonPropertyName("access_token")]
            public string AccessToken { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("token_type")]
            public string TokenType { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("expires_in")]
            public int ExpiresIn { get; set; }
        }

        sealed class FacebookPictureData
        {
            [System.Text.Json.Serialization.JsonPropertyName("url")]
            public string Url { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("width")]
            public int Width { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("height")]
            public int Height { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("is_silhouette")]
            public bool IsSilhouette { get; set; }
        }

        sealed class FacebookPicture
        {
            [System.Text.Json.Serialization.JsonPropertyName("data")]
            public FacebookPictureData Data { get; set; }
        }

        sealed class FacebookUserInfo
        {
            [System.Text.Json.Serialization.JsonPropertyName("id")]
            public string Id { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("name")]
            public string Name { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("email")]
            public string Email { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("picture")]
            public FacebookPicture Picture { get; set; }
        }

        sealed class TwitterTokenResponse
        {
            [System.Text.Json.Serialization.JsonPropertyName("access_token")]
            public string AccessToken { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("token_type")]
            public string TokenType { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("expires_in")]
            public int ExpiresIn { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("refresh_token")]
            public string RefreshToken { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("scope")]
            public string Scope { get; set; }
        }

        sealed class TwitterUserData
        {
            [System.Text.Json.Serialization.JsonPropertyName("id")]
            public string Id { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("name")]
            public string Name { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("username")]
            public string Username { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("profile_image_url")]
            public string ProfileImageUrl { get; set; }
        }

        sealed class TwitterUserInfoResponse
        {
            [System.Text.Json.Serialization.JsonPropertyName("data")]
            public TwitterUserData Data { get; set; }
        }

        sealed class MicrosoftTokenResponse
        {
            [System.Text.Json.Serialization.JsonPropertyName("access_token")]
            public string AccessToken { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("token_type")]
            public string TokenType { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("expires_in")]
            public int ExpiresIn { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("id_token")]
            public string IdToken { get; set; }
        }

        sealed class MicrosoftUserInfo
        {
            [System.Text.Json.Serialization.JsonPropertyName("id")]
            public string Id { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("displayName")]
            public string DisplayName { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("mail")]
            public string Mail { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("userPrincipalName")]
            public string UserPrincipalName { get; set; }
        }

        /// <summary>
        /// Generates the ES256-signed JWT client secret that Apple requires for token exchange.
        /// </summary>
        private static string GenerateAppleClientSecret()
        {
            var teamId = Environment.GetEnvironmentVariable("APPLE_TEAM_ID");
            var serviceId = Environment.GetEnvironmentVariable("APPLE_SERVICE_ID");
            var keyId = Environment.GetEnvironmentVariable("APPLE_KEY_ID");
            var privateKeyPem = Environment.GetEnvironmentVariable("APPLE_PRIVATE_KEY");

            if (string.IsNullOrWhiteSpace(teamId) || string.IsNullOrWhiteSpace(serviceId) ||
                string.IsNullOrWhiteSpace(keyId) || string.IsNullOrWhiteSpace(privateKeyPem))
            {
                throw new InvalidOperationException("Apple Sign in configuration is missing. Ensure APPLE_TEAM_ID, APPLE_SERVICE_ID, APPLE_KEY_ID, and APPLE_PRIVATE_KEY environment variables are set.");
            }

            // Parse the PEM-encoded private key (handle literal \n from env vars)
            var keyContent = privateKeyPem
                .Replace("\\n", "\n")
                .Replace("-----BEGIN PRIVATE KEY-----", "")
                .Replace("-----END PRIVATE KEY-----", "")
                .Replace("\n", "")
                .Replace("\r", "")
                .Trim();

            var keyBytes = Convert.FromBase64String(keyContent);

            // Parse the PKCS#8 ASN.1 structure to extract the raw EC private key.
            // Using ECParameters import instead of ImportPkcs8PrivateKey because
            // the CNG PKCS#8 import fails on Azure App Service Windows sandbox.
            var asnReader = new AsnReader(keyBytes, AsnEncodingRules.DER);
            var pkcs8Seq = asnReader.ReadSequence();
            pkcs8Seq.ReadInteger();                      // version (0)
            var algIdSeq = pkcs8Seq.ReadSequence();      // algorithm identifier
            algIdSeq.ReadObjectIdentifier();             // ecPublicKey OID
            algIdSeq.ReadObjectIdentifier();             // P-256 curve OID
            var ecPrivateKeyBlob = pkcs8Seq.ReadOctetString(); // SEC 1 EC private key

            var ecKeyReader = new AsnReader(ecPrivateKeyBlob, AsnEncodingRules.DER);
            var ecKeySeq = ecKeyReader.ReadSequence();
            ecKeySeq.ReadInteger();                      // version (1)
            var privateKeyD = ecKeySeq.ReadOctetString(); // 32-byte private key

            using var ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = privateKeyD
            });

            // Build JWT header and payload
            var now = DateTimeOffset.UtcNow;
            var headerJson = JsonSerializer.Serialize(new { alg = "ES256", kid = keyId });
            var payloadJson = JsonSerializer.Serialize(new
            {
                iss = teamId,
                iat = now.ToUnixTimeSeconds(),
                exp = now.AddMinutes(5).ToUnixTimeSeconds(),
                aud = "https://appleid.apple.com",
                sub = serviceId
            });

            var headerB64 = Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes(headerJson));
            var payloadB64 = Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes(payloadJson));
            var dataToSign = System.Text.Encoding.UTF8.GetBytes($"{headerB64}.{payloadB64}");

            var signature = ecdsa.SignData(dataToSign, HashAlgorithmName.SHA256);
            var signatureB64 = Base64UrlEncode(signature);

            return $"{headerB64}.{payloadB64}.{signatureB64}";
        }

        private static string Base64UrlEncode(byte[] data)
        {
            return Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }

        public async Task<ResponseWrapper<UserDetails>> LoginWithAppleAsync(
            string code,
            string redirect_uri,
            string? firstName,
            string? lastName,
            string? emailHandoff,
            string ipAddress,
            CompanioNita? companioNita = null)
        {
            try
            {
                if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(redirect_uri))
                    return ResponseWrapper<UserDetails>.Fail(ErrorCodes.InvalidInput, "Invalid Apple authorization code.");

                var serviceId = Environment.GetEnvironmentVariable("APPLE_SERVICE_ID");
                if (string.IsNullOrWhiteSpace(serviceId))
                {
                    ErrorLog.LogErrorMessage("Apple Sign in configuration is missing. Please make sure the APPLE_SERVICE_ID environment variable is defined.");
                    return ResponseWrapper<UserDetails>.Fail(ErrorCodes.ExternalServiceError, "Apple Sign in configuration is missing.");
                }

                // 1) Generate the client secret JWT
                string clientSecret;
                try
                {
                    clientSecret = GenerateAppleClientSecret();
                }
                catch (Exception ex)
                {
                    ErrorLog.LogErrorException(ex, "Failed to generate Apple client secret.");
                    return ResponseWrapper<UserDetails>.Fail(ErrorCodes.ExternalServiceError, "Apple Sign in configuration error.");
                }

                // 2) Exchange authorization code for tokens
                using var http = new HttpClient();
                var tokenRequest = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = redirect_uri,
                    ["client_id"] = serviceId,
                    ["client_secret"] = clientSecret
                });

                var tokenResponse = await http.PostAsync("https://appleid.apple.com/auth/token", tokenRequest);
                var tokenPayload = await tokenResponse.Content.ReadAsStringAsync();

                if (!tokenResponse.IsSuccessStatusCode || string.IsNullOrWhiteSpace(tokenPayload))
                {
                    ErrorLog.LogErrorMessage("Apple Login Error: " + tokenPayload);
                    return ResponseWrapper<UserDetails>.Fail(ErrorCodes.ExternalServiceError, "Apple sign-in failed.");
                }

                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var tokenObj = JsonSerializer.Deserialize<AppleTokenResponse>(tokenPayload, jsonOptions);

                if (tokenObj == null || string.IsNullOrWhiteSpace(tokenObj.IdToken))
                {
                    ErrorLog.LogErrorMessage("Apple Login Error — missing id_token: " + tokenPayload);
                    return ResponseWrapper<UserDetails>.Fail(ErrorCodes.ExternalServiceError, "Apple sign-in failed.");
                }

                // 3) Identity comes from the signed id_token. The "sub" claim is always
                // present and unforgeable, so it is the account anchor. The "email" claim
                // is trusted only when it is inside Apple's signature.
                string sub = TryGetClaimFromIdToken(tokenObj.IdToken, "sub") ?? string.Empty;
                string idTokenEmail = TryGetEmailFromIdToken(tokenObj.IdToken) ?? string.Empty;
                bool emailIsTrusted = IsValidEmail(idTokenEmail);

                // The form_post "user.email" is NOT trustworthy (the callback endpoint is
                // public and the form body is forgeable). It is decrypted here only as an
                // UNTRUSTED input used exclusively to create a brand-new account — the
                // cn_login_apple stored procedure refuses to look up an existing account
                // with it. The encryption provides privacy (the email never rides the URL
                // in plaintext), not authentication.
                string email = idTokenEmail;
                if (!emailIsTrusted)
                {
                    string handoffSecret = Environment.GetEnvironmentVariable(SecureUrlPayload.SecretEnvironmentVariable) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(handoffSecret)
                        && SecureUrlPayload.TryOpen(emailHandoff, AppleAuthEndpoints.AppleEmailHandoffPurpose, handoffSecret, out var handoffEmail, associatedData: code)
                        && IsValidEmail(handoffEmail))
                    {
                        email = handoffEmail!;
                    }
                }

                // Cannot identify the caller without either a subject or a trusted email.
                if (string.IsNullOrWhiteSpace(sub) && !emailIsTrusted)
                {
                    ErrorLog.LogErrorMessage(
                        "Apple Login Error — no usable identity. " +
                        $"id_token email claim: {(string.IsNullOrEmpty(idTokenEmail) ? "(none)" : idTokenEmail)}; " +
                        $"id_token sub claim: {(string.IsNullOrEmpty(sub) ? "(none)" : "present")}; " +
                        $"form_post email handoff: {(string.IsNullOrEmpty(email) ? "(none)" : "present")}");
                    return ResponseWrapper<UserDetails>.Fail(ErrorCodes.InvalidInput, "Apple sign-in failed.");
                }

                // 4) Log in (or create the session) keyed by the Apple subject.
                ResponseWrapper<UserDetails> loginResult;
                if (!string.IsNullOrWhiteSpace(sub))
                    loginResult = await LoginAppleAsync(sub, email, emailIsTrusted, ipAddress);
                else
                    loginResult = await LoginAsync(email, null, ipAddress, true); // legacy: trusted email but no sub claim

                if (!loginResult.IsSuccess || loginResult.Data == null) return loginResult;

                var details = loginResult.Data;

                // 5) If name is empty, update it from Apple (Apple only sends name on first authorization)
                try
                {
                    var appleName = BuildAppleName(firstName, lastName);
                    if (!string.IsNullOrWhiteSpace(appleName) && string.IsNullOrWhiteSpace(details.Name) && details.LoginToken.HasValue)
                    {
                        var trimmed = appleName.Trim();
                        if (trimmed.Length > 15) trimmed = trimmed.Substring(0, 15);

                        details.Name = trimmed;
                        var updateRes = await UpdateUserDetailsAsync(details.LoginToken.Value.ToString(), details);
                        if (!updateRes.IsSuccess)
                        {
                            ErrorLog.LogErrorMessage($"Failed to update user name from Apple profile for user {details.UserId}. Error: {updateRes.Message}");
                            details.Name = string.Empty;
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLog.LogErrorException(ex, "Error updating user name from Apple profile.");
                }

                return loginResult;
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                ErrorLog.LogErrorException(ex, "SQL Error in LoginWithAppleAsync method.");
                return ResponseWrapper<UserDetails>.Fail(ErrorCodes.InvalidInput, "Apple sign-in failed.");
            }
            catch (SqlException ex) when (ex.Number == 100005)
            {
                // cn_login_apple (untrusted email) refuses to attach to an account that
                // already exists — safe, and worth a clearer message than a crash.
                // Deliberately a SOFT outcome (EmailAlreadyExists): a user-state conflict,
                // not breakage, so it is shown to the user but never emailed.
                return ResponseWrapper<UserDetails>.Fail(ErrorCodes.EmailAlreadyExists, "An account with this email address already exists. Please sign in with your email instead.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error in LoginWithAppleAsync method.");
                return ResponseWrapper<UserDetails>.Fail(ErrorCodes.UnknownError, "Unexpected error occurred.");
            }
        }

        private static string? BuildAppleName(string? firstName, string? lastName)
        {
            var parts = new[] { firstName?.Trim(), lastName?.Trim() }
                .Where(p => !string.IsNullOrWhiteSpace(p));
            var combined = string.Join(" ", parts);
            return string.IsNullOrWhiteSpace(combined) ? null : combined;
        }

        /// <summary>
        /// Apple login through the subject-keyed stored procedure. The <c>sub</c> claim is
        /// the identity anchor; a trusted (signed id_token) email may link an existing
        /// account and auto-verify, while an untrusted (form_post) email is create-only.
        /// </summary>
        private async Task<ResponseWrapper<UserDetails>> LoginAppleAsync(
            string appleSub,
            string email,
            bool emailIsTrusted,
            string ipAddress)
        {
            using (var conn = new SqlConnection(_connectionString))
            {
                await conn.OpenAsync();

                using (var cmd = new SqlCommand("cn_login_apple", conn))
                {
                    cmd.CommandType = CommandType.StoredProcedure;
                    cmd.Parameters.Add(new SqlParameter("@apple_sub", appleSub));
                    cmd.Parameters.Add(new SqlParameter("@email", string.IsNullOrWhiteSpace(email) ? (object)DBNull.Value : email));
                    cmd.Parameters.Add(new SqlParameter("@email_is_trusted", emailIsTrusted));
                    cmd.Parameters.Add(new SqlParameter("@ip_address", ipAddress));
                    var isNewParam = new SqlParameter("@is_new_account", SqlDbType.Bit) { Direction = ParameterDirection.Output };
                    cmd.Parameters.Add(isNewParam);

                    UserDetails details;
                    using (var reader = await cmd.ExecuteReaderAsync())
                    {
                        if (await reader.ReadAsync())
                        {
                            details = ReadUserDetails(reader);
                            await reader.CloseAsync();
                            details.IsNewAccount = isNewParam.Value is bool b && b;
                            return ResponseWrapper<UserDetails>.Success(details);
                        }

                        // cn_login_apple always either resolves/creates a user or THROWS —
                        // zero rows means the data layer is broken, NOT bad credentials.
                        // Previously this returned "Invalid Credentials" (a soft code) with
                        // no logging, which made a real "login doesn't work at all" failure
                        // completely invisible. Report it loudly.
                        ErrorLog.LogErrorMessage(
                            "Apple login: cn_login_apple returned no rows " +
                            $"(apple_sub present: {!string.IsNullOrWhiteSpace(appleSub)}, email present: {!string.IsNullOrWhiteSpace(email)}, email trusted: {emailIsTrusted}).");
                        return ResponseWrapper<UserDetails>.Fail(ErrorCodes.UnknownError, "Apple sign-in failed. Please retry or pick another login option.");
                    }
                }
            }
        }

        public async Task<ResponseWrapper<UserDetails>> LoginWithFacebookAsync(string code, string code_verifier, string redirect_uri, string ipAddress, CompanioNita? companioNita = null)
        {
            try
            {
                if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(code_verifier) || string.IsNullOrEmpty(redirect_uri))
                    return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Facebook authorization code.");

                var appId = Environment.GetEnvironmentVariable("FACEBOOK_APP_ID");
                var appSecret = Environment.GetEnvironmentVariable("FACEBOOK_APP_SECRET");

                if (string.IsNullOrWhiteSpace(appId) || string.IsNullOrWhiteSpace(appSecret))
                {
                    ErrorLog.LogErrorMessage("Facebook OAuth configuration is missing. Please make sure the FACEBOOK_APP_ID and FACEBOOK_APP_SECRET environment variables are defined.");
                    return ResponseWrapper<UserDetails>.Fail(100000, "Facebook OAuth configuration is missing.");
                }

                using var http = new HttpClient();

                var profileResult = await GetFacebookProfileAsync(http, code, code_verifier, redirect_uri, appId, appSecret, ErrorLog.LogErrorMessage);
                if (!profileResult.IsSuccess || profileResult.Data == null)
                    return ResponseWrapper<UserDetails>.Fail(profileResult.ErrorCode, profileResult.Message);

                var email = profileResult.Data.Email;
                var fbName = profileResult.Data.Name;
                var fbPictureUrl = profileResult.Data.Picture?.Data?.Url;

                // 3) Log in (or create session) using email
                var loginResult = await LoginAsync(email, null, ipAddress, true);
                if (!loginResult.IsSuccess || loginResult.Data == null) return loginResult;

                var details = loginResult.Data;

                // 4) If name is empty, update it from Facebook profile
                try
                {
                    if (!string.IsNullOrWhiteSpace(fbName) && string.IsNullOrWhiteSpace(details.Name) && details.LoginToken.HasValue)
                    {
                        var trimmed = fbName.Trim();
                        if (trimmed.Length > 15) trimmed = trimmed.Substring(0, 15);

                        details.Name = trimmed;
                        var updateRes = await UpdateUserDetailsAsync(details.LoginToken.Value.ToString(), details);
                        if (!updateRes.IsSuccess)
                        {
                            ErrorLog.LogErrorMessage($"Failed to update user name from Facebook profile for user {details.UserId}. Error: {updateRes.Message}");
                            details.Name = string.Empty;
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLog.LogErrorException(ex, "Error updating user name from Facebook profile.");
                }

                // 5) If no thumbnail yet, try to pull Facebook profile picture and save as a photo
                try
                {
                    if (details.Thumbnail == Guid.Empty && !string.IsNullOrWhiteSpace(fbPictureUrl) && details.LoginToken.HasValue)
                    {
                        static async Task<byte[]?> DownloadAsync(HttpClient client, string url)
                        {
                            try
                            {
                                using var resp = await client.GetAsync(url);
                                if (!resp.IsSuccessStatusCode) return null;
                                var bytes = await resp.Content.ReadAsByteArrayAsync();
                                return (bytes != null && bytes.Length > 0) ? bytes : null;
                            }
                            catch
                            {
                                return null;
                            }
                        }

                        var imageBytes = await DownloadAsync(http, fbPictureUrl);
                        if (imageBytes != null)
                        {
                            bool passedCheck = true;
                            if (companioNita != null)
                            {
                                try
                                {
                                    var faceResult = await companioNita.DetectFaceAsync(imageBytes);
                                    passedCheck = faceResult.IsSuccess && faceResult.Data;
                                }
                                catch
                                {
                                    passedCheck = false;
                                }
                            }

                            if (passedCheck)
                            {
                                var uploadRes = await UploadPhotoAsync(details.LoginToken.Value.ToString(), imageBytes, ipAddress);
                                if (!uploadRes.IsSuccess)
                                {
                                    ErrorLog.LogErrorMessage($"Failed to save Facebook profile picture for user {details.UserId}. Error: {uploadRes.Message}");
                                }
                                else
                                {
                                    details.Thumbnail = uploadRes.Data;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLog.LogErrorException(ex, "Error saving Facebook profile picture.");
                }

                return loginResult;
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                ErrorLog.LogErrorException(ex, "SQL Error in LoginWithFacebookAsync method.");
                return ResponseWrapper<UserDetails>.Fail(100000, "Facebook sign-in failed.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorMessage($"Error in LoginWithFacebookAsync method ({ex.GetType().Name}, HRESULT {ex.HResult}).");
                return ResponseWrapper<UserDetails>.Fail(ex.HResult, "Unexpected error occurred.");
            }
        }

        // Provider payloads and exception messages may contain credentials or personal data; log only the stage and status.
        private async Task<ResponseWrapper<FacebookUserInfo>> GetFacebookProfileAsync(
            HttpClient http, string code, string verifier, string redirectUri, string appId, string appSecret,
            Func<string, Task> logError)
        {
            const string failure = "Facebook sign-in failed. Please retry or pick another login option.";
            var stage = "token exchange";
            try
            {
                using var tokenResponse = await http.PostAsync("https://graph.facebook.com/v22.0/oauth/access_token", new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirectUri,
                    ["client_id"] = appId, ["client_secret"] = appSecret, ["code_verifier"] = verifier
                }));
                if (!tokenResponse.IsSuccessStatusCode)
                {
                    await logError($"Facebook login {stage} failed (HTTP {(int)tokenResponse.StatusCode}).");
                    return ResponseWrapper<FacebookUserInfo>.Fail(ErrorCodes.InvalidInput, failure);
                }

                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var token = JsonSerializer.Deserialize<FacebookTokenResponse>(await tokenResponse.Content.ReadAsStringAsync(), options);
                if (string.IsNullOrWhiteSpace(token?.AccessToken))
                {
                    await logError("Facebook login token exchange returned no access token.");
                    return ResponseWrapper<FacebookUserInfo>.Fail(ErrorCodes.InvalidInput, failure);
                }

                stage = "profile request";
                using var request = new HttpRequestMessage(HttpMethod.Get, "https://graph.facebook.com/me?fields=id,name,email,picture.width(720)");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.AccessToken);
                request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));
                using var response = await http.SendAsync(request);
                if (!response.IsSuccessStatusCode)
                {
                    await logError($"Facebook login {stage} failed (HTTP {(int)response.StatusCode}).");
                    return ResponseWrapper<FacebookUserInfo>.Fail(ErrorCodes.InvalidInput, failure);
                }

                var profile = JsonSerializer.Deserialize<FacebookUserInfo>(await response.Content.ReadAsStringAsync(), options);
                if (profile == null)
                {
                    await logError("Facebook login profile response was invalid.");
                    return ResponseWrapper<FacebookUserInfo>.Fail(ErrorCodes.InvalidInput, failure);
                }
                if (string.IsNullOrWhiteSpace(profile.Email))
                    return ResponseWrapper<FacebookUserInfo>.Fail(ErrorCodes.OAuthEmailUnverified, "Facebook did not provide an email address. Please use another login option.");
                if (!IsValidEmail(profile.Email))
                {
                    await logError("Facebook login profile returned an invalid email address.");
                    return ResponseWrapper<FacebookUserInfo>.Fail(ErrorCodes.InvalidInput, failure);
                }
                return ResponseWrapper<FacebookUserInfo>.Success(profile);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or TimeoutException)
            {
                await logError($"Facebook login {stage} failed ({ex.GetType().Name}).");
                return ResponseWrapper<FacebookUserInfo>.Fail(ErrorCodes.InvalidInput, failure);
            }
        }

        public async Task<ResponseWrapper<UserDetails>> LoginWithTwitterAsync(string code, string code_verifier, string redirect_uri, string ipAddress, CompanioNita? companioNita = null)
        {
            try
            {
                if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(code_verifier) || string.IsNullOrEmpty(redirect_uri))
                    return ResponseWrapper<UserDetails>.Fail(100000, "Invalid X authorization code.");

                var clientId = Environment.GetEnvironmentVariable("TWITTER_CLIENT_ID");
                var clientSecret = Environment.GetEnvironmentVariable("TWITTER_CLIENT_SECRET");

                if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
                {
                    ErrorLog.LogErrorMessage("X OAuth configuration is missing. Please make sure the TWITTER_CLIENT_ID and TWITTER_CLIENT_SECRET environment variables are defined.");
                    return ResponseWrapper<UserDetails>.Fail(100000, "X OAuth configuration is missing.");
                }

                using var http = new HttpClient();

                // X uses Basic auth with client_id:client_secret for the token endpoint
                var authHeaderValue = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}"));

                // 1) Exchange authorization code for access token
                var tokenParams = new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = redirect_uri,
                    ["client_id"] = clientId,
                    ["code_verifier"] = code_verifier
                };

                using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, "https://api.twitter.com/2/oauth2/token")
                {
                    Content = new FormUrlEncodedContent(tokenParams)
                };
                tokenRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", authHeaderValue);

                var tokenResponse = await http.SendAsync(tokenRequest);
                var tokenPayload = await tokenResponse.Content.ReadAsStringAsync();

                if (!tokenResponse.IsSuccessStatusCode || string.IsNullOrWhiteSpace(tokenPayload))
                {
                    ErrorLog.LogErrorMessage("X Login Error (token exchange): " + tokenPayload);
                    return ResponseWrapper<UserDetails>.Fail(100000, "X sign-in failed.");
                }

                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var tokenObj = JsonSerializer.Deserialize<TwitterTokenResponse>(tokenPayload, jsonOptions);

                if (tokenObj == null || string.IsNullOrWhiteSpace(tokenObj.AccessToken))
                {
                    ErrorLog.LogErrorMessage("X Login Error — missing access_token: " + tokenPayload);
                    return ResponseWrapper<UserDetails>.Fail(100000, "X sign-in failed.");
                }

                // 2) Retrieve user info (X OAuth 2.0 does NOT return email by default)
                string? xUserId = null;
                string? xName = null;
                string? xProfileImageUrl = null;

                using (var userInfoRequest = new HttpRequestMessage(HttpMethod.Get,
                    "https://api.twitter.com/2/users/me?user.fields=profile_image_url"))
                {
                    userInfoRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", tokenObj.AccessToken);

                    var userInfoResponse = await http.SendAsync(userInfoRequest);
                    var userInfoJson = await userInfoResponse.Content.ReadAsStringAsync();

                    if (userInfoResponse.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(userInfoJson))
                    {
                        var xUser = JsonSerializer.Deserialize<TwitterUserInfoResponse>(userInfoJson, jsonOptions);
                        xUserId = xUser?.Data?.Id;
                        xName = xUser?.Data?.Name;
                        xProfileImageUrl = xUser?.Data?.ProfileImageUrl;
                    }
                }

                if (string.IsNullOrWhiteSpace(xUserId))
                {
                    ErrorLog.LogErrorMessage("X Login Error — no user ID returned.");
                    return ResponseWrapper<UserDetails>.Fail(100000, "X sign-in failed.");
                }

                // X does not return email for OAuth 2.0 without elevated access.
                // Use the X user ID as a surrogate email: x_{userId}@twitter.user
                // This creates a unique, stable identifier for the account.
                var surrogateEmail = $"x_{xUserId}@twitter.user";

                // 3) Log in (or create session) using the surrogate email
                var loginResult = await LoginAsync(surrogateEmail, null, ipAddress, true);
                if (!loginResult.IsSuccess || loginResult.Data == null) return loginResult;

                var details = loginResult.Data;

                // 4) If name is empty, update it from X profile
                try
                {
                    if (!string.IsNullOrWhiteSpace(xName) && string.IsNullOrWhiteSpace(details.Name) && details.LoginToken.HasValue)
                    {
                        var trimmed = xName.Trim();
                        if (trimmed.Length > 15) trimmed = trimmed.Substring(0, 15);

                        details.Name = trimmed;
                        var updateRes = await UpdateUserDetailsAsync(details.LoginToken.Value.ToString(), details);
                        if (!updateRes.IsSuccess)
                        {
                            ErrorLog.LogErrorMessage($"Failed to update user name from X profile for user {details.UserId}. Error: {updateRes.Message}");
                            details.Name = string.Empty;
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLog.LogErrorException(ex, "Error updating user name from X profile.");
                }

                // 5) If no thumbnail yet, try to pull X profile picture and save as a photo
                try
                {
                    if (details.Thumbnail == Guid.Empty && !string.IsNullOrWhiteSpace(xProfileImageUrl) && details.LoginToken.HasValue)
                    {
                        // X returns _normal suffix; remove it for full-size image
                        var fullSizeUrl = xProfileImageUrl.Replace("_normal.", ".");

                        static async Task<byte[]?> DownloadAsync(HttpClient client, string url)
                        {
                            try
                            {
                                using var resp = await client.GetAsync(url);
                                if (!resp.IsSuccessStatusCode) return null;
                                var bytes = await resp.Content.ReadAsByteArrayAsync();
                                return (bytes != null && bytes.Length > 0) ? bytes : null;
                            }
                            catch
                            {
                                return null;
                            }
                        }

                        var imageBytes = await DownloadAsync(http, fullSizeUrl);
                        if (imageBytes != null)
                        {
                            bool passedCheck = true;
                            if (companioNita != null)
                            {
                                try
                                {
                                    var faceResult = await companioNita.DetectFaceAsync(imageBytes);
                                    passedCheck = faceResult.IsSuccess && faceResult.Data;
                                }
                                catch
                                {
                                    passedCheck = false;
                                }
                            }

                            if (passedCheck)
                            {
                                var uploadRes = await UploadPhotoAsync(details.LoginToken.Value.ToString(), imageBytes, ipAddress);
                                if (!uploadRes.IsSuccess)
                                {
                                    ErrorLog.LogErrorMessage($"Failed to save X profile picture for user {details.UserId}. Error: {uploadRes.Message}");
                                }
                                else
                                {
                                    details.Thumbnail = uploadRes.Data;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLog.LogErrorException(ex, "Error saving X profile picture.");
                }

                return loginResult;
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                ErrorLog.LogErrorException(ex, "SQL Error in LoginWithTwitterAsync method.");
                return ResponseWrapper<UserDetails>.Fail(100000, "X sign-in failed.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error in LoginWithTwitterAsync method.");
                return ResponseWrapper<UserDetails>.Fail(ex.HResult, "Unexpected error occurred.");
            }
        }

        public async Task<ResponseWrapper<UserDetails>> LoginWithMicrosoftAsync(string code, string code_verifier, string redirect_uri, string ipAddress, CompanioNita? companioNita = null)
        {
            try
            {
                if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(code_verifier) || string.IsNullOrEmpty(redirect_uri))
                    return ResponseWrapper<UserDetails>.Fail(100000, "Invalid Microsoft authorization code.");

                var clientId = Environment.GetEnvironmentVariable("MICROSOFT_CLIENT_ID");
                var clientSecret = Environment.GetEnvironmentVariable("MICROSOFT_CLIENT_SECRET");

                if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
                {
                    ErrorLog.LogErrorMessage("Microsoft OAuth configuration is missing. Please make sure the MICROSOFT_CLIENT_ID and MICROSOFT_CLIENT_SECRET environment variables are defined.");
                    return ResponseWrapper<UserDetails>.Fail(100000, "Microsoft OAuth configuration is missing.");
                }

                using var http = new HttpClient();

                // 1) Exchange authorization code for tokens
                var tokenParams = new Dictionary<string, string>
                {
                    ["grant_type"] = "authorization_code",
                    ["code"] = code,
                    ["redirect_uri"] = redirect_uri,
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret,
                    ["code_verifier"] = code_verifier
                };

                var tokenResponse = await http.PostAsync("https://login.microsoftonline.com/common/oauth2/v2.0/token", new FormUrlEncodedContent(tokenParams));
                var tokenPayload = await tokenResponse.Content.ReadAsStringAsync();

                if (!tokenResponse.IsSuccessStatusCode || string.IsNullOrWhiteSpace(tokenPayload))
                {
                    ErrorLog.LogErrorMessage(
                        $"Microsoft Login Error (token exchange): {tokenPayload} | " +
                        $"Diagnostic: client_id={clientId}, " +
                        $"secret_len={clientSecret.Length}, secret_prefix={clientSecret[..Math.Min(4, clientSecret.Length)]}..., " +
                        $"redirect_uri={redirect_uri}");
                    return ResponseWrapper<UserDetails>.Fail(100000, "Microsoft sign-in failed.");
                }

                var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var tokenObj = JsonSerializer.Deserialize<MicrosoftTokenResponse>(tokenPayload, jsonOptions);

                if (tokenObj == null || string.IsNullOrWhiteSpace(tokenObj.AccessToken))
                {
                    ErrorLog.LogErrorMessage("Microsoft Login Error — missing access_token: " + tokenPayload);
                    return ResponseWrapper<UserDetails>.Fail(100000, "Microsoft sign-in failed.");
                }

                // 2) Retrieve user info from Microsoft Graph
                string email = string.Empty;
                string? msName = null;
                string? graphResponse = null;

                using (var userInfoRequest = new HttpRequestMessage(HttpMethod.Get, "https://graph.microsoft.com/v1.0/me"))
                {
                    userInfoRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", tokenObj.AccessToken);
                    userInfoRequest.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/json"));

                    var userInfoResponse = await http.SendAsync(userInfoRequest);
                    graphResponse = await userInfoResponse.Content.ReadAsStringAsync();

                    if (userInfoResponse.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(graphResponse))
                    {
                        var msUser = JsonSerializer.Deserialize<MicrosoftUserInfo>(graphResponse, jsonOptions);
                        email = msUser?.Mail ?? msUser?.UserPrincipalName ?? string.Empty;
                        msName = msUser?.DisplayName;
                    }
                }

                // Fallback: parse email from ID token if Graph didn't return one
                if (string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(tokenObj.IdToken))
                {
                    email = TryGetEmailFromIdToken(tokenObj.IdToken) ?? string.Empty;
                }

                if (string.IsNullOrWhiteSpace(email) || !IsValidEmail(email))
                {
                    ErrorLog.LogErrorMessage(
                        $"Microsoft Login Error — no verified email returned. " +
                        $"Graph response: {graphResponse ?? "(null)"} | " +
                        $"id_token email claim: {TryGetEmailFromIdToken(tokenObj.IdToken) ?? "(none)"}");
                    return ResponseWrapper<UserDetails>.Fail(100000, "Microsoft sign-in failed.");
                }

                // 3) Log in (or create session) using email
                var loginResult = await LoginAsync(email, null, ipAddress, true);
                if (!loginResult.IsSuccess || loginResult.Data == null) return loginResult;

                var details = loginResult.Data;

                // 4) If name is empty, update it from Microsoft profile
                try
                {
                    if (!string.IsNullOrWhiteSpace(msName) && string.IsNullOrWhiteSpace(details.Name) && details.LoginToken.HasValue)
                    {
                        var trimmed = msName.Trim();
                        if (trimmed.Length > 15) trimmed = trimmed.Substring(0, 15);

                        details.Name = trimmed;
                        var updateRes = await UpdateUserDetailsAsync(details.LoginToken.Value.ToString(), details);
                        if (!updateRes.IsSuccess)
                        {
                            ErrorLog.LogErrorMessage($"Failed to update user name from Microsoft profile for user {details.UserId}. Error: {updateRes.Message}");
                            details.Name = string.Empty;
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLog.LogErrorException(ex, "Error updating user name from Microsoft profile.");
                }

                // 5) If no thumbnail yet, try to pull Microsoft profile picture and save as a photo
                try
                {
                    if (details.Thumbnail == Guid.Empty && details.LoginToken.HasValue)
                    {
                        static async Task<byte[]?> DownloadPhotoAsync(HttpClient client, string url, string bearerToken)
                        {
                            try
                            {
                                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearerToken);
                                var resp = await client.SendAsync(req);
                                if (!resp.IsSuccessStatusCode) return null;
                                var contentType = resp.Content.Headers.ContentType?.MediaType ?? "";
                                if (!contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(contentType))
                                    return null;
                                var bytes = await resp.Content.ReadAsByteArrayAsync();
                                return (bytes != null && bytes.Length > 0) ? bytes : null;
                            }
                            catch
                            {
                                return null;
                            }
                        }

                        var imageBytes = await DownloadPhotoAsync(http, "https://graph.microsoft.com/v1.0/me/photo/$value", tokenObj.AccessToken);
                        if (imageBytes != null)
                        {
                            bool passedCheck = true;
                            if (companioNita != null)
                            {
                                try
                                {
                                    var faceResult = await companioNita.DetectFaceAsync(imageBytes);
                                    passedCheck = faceResult.IsSuccess && faceResult.Data;
                                }
                                catch
                                {
                                    passedCheck = false;
                                }
                            }

                            if (passedCheck)
                            {
                                var uploadRes = await UploadPhotoAsync(details.LoginToken.Value.ToString(), imageBytes, ipAddress);
                                if (!uploadRes.IsSuccess)
                                {
                                    ErrorLog.LogErrorMessage($"Failed to save Microsoft profile picture for user {details.UserId}. Error: {uploadRes.Message}");
                                }
                                else
                                {
                                    details.Thumbnail = uploadRes.Data;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ErrorLog.LogErrorException(ex, "Error saving Microsoft profile picture.");
                }

                return loginResult;
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                ErrorLog.LogErrorException(ex, "SQL Error in LoginWithMicrosoftAsync method.");
                return ResponseWrapper<UserDetails>.Fail(100000, "Microsoft sign-in failed.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error in LoginWithMicrosoftAsync method.");
                return ResponseWrapper<UserDetails>.Fail(ex.HResult, "Unexpected error occurred.");
            }
        }


        public async Task<ResponseWrapper<List<Companion>>> GetContestLeaderBoard()
        {
            var companions = new List<Companion>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_contest_leaderboard", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                var companion = new Companion
                                {
                                    UserId = reader.GetInt32(reader.GetOrdinal("user_id")),
                                    Name = reader.GetString(reader.GetOrdinal("name")),
                                    Gender = reader.IsDBNull(reader.GetOrdinal("gender")) ? 0 : reader.GetInt32(reader.GetOrdinal("gender")),
                                    Birthday = reader.IsDBNull(reader.GetOrdinal("bday")) ? (DateTime?)null : (DateTime)reader.GetDateTime(reader.GetOrdinal("bday")), // Handle nulls here
                                    Description = reader.GetString(reader.GetOrdinal("description")),
                                    Ranking = reader.GetInt32(reader.GetOrdinal("ranking")),
                                    CityDisplayName = (reader.IsDBNull(reader.GetOrdinal("city_name")) ? string.Empty : reader.GetString("city_name")) +
                                                     ", " +
                                                     (reader.IsDBNull(reader.GetOrdinal("admin1_name")) ? string.Empty : reader.GetString("admin1_name")) +
                                                     ", " +
                                                     (reader.IsDBNull(reader.GetOrdinal("country_name")) ? string.Empty : reader.GetString("country_name")),
                                    Referrals = reader.GetInt32("referrals")
                                };

                                // Ensure the imagesJson string is not empty or improperly formatted before deserialization
                                string imagesJson = reader.IsDBNull(reader.GetOrdinal("images"))
                                    ? string.Empty
                                    : reader.GetString(reader.GetOrdinal("images"));

                                companion.Images = await ParseImages(imagesJson);

                                companions.Add(companion);
                            }
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<List<Companion>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching leaderboard");
                return ResponseWrapper<List<Companion>>.Fail(ex.HResult, "Error fetching companions");
            }

            return ResponseWrapper<List<Companion>>.Success(companions);
        }

        public async Task<ResponseWrapper<CompanioNitaAdvice>> GetCompanitaAdvice(int adviceId, string languageCode = "en")
        {
            try
            {
                CompanioNitaAdvice advice = null;

                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_companionita_advice_by_id", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@advice_id", adviceId);
                        cmd.Parameters.AddWithValue("@language_code", languageCode);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                advice = new CompanioNitaAdvice();
                                advice.AdviceId = reader.GetInt32("advice_id");
                                advice.DateCreated = reader.GetDateTime("date_created");
                                advice.Advice = reader.GetString("advice_text");
                            }
                        }
                    }
                }

                return ResponseWrapper<CompanioNitaAdvice>.Success(advice);
            }
            catch (Exception ex)
            {
                return ResponseWrapper<CompanioNitaAdvice>.Fail(ex.HResult, ex.Message);
            }
        }
        public async Task<ResponseWrapper<List<CompanioNitaAdvice>>> GetCompanitaAdvice(int start, int count, string languageCode = "en")
        {
            try
            {
                List<CompanioNitaAdvice> advice = new List<CompanioNitaAdvice>(count);

                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_companionita_advice", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@start", start);
                        cmd.Parameters.AddWithValue("@count", count);
                        cmd.Parameters.AddWithValue("@language_code", languageCode);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                CompanioNitaAdvice a = new CompanioNitaAdvice();
                                a.AdviceId = reader.GetInt32("advice_id");
                                a.DateCreated = reader.GetDateTime("date_created");
                                a.Advice = reader.GetString("advice_text");

                                advice.Add(a);
                            }
                        }
                    }
                }

                return ResponseWrapper<List<CompanioNitaAdvice>>.Success(advice);
            }
            catch (Exception ex)
            {
                return ResponseWrapper<List<CompanioNitaAdvice>>.Fail(ex.HResult, ex.Message);
            }
        }

        /// <summary>
        /// Returns the most recent advice row's id together with its stored English outline.
        /// Recovery needs BOTH: the outline so a regenerated column matches its siblings, and
        /// the id so the write updates that day in place. Passing a null id to the save proc
        /// would create a whole new advice day (with an empty English column) instead.
        /// Returns id 0 with an empty outline when nothing has been stored yet.
        /// </summary>
        public async Task<ResponseWrapper<(int AdviceId, DateTime DateCreated, string Outline)>> GetLatestAdviceContextAsync()
        {
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_latest_companionita_advice_context", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                int adviceId = reader.GetInt32("advice_id");
                                DateTime dateCreated = reader.GetDateTime("date_created");
                                int outlineOrdinal = reader.GetOrdinal("outline_text");
                                string outline = reader.IsDBNull(outlineOrdinal)
                                    ? string.Empty
                                    : reader.GetString(outlineOrdinal);

                                return ResponseWrapper<(int AdviceId, DateTime DateCreated, string Outline)>.Success(
                                    (adviceId, dateCreated, outline));
                            }
                        }
                    }
                }

                return ResponseWrapper<(int AdviceId, DateTime DateCreated, string Outline)>.Success(
                    (0, default, string.Empty));
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching the latest companionita advice context.");
                return ResponseWrapper<(int AdviceId, DateTime DateCreated, string Outline)>.Fail(ex.HResult,
                    "Error fetching the latest companionita advice context.");
            }
        }

        public async Task<ResponseWrapper<int>> SaveCompanionitaAdvice(string languageCode, string adviceText, string outlineText, int? adviceId)
        {
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_add_companionita_advice", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;

                        cmd.Parameters.AddWithValue("@advice_id", adviceId.HasValue ? (object)adviceId.Value : DBNull.Value);
                        cmd.Parameters.AddWithValue("@outline_text", (object?)outlineText ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@language_code", languageCode);
                        cmd.Parameters.AddWithValue("@advice_text", adviceText);

                        object result = await cmd.ExecuteScalarAsync();
                        int newAdviceId = result is int id ? id : 0;
                        return ResponseWrapper<int>.Success(newAdviceId);
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error saving companionita advice.");
                return ResponseWrapper<int>.Fail(ex.HResult, "Error saving companionita advice.");
            }
        }

        // Method to get all settings from the database (assuming a single-row settings table)
        public async Task<Settings> GetAllSettingsAsync(string languageCode = "en")
        {
            Settings settings = new Settings();

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_getsettings", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@language_code", languageCode);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                // Populate settings object with values from the single row.
                                // Guard against NULL even though cn_settings defaults these to ''
                                // — older/migrated rows can still contain NULL, which makes
                                // GetString throw and fail the entire GetSettings call.
                                settings.DailyAdvice = reader.IsDBNull("daily_advice")
                                    ? string.Empty : reader.GetString("daily_advice");
                                settings.PreviousDailyAdvice = reader.IsDBNull("previous_daily_advice")
                                    ? string.Empty : reader.GetString("previous_daily_advice");
                                settings.LastMaintenanceRun = reader.IsDBNull("last_maintenance_run")
                                    ? DateTime.MinValue : reader.GetDateTime("last_maintenance_run");
                                // Add more settings as needed
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error retrieving all settings.");
                return null;
            }

            return settings;
        }

        // Method to save all settings to the database (assuming a single-row settings table)
        public async Task<ResponseWrapper<bool>> SaveAllSettingsAsync(Settings settings, string languageCode = "en")
        {
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_savesettings", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;

                        // Add parameters for each setting to be saved
                        cmd.Parameters.AddWithValue("@language_code", languageCode);
                        cmd.Parameters.AddWithValue("@daily_advice", settings.DailyAdvice);
                        cmd.Parameters.AddWithValue("@last_maintenance_run", settings.LastMaintenanceRun == default ? DBNull.Value : settings.LastMaintenanceRun);
                        cmd.Parameters.AddWithValue("@previous_daily_advice", settings.PreviousDailyAdvice);
                        // Add more settings as needed

                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error saving all settings.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Error saving all settings.");
            }
        }

        public async Task<ResponseWrapper<bool>> RunDatabaseMaintenance()
        {
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_maintenance", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        await cmd.ExecuteNonQueryAsync();
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error in database maintenance.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Error in database maintenance.");
            }

            return ResponseWrapper<bool>.Success(true);
        }


        public bool IsValidEmail(string email)
        {
            if (string.IsNullOrWhiteSpace(email) || email.Length > 255)
                return false;

            // Real account addresses may not use the reserved tombstone suffix.
            if (email.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase))
                return false;

            try
            {
                var mailAddress = new MailAddress(email);
                return mailAddress.Address == email;
            }
            catch (FormatException)
            {
                return false;
            }
        }


        // Used by hub StartUserConversation and CompanioNitaBase introduction flow.
        // A future public-profile lookup API (no login token) may supplement this.
        public async Task<ResponseWrapper<UserConversation>> StartUserConversationAsync(string loginToken, int userId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<UserConversation>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_start_user_conversation", conn)) // Ensure the stored procedure exists
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@user_id", userId));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                UserConversation convo = new UserConversation();
                                convo.UserId = reader.GetInt32(reader.GetOrdinal("user_id"));
                                convo.Name = reader.GetString(reader.GetOrdinal("name"));
                                convo.Description = reader.GetString(reader.GetOrdinal("description"));
                                convo.Ranking = reader.GetInt32(reader.GetOrdinal("ranking"));
                                convo.Gender = reader.IsDBNull(reader.GetOrdinal("gender")) ? 0 : reader.GetInt32(reader.GetOrdinal("gender"));
                                convo.Birthday = reader.IsDBNull(reader.GetOrdinal("bday")) ? (DateTime?)null : (DateTime)reader.GetDateTime(reader.GetOrdinal("bday"));

                                // Create and populate the Location object
                                convo.Location = new City
                                {
                                    Geonameid = reader.IsDBNull(reader.GetOrdinal("geonameid")) ? 0 : reader.GetInt32(reader.GetOrdinal("geonameid")),
                                    ContinentCode = reader.IsDBNull(reader.GetOrdinal("continent_code")) ? string.Empty : reader.GetString(reader.GetOrdinal("continent_code")),
                                    CountryCode = reader.IsDBNull(reader.GetOrdinal("country_code")) ? string.Empty : reader.GetString(reader.GetOrdinal("country_code")),
                                    CountryName = reader.IsDBNull(reader.GetOrdinal("country_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("country_name")),
                                    Admin1Name = reader.IsDBNull(reader.GetOrdinal("admin1_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("admin1_name")),
                                    CityName = reader.IsDBNull(reader.GetOrdinal("city_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("city_name"))
                                };

                                convo.IgnoredByMe = reader.GetBoolean(reader.GetOrdinal("ignored_by_me"));
                                convo.IsIgnored = reader.GetBoolean(reader.GetOrdinal("is_ignored"));
                                convo.ScamRating = reader.IsDBNull(reader.GetOrdinal("scam_rating")) ? (int?)null : reader.GetInt32(reader.GetOrdinal("scam_rating"));
                                convo.ScamRatingRationale = reader.IsDBNull(reader.GetOrdinal("scam_rating_rationale")) ? null : reader.GetString(reader.GetOrdinal("scam_rating_rationale"));
                                convo.UnreadMessageCount = 0;
                                convo.NewestMessage = 0;

                                // Ensure the imagesJson string is not empty or improperly formatted before deserialization
                                string imagesJson = reader.IsDBNull(reader.GetOrdinal("images"))
                                    ? string.Empty
                                    : reader.GetString(reader.GetOrdinal("images"));

                                convo.Photos = await ParseImages(imagesJson);

                                // Read the reviews Json string
                                string reviewsJson = reader.IsDBNull(reader.GetOrdinal("reviews"))
                                    ? string.Empty
                                    : reader.GetString(reader.GetOrdinal("reviews"));

                                convo.Reviews = await ParseReviews(reviewsJson);

                                return ResponseWrapper<UserConversation>.Success(convo);
                            }
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<UserConversation>.Fail(100000, "Login token expired.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching user details.");
                return ResponseWrapper<UserConversation>.Fail(50000, "Unknown error");
            }
            return ResponseWrapper<UserConversation>.Fail(50000, "Unknown error");
        }



        /// <summary>
        /// Optional local directory used instead of Azure Blob Storage when set. UI tests
        /// point this at a throwaway folder so photo uploads never touch a live storage account.
        /// </summary>
        private static string? LocalBlobDirectory => Environment.GetEnvironmentVariable("COMPANIONATION_LOCAL_BLOB_DIR");

        private async Task<bool> UploadBlobToAzureAsync(Guid imageGuid, byte[] imageData)
        {
            try
            {
                string? localDirectory = LocalBlobDirectory;
                if (!string.IsNullOrWhiteSpace(localDirectory))
                {
                    Directory.CreateDirectory(localDirectory);
                    await File.WriteAllBytesAsync(Path.Combine(localDirectory, $"{imageGuid}.jpg"), imageData);
                    return true;
                }

                string containerName = Environment.GetEnvironmentVariable("AZURE_STORAGE_CONTAINER_NAME");

                // Create a BlobServiceClient object
                BlobServiceClient blobServiceClient = new BlobServiceClient(Environment.GetEnvironmentVariable("AZURE_STORAGE_CONNECTION_STRING"));

                // Get a reference to the container
                BlobContainerClient containerClient = blobServiceClient.GetBlobContainerClient(containerName);

                // Ensure that the container exists
                await containerClient.CreateIfNotExistsAsync(PublicAccessType.Blob);

                // Get a reference to the blob
                BlobClient blobClient = containerClient.GetBlobClient($"{imageGuid}.jpg");

                // Upload the image data to the blob
                using (var memoryStream = new MemoryStream(imageData))
                {
                    await blobClient.UploadAsync(memoryStream, true);
                }

                return true;
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error uploading blob to Azure");
                return false;
            }
        }

        public async Task<ResponseWrapper<object>> CheckVerificationCode(string verificationCode)
        {
            if (string.IsNullOrWhiteSpace(verificationCode))
                return ResponseWrapper<object>.Fail(ErrorCodes.InvalidVerificationCode, "Invalid or expired verification code.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_check_verification_code", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@verification_code", verificationCode);

                        try
                        {
                            await cmd.ExecuteNonQueryAsync();
                            return ResponseWrapper<object>.Success(null);
                        }
                        catch (SqlException ex) when (ex.Number == 50001)
                        {
                            return ResponseWrapper<object>.Fail(ErrorCodes.InvalidVerificationCode, "Invalid or expired verification code.");
                        }
                        catch (SqlException ex)
                        {
                            ErrorLog.LogErrorException(ex);
                            return ResponseWrapper<object>.Fail(ex.Number, "Unknown SQL Error Occurred");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex);
                return ResponseWrapper<object>.Fail(ex.HResult, "Unknown OTHER Error Occurred");
            }
        }
        public async Task<ResponseWrapper<object>> ResetPasswordAsync(string verificationCode, string newPassword)
        {
            if (string.IsNullOrWhiteSpace(verificationCode) || string.IsNullOrWhiteSpace(newPassword))
                return ResponseWrapper<object>.Fail(ErrorCodes.InvalidVerificationCode, "Invalid or expired verification code.");

            try
            {
                // Hash the new password before storing
                var (hash, version) = PasswordHasher.HashPassword(newPassword);

                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_reset_password", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@verification_code", verificationCode);
                        cmd.Parameters.AddWithValue("@new_password", DBNull.Value);
                        cmd.Parameters.AddWithValue("@new_password_hash", hash);
                        cmd.Parameters.AddWithValue("@new_password_hash_version", version);

                        try
                        {
                            await cmd.ExecuteNonQueryAsync();
                            return ResponseWrapper<object>.Success(null);
                        }
                        catch (SqlException ex) when (ex.Number == 50001)
                        {
                            return ResponseWrapper<object>.Fail(ErrorCodes.InvalidVerificationCode, "Invalid or expired verification code.");
                        }
                        catch (SqlException ex)
                        {
                            ErrorLog.LogErrorException(ex);
                            return ResponseWrapper<object>.Fail(ex.Number, "Unknown SQL Error Occurred");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex);
                return ResponseWrapper<object>.Fail(ex.HResult, "Unknown OTHER Error Occurred");
            }
        }


        public async Task<ResponseWrapper<List<UserImage>>> GetUserImagesAsync(string loginToken, int? targetUserId = null)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<UserImage>>.Fail(100000, "Login token expired.");

            var images = new List<UserImage>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_user_images", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.AddWithValue("@target_user_id", (object?)targetUserId ?? DBNull.Value);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                images.Add(new UserImage
                                {
                                    ImageId = reader.GetInt32(reader.GetOrdinal("image_id")),
                                    ImageGuid = reader.GetGuid(reader.GetOrdinal("image_guid")),
                                    DateCreated = reader.GetDateTime(reader.GetOrdinal("date_created")),
                                    Rating = reader.IsDBNull(reader.GetOrdinal("rating")) ? null : reader.GetInt32(reader.GetOrdinal("rating")),
                                    Review = reader.IsDBNull(reader.GetOrdinal("review")) ? null : reader.GetString(reader.GetOrdinal("review")),
                                    ImageVisible = reader.GetBoolean(reader.GetOrdinal("image_visible")),
                                    ReviewVisible = reader.GetBoolean(reader.GetOrdinal("review_visible"))
                                });
                            }
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<List<UserImage>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (SqlException ex) when (ex.Number == 400000)
            {
                return ResponseWrapper<List<UserImage>>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching user images.");
                return ResponseWrapper<List<UserImage>>.Fail(ex.HResult, "Error fetching user images.");
            }

            return ResponseWrapper<List<UserImage>>.Success(images);
        }


        public async Task<ResponseWrapper<List<UserConversation>>> GetUserConversationsAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<UserConversation>>.Fail(100000, "Login token expired.");

            var conversations = new List<UserConversation>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_user_conversations", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                UserConversation convo = new UserConversation();

                                convo.UserId = reader.GetInt32(reader.GetOrdinal("user_id"));
                                convo.Name = reader.GetString(reader.GetOrdinal("name"));
                                convo.Description = reader.GetString(reader.GetOrdinal("description"));
                                convo.Gender = reader.IsDBNull(reader.GetOrdinal("gender")) ? 0 : reader.GetInt32(reader.GetOrdinal("gender"));
                                convo.Birthday = reader.IsDBNull(reader.GetOrdinal("bday")) ? (DateTime?)null : (DateTime)reader.GetDateTime(reader.GetOrdinal("bday"));
                                convo.Ranking = reader.GetInt32(reader.GetOrdinal("ranking"));
                                convo.UnreadMessageCount = reader.GetInt32(reader.GetOrdinal("unread_message_count"));
                                convo.NewestMessage = reader.GetInt32(reader.GetOrdinal("newest_message"));
                                convo.IsIgnored = reader.GetBoolean(reader.GetOrdinal("is_ignored"));
                                convo.IgnoredByMe = reader.GetBoolean(reader.GetOrdinal("ignored_by_me"));
                                convo.ScamRating = reader.IsDBNull(reader.GetOrdinal("scam_rating")) ? (int?)null : reader.GetInt32(reader.GetOrdinal("scam_rating"));
                                convo.ScamRatingRationale = reader.IsDBNull(reader.GetOrdinal("scam_rating_rationale")) ? null : reader.GetString(reader.GetOrdinal("scam_rating_rationale"));

                                // Create and populate the Location object
                                convo.Location = new City
                                {
                                    Geonameid = reader.IsDBNull("geonameid") ? 0 : reader.GetInt32(reader.GetOrdinal("geonameid")),
                                    ContinentCode = reader.IsDBNull(reader.GetOrdinal("continent_code")) ? string.Empty : reader.GetString(reader.GetOrdinal("continent_code")),
                                    CountryCode = reader.IsDBNull(reader.GetOrdinal("country_code")) ? string.Empty : reader.GetString(reader.GetOrdinal("country_code")),
                                    CountryName = reader.IsDBNull(reader.GetOrdinal("country_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("country_name")),
                                    Admin1Name = reader.IsDBNull(reader.GetOrdinal("admin1_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("admin1_name")),
                                    CityName = reader.IsDBNull(reader.GetOrdinal("city_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("city_name"))
                                };

                                // Ensure the imagesJson string is not empty or improperly formatted before deserialization
                                string imagesJson = reader.IsDBNull(reader.GetOrdinal("images"))
                                    ? string.Empty
                                    : reader.GetString(reader.GetOrdinal("images"));

                                convo.Photos = await ParseImages(imagesJson);

                                // Read the reviews Json string
                                string reviewsJson = reader.IsDBNull(reader.GetOrdinal("reviews"))
                                    ? string.Empty
                                    : reader.GetString(reader.GetOrdinal("reviews"));

                                convo.Reviews = await ParseReviews(reviewsJson);

                                conversations.Add(convo);
                            }
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<List<UserConversation>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching user conversations.");
                return ResponseWrapper<List<UserConversation>>.Fail(ex.HResult, "Error fetching user conversation.");
            }

            return ResponseWrapper<List<UserConversation>>.Success(conversations);
        }

        private string StripHTML(string html)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(html)) return "";

                // Include DOCTYPE in tags to remove
                string[] tagsToRemove = { "html", "head", "body", "meta", "script", "title", "!DOCTYPE" };

                // Remove all specified opening and closing tags
                foreach (var tag in tagsToRemove)
                {
                    html = Regex.Replace(html, $"<\\s*/?\\s*{tag}[^>]*>", string.Empty, RegexOptions.IgnoreCase | RegexOptions.Singleline);
                }

                return html.Trim();
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error stripping HTML.");
                return html;
            }
        }

        public async Task<ResponseWrapper<List<UserMessage>>> GetMessagesWithUserAsync(string loginToken, int userId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<UserMessage>>.Fail(100000, "Login token expired.");

            var messages = new List<UserMessage>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_messages_with_user", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@user_id", userId));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                messages.Add(new UserMessage
                                {
                                    MessageId = reader.GetInt32(reader.GetOrdinal("message_id")),
                                    FromUserId = reader.GetInt32(reader.GetOrdinal("from_user_id")),
                                    ToUserId = reader.GetInt32(reader.GetOrdinal("to_user_id")),
                                    MessageText = reader.GetString(reader.GetOrdinal("message_text")),
                                    IsRead = reader.GetBoolean(reader.GetOrdinal("isread")),
                                    DateCreated = reader.GetDateTime(reader.GetOrdinal("date_created")),
                                    FromUserName = reader.GetString(reader.GetOrdinal("from_user_name")),
                                    ToUserName = reader.GetString(reader.GetOrdinal("to_user_name")),
                                    IsCompanioNitaAdvice = reader.GetBoolean(reader.GetOrdinal("companionita"))
                                });
                            }
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<List<UserMessage>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching messages with user.");
                return ResponseWrapper<List<UserMessage>>.Fail(ex.HResult, "Error fetcing messages with user.");
            }

            return ResponseWrapper<List<UserMessage>>.Success(messages);
        }

        public async Task<string> GetRecentMessages()
        {
            string messages = "";
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_recent_messages", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                string name_from = reader.GetString(reader.GetOrdinal("name_from"));
                                string name_to = reader.GetString(reader.GetOrdinal("name_to"));
                                string message_text = reader.GetString(reader.GetOrdinal("message_text"));
                                DateTime date_created = reader.GetDateTime(reader.GetOrdinal("date_created"));
                                messages = date_created.ToString("D") + " (" + name_from + " > " + name_to + ") " + message_text + "\n" + messages;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error sending message.");
                return "";
            }
            return messages;
        }

        public async Task<ResponseWrapper<SendMessageResult>> SendMessageAsync(string loginToken, int userId, string messageText, bool isCompanioNita = false)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<SendMessageResult>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_send_message", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@user_id", userId));
                        cmd.Parameters.Add(new SqlParameter("@message_text", messageText));
                        cmd.Parameters.Add(new SqlParameter("@is_companionita", isCompanioNita));
                        // Only the tail of each unread message is ever displayed, so the stored
                        // procedure clips rows to this many characters instead of shipping
                        // whole multi-kilobyte bodies up to the app.
                        cmd.Parameters.Add(new SqlParameter("@push_body_length", PushNotificationText.MaxBodyLength));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!await reader.ReadAsync()) return ResponseWrapper<SendMessageResult>.Fail(50000, "database error");

                            SendMessageResult msg = new SendMessageResult();
                            // Assign just the parameters that we need
                            msg.LoginToken = loginToken;
                            msg.ToUserId = userId;
                            msg.MessageText = messageText;
                            msg.MessageId = reader.GetInt32(reader.GetOrdinal("message_id"));
                            msg.FromUserName = reader.GetString(reader.GetOrdinal("name"));
                            msg.FromUserId = reader.GetInt32(reader.GetOrdinal("user_id"));
                            msg.IsCompanioNitaAdvice = reader.GetBoolean(reader.GetOrdinal("companionita"));
                            msg.IgnoredSince = reader.IsDBNull(reader.GetOrdinal("ignored_since")) ? (DateTime?)null : reader.GetDateTime(reader.GetOrdinal("ignored_since"));
                            // push_token belongs to the RECIPIENT; guard NULL so a legacy
                            // row cannot throw after the message was already inserted.
                            msg.PushToken = reader.IsDBNull(reader.GetOrdinal("push_token")) ? string.Empty : reader.GetString(reader.GetOrdinal("push_token"));
                            msg.PushTokenUserId = reader.IsDBNull(reader.GetOrdinal("push_token_user_id")) ? 0 : reader.GetInt32(reader.GetOrdinal("push_token_user_id"));
                            // recipient_unread_count was added after push_token_user_id; tolerate
                            // its absence so a message isn't lost when the app runs ahead of the
                            // deployed cn_send_message stored procedure.
                            if (TryGetOrdinal(reader, "recipient_unread_count", out int unreadOrdinal))
                            {
                                msg.RecipientUnreadCount = reader.IsDBNull(unreadOrdinal) ? 0 : reader.GetInt32(unreadOrdinal);
                            }
                            if (!string.IsNullOrEmpty(msg.PushToken) && msg.IgnoredSince == null)
                            {
                                if (await reader.NextResultAsync())
                                {
                                    msg.PushBody = await PushNotificationText.ReadUnreadSummaryAsync(reader);
                                }
                                else
                                {
                                    await ErrorLog.LogErrorMessage("Message push skipped: cn_send_message did not return the unread message result set.");
                                }
                            }
                            return ResponseWrapper<SendMessageResult>.Success(msg);
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<SendMessageResult>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error sending message.");
                return ResponseWrapper<SendMessageResult>.Fail(ex.HResult, "Error sending message.");
            }
        }

        /// <summary>
        /// Resolves a column ordinal without throwing when the column is absent.
        /// Keeps <see cref="SendMessageAsync"/> resilient while the application and the
        /// deployed <c>cn_send_message</c> stored procedure roll out on separate schedules.
        /// </summary>
        private static bool TryGetOrdinal(SqlDataReader reader, string name, out int ordinal)
        {
            for (int i = 0; i < reader.FieldCount; i++)
            {
                if (string.Equals(reader.GetName(i), name, StringComparison.OrdinalIgnoreCase))
                {
                    ordinal = i;
                    return true;
                }
            }

            ordinal = -1;
            return false;
        }

        /// <summary>
        /// Reads the schema version stamp. The stamp is the cn_db_version VIEW, whose
        /// definition embeds the build version literal — it is part of the schema itself
        /// and therefore travels with every DACPAC extract/publish. Returns null when the
        /// stamp is absent because the current schema has not been published yet.
        /// </summary>
        public async Task<string?> GetDbSchemaVersionAsync()
        {
            using var conn = new SqlConnection(_connectionString);
            await conn.OpenAsync();

            using var cmd = new SqlCommand("cn_get_db_version", conn)
            {
                CommandType = CommandType.StoredProcedure
            };

            using var reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return null;

            return reader.IsDBNull(reader.GetOrdinal("schema_version"))
                ? null
                : reader.GetString(reader.GetOrdinal("schema_version"));
        }

        /// <summary>
        /// True when the deployed schema is older than <paramref name="minimumVersion"/>.
        /// Uses the cached stamp in the steady state and re-reads it only when the cached
        /// value already looks too old. Never throws: a read fault leaves the gate closed
        /// so schema-dependent work fails softly instead of touching the wrong schema.
        /// </summary>
        public async Task<bool> IsSchemaOlderThanAsync(string minimumVersion)
        {
            string? deployed = DatabaseUpdateState.CurrentVersion;
            if (!ClientVersion.IsOlderThan(deployed, minimumVersion))
                return false;

            try
            {
                deployed = await GetDbSchemaVersionAsync();
                DatabaseUpdateState.SetCurrentVersion(deployed);
            }
            catch (Exception ex)
            {
                await ErrorLog.LogErrorException(ex, "Database version gate: could not re-read cn_db_version.");
            }

            return ClientVersion.IsOlderThan(deployed, minimumVersion);
        }

        /// <summary>
        /// Appends one row to the payment/webhook audit ledger. Returns false when the
        /// audit table/proc is not deployed yet or the write fails; callers must not let
        /// audit failure break payment processing.
        /// </summary>
        public async Task<bool> LogWebhookEventAsync(
            string provider,
            string? eventType,
            string? providerEventId,
            string? email,
            string? transactionId,
            DateTime? expiryDate,
            int? userId,
            string? outcome,
            string? rawPayload)
        {
            if (await IsSchemaOlderThanAsync(DatabaseUpdateState.AccountSafetyMinimumSchemaVersion))
                return false;

            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = new SqlCommand("cn_log_webhook_event", conn) { CommandType = CommandType.StoredProcedure };
                cmd.Parameters.AddWithValue("@provider", provider);
                cmd.Parameters.AddWithValue("@event_type", (object?)eventType ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@provider_event_id", (object?)providerEventId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@email", (object?)email ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@transaction_id", (object?)transactionId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@expiry_date", (object?)expiryDate ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@user_id", (object?)userId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@outcome", (object?)outcome ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@raw_payload", (object?)rawPayload ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync();
                return true;
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Failed to append webhook audit event.");
                return false;
            }
        }

        /// <summary>
        /// Reads the deployed schema stamp and caches it in <see cref="DatabaseUpdateState"/> for
        /// the hub's per-method database-version gate. A mismatch is reported, never acted on.
        /// <para>
        /// This NEVER throws, in any environment. Refusing to start would turn a degraded
        /// feature into a full outage, which is exactly what the zero-downtime promotion model
        /// exists to prevent: during a promotion production legitimately runs a new build
        /// against the previous schema (and, after a rollback swap, the previous build against
        /// the new one). A schema the build cannot use is reported through the durable error
        /// pipeline and surfaced to users by the gated methods, which answer
        /// <see cref="ErrorCodes.DatabaseUpdateInProgress"/> until the DACPAC catches up.
        /// </para>
        /// </summary>
        public async Task CheckSchemaVersionAsync()
        {
            string appVersion = Util.GetCurrentVersion();
            string? dbVersion;

            try
            {
                dbVersion = await GetDbSchemaVersionAsync();
            }
            catch (Exception ex)
            {
                // A missing cn_get_db_version SP/view means the deployed schema is behind
                // this build. This is a REAL fault, never "maintenance" — the stamp is a
                // schema object, so it is absent only when the schema was never published.
                // It is reported loudly, but the host still starts: an empty cached stamp
                // makes every gated method answer DatabaseUpdateInProgress, which is a far
                // better outcome for users than a slot that refuses to boot.
                DatabaseUpdateState.SetCurrentVersion(null);
                await ErrorLog.LogErrorMessage(
                    $"Database schema version could not be read (is cn_db_version deployed?): {ex.Message} " +
                    "Startup continues and gated methods will answer DatabaseUpdateInProgress until the DACPAC is published.");
                return;
            }

            // Cached for the per-method database-version gate: read once here, so the gate
            // costs no database round trip per hub call.
            DatabaseUpdateState.SetCurrentVersion(dbVersion);

            if (!string.Equals(dbVersion, appVersion, StringComparison.Ordinal))
            {
                // A breadcrumb, not an alarm, and never fatal. Build N+1 in front of schema N
                // (and, after a rollback swap, build N in front of schema N+1) is the DESIGNED
                // state during every promotion, so emailing here would spend the budgeted error
                // quota on every release. The actionable alarm is the gate's own sanity check:
                // it fires only when a caller reaches a method that needs the newer schema while
                // no update is flagged as in progress.
                ErrorLog.LogInfo(
                    $"Database schema v{dbVersion ?? "(unknown)"} differs from this build v{appVersion}. " +
                    "Gated methods answer DatabaseUpdateInProgress until they agree.");
            }
        }

        public async Task<ResponseWrapper<bool>> SaveAdvice(string loginToken, string prompt, string advice)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_add_advice", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@advice", advice));
                        cmd.Parameters.Add(new SqlParameter("@prompt", prompt));

                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error sending message.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Error sending message.");
            }
        }


        public async Task<ResponseWrapper<List<Advice>>> GetAdvice(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<Advice>>.Fail(100000, "Login token expired.");

            List<Advice> adviceList = new List<Advice>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_advice", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                Advice advice = new Advice();
                                advice.Prompt = reader.GetString(reader.GetOrdinal("prompt"));
                                advice.Response = reader.GetString(reader.GetOrdinal("advice"));
                                adviceList.Add(advice);
                            }
                        }
                        return ResponseWrapper<List<Advice>>.Success(adviceList);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<List<Advice>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error sending message.");
                return ResponseWrapper<List<Advice>>.Fail(ex.HResult, "Error sending message.");
            }
        }

        /// <summary>
        /// Creates a new CompanioNita advice thread for the user and returns its id.
        /// </summary>
        public async Task<ResponseWrapper<int>> StartAdviceThreadAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<int>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_start_advice_thread", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));

                        var result = await cmd.ExecuteScalarAsync();
                        if (result is null || result == DBNull.Value)
                            return ResponseWrapper<int>.Fail(ErrorCodes.UnknownError, "Could not create advice thread.");

                        return ResponseWrapper<int>.Success(Convert.ToInt32(result));
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<int>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error starting advice thread.");
                return ResponseWrapper<int>.Fail(ex.HResult, "Error starting advice thread.");
            }
        }

        /// <summary>
        /// Returns the current user's CompanioNita advice threads, newest first.
        /// </summary>
        public async Task<ResponseWrapper<List<AdviceThread>>> GetAdviceThreadsAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<AdviceThread>>.Fail(100000, "Login token expired.");

            List<AdviceThread> threads = new List<AdviceThread>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_advice_threads", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                threads.Add(new AdviceThread
                                {
                                    ThreadId = reader.IsDBNull(reader.GetOrdinal("thread_id")) ? 0 : reader.GetInt32(reader.GetOrdinal("thread_id")),
                                    Title = reader.IsDBNull(reader.GetOrdinal("title")) ? null : reader.GetString(reader.GetOrdinal("title")),
                                    LastPrompt = reader.IsDBNull(reader.GetOrdinal("last_prompt")) ? null : reader.GetString(reader.GetOrdinal("last_prompt")),
                                    ExchangeCount = reader.IsDBNull(reader.GetOrdinal("exchange_count")) ? 0 : reader.GetInt32(reader.GetOrdinal("exchange_count")),
                                    DateCreated = reader.GetDateTime(reader.GetOrdinal("date_created")),
                                    LastUpdated = reader.GetDateTime(reader.GetOrdinal("last_updated"))
                                });
                            }
                        }
                        return ResponseWrapper<List<AdviceThread>>.Success(threads);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<List<AdviceThread>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error getting advice threads.");
                return ResponseWrapper<List<AdviceThread>>.Fail(ex.HResult, "Error getting advice threads.");
            }
        }

        /// <summary>
        /// Returns the question/answer exchanges of one of the current user's CompanioNita
        /// advice threads, oldest first.
        /// </summary>
        public virtual async Task<ResponseWrapper<List<AdviceExchange>>> GetAdviceExchangesAsync(string loginToken, int threadId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<AdviceExchange>>.Fail(100000, "Login token expired.");

            List<AdviceExchange> exchanges = new List<AdviceExchange>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_advice_exchanges", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@thread_id", threadId));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                exchanges.Add(new AdviceExchange
                                {
                                    ExchangeId = reader.IsDBNull(reader.GetOrdinal("exchange_id")) ? 0 : reader.GetInt32(reader.GetOrdinal("exchange_id")),
                                    Prompt = reader.IsDBNull(reader.GetOrdinal("prompt")) ? string.Empty : reader.GetString(reader.GetOrdinal("prompt")),
                                    Response = reader.IsDBNull(reader.GetOrdinal("response")) ? null : reader.GetString(reader.GetOrdinal("response")),
                                    DateCreated = reader.GetDateTime(reader.GetOrdinal("date_created"))
                                });
                            }
                        }
                        return ResponseWrapper<List<AdviceExchange>>.Success(exchanges);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<List<AdviceExchange>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error getting advice exchanges.");
                return ResponseWrapper<List<AdviceExchange>>.Fail(ex.HResult, "Error getting advice exchanges.");
            }
        }

        /// <summary>
        /// Records the member's prompt in a CompanioNita advice thread and returns the
        /// exchange id. The response is filled in later by <see cref="SetAdviceResponseAsync"/>.
        /// </summary>
        public virtual async Task<ResponseWrapper<int>> AddAdvicePromptAsync(string loginToken, int threadId, string prompt)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<int>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_add_advice_prompt", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@thread_id", threadId));
                        cmd.Parameters.Add(new SqlParameter("@prompt", prompt ?? string.Empty));

                        var result = await cmd.ExecuteScalarAsync();
                        if (result is null || result == DBNull.Value)
                            return ResponseWrapper<int>.Fail(ErrorCodes.UnknownError, "Could not add advice prompt.");

                        return ResponseWrapper<int>.Success(Convert.ToInt32(result));
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<int>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error adding advice prompt.");
                return ResponseWrapper<int>.Fail(ex.HResult, "Error adding advice prompt.");
            }
        }

        /// <summary>
        /// Atomically reserves one premium CompanioNita query for the caller in the current UTC
        /// day. Returns true when the query was reserved and false when the caller has already
        /// used <paramref name="dailyLimit"/> queries today. The reservation happens inside a
        /// single UPDATE in the stored procedure, so concurrent requests serialise on the user
        /// row and can never exceed the limit.
        /// </summary>
        public virtual async Task<ResponseWrapper<bool>> ConsumeCompanioNitaQueryAsync(string loginToken, int dailyLimit)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_consume_companionita_query", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@daily_limit", dailyLimit));

                        var result = await cmd.ExecuteScalarAsync();
                        if (result is null || result == DBNull.Value)
                            return ResponseWrapper<bool>.Fail(ErrorCodes.UnknownError, "Could not reserve a CompanioNita query.");

                        return ResponseWrapper<bool>.Success(Convert.ToBoolean(result));
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error reserving a CompanioNita daily query.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Error reserving a CompanioNita daily query.");
            }
        }

        /// <summary>
        /// Fills in CompanioNita's response for a previously recorded prompt.
        /// </summary>
        public virtual async Task<ResponseWrapper<bool>> SetAdviceResponseAsync(string loginToken, int threadId, int exchangeId, string response)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_set_advice_response", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@thread_id", threadId));
                        cmd.Parameters.Add(new SqlParameter("@exchange_id", exchangeId));
                        cmd.Parameters.Add(new SqlParameter("@response", response ?? string.Empty));

                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error setting advice response.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Error setting advice response.");
            }
        }

        /// <summary>
        /// Returns the most recent question/answer exchanges from the user's OTHER
        /// CompanioNita advice threads, newest first, used as past context for the AI prompt.
        /// </summary>
        public virtual async Task<ResponseWrapper<List<AdviceExchange>>> GetRecentAdviceExchangesAsync(string loginToken, int threadId, int count = 10)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<AdviceExchange>>.Fail(100000, "Login token expired.");

            List<AdviceExchange> exchanges = new List<AdviceExchange>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_recent_advice_exchanges", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@thread_id", threadId));
                        cmd.Parameters.Add(new SqlParameter("@count", count));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                exchanges.Add(new AdviceExchange
                                {
                                    ExchangeId = reader.IsDBNull(reader.GetOrdinal("exchange_id")) ? 0 : reader.GetInt32(reader.GetOrdinal("exchange_id")),
                                    Prompt = reader.IsDBNull(reader.GetOrdinal("prompt")) ? string.Empty : reader.GetString(reader.GetOrdinal("prompt")),
                                    Response = reader.IsDBNull(reader.GetOrdinal("response")) ? null : reader.GetString(reader.GetOrdinal("response")),
                                    DateCreated = reader.GetDateTime(reader.GetOrdinal("date_created"))
                                });
                            }
                        }
                        return ResponseWrapper<List<AdviceExchange>>.Success(exchanges);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<List<AdviceExchange>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error getting recent advice exchanges.");
                return ResponseWrapper<List<AdviceExchange>>.Fail(ex.HResult, "Error getting recent advice exchanges.");
            }
        }

        public async Task<ResponseWrapper<bool>> AddIgnore(string loginToken, int userId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_add_ignore", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@user_id_to_ignore", userId));
                        cmd.ExecuteNonQuery();
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error adding ignore.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Error adding ignore.");
            }

            return ResponseWrapper<bool>.Success(true);            
        }
        public async Task<ResponseWrapper<bool>> RemoveIgnore(string loginToken, int userId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_remove_ignore", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@user_id_to_ignore", userId));
                        cmd.ExecuteNonQuery();
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error removing ignore.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Error removing ignore.");
            }

            return ResponseWrapper<bool>.Success(true);
        }


        public async Task<ResponseWrapper<List<UserMessage>>> GetIgnoredMessagesAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<UserMessage>>.Fail(100000, "Login token expired.");

            var ignoredMessages = new List<UserMessage>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_ignored_messages", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken)); // Correctly pass the login token

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                ignoredMessages.Add(new UserMessage
                                {
                                    MessageId = reader.GetInt32(reader.GetOrdinal("message_id")),
                                    FromUserId = reader.GetInt32(reader.GetOrdinal("from_user_id")),
                                    ToUserId = reader.GetInt32(reader.GetOrdinal("to_user_id")),
                                    MessageText = reader.GetString(reader.GetOrdinal("message_text")),
                                    IsRead = reader.GetBoolean(reader.GetOrdinal("isread")),
                                    DateCreated = reader.GetDateTime(reader.GetOrdinal("date_created"))
                                });
                            }
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<List<UserMessage>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching ignored messages.");
                return ResponseWrapper<List<UserMessage>>.Fail(ex.HResult, "Error fetching ignored messages.");
            }

            return ResponseWrapper<List<UserMessage>>.Success(ignoredMessages);
        }



        private async Task<List<Guid>> ParseImages(string imagesJson)
        {
            if (!string.IsNullOrWhiteSpace(imagesJson))
            {
                try
                {
                    // Attempt to deserialize only if the string contains valid JSON data
                    var imageList = JsonSerializer.Deserialize<List<ImageItem>>(imagesJson);
                    return imageList?.Select(i => i.image_guid).ToList() ?? new List<Guid>();
                }
                catch (JsonException jsonEx)
                {
                    // Log the deserialization error and the offending JSON content for debugging
                    ErrorLog.LogErrorException(jsonEx, $"Failed to parse image GUIDs for user. Raw JSON: '{imagesJson}'");
                    return new List<Guid>(); // Assign an empty list if parsing fails
                }
            }
            else
            {
                // Handle cases where imagesJson is empty or contains invalid data
                return new List<Guid>();
            }
        }

        private async Task<List<Review>> ParseReviews(string reviewsJson)
        {
            if (!string.IsNullOrWhiteSpace(reviewsJson))
            {
                try
                {
                    // Attempt to deserialize only if the string contains valid JSON data
                    var reviewList = JsonSerializer.Deserialize<List<ReviewItem>>(reviewsJson);
                    return reviewList?.Select(r => new Review() { Text = r.review, Date = r.date_created }).ToList() ?? new List<Review>();
                }
                catch (JsonException jsonEx)
                {
                    // Log the deserialization error and the offending JSON content for debugging
                    ErrorLog.LogErrorException(jsonEx, $"Failed to parse reviews for user. Raw JSON: '{reviewsJson}'");
                    return new List<Review>(); // Assign an empty list if parsing fails
                }
            }
            else
            {
                // Handle cases where reviewsJson is empty or contains invalid data
                return new List<Review>();
            }
        }

        private async Task<List<EventBadge>> ParseBadges(string badgesJson)
        {
            if (!string.IsNullOrWhiteSpace(badgesJson))
            {
                try
                {
                    var badgeList = JsonSerializer.Deserialize<List<BadgeItem>>(badgesJson);
                    return badgeList?.Select(b => new EventBadge
                    {
                        Name = b.name ?? string.Empty,
                        Description = b.description ?? string.Empty,
                        Icon = string.IsNullOrWhiteSpace(b.icon) ? "🏅" : b.icon,
                        IconType = string.IsNullOrWhiteSpace(b.icon_type) ? BadgeIconTypes.Emoji : b.icon_type,
                        IconImageGuid = b.icon_image_guid
                    }).ToList() ?? new List<EventBadge>();
                }
                catch (JsonException jsonEx)
                {
                    ErrorLog.LogErrorException(jsonEx, $"Failed to parse badges. Raw JSON: '{badgesJson}'");
                    return new List<EventBadge>();
                }
            }
            return new List<EventBadge>();
        }
        public async Task<ResponseWrapper<List<Companion>>> FindCompanionsAsync(string loginToken, bool cisMale, bool cisFemale, bool other, bool transMale, bool transFemale, List<int> cities, int ageMin, int ageMax, bool showIgnoredUsers, List<int>? badges = null)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<Companion>>.Fail(100000, "Login token expired.");

            // Make sure the age is within the limits, so that the sql doesn't error out with overflow mainly
            if (ageMin < 18) ageMin = 18;
            if (ageMin > 100) ageMin = 100;
            if (ageMax < 18) ageMax = 18;
            if (ageMax > 100) ageMax = 100;

            var companions = new List<Companion>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_find_companion", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;

                        // Create and add the TVP parameter for cities
                        var citiesTable = new DataTable();
                        citiesTable.Columns.Add("geonameid", typeof(int));
                        foreach (var id in cities)
                        {
                            citiesTable.Rows.Add(id);
                        }
                        var citiesParam = new SqlParameter("@cities", SqlDbType.Structured)
                        {
                            TypeName = "dbo.cn_cities_type",
                            Value = citiesTable
                        };
                        cmd.Parameters.Add(citiesParam);

                        // Must-have badge filter TVP (empty = no badge filter).
                        var badgesTable = new DataTable();
                        badgesTable.Columns.Add("badge_id", typeof(int));
                        foreach (var id in badges ?? new List<int>())
                        {
                            badgesTable.Rows.Add(id);
                        }
                        var badgesParam = new SqlParameter("@badges", SqlDbType.Structured)
                        {
                            TypeName = "dbo.cn_badges_type",
                            Value = badgesTable
                        };
                        cmd.Parameters.Add(badgesParam);

                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@cismale", cisMale));
                        cmd.Parameters.Add(new SqlParameter("@cisfemale", cisFemale));
                        cmd.Parameters.Add(new SqlParameter("@other", other));
                        cmd.Parameters.Add(new SqlParameter("@transmale", transMale));
                        cmd.Parameters.Add(new SqlParameter("@transfemale", transFemale));
                        cmd.Parameters.Add(new SqlParameter("@agemin", ageMin));
                        cmd.Parameters.Add(new SqlParameter("@agemax", ageMax));
                        cmd.Parameters.Add(new SqlParameter("@include_ignored_users", showIgnoredUsers));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                var companion = new Companion
                                {
                                    UserId = reader.GetInt32(reader.GetOrdinal("user_id")),
                                    Name = reader.GetString(reader.GetOrdinal("name")),
                                    Gender = reader.IsDBNull(reader.GetOrdinal("gender")) ? 0 : reader.GetInt32(reader.GetOrdinal("gender")),
                                    Birthday = reader.IsDBNull(reader.GetOrdinal("bday")) ? (DateTime?)null : (DateTime)reader.GetDateTime(reader.GetOrdinal("bday")), // Handle nulls here
                                    Description = reader.GetString(reader.GetOrdinal("description")),
                                    Ranking = reader.GetInt32(reader.GetOrdinal("ranking")),
                                    IsIgnored = reader.GetBoolean(reader.GetOrdinal("is_ignored")),
                                    ScamRating = reader.IsDBNull(reader.GetOrdinal("scam_rating")) ? (int?)null : reader.GetInt32(reader.GetOrdinal("scam_rating")),
                                    ScamRatingRationale = reader.IsDBNull(reader.GetOrdinal("scam_rating_rationale")) ? null : reader.GetString(reader.GetOrdinal("scam_rating_rationale")),
                                    CityDisplayName = (reader.IsDBNull(reader.GetOrdinal("city_name")) ? string.Empty : reader.GetString("city_name")) +
                                                     ", " +
                                                     (reader.IsDBNull(reader.GetOrdinal("admin1_name")) ? string.Empty : reader.GetString("admin1_name")) +
                                                     ", " +
                                                     (reader.IsDBNull(reader.GetOrdinal("country_name")) ? string.Empty : reader.GetString("country_name")),
                                };

                                // Ensure the imagesJson string is not empty or improperly formatted before deserialization
                                string imagesJson = reader.IsDBNull(reader.GetOrdinal("images"))
                                    ? string.Empty
                                    : reader.GetString(reader.GetOrdinal("images"));
                                
                                companion.Images = await ParseImages(imagesJson);

                                // Read the reviews Json string
                                string reviewsJson = reader.IsDBNull(reader.GetOrdinal("reviews"))
                                    ? string.Empty
                                    : reader.GetString(reader.GetOrdinal("reviews"));

                                companion.Reviews = await ParseReviews(reviewsJson);

                                string badgesJson = reader.IsDBNull(reader.GetOrdinal("badges"))
                                    ? string.Empty
                                    : reader.GetString(reader.GetOrdinal("badges"));

                                companion.Badges = await ParseBadges(badgesJson);

                                companions.Add(companion);
                            }
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<List<Companion>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching companions");
                return ResponseWrapper<List<Companion>>.Fail(ex.HResult, "Error fetching companions");
            }

            return ResponseWrapper<List<Companion>>.Success(companions);
        }

        // Helper class to map the JSON structure
        private class ImageItem
        {
            public Guid image_guid { get; set; }
        }

        private class ReviewItem
        {
            public string review { get; set; }
            public DateTime date_created { get; set; }
        }

        private class BadgeItem
        {
            public string? name { get; set; }
            public string? description { get; set; }
            public string? icon { get; set; }
            public string? icon_type { get; set; }
            public Guid? icon_image_guid { get; set; }
        }

        public async Task<string> GenerateNewVerificationCodeAsync(string email)
        {
            if (string.IsNullOrWhiteSpace(email)) return "";

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_generate_verification_code", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@Email", email);

                        // Execute the command and get the new verification code
                        var verificationCode = (string)await cmd.ExecuteScalarAsync();

                        // If no verification code is returned, handle it internally without leaking info
                        if (string.IsNullOrWhiteSpace(verificationCode))
                        {
                            throw new Exception("Failed to generate a new verification code.");
                        }

                        return verificationCode;
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 50001)
            {
                // Email not found in the system
                return "";
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error generating new verification code.");
                throw; // Ensure exceptions are logged but not leaked back to the client
            }
        }


        private async Task<bool> DeleteBlobFromAzureAsync(Guid imageGuid)
        {
            try
            {
                string? localDirectory = LocalBlobDirectory;
                if (!string.IsNullOrWhiteSpace(localDirectory))
                {
                    string localPath = Path.Combine(localDirectory, $"{imageGuid}.jpg");
                    if (File.Exists(localPath)) File.Delete(localPath);
                    return true;
                }

                string containerName = Environment.GetEnvironmentVariable("AZURE_STORAGE_CONTAINER_NAME");
                    
                // Create a BlobServiceClient object
                BlobServiceClient blobServiceClient = new BlobServiceClient(Environment.GetEnvironmentVariable("AZURE_STORAGE_CONNECTION_STRING"));

                // Get a reference to the container
                BlobContainerClient containerClient = blobServiceClient.GetBlobContainerClient(containerName);

                // Get a reference to the blob
                BlobClient blobClient = containerClient.GetBlobClient($"{imageGuid}.jpg");

                // Delete the blob
                await blobClient.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots);
                return true;
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error deleting blob from Azure");
                return false;
            }
        }

        /// <summary>
        /// Downloads image bytes from Azure Blob Storage by image GUID.
        /// Returns null if the blob does not exist or an error occurs.
        /// </summary>
        /// <param name="imageGuid">The image GUID.</param>
        /// <param name="virtualDirectory">
        /// Optional folder prefix inside the container (e.g. "photos"). Local Azurite
        /// workspaces seeded from production keep blobs under such a folder, while blobs
        /// written by the app live at the container root.
        /// </param>
        public async Task<byte[]?> DownloadBlobFromAzureAsync(Guid imageGuid, string? virtualDirectory = null)
        {
            try
            {
                string? localDirectory = LocalBlobDirectory;
                if (!string.IsNullOrWhiteSpace(localDirectory))
                {
                    string localPath = Path.Combine(localDirectory, $"{imageGuid}.jpg");
                    return File.Exists(localPath) ? await File.ReadAllBytesAsync(localPath) : null;
                }

                string containerName = Environment.GetEnvironmentVariable("AZURE_STORAGE_CONTAINER_NAME");
                var blobServiceClient = new BlobServiceClient(Environment.GetEnvironmentVariable("AZURE_STORAGE_CONNECTION_STRING"));
                var containerClient = blobServiceClient.GetBlobContainerClient(containerName);
                string blobName = string.IsNullOrEmpty(virtualDirectory)
                    ? $"{imageGuid}.jpg"
                    : $"{virtualDirectory.TrimEnd('/')}/{imageGuid}.jpg";
                var blobClient = containerClient.GetBlobClient(blobName);

                if (!await blobClient.ExistsAsync())
                    return null;

                using var stream = new MemoryStream();
                await blobClient.DownloadToAsync(stream);
                return stream.ToArray();
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, $"Error downloading blob from Azure. ImageGuid={imageGuid}");
                return null;
            }
        }


        public async Task<ResponseWrapper<bool>> UpdateUserDetailsAsync(string loginToken, UserDetails userDetails)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                // Guard against a null Name coming from a client payload.
                userDetails.Name ??= string.Empty;
                if (userDetails.Name.Length > 15)
                {
                    userDetails.Name = userDetails.Name.Substring(0, 15);
                }

                // Guard against out-of-range birth dates. SQL datetime only supports
                // 1753-01-01 .. 9999-12-31; a two-digit year that parses below 1753
                // (or the DateTime.MinValue sentinel) would otherwise throw
                // SqlDateTime overflow on the @dob parameter below. Treat it as
                // invalid user input rather than a crash + error email.
                if (userDetails.DateOfBirth.HasValue &&
                    (userDetails.DateOfBirth.Value.Year < 1753 || userDetails.DateOfBirth.Value.Year > 9999))
                {
                    return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidInput, "Please enter a valid date of birth.");
                }

                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_update_user_info", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@target_user_id", userDetails.UserId == 0 ? DBNull.Value : userDetails.UserId);
                        cmd.Parameters.AddWithValue("@name", userDetails.Name);
                        cmd.Parameters.AddWithValue("@description", userDetails.Description);
                        cmd.Parameters.AddWithValue("@searchable", userDetails.Searchable);
                        cmd.Parameters.AddWithValue("@gender", userDetails.Gender);
                        cmd.Parameters.AddWithValue("@geonameid", userDetails.Geonameid == 0 ? DBNull.Value : userDetails.Geonameid);
                        cmd.Parameters.AddWithValue("@dob", (object?)userDetails.DateOfBirth ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@notify_local_events", userDetails.NotifyLocalEvents);


                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (SqlException ex) when (ex.Number == 400000)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (Exception ex)
            {
                // Include the affected user's identity so an incident like the two-digit
                // birth-year overflow is diagnosable (which account, which email). The
                // login token is intentionally NOT logged — it is a session credential.
                ErrorLog.LogErrorException(ex, $"Error updating user details. Email={userDetails.Email}, UserId={userDetails.UserId}.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Error updating user details.");
            }
        }


        /// <summary>
        /// Admin-only update of account-level user attributes. Hashes an optional new
        /// password before invoking the stored procedure, which enforces admin access.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminUpdateUserAttributesAsync(string loginToken, AdminUserAttributes attributes)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                string? passwordHash = null;
                int? passwordHashVersion = null;
                if (!string.IsNullOrWhiteSpace(attributes.NewPassword))
                {
                    var (hash, version) = PasswordHasher.HashPassword(attributes.NewPassword);
                    passwordHash = hash;
                    passwordHashVersion = version;
                }

                // SqlDateTime spans only 1/1/1753..12/31/9999. An out-of-range value throws
                // SqlTypeException while the parameter is being written, which surfaces as an
                // opaque "unexpected error" and pages the developer, so reject it up front.
                var subscriptionExpiry = attributes.SubscriptionExpiry;
                if (subscriptionExpiry is { } expiryValue && (expiryValue.Year < 1753 || expiryValue.Year > 9999))
                    return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidInput, "Subscription expiry is outside the supported date range.");

                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_admin_update_user_attributes", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@target_user_id", attributes.UserId);
                        cmd.Parameters.AddWithValue("@subscription_expiry", (object?)subscriptionExpiry ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@is_administrator", attributes.IsAdministrator);
                        cmd.Parameters.AddWithValue("@verified", attributes.Verified);
                        cmd.Parameters.AddWithValue("@is_muted", attributes.IsMuted);
                        cmd.Parameters.AddWithValue("@new_password_hash", (object?)passwordHash ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@new_password_hash_version", (object?)passwordHashVersion ?? DBNull.Value);

                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (SqlException ex) when (ex.Number == 400000)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminSelfModificationDenied)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminSelfModificationDenied, "Cannot remove your own administrator status.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error updating user attributes.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Error updating user attributes.");
            }
        }


        /// <summary>
        /// Stages an email address change and returns the verification code sent to the new address.
        /// </summary>
        public async Task<ResponseWrapper<string>> RequestEmailChangeAsync(string loginToken, string newEmail)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<string>.Fail(100000, "Login token expired.");

            newEmail = newEmail?.Trim();
            if (string.IsNullOrWhiteSpace(newEmail) || !IsValidEmail(newEmail))
                return ResponseWrapper<string>.Fail(ErrorCodes.InvalidInput, "Not a valid email address.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_request_email_change", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@new_email", newEmail);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                var verificationCode = reader.IsDBNull(reader.GetOrdinal("verification_code"))
                                    ? null
                                    : reader.GetGuid(reader.GetOrdinal("verification_code")).ToString();
                                return ResponseWrapper<string>.Success(verificationCode);
                            }
                        }
                    }
                }

                return ResponseWrapper<string>.Fail(50000, "Could not request email change.");
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<string>.Fail(100000, "Invalid or expired login token.");
            }
            catch (SqlException ex) when (ex.Number == 50003)
            {
                return ResponseWrapper<string>.Fail(ErrorCodes.OperationNotAllowed, ex.Message);
            }
            catch (SqlException ex) when (ex.Number == 50001)
            {
                return ResponseWrapper<string>.Fail(ErrorCodes.InvalidInput, ex.Message);
            }
            catch (SqlException ex) when (ex.Number == 100005)
            {
                return ResponseWrapper<string>.Fail(ErrorCodes.EmailAlreadyExists, ex.Message);
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error requesting email change.");
                return ResponseWrapper<string>.Fail(ex.HResult, "Error requesting email change.");
            }
        }


        /// <summary>
        /// Confirms a staged email address change using the verification code sent to the new address.
        /// </summary>
        public async Task<ResponseWrapper<bool>> ConfirmEmailChangeAsync(string loginToken, string verificationCode)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            if (string.IsNullOrWhiteSpace(verificationCode))
                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidVerificationCode, "Invalid or expired verification code.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_confirm_email_change", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@verification_code", verificationCode);

                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (SqlException ex) when (ex.Number == 50001)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidVerificationCode, ex.Message);
            }
            catch (SqlException ex) when (ex.Number == 100005 || ex.Number == 2627)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.EmailAlreadyExists, "An account with this email address already exists.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error confirming email change.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Error confirming email change.");
            }
        }



        // Method to update image visibility
        public async Task<ResponseWrapper<bool>> UpdateImageVisibilityAsync(string loginToken, int imageId, bool isVisible)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_update_image_visibility", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@image_id", imageId);
                        cmd.Parameters.AddWithValue("@is_visible", isVisible);

                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error updating image visibility.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Error updating image visibility.");
            }
        }


        public async Task<ResponseWrapper<bool>> UpdateReviewVisibilityAsync(string loginToken, int imageId, bool isPublic)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_update_review_visibility", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@image_id", imageId);
                        cmd.Parameters.AddWithValue("@is_public", isPublic);

                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true, "Visibility updated successfully.");
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex, "Error updating review visibility.");
                return ResponseWrapper<bool>.Fail(ex.Number, "Failed to update visibility.");
            }
        }



        public async Task<ResponseWrapper<bool>> UpdateImageReviewAsync(string loginToken, int imageId, int rating, string review)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_update_image_review", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@image_id", imageId);
                        cmd.Parameters.AddWithValue("@rating", rating);
                        cmd.Parameters.AddWithValue("@review", review);

                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true, "Review updated successfully.");
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex, "Error updating image review.");
                return ResponseWrapper<bool>.Fail(ex.Number, "Failed to update review.");
            }
        }

        public async Task<ResponseWrapper<bool>> SetConnectionReviewAsync(string loginToken, int connectionId, int rating, string review)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_set_connection_review", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@connection_id", connectionId);
                        cmd.Parameters.AddWithValue("@rating", rating);
                        cmd.Parameters.AddWithValue("@review", (object?)review ?? DBNull.Value);

                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true, "Review updated successfully.");
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex, "Error updating connection review.");
                return ResponseWrapper<bool>.Fail(ex.Number, "Failed to update review.");
            }
        }

        public async Task<ResponseWrapper<bool>> SetConnectionReviewVisibilityAsync(string loginToken, int connectionId, bool isVisible)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_set_connection_review_visibility", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@connection_id", connectionId);
                        cmd.Parameters.AddWithValue("@is_visible", isVisible);

                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true, "Visibility updated successfully.");
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex, "Error updating connection review visibility.");
                return ResponseWrapper<bool>.Fail(ex.Number, "Failed to update visibility.");
            }
        }

        public async Task<ResponseWrapper<bool>> UpdatePushTokenAsync(string loginToken, string pushToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");

            if (pushToken == null) pushToken = "";
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_update_push_token", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;

                        // Add parameters
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@push_token", pushToken);

                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true, "Push token updated successfully.");
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid login token error
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                // Log the error and return a failure response
                ErrorLog.LogErrorException(ex, "Error updating push token.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Failed to update push token.");
            }
        }

        /// <summary>
        /// Clears the push token of a specific user by user ID. Used only by
        /// server-side push-delivery cleanup when a recipient's token is stale;
        /// it is intentionally not exposed through the hub (no login token).
        /// </summary>
        public async Task<ResponseWrapper<bool>> ClearPushTokenByUserIdAsync(int userId)
        {
            if (userId <= 0)
                return ResponseWrapper<bool>.Fail(50001, "User ID is required.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_clear_push_token_by_user", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@user_id", userId);

                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true);
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error clearing push token by user ID.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Failed to clear push token.");
            }
        }



        /// <summary>
        /// True for a SQL fault that is worth one more attempt: a client-side
        /// command/connection timeout, a deadlock victim, or any fault Azure SQL
        /// itself classifies as transient (throttling, failover, and so on).
        /// </summary>
        private static bool IsTransientSqlFailure(SqlException ex) =>
            ex.Number == -2      // client-side command/connection timeout
            || ex.Number == 1205 // deadlock victim
            || ex.IsTransient;   // Azure SQL transient (throttling, failover, ...)

        /// <summary>
        /// Runs a read-only stored procedure that returns rows and maps each row to
        /// <typeparamref name="T"/>, retrying a bounded number of times on a transient
        /// SQL fault. Azure SQL intermittently stalls under momentary load; a one-shot
        /// command turns that into a user-visible error and an error email, whereas a
        /// retry absorbs it. Each attempt uses a fresh connection because SqlClient
        /// abandons the connection after a command timeout.
        /// </summary>
        private async Task<List<T>> ReadListWithRetryAsync<T>(
            string procedureName,
            Action<SqlCommand> bindParameters,
            Func<SqlDataReader, T> mapRow)
        {
            const int maxAttempts = 3;

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    var items = new List<T>();

                    using (var conn = new SqlConnection(_connectionString))
                    {
                        await conn.OpenAsync();

                        using (var cmd = new SqlCommand(procedureName, conn))
                        {
                            cmd.CommandType = CommandType.StoredProcedure;
                            bindParameters(cmd);

                            using (var reader = await cmd.ExecuteReaderAsync())
                            {
                                while (await reader.ReadAsync())
                                {
                                    items.Add(mapRow(reader));
                                }
                            }
                        }
                    }

                    return items;
                }
                catch (SqlException ex) when (attempt < maxAttempts && IsTransientSqlFailure(ex))
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt));
                }
            }
        }

        public async Task<ResponseWrapper<List<Country>>> GetCountriesAsync(string continent)
        {
            try
            {
                var countries = await ReadListWithRetryAsync(
                    "cn_get_countries",
                    cmd => cmd.Parameters.Add(new SqlParameter("@continent", continent)),
                    reader => new Country
                    {
                        CountryCode = reader.GetString(reader.GetOrdinal("country_code")),
                        CountryName = reader.GetString(reader.GetOrdinal("country_name"))
                    });

                return ResponseWrapper<List<Country>>.Success(countries);
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<List<Country>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching countries.");
                return ResponseWrapper<List<Country>>.Fail(ex.HResult, "Error fetching countries.");
            }
        }

        public async Task<ResponseWrapper<List<City>>> GetCitiesAsync(string country, string searchTerm)
        {
            try
            {
                var cities = await ReadListWithRetryAsync(
                    "cn_get_cities",
                    cmd =>
                    {
                        cmd.Parameters.Add(new SqlParameter("@country", country));
                        cmd.Parameters.Add(new SqlParameter("@search_term", searchTerm));
                    },
                    reader => new City
                    {
                        Geonameid = reader.GetInt32(reader.GetOrdinal("geonameid")),
                        ContinentCode = reader.GetString(reader.GetOrdinal("continent_code")),
                        CountryCode = reader.GetString(reader.GetOrdinal("country_code")),
                        CountryName = reader.GetString("country_name"),
                        Admin1Name = reader.GetString(reader.GetOrdinal("admin1_name")),
                        CityName = reader.GetString(reader.GetOrdinal("city_name"))
                    });

                return ResponseWrapper<List<City>>.Success(cities);
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<List<City>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching cities.");
                return ResponseWrapper<List<City>>.Fail(ex.HResult, "Error fetching cities.");
            }
        }
        public async Task<ResponseWrapper<List<City>>> GetNearbyCitiesAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<City>>.Fail(100000, "Login token expired.");

            var cities = new List<City>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_nearby_cities", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                cities.Add(new City
                                {
                                    Geonameid = reader.GetInt32(reader.GetOrdinal("geonameid")),
                                    ContinentCode = reader.GetString(reader.GetOrdinal("continent_code")),
                                    CountryCode = reader.GetString(reader.GetOrdinal("country_code")),
                                    CountryName = reader.GetString("country_name"),
                                    Admin1Name = reader.GetString(reader.GetOrdinal("admin1_name")),
                                    CityName = reader.GetString(reader.GetOrdinal("city_name"))
                                });
                            }
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                // Handle invalid credentials error / expired login token
                return ResponseWrapper<List<City>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                // Log the error asynchronously so that it doesn't bog down the server
                ErrorLog.LogErrorException(ex, "Error fetching searchable cities.");
                return ResponseWrapper<List<City>>.Fail(ex.HResult, "An unexpected error occurred while fetching searchable cities.");
            }

            return ResponseWrapper<List<City>>.Success(cities);
        }

        internal async Task<ResponseWrapper<City>> GetCityAsync(string loginToken, int geonameid)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<City>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_get_city", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@geonameid", geonameid));
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                return ResponseWrapper<City>.Success(new City
                                {
                                    Geonameid = reader.GetInt32(reader.GetOrdinal("geonameid")),
                                    ContinentCode = reader.GetString(reader.GetOrdinal("continent_code")),
                                    CountryCode = reader.GetString(reader.GetOrdinal("country_code")),
                                    CountryName = reader.GetString("country_name"),
                                    Admin1Name = reader.GetString(reader.GetOrdinal("admin1_name")),
                                    CityName = reader.GetString(reader.GetOrdinal("city_name"))
                                });
                            }
                            else return ResponseWrapper<City>.Fail(50002, "City not found.");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching city.");
                return ResponseWrapper<City>.Fail(ex.HResult, "Error fetching city.");
            }
        }

        // Returns up to the five closest cities to the supplied GPS coordinates,
        // ordered nearest-first, so the client can pre-fill the city selector and
        // offer nearby alternatives during profile setup / editing.
        internal async Task<ResponseWrapper<List<City>>> GetNearestCitiesAsync(string loginToken, double latitude, double longitude)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<City>>.Fail(100000, "Login token expired.");

            var cities = new List<City>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_get_nearest_city", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@latitude", latitude));
                        cmd.Parameters.Add(new SqlParameter("@longitude", longitude));
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                cities.Add(new City
                                {
                                    Geonameid = reader.GetInt32(reader.GetOrdinal("geonameid")),
                                    ContinentCode = reader.GetString(reader.GetOrdinal("continent_code")),
                                    CountryCode = reader.GetString(reader.GetOrdinal("country_code")),
                                    CountryName = reader.GetString("country_name"),
                                    Admin1Name = reader.GetString(reader.GetOrdinal("admin1_name")),
                                    CityName = reader.GetString(reader.GetOrdinal("city_name"))
                                });
                            }
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<List<City>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching nearest cities.");
                return ResponseWrapper<List<City>>.Fail(ex.HResult, "Error fetching nearest cities.");
            }

            return ResponseWrapper<List<City>>.Success(cities);
        }



        // Returns (bool emailExists, bool oauthRequired)
        public async Task<CheckEmailResult> CheckEmailExistsAsync(string email)
        {
            CheckEmailResult emailResult = new CheckEmailResult();
            emailResult.emailExists = false;
            emailResult.oauthRequired = false;

            email = email?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(email) || !IsValidEmail(email)) return emailResult;

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_check_email_exists", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@email", email);

                        var result = await cmd.ExecuteScalarAsync();
                        if (result != null)
                        {
                            emailResult.emailExists = true;
                            emailResult.oauthRequired = (bool)result;
                        }
                        return emailResult;
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error checking if email exists.");
                throw;
            }
        }

        // Returns (user_id, validation_code) when a brand-new account was created.
        public async Task<(int UserId, string ValidationCode)?> CreateNewUserAsync(string email, string password, string ipAddress, bool oauthLogin = false)
        {
            email = email?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(email) || !IsValidEmail(email)) return null;
            if (string.IsNullOrWhiteSpace(password)) return null;

            try
            {
                // Hash the password before storing — never store plaintext
                var (hash, version) = PasswordHasher.HashPassword(password);

                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_create_new_user", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@email", email);
                        cmd.Parameters.AddWithValue("@password", DBNull.Value);
                        cmd.Parameters.AddWithValue("@password_hash", hash);
                        cmd.Parameters.AddWithValue("@password_hash_version", version);
                        cmd.Parameters.AddWithValue("@ip_address", ipAddress);
                        cmd.Parameters.AddWithValue("@oauth_login", oauthLogin);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!await reader.ReadAsync())
                                return null;

                            int userId = reader.GetInt32(reader.GetOrdinal("user_id"));
                            string validationCode = reader.GetGuid(reader.GetOrdinal("verification_code")).ToString();
                            return (userId, validationCode);
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100005)
            {
                // Duplicate email — validation case, not a system error.
                return null;
            }
            catch (SqlException ex) when (ex.Number == 100004)
            {
                // IP rate-limited — validation case, not a system error.
                return null;
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error creating new user.");
                throw;
            }
        }

        public async Task<ResponseWrapper<Guid>> UploadPhotoAsync(string loginToken, byte[] imageData, string ipAddress)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<Guid>.Fail(100000, "Login token expired.");

            if (imageData == null || imageData.Length == 0)
                return ResponseWrapper<Guid>.Fail(50000, "Invalid image data.");

            try
            {
                Guid imageGuid = Guid.NewGuid();

                // Upload the image to Azure Blob Storage
                bool uploadResult = await UploadBlobToAzureAsync(imageGuid, imageData);
                if (!uploadResult)
                {
                    return ResponseWrapper<Guid>.Fail(ErrorCodes.ExternalServiceError, "Could not upload BLOB to Azure");
                }

                // Save the image details to the database
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_save_image", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@image_guid", imageGuid);
                        cmd.Parameters.AddWithValue("@ip_address", ipAddress);

                        await cmd.ExecuteNonQueryAsync();
                    }
                }

                return ResponseWrapper<Guid>.Success(imageGuid);
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<Guid>.Fail(100000, "Login token expired.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error uploading photo.");
                return ResponseWrapper<Guid>.Fail(ex.HResult, "Unexpected error.");
            }
        }

        // =============================================
        // Subscription Management Methods
        // =============================================

        /// <summary>
        /// Add or subtract subscription days by email.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AddSubscriptionDaysByEmailAsync(string email, int daysToAdd)
        {
            if (string.IsNullOrWhiteSpace(email))
            {
                return ResponseWrapper<bool>.Fail(50001, "Email is required.");
            }

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_add_subscription_days", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@email", email);
                        cmd.Parameters.AddWithValue("@days_to_add", daysToAdd);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                int rowsAffected = reader.GetInt32(0);
                                if (rowsAffected > 0)
                                {
                                    return ResponseWrapper<bool>.Success(true);
                                }

                                return ResponseWrapper<bool>.Fail(50000, "No user found with that email.");
                            }
                        }
                    }
                }

                return ResponseWrapper<bool>.Fail(50000, "No user found with that email.");
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex, $"Error updating subscription days for email {email}");
                return ResponseWrapper<bool>.Fail(ex.Number, "Error updating subscription days.");
            }
        }

        /// <summary>
        /// Set the subscription expiry date directly by email. When
        /// <paramref name="paymentSystem"/> is supplied it is recorded on the user (the SP
        /// COALESCEs, so null leaves any existing value intact) so cancel/manage routing can be
        /// resolved per user.
        /// </summary>
        public async Task<ResponseWrapper<DateTime?>> SetSubscriptionExpiryByEmailAsync(string email, DateTime expiryDate, string? paymentSystem = null)
        {
            if (string.IsNullOrWhiteSpace(email))
            {
                return ResponseWrapper<DateTime?>.Fail(50001, "Email is required.");
            }

            if (await IsSchemaOlderThanAsync(DatabaseUpdateState.AccountSafetyMinimumSchemaVersion))
            {
                return ResponseWrapper<DateTime?>.Fail(ErrorCodes.DatabaseUpdateInProgress,
                    "CompanioNation is applying a database update. This feature will be available in a few minutes.");
            }

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_set_subscription_expiry", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@email", email);
                        cmd.Parameters.AddWithValue("@expiry_date", expiryDate);
                        cmd.Parameters.AddWithValue("@payment_system", string.IsNullOrWhiteSpace(paymentSystem) ? (object)DBNull.Value : paymentSystem);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            // Do NOT assume the first result set is ours: these procs may
                            // EXEC cn_create_new_user, which can emit its own result set.
                            if (await TryReadResultSetAsync(reader, "previous_expiry"))
                            {
                                int rowsAffected = reader.GetInt32(reader.GetOrdinal("rows_affected"));
                                DateTime? previousExpiry = reader.IsDBNull(reader.GetOrdinal("previous_expiry"))
                                    ? null
                                    : reader.GetDateTime(reader.GetOrdinal("previous_expiry"));
                                if (rowsAffected > 0)
                                {
                                    // Data carries the PREVIOUS expiry so callers can suppress
                                    // duplicate emails for replays.
                                    return ResponseWrapper<DateTime?>.Success(previousExpiry);
                                }

                                return ResponseWrapper<DateTime?>.Fail(50000, "No user found with that email.");
                            }
                        }
                    }
                }

                return ResponseWrapper<DateTime?>.Fail(50000, "No user found with that email.");
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex, $"Error setting subscription expiry for email {email}");
                return ResponseWrapper<DateTime?>.Fail(ex.Number, "Error setting subscription expiry.");
            }
        }

        /// <summary>
        /// Sets a user's subscription expiry, payment system label, and Apple original
        /// transaction ID via the cn_set_apple_subscription stored procedure. The account
        /// must already exist; subscription paths never create accounts. Used by Apple In-App
        /// Purchase activation and App Store Server Notification webhooks.
        /// </summary>
        public async Task<ResponseWrapper<DateTime?>> SetAppleSubscriptionAsync(string email, DateTime expiryDate, string appleTransactionId, string paymentSystem)
        {
            if (string.IsNullOrWhiteSpace(email))
            {
                return ResponseWrapper<DateTime?>.Fail(50001, "Email is required.");
            }

            if (string.IsNullOrWhiteSpace(appleTransactionId))
            {
                return ResponseWrapper<DateTime?>.Fail(50001, "Apple transaction ID is required.");
            }

            if (string.IsNullOrWhiteSpace(paymentSystem))
            {
                return ResponseWrapper<DateTime?>.Fail(50001, "Payment system is required.");
            }

            try
            {
                DateTime? previousExpiry = null;
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_set_apple_subscription", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@email", email);
                        cmd.Parameters.AddWithValue("@expiry_date", expiryDate);
                        cmd.Parameters.AddWithValue("@apple_transaction_id", appleTransactionId);
                        cmd.Parameters.AddWithValue("@payment_system", paymentSystem);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await TryReadResultSetAsync(reader, "previous_expiry"))
                            {
                                previousExpiry = reader.IsDBNull(reader.GetOrdinal("previous_expiry"))
                                    ? null
                                    : reader.GetDateTime(reader.GetOrdinal("previous_expiry"));
                            }
                        }
                    }
                }

                return ResponseWrapper<DateTime?>.Success(previousExpiry);
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex, $"Error setting Apple subscription for email {email}");
                return ResponseWrapper<DateTime?>.Fail(ex.Number, "Error setting Apple subscription.");
            }
        }

        /// <summary>
        /// Resolves the email address associated with an Apple original transaction ID via
        /// the cn_get_user_by_apple_transaction stored procedure. Used by App Store Server
        /// Notification webhooks to map a renewal/refund event back to a CompanioNation user.
        /// Returns null email data when no matching user is found.
        /// </summary>
        public async Task<ResponseWrapper<string?>> GetUserEmailByAppleTransactionAsync(string appleTransactionId)
        {
            if (string.IsNullOrWhiteSpace(appleTransactionId))
            {
                return ResponseWrapper<string?>.Fail(50001, "Apple transaction ID is required.");
            }

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_user_by_apple_transaction", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@apple_transaction_id", appleTransactionId);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                string email = reader.GetString(reader.GetOrdinal("email"));
                                return ResponseWrapper<string?>.Success(email);
                            }
                        }
                    }
                }

                return ResponseWrapper<string?>.Success(null);
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex, $"Error looking up user by Apple transaction {appleTransactionId}");
                return ResponseWrapper<string?>.Fail(ex.Number, "Error looking up Apple transaction.");
            }
        }

        /// <summary>
        /// Sets a user's subscription expiry, payment system label, and Google Play purchase
        /// token via the cn_set_google_subscription stored procedure. The account must already
        /// exist; subscription paths never create accounts. Used by Google Play Billing activation
        /// and Real-Time Developer Notification handling.
        /// </summary>
        public async Task<ResponseWrapper<DateTime?>> SetGoogleSubscriptionAsync(string email, DateTime expiryDate, string googlePurchaseToken, string paymentSystem)
        {
            if (string.IsNullOrWhiteSpace(email))
            {
                return ResponseWrapper<DateTime?>.Fail(50001, "Email is required.");
            }

            if (string.IsNullOrWhiteSpace(googlePurchaseToken))
            {
                return ResponseWrapper<DateTime?>.Fail(50001, "Google purchase token is required.");
            }

            if (string.IsNullOrWhiteSpace(paymentSystem))
            {
                return ResponseWrapper<DateTime?>.Fail(50001, "Payment system is required.");
            }

            try
            {
                DateTime? previousExpiry = null;
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_set_google_subscription", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@email", email);
                        cmd.Parameters.AddWithValue("@expiry_date", expiryDate);
                        cmd.Parameters.AddWithValue("@google_purchase_token", googlePurchaseToken);
                        cmd.Parameters.AddWithValue("@payment_system", paymentSystem);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await TryReadResultSetAsync(reader, "previous_expiry"))
                            {
                                previousExpiry = reader.IsDBNull(reader.GetOrdinal("previous_expiry"))
                                    ? null
                                    : reader.GetDateTime(reader.GetOrdinal("previous_expiry"));
                            }
                        }
                    }
                }

                return ResponseWrapper<DateTime?>.Success(previousExpiry);
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex, $"Error setting Google subscription for email {email}");
                return ResponseWrapper<DateTime?>.Fail(ex.Number, "Error setting Google subscription.");
            }
        }

        /// <summary>
        /// Resolves the email address associated with a Google Play purchase token via the
        /// cn_get_user_by_google_token stored procedure. Used by Real-Time Developer
        /// Notification handling to map a renewal/refund event back to a CompanioNation user.
        /// Returns null email data when no matching user is found.
        /// </summary>
        public async Task<ResponseWrapper<string?>> GetUserEmailByGoogleTokenAsync(string googlePurchaseToken)
        {
            if (string.IsNullOrWhiteSpace(googlePurchaseToken))
            {
                return ResponseWrapper<string?>.Fail(50001, "Google purchase token is required.");
            }

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_user_by_google_token", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@google_purchase_token", googlePurchaseToken);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                string email = reader.GetString(reader.GetOrdinal("email"));
                                return ResponseWrapper<string?>.Success(email);
                            }
                        }
                    }
                }

                return ResponseWrapper<string?>.Success(null);
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex, $"Error looking up user by Google token {googlePurchaseToken}");
                return ResponseWrapper<string?>.Fail(ex.Number, "Error looking up Google token.");
            }
        }

        /// <summary>
        /// Sets a user's subscription expiry, payment system label, and Microsoft Store
        /// transaction ID via the cn_set_microsoft_subscription stored procedure. The account
        /// must already exist; subscription paths never create accounts. Used by Microsoft Store
        /// purchase activation and collection/clawback reconciliation.
        /// </summary>
        public async Task<ResponseWrapper<DateTime?>> SetMicrosoftSubscriptionAsync(string email, DateTime expiryDate, string microsoftTransactionId, string paymentSystem)
        {
            if (string.IsNullOrWhiteSpace(email))
            {
                return ResponseWrapper<DateTime?>.Fail(50001, "Email is required.");
            }

            if (string.IsNullOrWhiteSpace(microsoftTransactionId))
            {
                return ResponseWrapper<DateTime?>.Fail(50001, "Microsoft transaction ID is required.");
            }

            if (string.IsNullOrWhiteSpace(paymentSystem))
            {
                return ResponseWrapper<DateTime?>.Fail(50001, "Payment system is required.");
            }

            try
            {
                DateTime? previousExpiry = null;
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_set_microsoft_subscription", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@email", email);
                        cmd.Parameters.AddWithValue("@expiry_date", expiryDate);
                        cmd.Parameters.AddWithValue("@microsoft_transaction_id", microsoftTransactionId);
                        cmd.Parameters.AddWithValue("@payment_system", paymentSystem);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await TryReadResultSetAsync(reader, "previous_expiry"))
                            {
                                previousExpiry = reader.IsDBNull(reader.GetOrdinal("previous_expiry"))
                                    ? null
                                    : reader.GetDateTime(reader.GetOrdinal("previous_expiry"));
                            }
                        }
                    }
                }

                return ResponseWrapper<DateTime?>.Success(previousExpiry);
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex, $"Error setting Microsoft subscription for email {email}");
                return ResponseWrapper<DateTime?>.Fail(ex.Number, "Error setting Microsoft subscription.");
            }
        }

        /// <summary>
        /// Claims a provider webhook message ID for at-least-once delivery de-duplication.
        /// Returns true the first time a message ID is seen (the caller should process it)
        /// and false on a redelivery (the caller should skip it). Returns a failure when the
        /// ledger cannot be reached, so callers can decide how to handle an unknown state.
        /// </summary>
        public async Task<ResponseWrapper<bool>> TryMarkWebhookMessageProcessedAsync(string messageId, string provider)
        {
            if (string.IsNullOrWhiteSpace(messageId))
            {
                return ResponseWrapper<bool>.Fail(50001, "Message ID is required.");
            }

            if (string.IsNullOrWhiteSpace(provider))
            {
                return ResponseWrapper<bool>.Fail(50001, "Provider is required.");
            }

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_try_mark_webhook_message_processed", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@message_id", messageId);
                        cmd.Parameters.AddWithValue("@provider", provider);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await TryReadResultSetAsync(reader, "is_new"))
                            {
                                return ResponseWrapper<bool>.Success(reader.GetBoolean(reader.GetOrdinal("is_new")));
                            }
                        }
                    }
                }

                return ResponseWrapper<bool>.Fail(50000, "No result returned by cn_try_mark_webhook_message_processed.");
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex, $"Error claiming webhook message {provider}/{messageId}");
                return ResponseWrapper<bool>.Fail(ex.Number, "Error claiming webhook message.");
            }
        }

        /// <summary>
        /// Advances <paramref name="reader"/> to the first result set containing a column named
        /// <paramref name="columnName"/> and positions it on that set's first row.
        ///
        /// Necessary because the set-subscription procedures may EXEC cn_create_new_user, which
        /// can emit its own result set ahead of the procedure's final SELECT. Assuming the wanted
        /// set is first would then read the wrong columns (or throw from GetOrdinal).
        /// </summary>
        private static async Task<bool> TryReadResultSetAsync(SqlDataReader reader, string columnName)
        {
            do
            {
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    if (string.Equals(reader.GetName(i), columnName, StringComparison.OrdinalIgnoreCase))
                        return await reader.ReadAsync();
                }
            }
            while (await reader.NextResultAsync());

            return false;
        }

        /// <summary>
        /// Resolves the email address associated with a Microsoft Store transaction ID via the
        /// cn_get_user_by_microsoft_transaction stored procedure. Used by collection/clawback
        /// reconciliation to map a renewal/refund event back to a CompanioNation user.
        /// Returns null email data when no matching user is found.
        /// </summary>
        public async Task<ResponseWrapper<string?>> GetUserEmailByMicrosoftTransactionAsync(string microsoftTransactionId)
        {
            if (string.IsNullOrWhiteSpace(microsoftTransactionId))
            {
                return ResponseWrapper<string?>.Fail(50001, "Microsoft transaction ID is required.");
            }

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_get_user_by_microsoft_transaction", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@microsoft_transaction_id", microsoftTransactionId);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                string email = reader.GetString(reader.GetOrdinal("email"));
                                return ResponseWrapper<string?>.Success(email);
                            }
                        }
                    }
                }

                return ResponseWrapper<string?>.Success(null);
            }
            catch (SqlException ex)
            {
                ErrorLog.LogErrorException(ex, $"Error looking up user by Microsoft transaction {microsoftTransactionId}");
                return ResponseWrapper<string?>.Fail(ex.Number, "Error looking up Microsoft transaction.");
            }
        }



        // =============================================
        // Admin Profile Moderation Methods
        // =============================================

        /// <summary>
        /// Retrieves a paginated list of user profiles for admin triage / the bulk
        /// scam-scan queue: unresolved-report profiles first (most reported on top), then
        /// everyone else ordered by most recent login. When no search term is given, only
        /// profiles whose last AI scam-check is older than 24 hours (or that were never
        /// checked) are returned. Supports optional search by name, email, or user ID.
        /// Auth check is performed by the stored procedure.
        /// </summary>
        public async Task<ResponseWrapper<List<UserDetails>>> GetFlaggedProfilesAsync(string loginToken, int offset, int count, string? searchTerm = null)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<UserDetails>>.Fail(100000, "Login token expired.");

            if (count <= 0) count = 20;
            // Cap kept in sync with the bulk scam-scan MaxCount ceiling (200) so both
            // paths can classify the same maximum set of users.
            if (count > 200) count = 200;
            if (offset < 0) offset = 0;

            var profiles = new List<UserDetails>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    using (var cmd = new SqlCommand("cn_admin_get_profiles", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@offset", offset);
                        cmd.Parameters.AddWithValue("@count", count);
                        cmd.Parameters.AddWithValue("@search_term", string.IsNullOrWhiteSpace(searchTerm) ? (object)DBNull.Value : searchTerm.Trim());

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                profiles.Add(new UserDetails
                                {
                                    UserId = reader.GetInt32(reader.GetOrdinal("user_id")),
                                    Name = reader.IsDBNull("name") ? string.Empty : reader.GetString(reader.GetOrdinal("name")),
                                    Email = reader.IsDBNull("email") ? string.Empty : reader.GetString(reader.GetOrdinal("email")),
                                    Description = reader.IsDBNull("description") ? string.Empty : reader.GetString(reader.GetOrdinal("description")),
                                    Gender = reader.IsDBNull("gender") ? 0 : reader.GetInt32(reader.GetOrdinal("gender")),
                                    DateOfBirth = reader.IsDBNull(reader.GetOrdinal("bday")) ? null : reader.GetDateTime(reader.GetOrdinal("bday")),
                                    Ranking = reader.GetInt32(reader.GetOrdinal("ranking")),
                                    Searchable = reader.GetBoolean(reader.GetOrdinal("searchable")),
                                    DateCreated = reader.GetDateTime(reader.GetOrdinal("date_created")),
                                    LastLogin = reader.IsDBNull(reader.GetOrdinal("last_login")) ? null : reader.GetDateTime(reader.GetOrdinal("last_login")),
                                    Thumbnail = reader.IsDBNull("thumbnail") ? Guid.Empty : reader.GetGuid("thumbnail"),
                                    IsMuted = reader.GetBoolean(reader.GetOrdinal("is_muted")),
                                    IsDeleted = reader.GetBoolean(reader.GetOrdinal("is_deleted")),
                                    PaymentSystem = reader.IsDBNull(reader.GetOrdinal("payment_system")) ? null : reader.GetString(reader.GetOrdinal("payment_system")),
                                    PendingReportsCount = reader.GetInt32(reader.GetOrdinal("pending_reports")),
                                    ScamRating = reader.IsDBNull(reader.GetOrdinal("scam_rating")) ? (int?)null : reader.GetInt32(reader.GetOrdinal("scam_rating")),
                                    ScamRatingRationale = reader.IsDBNull(reader.GetOrdinal("scam_rating_rationale")) ? null : reader.GetString(reader.GetOrdinal("scam_rating_rationale")),
                                    CityDisplayName = (reader.IsDBNull(reader.GetOrdinal("city_name")) ? string.Empty : reader.GetString("city_name")) +
                                                      ", " +
                                                      (reader.IsDBNull(reader.GetOrdinal("admin1_name")) ? string.Empty : reader.GetString("admin1_name")) +
                                                      ", " +
                                                      (reader.IsDBNull(reader.GetOrdinal("country_name")) ? string.Empty : reader.GetString("country_name"))
                                });
                            }
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<List<UserDetails>>.Fail(100000, "Invalid or expired login token.");
            }
            catch (SqlException ex) when (ex.Number == 400000)
            {
                return ResponseWrapper<List<UserDetails>>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching flagged profiles.");
                return ResponseWrapper<List<UserDetails>>.Fail(ErrorCodes.DatabaseError, "Error fetching profiles for review.");
            }

            return ResponseWrapper<List<UserDetails>>.Success(profiles);
        }

        /// <summary>
        /// Server-side lookup of a user (by id, or by email when no id is supplied) for
        /// scam classification. Uses cn_get_user so the row carries the stored
        /// scam_rating/rationale/timestamp for the once-per-24h check. Reached only
        /// behind hub-level admin authorization (admin classify) or by the automatic
        /// post-report job - never directly by a client.
        /// </summary>
        public async Task<ResponseWrapper<UserDetails>> GetUserForClassificationAsync(int? userId, string? email)
        {
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_get_user", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@user_id", (object?)userId ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@email", string.IsNullOrWhiteSpace(email) ? DBNull.Value : email.Trim());

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!await reader.ReadAsync())
                                return ResponseWrapper<UserDetails>.Fail(ErrorCodes.AdminProfileNotFound, "Profile not found.");

                            return ResponseWrapper<UserDetails>.Success(ReadUserDetails(reader));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, $"Error fetching user for classification. UserId={userId}");
                return ResponseWrapper<UserDetails>.Fail(ErrorCodes.DatabaseError, "Error fetching profile for classification.");
            }
        }

        /// <summary>
        /// Server-side fetch of a user's message history for AI classification. Returns
        /// newest-first, never marks read. Reached only behind hub-level admin
        /// authorization or by the automatic post-report job.
        /// </summary>
        public async Task<ResponseWrapper<List<UserMessage>>> GetUserMessagesForClassificationAsync(int targetUserId, int maxMessages = 200)
        {
            var messages = new List<UserMessage>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_get_user_messages_for_classification", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@target_user_id", targetUserId);
                        cmd.Parameters.AddWithValue("@max_messages", maxMessages);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                messages.Add(new UserMessage
                                {
                                    MessageId = reader.GetInt32(reader.GetOrdinal("message_id")),
                                    FromUserId = reader.GetInt32(reader.GetOrdinal("from_user_id")),
                                    ToUserId = reader.GetInt32(reader.GetOrdinal("to_user_id")),
                                    MessageText = reader.GetString(reader.GetOrdinal("message_text")),
                                    IsRead = reader.GetBoolean(reader.GetOrdinal("isread")),
                                    DateCreated = reader.GetDateTime(reader.GetOrdinal("date_created")),
                                    FromUserName = reader.GetString(reader.GetOrdinal("from_user_name")),
                                    ToUserName = reader.GetString(reader.GetOrdinal("to_user_name")),
                                    IsCompanioNitaAdvice = reader.GetBoolean(reader.GetOrdinal("companionita"))
                                });
                            }
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<List<UserMessage>>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminProfileNotFound)
            {
                return ResponseWrapper<List<UserMessage>>.Fail(ErrorCodes.AdminProfileNotFound, "User not found.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.InvalidCredentials)
            {
                return ResponseWrapper<List<UserMessage>>.Fail(ErrorCodes.InvalidCredentials, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, $"Error fetching messages for classification. UserId={targetUserId}");
                return ResponseWrapper<List<UserMessage>>.Fail(ErrorCodes.DatabaseError, "Error fetching messages for classification.");
            }

            return ResponseWrapper<List<UserMessage>>.Success(messages);
        }

        /// <summary>
        /// Server-side persist of a scam classification result. The once-per-24h cap is
        /// enforced UPSTREAM at the LLM-call gate (see the hub's IsClassifiedRecently) —
        /// the LLM API is the expensive resource. A computed result is therefore ALWAYS
        /// written here: database writes are cheap and must never be refused. Reached only
        /// behind hub-level admin authorization or by the automatic post-report job.
        /// </summary>
        public async Task<ResponseWrapper<ScamClassification>> SetScamRatingForClassificationAsync(int targetUserId, int rating, string? rationale)
        {
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_set_scam_rating", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@target_user_id", targetUserId);
                        cmd.Parameters.AddWithValue("@rating", rating);
                        cmd.Parameters.AddWithValue("@rationale", string.IsNullOrWhiteSpace(rationale) ? DBNull.Value : rationale.Trim());

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!await reader.ReadAsync())
                                return ResponseWrapper<ScamClassification>.Fail(ErrorCodes.DatabaseError, "Failed to store scam rating.");

                            return ResponseWrapper<ScamClassification>.Success(new ScamClassification
                            {
                                UserId = targetUserId,
                                Rating = reader.IsDBNull(reader.GetOrdinal("scam_rating")) ? (int?)null : reader.GetInt32(reader.GetOrdinal("scam_rating")),
                                Rationale = reader.IsDBNull(reader.GetOrdinal("scam_rating_rationale")) ? null : reader.GetString(reader.GetOrdinal("scam_rating_rationale")),
                                Timestamp = reader.IsDBNull(reader.GetOrdinal("scam_rating_timestamp")) ? (DateTime?)null : reader.GetDateTime(reader.GetOrdinal("scam_rating_timestamp")),
                                SkippedDueToDailyLimit = reader.GetBoolean(reader.GetOrdinal("skipped_due_to_limit"))
                            });
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<ScamClassification>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminProfileNotFound)
            {
                return ResponseWrapper<ScamClassification>.Fail(ErrorCodes.AdminProfileNotFound, "User not found.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, $"Error storing scam rating. UserId={targetUserId}");
                return ResponseWrapper<ScamClassification>.Fail(ErrorCodes.DatabaseError, "Error storing scam rating.");
            }
        }

        /// <summary>
        /// Retrieves full profile details and all photos for admin audit of a specific user.
        /// Reuses GetUserAsync and GetUserImagesAsync with ReadUserDetails for consistent mapping.
        /// </summary>
        public async Task<ResponseWrapper<UserDetails>> GetProfileForAuditAsync(string loginToken, int userId)
        {
            // Validate caller is admin via the existing method
            ResponseWrapper<UserDetails> callerResult = await GetUserAsync(loginToken);
            if (!callerResult.IsSuccess)
                return callerResult;

            if (!callerResult.Data.IsAdministrator)
                return ResponseWrapper<UserDetails>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");

            // Get the target user's images (SP handles admin-or-self check)
            ResponseWrapper<List<UserImage>> imagesResult = await GetUserImagesAsync(loginToken, userId);
            if (!imagesResult.IsSuccess)
                return ResponseWrapper<UserDetails>.Fail(imagesResult.ErrorCode, imagesResult.Message);

            // Get the target user's details via cn_get_user, reusing ReadUserDetails
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_get_user", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@user_id", userId);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!await reader.ReadAsync())
                                return ResponseWrapper<UserDetails>.Fail(ErrorCodes.AdminProfileNotFound, "Profile not found.");

                            UserDetails profile = ReadUserDetails(reader);
                            profile.Photos = imagesResult.Data ?? new List<UserImage>();
                            return ResponseWrapper<UserDetails>.Success(profile);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, $"Error fetching profile for audit. UserId={userId}");
                return ResponseWrapper<UserDetails>.Fail(ErrorCodes.DatabaseError, "Error fetching profile for audit.");
            }
        }

        /// <summary>
        /// Admin deletion of a user's photo via stored procedure (removes from DB and Azure Blob Storage).
        /// </summary>
        /// <summary>
        /// Returns the event badges awarded to a user. Any authenticated caller may read badges.
        /// </summary>
        public async Task<ResponseWrapper<List<EventBadge>>> GetUserBadgesAsync(string loginToken, int targetUserId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<EventBadge>>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                var badges = new List<EventBadge>();
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_get_user_badges", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@target_user_id", targetUserId);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                badges.Add(new EventBadge
                                {
                                    BadgeId = reader.GetInt32(reader.GetOrdinal("badge_id")),
                                    Name = reader.GetString(reader.GetOrdinal("name")),
                                    Description = reader.GetString(reader.GetOrdinal("description")),
                                    Icon = reader.GetString(reader.GetOrdinal("icon")),
                                    IconType = reader.GetString(reader.GetOrdinal("icon_type")),
                                    IconImageGuid = reader.IsDBNull(reader.GetOrdinal("icon_image_guid")) ? null : reader.GetGuid(reader.GetOrdinal("icon_image_guid")),
                                    TransferMode = reader.GetByte(reader.GetOrdinal("transfer_mode")),
                                    ReceivedFromUserId = reader.IsDBNull(reader.GetOrdinal("received_from_user_id")) ? null : reader.GetInt32(reader.GetOrdinal("received_from_user_id")),
                                    Generation = reader.GetInt32(reader.GetOrdinal("generation")),
                                    DateAwarded = reader.GetDateTime(reader.GetOrdinal("date_awarded"))
                                });
                            }
                        }
                    }
                }
                return ResponseWrapper<List<EventBadge>>.Success(badges);
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.InvalidCredentials)
            {
                return ResponseWrapper<List<EventBadge>>.Fail(ErrorCodes.InvalidCredentials, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching user badges.");
                return ResponseWrapper<List<EventBadge>>.Fail(ErrorCodes.DatabaseError, "Error fetching user badges.");
            }
        }

        /// <summary>
        /// Returns all event badge definitions for the admin badge editor.
        /// </summary>
        public async Task<ResponseWrapper<List<EventBadge>>> AdminListEventBadgesAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<EventBadge>>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                var badges = new List<EventBadge>();
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_admin_list_event_badges", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                badges.Add(new EventBadge
                                {
                                    BadgeId = reader.GetInt32(reader.GetOrdinal("badge_id")),
                                    Name = reader.GetString(reader.GetOrdinal("name")),
                                    Description = reader.GetString(reader.GetOrdinal("description")),
                                    Icon = reader.GetString(reader.GetOrdinal("icon")),
                                    IconType = reader.GetString(reader.GetOrdinal("icon_type")),
                                    IconImageGuid = reader.IsDBNull(reader.GetOrdinal("icon_image_guid")) ? null : reader.GetGuid(reader.GetOrdinal("icon_image_guid")),
                                    IsActive = reader.GetBoolean(reader.GetOrdinal("is_active")),
                                    IsVisible = reader.GetBoolean(reader.GetOrdinal("is_visible")),
                                    SearchWeight = reader.GetInt32(reader.GetOrdinal("search_weight")),
                                    IsSearchFilter = reader.GetBoolean(reader.GetOrdinal("is_search_filter")),
                                    TransferMode = reader.GetByte(reader.GetOrdinal("transfer_mode")),
                                    AwardCount = reader.GetInt32(reader.GetOrdinal("award_count"))
                                });
                            }
                        }
                    }
                }
                return ResponseWrapper<List<EventBadge>>.Success(badges);
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<List<EventBadge>>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error listing event badges.");
                return ResponseWrapper<List<EventBadge>>.Fail(ErrorCodes.DatabaseError, "Error listing event badges.");
            }
        }

        /// <summary>
        /// Admin awards an event badge to a user. Idempotent.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminAwardEventBadgeAsync(string loginToken, int targetUserId, int badgeId)
        {
            return await AdminSetEventBadgeAsync(loginToken, targetUserId, badgeId, award: true);
        }

        /// <summary>
        /// Admin revokes an event badge from a user. Idempotent.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminRevokeEventBadgeAsync(string loginToken, int targetUserId, int badgeId)
        {
            return await AdminSetEventBadgeAsync(loginToken, targetUserId, badgeId, award: false);
        }

        private async Task<ResponseWrapper<bool>> AdminSetEventBadgeAsync(string loginToken, int targetUserId, int badgeId, bool award)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand(award ? "cn_admin_award_event_badge" : "cn_admin_revoke_event_badge", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@target_user_id", targetUserId);
                        cmd.Parameters.AddWithValue("@badge_id", badgeId);

                        await cmd.ExecuteNonQueryAsync();
                        return ResponseWrapper<bool>.Success(true);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.InvalidCredentials)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidCredentials, "Invalid or expired login token.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (SqlException ex) when (ex.Number == 400001)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminProfileNotFound, "User not found.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.BadgeNotFound)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.BadgeNotFound, "Badge not found.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, award ? "Error awarding event badge." : "Error revoking event badge.");
                return ResponseWrapper<bool>.Fail(ErrorCodes.DatabaseError, "Error updating event badge.");
            }
        }

        // ─────────────────────────────────────────────────────────────
        // Badge administration (create / update / delete / icons)
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Admin creates a new event badge definition. Returns the new badge id.
        /// </summary>
        public async Task<ResponseWrapper<int>> AdminCreateEventBadgeAsync(string loginToken, EventBadge badge)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<int>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_admin_create_event_badge", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@name", badge.Name ?? string.Empty);
                        cmd.Parameters.AddWithValue("@description", badge.Description ?? string.Empty);
                        cmd.Parameters.AddWithValue("@icon", string.IsNullOrWhiteSpace(badge.Icon) ? "🏅" : badge.Icon);
                        cmd.Parameters.AddWithValue("@icon_type", string.IsNullOrWhiteSpace(badge.IconType) ? BadgeIconTypes.Emoji : badge.IconType);
                        cmd.Parameters.AddWithValue("@icon_image_guid", (object?)badge.IconImageGuid ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@is_visible", badge.IsVisible);
                        cmd.Parameters.AddWithValue("@search_weight", badge.SearchWeight);
                        cmd.Parameters.AddWithValue("@is_search_filter", badge.IsSearchFilter);
                        cmd.Parameters.AddWithValue("@transfer_mode", badge.TransferMode);

                        object? scalar = await cmd.ExecuteScalarAsync();
                        int newBadgeId = scalar == null || scalar == DBNull.Value ? 0 : Convert.ToInt32(scalar);
                        return ResponseWrapper<int>.Success(newBadgeId);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<int>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.InvalidInput)
            {
                return ResponseWrapper<int>.Fail(ErrorCodes.InvalidInput, "A badge name is required.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error creating event badge.");
                return ResponseWrapper<int>.Fail(ErrorCodes.DatabaseError, "Error creating event badge.");
            }
        }

        /// <summary>
        /// Admin updates an event badge definition. If the icon image changed, the previous
        /// icon blob is deleted from storage.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminUpdateEventBadgeAsync(string loginToken, EventBadge badge)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                Guid? previousIconGuid = null;
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_admin_update_event_badge", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@badge_id", badge.BadgeId);
                        cmd.Parameters.AddWithValue("@name", badge.Name ?? string.Empty);
                        cmd.Parameters.AddWithValue("@description", badge.Description ?? string.Empty);
                        cmd.Parameters.AddWithValue("@icon", string.IsNullOrWhiteSpace(badge.Icon) ? "🏅" : badge.Icon);
                        cmd.Parameters.AddWithValue("@icon_type", string.IsNullOrWhiteSpace(badge.IconType) ? BadgeIconTypes.Emoji : badge.IconType);
                        cmd.Parameters.AddWithValue("@icon_image_guid", (object?)badge.IconImageGuid ?? DBNull.Value);
                        cmd.Parameters.AddWithValue("@is_active", badge.IsActive);
                        cmd.Parameters.AddWithValue("@is_visible", badge.IsVisible);
                        cmd.Parameters.AddWithValue("@search_weight", badge.SearchWeight);
                        cmd.Parameters.AddWithValue("@is_search_filter", badge.IsSearchFilter);
                        cmd.Parameters.AddWithValue("@transfer_mode", badge.TransferMode);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                previousIconGuid = reader.IsDBNull(reader.GetOrdinal("previous_icon_image_guid"))
                                    ? null
                                    : reader.GetGuid(reader.GetOrdinal("previous_icon_image_guid"));
                            }
                        }
                    }
                }

                // The icon was replaced (or removed) — clean up the old blob.
                if (previousIconGuid != null && previousIconGuid != badge.IconImageGuid)
                    await DeleteBadgeIconFromAzureAsync(previousIconGuid.Value);

                return ResponseWrapper<bool>.Success(true);
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.BadgeNotFound)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.BadgeNotFound, "Badge not found.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.InvalidInput)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidInput, "A badge name is required.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error updating event badge.");
                return ResponseWrapper<bool>.Fail(ErrorCodes.DatabaseError, "Error updating event badge.");
            }
        }

        /// <summary>
        /// Admin hard-deletes an event badge and all of its awards; the icon blob is removed too.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminDeleteEventBadgeAsync(string loginToken, int badgeId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                Guid? iconGuid = null;
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_admin_delete_event_badge", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@badge_id", badgeId);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                iconGuid = reader.IsDBNull(reader.GetOrdinal("icon_image_guid"))
                                    ? null
                                    : reader.GetGuid(reader.GetOrdinal("icon_image_guid"));
                            }
                        }
                    }
                }

                if (iconGuid != null)
                    await DeleteBadgeIconFromAzureAsync(iconGuid.Value);

                return ResponseWrapper<bool>.Success(true);
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.BadgeNotFound)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.BadgeNotFound, "Badge not found.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error deleting event badge.");
                return ResponseWrapper<bool>.Fail(ErrorCodes.DatabaseError, "Error deleting event badge.");
            }
        }

        /// <summary>
        /// Uploads a badge icon image to the dedicated badge-icon blob container.
        /// </summary>
        public async Task<bool> UploadBadgeIconToAzureAsync(Guid imageGuid, byte[] imageData)
        {
            try
            {
                string containerName = Environment.GetEnvironmentVariable("AZURE_STORAGE_BADGE_CONTAINER_NAME");
                if (string.IsNullOrWhiteSpace(containerName))
                    return false;

                BlobServiceClient blobServiceClient = new BlobServiceClient(Environment.GetEnvironmentVariable("AZURE_STORAGE_CONNECTION_STRING"));
                BlobContainerClient containerClient = blobServiceClient.GetBlobContainerClient(containerName);
                await containerClient.CreateIfNotExistsAsync(PublicAccessType.Blob);

                BlobClient blobClient = containerClient.GetBlobClient($"{imageGuid}.jpg");
                using (var memoryStream = new MemoryStream(imageData))
                {
                    await blobClient.UploadAsync(memoryStream, true);
                }
                return true;
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error uploading badge icon to Azure");
                return false;
            }
        }

        /// <summary>
        /// Deletes a badge icon blob from the dedicated badge-icon container.
        /// </summary>
        public async Task<bool> DeleteBadgeIconFromAzureAsync(Guid imageGuid)
        {
            if (imageGuid == Guid.Empty)
                return true;

            try
            {
                string containerName = Environment.GetEnvironmentVariable("AZURE_STORAGE_BADGE_CONTAINER_NAME");
                if (string.IsNullOrWhiteSpace(containerName))
                    return false;

                BlobServiceClient blobServiceClient = new BlobServiceClient(Environment.GetEnvironmentVariable("AZURE_STORAGE_CONNECTION_STRING"));
                BlobContainerClient containerClient = blobServiceClient.GetBlobContainerClient(containerName);
                BlobClient blobClient = containerClient.GetBlobClient($"{imageGuid}.jpg");
                await blobClient.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots);
                return true;
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error deleting badge icon from Azure");
                return false;
            }
        }

        /// <summary>
        /// Returns the badges offered as "must have" filters in find-companion search.
        /// </summary>
        public async Task<ResponseWrapper<List<EventBadge>>> GetSearchFilterBadgesAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<EventBadge>>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                var badges = new List<EventBadge>();
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_get_search_filter_badges", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                badges.Add(new EventBadge
                                {
                                    BadgeId = reader.GetInt32(reader.GetOrdinal("badge_id")),
                                    Name = reader.GetString(reader.GetOrdinal("name")),
                                    Icon = reader.GetString(reader.GetOrdinal("icon")),
                                    IconType = reader.GetString(reader.GetOrdinal("icon_type")),
                                    IconImageGuid = reader.IsDBNull(reader.GetOrdinal("icon_image_guid")) ? null : reader.GetGuid(reader.GetOrdinal("icon_image_guid"))
                                });
                            }
                        }
                    }
                }
                return ResponseWrapper<List<EventBadge>>.Success(badges);
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.InvalidCredentials)
            {
                return ResponseWrapper<List<EventBadge>>.Fail(ErrorCodes.InvalidCredentials, "Invalid or expired login token.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching search filter badges.");
                return ResponseWrapper<List<EventBadge>>.Fail(ErrorCodes.DatabaseError, "Error fetching badge filters.");
            }
        }

        /// <summary>
        /// Redeems a validated badge QR: awards a fresh instance (admin origin), a child copy
        /// (multiplicative), or moves the instance (singleton), per the badge's transfer_mode.
        /// </summary>
        public async Task<ResponseWrapper<EventBadgeRedeemResult>> RedeemEventBadgeAsync(string loginToken, int badgeId, int issuerUserId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<EventBadgeRedeemResult>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_redeem_event_badge", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@badge_id", badgeId);
                        cmd.Parameters.AddWithValue("@issuer_user_id", issuerUserId);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                return ResponseWrapper<EventBadgeRedeemResult>.Success(new EventBadgeRedeemResult
                                {
                                    Outcome = reader.GetString(reader.GetOrdinal("outcome")),
                                    BadgeId = reader.GetInt32(reader.GetOrdinal("badge_id")),
                                    Name = reader.GetString(reader.GetOrdinal("name")),
                                    Icon = reader.IsDBNull(reader.GetOrdinal("icon")) ? "🏅" : reader.GetString(reader.GetOrdinal("icon")),
                                    IconType = reader.IsDBNull(reader.GetOrdinal("icon_type")) ? BadgeIconTypes.Emoji : reader.GetString(reader.GetOrdinal("icon_type")),
                                    IconImageGuid = reader.IsDBNull(reader.GetOrdinal("icon_image_guid")) ? null : reader.GetGuid(reader.GetOrdinal("icon_image_guid"))
                                });
                            }
                        }
                    }
                }
                return ResponseWrapper<EventBadgeRedeemResult>.Fail(ErrorCodes.DatabaseError, "Badge redemption failed.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.InvalidCredentials)
            {
                return ResponseWrapper<EventBadgeRedeemResult>.Fail(ErrorCodes.InvalidCredentials, "Invalid or expired login token.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.BadgeNotFound)
            {
                return ResponseWrapper<EventBadgeRedeemResult>.Fail(ErrorCodes.BadgeNotFound, "Badge not found.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.OperationNotAllowed)
            {
                // Badge inactive, not transferable, or the sharer no longer holds it.
                return ResponseWrapper<EventBadgeRedeemResult>.Fail(ErrorCodes.OperationNotAllowed, ex.Message);
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error redeeming event badge.");
                return ResponseWrapper<EventBadgeRedeemResult>.Fail(ErrorCodes.DatabaseError, "Error redeeming badge.");
            }
        }

        /// <summary>
        /// Returns the propagation tree of a badge (admin only).
        /// </summary>
        public async Task<ResponseWrapper<List<BadgeTreeNode>>> GetBadgeTreeAsync(string loginToken, int badgeId, int? rootUserId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<BadgeTreeNode>>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                var nodes = new List<BadgeTreeNode>();
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_get_badge_tree", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@badge_id", badgeId);
                        cmd.Parameters.AddWithValue("@root_user_id", (object?)rootUserId ?? DBNull.Value);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                nodes.Add(new BadgeTreeNode
                                {
                                    UserBadgeId = reader.GetInt32(reader.GetOrdinal("user_badge_id")),
                                    UserId = reader.GetInt32(reader.GetOrdinal("user_id")),
                                    UserName = reader.GetString(reader.GetOrdinal("user_name")),
                                    ReceivedFromUserId = reader.IsDBNull(reader.GetOrdinal("received_from_user_id")) ? null : reader.GetInt32(reader.GetOrdinal("received_from_user_id")),
                                    Generation = reader.GetInt32(reader.GetOrdinal("generation")),
                                    Depth = reader.GetInt32(reader.GetOrdinal("depth")),
                                    DateAwarded = reader.GetDateTime(reader.GetOrdinal("date_awarded"))
                                });
                            }
                        }
                    }
                }
                return ResponseWrapper<List<BadgeTreeNode>>.Success(nodes);
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<List<BadgeTreeNode>>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching badge tree.");
                return ResponseWrapper<List<BadgeTreeNode>>.Fail(ErrorCodes.DatabaseError, "Error fetching badge tree.");
            }
        }

        /// <summary>
        /// Returns non-empty push tokens for a broadcast (or a single user by email).
        /// Admin-only; authorization is enforced by the stored procedure.
        /// </summary>
        public async Task<ResponseWrapper<List<PushTokenRow>>> AdminGetPushTokensAsync(string loginToken, string? targetEmail = null)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<PushTokenRow>>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                var rows = new List<PushTokenRow>();
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_admin_get_push_tokens", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@target_email", (object?)targetEmail ?? DBNull.Value);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                rows.Add(new PushTokenRow(
                                    reader.GetInt32(reader.GetOrdinal("user_id")),
                                    reader.GetString(reader.GetOrdinal("push_token"))));
                            }
                        }
                    }
                }
                return ResponseWrapper<List<PushTokenRow>>.Success(rows);
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.InvalidCredentials)
            {
                return ResponseWrapper<List<PushTokenRow>>.Fail(ErrorCodes.InvalidCredentials, "Invalid or expired login token.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<List<PushTokenRow>>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error enumerating push tokens.");
                return ResponseWrapper<List<PushTokenRow>>.Fail(ErrorCodes.DatabaseError, "Error enumerating push tokens.");
            }
        }

        public async Task<ResponseWrapper<bool>> AdminDeletePhotoAsync(string loginToken, int userId, int imageId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                Guid imageGuid;
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_admin_delete_image", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@target_user_id", userId);
                        cmd.Parameters.AddWithValue("@image_id", imageId);

                        var outputParam = new SqlParameter("@image_guid", SqlDbType.UniqueIdentifier)
                        {
                            Direction = ParameterDirection.Output
                        };
                        cmd.Parameters.Add(outputParam);

                        await cmd.ExecuteNonQueryAsync();
                        imageGuid = (Guid)outputParam.Value;
                    }
                }

                // Delete the blob from Azure
                bool blobDeleted = await DeleteBlobFromAzureAsync(imageGuid);
                if (!blobDeleted)
                    ErrorLog.LogErrorMessage($"Failed to delete blob {imageGuid} after admin photo deletion.");

                return ResponseWrapper<bool>.Success(true);
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (SqlException ex) when (ex.Number == 400000)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (SqlException ex) when (ex.Number == 400001)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminProfileNotFound, "Photo not found.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, $"Error in AdminDeletePhoto. UserId={userId}, ImageId={imageId}");
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminOperationFailed, "Error deleting photo.");
            }
        }

        /// <summary>
        /// Admin action to dismiss/clear a profile from the triage queue via stored procedure.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminDismissProfileAsync(string loginToken, int userId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_admin_dismiss_profile", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@target_user_id", userId);
                        await cmd.ExecuteNonQueryAsync();
                    }
                }
                return ResponseWrapper<bool>.Success(true);
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (SqlException ex) when (ex.Number == 400000)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (SqlException ex) when (ex.Number == 400001)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminProfileNotFound, "Profile not found.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, $"Error in AdminDismissProfile. UserId={userId}");
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminOperationFailed, "Error dismissing profile.");
            }
        }

        /// <summary>
        /// Admin action to soft-delete a target user's profile via stored procedure.
        /// Mirrors self-delete: hides images, clears personal fields, and invalidates the login token.
        /// </summary>
        /// <summary>
        /// Retrieves all photos in the system for admin bulk compliance scanning.
        /// Returns image_id, image_guid, and user_id for each photo.
        /// </summary>
        public async Task<ResponseWrapper<List<UserImage>>> AdminGetAllPhotosAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<UserImage>>.Fail(100000, "Login token expired.");

            // Validate admin
            ResponseWrapper<UserDetails> callerResult = await GetUserAsync(loginToken);
            if (!callerResult.IsSuccess)
                return ResponseWrapper<List<UserImage>>.Fail(callerResult.ErrorCode, callerResult.Message);
            if (!callerResult.Data.IsAdministrator)
                return ResponseWrapper<List<UserImage>>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");

            if (await IsSchemaOlderThanAsync(DatabaseUpdateState.AdminPhotoScanMinimumSchemaVersion))
                return ResponseWrapper<List<UserImage>>.Fail(ErrorCodes.DatabaseUpdateInProgress,
                    "CompanioNation is applying a database update. This feature will be available in a few minutes.");

            var photos = new List<UserImage>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_admin_get_all_photos", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                photos.Add(new UserImage
                                {
                                    ImageId = reader.GetInt32(reader.GetOrdinal("image_id")),
                                    ImageGuid = reader.GetGuid(reader.GetOrdinal("image_guid")),
                                    UserId = reader.GetInt32(reader.GetOrdinal("user_id"))
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching all photos for admin scan.");
                return ResponseWrapper<List<UserImage>>.Fail(ErrorCodes.DatabaseError, "Error fetching photos.");
            }

            return ResponseWrapper<List<UserImage>>.Success(photos);
        }

        /// <summary>
        /// Finds Azure blob storage images that have no matching record in cn_images.
        /// Returns the orphaned image GUIDs and blob names for admin cleanup.
        /// </summary>
        public async Task<ResponseWrapper<List<OrphanedImage>>> AdminFindOrphanedImagesAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<OrphanedImage>>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            // Validate admin
            ResponseWrapper<UserDetails> callerResult = await GetUserAsync(loginToken);
            if (!callerResult.IsSuccess)
                return ResponseWrapper<List<OrphanedImage>>.Fail(callerResult.ErrorCode, callerResult.Message);
            if (!callerResult.Data.IsAdministrator)
                return ResponseWrapper<List<OrphanedImage>>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");

            if (await IsSchemaOlderThanAsync(DatabaseUpdateState.AdminPhotoScanMinimumSchemaVersion))
                return ResponseWrapper<List<OrphanedImage>>.Fail(ErrorCodes.DatabaseUpdateInProgress,
                    "CompanioNation is applying a database update. This feature will be available in a few minutes.");

            try
            {
                // Load every image GUID currently referenced by the database.
                var databaseGuids = new HashSet<Guid>();
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_admin_get_all_image_guids", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                databaseGuids.Add(reader.GetGuid(reader.GetOrdinal("image_guid")));
                            }
                        }
                    }
                }

                // Enumerate Azure blobs and find those with no matching database record.
                string containerName = Environment.GetEnvironmentVariable("AZURE_STORAGE_CONTAINER_NAME");
                var blobServiceClient = new BlobServiceClient(Environment.GetEnvironmentVariable("AZURE_STORAGE_CONNECTION_STRING"));
                var containerClient = blobServiceClient.GetBlobContainerClient(containerName);

                var orphans = new List<OrphanedImage>();
                await foreach (var blobItem in containerClient.GetBlobsAsync())
                {
                    if (Util.TryGetImageGuidFromBlobName(blobItem.Name, out var imageGuid) &&
                        !databaseGuids.Contains(imageGuid))
                    {
                        orphans.Add(new OrphanedImage
                        {
                            ImageGuid = imageGuid,
                            BlobName = blobItem.Name
                        });
                    }
                }

                return ResponseWrapper<List<OrphanedImage>>.Success(orphans);
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error finding orphaned images.");
                return ResponseWrapper<List<OrphanedImage>>.Fail(ErrorCodes.AdminOperationFailed, "Error finding orphaned images.");
            }
        }

        /// <summary>
        /// Deletes the specified orphaned blobs from Azure storage. The caller must
        /// already have confirmed the list; each GUID is deleted individually.
        /// </summary>
        public async Task<ResponseWrapper<int>> AdminDeleteOrphanedImagesAsync(string loginToken, List<Guid> imageGuids)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<int>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            if (imageGuids == null || imageGuids.Count == 0)
                return ResponseWrapper<int>.Fail(ErrorCodes.InvalidInput, "No images selected.");

            // Validate admin
            ResponseWrapper<UserDetails> callerResult = await GetUserAsync(loginToken);
            if (!callerResult.IsSuccess)
                return ResponseWrapper<int>.Fail(callerResult.ErrorCode, callerResult.Message);
            if (!callerResult.Data.IsAdministrator)
                return ResponseWrapper<int>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");

            int deletedCount = 0;
            foreach (var imageGuid in imageGuids.Distinct())
            {
                if (await DeleteBlobFromAzureAsync(imageGuid))
                    deletedCount++;
            }

            return ResponseWrapper<int>.Success(deletedCount, $"Deleted {deletedCount} orphaned image(s).");
        }

        /// <summary>
        /// Aggregates site-wide statistics for the admin dashboard:
        /// headline totals, signup snapshots, time-series buckets (day/month/year),
        /// and a "last login" based active-users-by-day series.
        /// </summary>
        public async Task<ResponseWrapper<SiteStats>> GetSiteStatsAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<SiteStats>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = new SqlCommand("cn_admin_get_site_stats", conn);
                cmd.CommandType = CommandType.StoredProcedure;
                cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));

                var stats = new SiteStats { GeneratedAtUtc = DateTime.UtcNow };
                await ReadSiteStatsAsync(stats, cmd);
                return ResponseWrapper<SiteStats>.Success(stats);
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<SiteStats>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error generating site stats for admin dashboard.");
                return ResponseWrapper<SiteStats>.Fail(ErrorCodes.DatabaseError, "Error generating site statistics.");
            }
        }

        /// <summary>
        /// Site statistics for the nightly maintenance report — the same figures as the admin
        /// dashboard, reached without a login token because the nightly job is a trusted
        /// server-side caller with no admin session.
        /// SECURITY: calls the unauthenticated <c>cn_get_site_stats</c>. Never expose this
        /// through a hub method; the token-validating <see cref="GetSiteStatsAsync"/> is the
        /// only path clients may use.
        /// </summary>
        public async Task<ResponseWrapper<SiteStats>> GetSiteStatsForMaintenanceAsync()
        {
            try
            {
                using var conn = new SqlConnection(_connectionString);
                await conn.OpenAsync();
                using var cmd = new SqlCommand("cn_get_site_stats", conn);
                cmd.CommandType = CommandType.StoredProcedure;

                var stats = new SiteStats { GeneratedAtUtc = DateTime.UtcNow };
                await ReadSiteStatsAsync(stats, cmd);
                return ResponseWrapper<SiteStats>.Success(stats);
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error generating site stats for the nightly report.");
                return ResponseWrapper<SiteStats>.Fail(ErrorCodes.DatabaseError, "Error generating site statistics.");
            }
        }

        /// <summary>
        /// Parses the five result sets returned by the site-stats procedure. Shared by the admin
        /// and maintenance callers so the two can never disagree about how the figures are read.
        /// </summary>
        private static async Task ReadSiteStatsAsync(SiteStats stats, SqlCommand cmd)
        {
            using var reader = await cmd.ExecuteReaderAsync();

            // Result set 1: headline totals
            if (await reader.ReadAsync())
            {
                stats.TotalUsers = reader.GetInt32(reader.GetOrdinal("total_users"));
                stats.VerifiedUsers = reader.GetInt32(reader.GetOrdinal("verified_users"));
                stats.UsersWithActiveSubscription = reader.GetInt32(reader.GetOrdinal("subscribers"));
                stats.Administrators = reader.GetInt32(reader.GetOrdinal("administrators"));
                stats.MutedUsers = reader.GetInt32(reader.GetOrdinal("muted_users"));
                stats.UsersWithPhotos = reader.GetInt32(reader.GetOrdinal("users_with_photos"));
                stats.TotalPhotos = reader.GetInt32(reader.GetOrdinal("total_photos"));
                stats.TotalMessages = reader.GetInt32(reader.GetOrdinal("total_messages"));
                stats.TotalConnections = reader.GetInt32(reader.GetOrdinal("total_connections"));
                stats.SignupsYesterday = reader.GetInt32(reader.GetOrdinal("signups_yesterday"));
                stats.SignupsLast7Days = reader.GetInt32(reader.GetOrdinal("signups_7"));
                stats.SignupsLast30Days = reader.GetInt32(reader.GetOrdinal("signups_30"));
                stats.ActiveYesterday = reader.GetInt32(reader.GetOrdinal("active_yesterday"));
                stats.ActiveLast7Days = reader.GetInt32(reader.GetOrdinal("active_7"));
                stats.ActiveLast30Days = reader.GetInt32(reader.GetOrdinal("active_30"));
            }

            // Result set 2: signups by day
            await reader.NextResultAsync();
            while (await reader.ReadAsync())
            {
                var d = reader.GetDateTime(0);
                stats.SignupsByDay.Add(new StatBucket { Label = d.ToString("yyyy-MM-dd"), Count = reader.GetInt32(1) });
            }

            // Result set 3: signups by month
            await reader.NextResultAsync();
            while (await reader.ReadAsync())
            {
                var m = reader.GetDateTime(0);
                stats.SignupsByMonth.Add(new StatBucket { Label = m.ToString("yyyy-MM"), Count = reader.GetInt32(1) });
            }

            // Result set 4: signups by year
            await reader.NextResultAsync();
            while (await reader.ReadAsync())
            {
                stats.SignupsByYear.Add(new StatBucket { Label = reader.GetInt32(0).ToString(), Count = reader.GetInt32(1) });
            }

            // Result set 5: active users by day
            await reader.NextResultAsync();
            while (await reader.ReadAsync())
            {
                var d = reader.GetDateTime(0);
                stats.ActiveUsersByDay.Add(new StatBucket { Label = d.ToString("yyyy-MM-dd"), Count = reader.GetInt32(1) });
            }
        }

        /// <summary>
        /// Permanently retires the caller's profile: deletes photos, scrubs credentials and
        /// personal fields, tombstones the email, and invalidates the login token. Historical
        /// records stay attached to the original user_id and are displayed as Deleted User.
        /// </summary>
        public async Task<ResponseWrapper<bool>> DeleteProfileAsync(string loginToken)
        {
            return await DeleteProfileCoreAsync(loginToken, null);
        }

        /// <summary>
        /// Soft-deletes a target user's profile. Admin authorization is enforced by the stored procedure.
        /// </summary>
        public async Task<ResponseWrapper<bool>> AdminDeleteProfileAsync(string loginToken, int userId)
        {
            if (userId <= 0)
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminProfileNotFound, "Profile not found.");

            return await DeleteProfileCoreAsync(loginToken, userId);
        }

        /// <summary>
        /// Shared delete path for self-delete and admin-targeted delete. The single
        /// cn_delete_profile procedure removes photos (returning their blobs for Azure
        /// cleanup), scrubs credentials/personal data, and permanently tombstones the
        /// row without removing historical records. Photo karma is deliberately NOT
        /// reversed: the deleted user's ranking is moot and a confirmed LINK photo
        /// must not dock the surviving linked user's ranking.
        /// </summary>
        private async Task<ResponseWrapper<bool>> DeleteProfileCoreAsync(string loginToken, int? targetUserId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(100000, "Login token expired.");

            var imageGuids = new List<Guid>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_delete_profile", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@target_user_id", (object?)targetUserId ?? DBNull.Value);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                imageGuids.Add(reader.GetGuid(reader.GetOrdinal("image_guid")));
                            }
                        }
                    }
                }

                // Delete the Azure blobs after the rows are gone. A blob failure is
                // logged, not fatal — the DB no longer references the image.
                foreach (var imageGuid in imageGuids)
                {
                    bool blobDeleted = await DeleteBlobFromAzureAsync(imageGuid);
                    if (!blobDeleted)
                        ErrorLog.LogErrorMessage($"Failed to delete blob {imageGuid} after profile deletion.");
                }

                return ResponseWrapper<bool>.Success(true);
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<bool>.Fail(100000, "Invalid or expired login token.");
            }
            catch (SqlException ex) when (ex.Number == 400000)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (SqlException ex) when (ex.Number == 400001)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminProfileNotFound, "Profile not found.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error deleting profile.");
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminOperationFailed, "Error deleting profile.");
            }
        }

        // =============================================
        // SEO Browse Methods (no auth required)
        // =============================================

        /// <summary>
        /// Returns every country that has cities, with the count of searchable profiles that
        /// have a visible photo (0 when nobody is there yet).
        /// </summary>
        public async Task<ResponseWrapper<List<BrowseCountry>>> BrowseCountriesAsync()
        {
            var countries = new List<BrowseCountry>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_browse_countries", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                countries.Add(new BrowseCountry
                                {
                                    CountryCode = reader.GetString(reader.GetOrdinal("country_code")),
                                    CountryName = reader.GetString(reader.GetOrdinal("country_name")),
                                    ContinentCode = reader.GetString(reader.GetOrdinal("continent_code")),
                                    ProfileCount = reader.GetInt32(reader.GetOrdinal("profile_count"))
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching browse countries.");
                return ResponseWrapper<List<BrowseCountry>>.Fail(ErrorCodes.DatabaseError, "Error fetching countries.");
            }
            return ResponseWrapper<List<BrowseCountry>>.Success(countries);
        }

        /// <summary>
        /// Returns every province/state within a country that has cities, with the count of
        /// searchable profiles (0 when nobody is there yet).
        /// </summary>
        public async Task<ResponseWrapper<List<BrowseProvince>>> BrowseProvincesAsync(string countryCode)
        {
            ArgumentNullException.ThrowIfNull(countryCode);
            var provinces = new List<BrowseProvince>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_browse_provinces", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@country_code", countryCode));
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                provinces.Add(new BrowseProvince
                                {
                                    Admin1Code = reader.GetString(reader.GetOrdinal("admin1_code")),
                                    Admin1Name = reader.GetString(reader.GetOrdinal("admin1_name")),
                                    ProfileCount = reader.GetInt32(reader.GetOrdinal("profile_count"))
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, $"Error fetching browse provinces for country={countryCode}");
                return ResponseWrapper<List<BrowseProvince>>.Fail(ErrorCodes.DatabaseError, "Error fetching provinces.");
            }
            return ResponseWrapper<List<BrowseProvince>>.Success(provinces);
        }

        /// <summary>
        /// Returns every city within a province, with the count of searchable profiles
        /// (0 when nobody is there yet) so empty cities link to the nearby fallback.
        /// </summary>
        public async Task<ResponseWrapper<List<BrowseCity>>> BrowseCitiesAsync(string countryCode, string admin1Code)
        {
            ArgumentNullException.ThrowIfNull(countryCode);
            ArgumentNullException.ThrowIfNull(admin1Code);
            var cities = new List<BrowseCity>();
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_browse_cities", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@country_code", countryCode));
                        cmd.Parameters.Add(new SqlParameter("@admin1_code", admin1Code));
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                cities.Add(new BrowseCity
                                {
                                    Geonameid = reader.GetInt32(reader.GetOrdinal("geonameid")),
                                    CityName = reader.GetString(reader.GetOrdinal("city_name")),
                                    ProfileCount = reader.GetInt32(reader.GetOrdinal("profile_count"))
                                });
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, $"Error fetching browse cities for country={countryCode}, admin1={admin1Code}");
                return ResponseWrapper<List<BrowseCity>>.Fail(ErrorCodes.DatabaseError, "Error fetching cities.");
            }
            return ResponseWrapper<List<BrowseCity>>.Success(cities);
        }

        /// <summary>
        /// Returns paginated profiles in a city, sorted by ranking + seo_clicks.
        /// </summary>
        public async Task<ResponseWrapper<BrowseProfilesResult>> BrowseProfilesAsync(int geonameid, int offset, int pageSize)
        {
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_browse_profiles", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@geonameid", geonameid));
                        cmd.Parameters.Add(new SqlParameter("@offset", offset));
                        cmd.Parameters.Add(new SqlParameter("@page_size", pageSize));
                        return ResponseWrapper<BrowseProfilesResult>.Success(await ReadBrowseProfilesAsync(cmd));
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, $"Error fetching browse profiles for geonameid={geonameid}");
                return ResponseWrapper<BrowseProfilesResult>.Fail(ErrorCodes.DatabaseError, "Error fetching profiles.");
            }
        }

        /// <summary>
        /// Returns paginated profiles from the cities nearest to <paramref name="geonameid"/>,
        /// ordered by distance. Used as the SEO browse fallback when the requested city has no
        /// companions of its own. The stored procedure is newer than the rest of the browse
        /// queries, so an older deployed schema yields an empty result instead of an error.
        /// </summary>
        public async Task<ResponseWrapper<BrowseProfilesResult>> BrowseNearbyProfilesAsync(int geonameid, int offset, int pageSize)
        {
            if (await IsSchemaOlderThanAsync(DatabaseUpdateState.BrowseNearbyMinimumSchemaVersion))
                return ResponseWrapper<BrowseProfilesResult>.Success(new BrowseProfilesResult());

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_browse_nearby_profiles", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@geonameid", geonameid));
                        cmd.Parameters.Add(new SqlParameter("@offset", offset));
                        cmd.Parameters.Add(new SqlParameter("@page_size", pageSize));
                        return ResponseWrapper<BrowseProfilesResult>.Success(await ReadBrowseProfilesAsync(cmd));
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, $"Error fetching nearby browse profiles for geonameid={geonameid}");
                return ResponseWrapper<BrowseProfilesResult>.Fail(ErrorCodes.DatabaseError, "Error fetching nearby profiles.");
            }
        }

        // Shared result-set reader for cn_browse_profiles / cn_browse_nearby_profiles:
        // the first result set is total_count and the second is the profile rows.
        private static async Task<BrowseProfilesResult> ReadBrowseProfilesAsync(SqlCommand cmd)
        {
            var result = new BrowseProfilesResult();
            var profiles = new List<BrowseProfileSummary>();
            using (var reader = await cmd.ExecuteReaderAsync())
            {
                // cn_browse_nearby_profiles also returns origin_city_name; cn_browse_profiles
                // does not, so treat the column as optional.
                int originCityNameOrdinal = -1;
                try { originCityNameOrdinal = reader.GetOrdinal("origin_city_name"); }
                catch (IndexOutOfRangeException) { }

                if (await reader.ReadAsync())
                {
                    result = result with
                    {
                        TotalCount = reader.GetInt32(reader.GetOrdinal("total_count")),
                        OriginCityName = originCityNameOrdinal >= 0 && !reader.IsDBNull(originCityNameOrdinal)
                            ? reader.GetString(originCityNameOrdinal)
                            : null
                    };
                }

                if (await reader.NextResultAsync())
                {
                    while (await reader.ReadAsync())
                    {
                        profiles.Add(new BrowseProfileSummary
                        {
                            UserId = reader.GetInt32(reader.GetOrdinal("user_id")),
                            Name = reader.GetString(reader.GetOrdinal("name")),
                            Gender = reader.IsDBNull(reader.GetOrdinal("gender")) ? 0 : reader.GetInt32(reader.GetOrdinal("gender")),
                            Description = reader.GetString(reader.GetOrdinal("description")),
                            Ranking = reader.GetInt32(reader.GetOrdinal("ranking")),
                            SeoClicks = reader.GetInt32(reader.GetOrdinal("seo_clicks")),
                            Birthday = reader.IsDBNull(reader.GetOrdinal("bday")) ? null : reader.GetDateTime(reader.GetOrdinal("bday")),
                            Thumbnail = reader.IsDBNull(reader.GetOrdinal("thumbnail")) ? Guid.Empty : reader.GetGuid(reader.GetOrdinal("thumbnail")),
                            CityDisplayName = (reader.IsDBNull(reader.GetOrdinal("city_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("city_name"))) + ", " +
                                             (reader.IsDBNull(reader.GetOrdinal("admin1_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("admin1_name"))) + ", " +
                                             (reader.IsDBNull(reader.GetOrdinal("country_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("country_name")))
                        });
                    }
                }
            }
            return result with { Profiles = profiles };
        }

        /// <summary>
        /// Returns a single public profile detail and increments the SEO click count.
        /// </summary>
        public async Task<ResponseWrapper<BrowseProfileDetail>> BrowseProfileAsync(int userId)
        {
            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_browse_profile", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@user_id", userId));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                string imagesJson = reader.IsDBNull(reader.GetOrdinal("images"))
                                    ? string.Empty
                                    : reader.GetString(reader.GetOrdinal("images"));

                                string reviewsJson = reader.IsDBNull(reader.GetOrdinal("reviews"))
                                    ? string.Empty
                                    : reader.GetString(reader.GetOrdinal("reviews"));

                                string badgesJson = reader.IsDBNull(reader.GetOrdinal("badges"))
                                    ? string.Empty
                                    : reader.GetString(reader.GetOrdinal("badges"));

                                var profile = new BrowseProfileDetail
                                {
                                    UserId = reader.GetInt32(reader.GetOrdinal("user_id")),
                                    Name = reader.GetString(reader.GetOrdinal("name")),
                                    Gender = reader.IsDBNull(reader.GetOrdinal("gender")) ? 0 : reader.GetInt32(reader.GetOrdinal("gender")),
                                    Description = reader.GetString(reader.GetOrdinal("description")),
                                    Ranking = reader.GetInt32(reader.GetOrdinal("ranking")),
                                    SeoClicks = reader.GetInt32(reader.GetOrdinal("seo_clicks")),
                                    Birthday = reader.IsDBNull(reader.GetOrdinal("bday")) ? null : reader.GetDateTime(reader.GetOrdinal("bday")),
                                    CityDisplayName = (reader.IsDBNull(reader.GetOrdinal("city_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("city_name"))) + ", " +
                                                     (reader.IsDBNull(reader.GetOrdinal("admin1_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("admin1_name"))) + ", " +
                                                     (reader.IsDBNull(reader.GetOrdinal("country_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("country_name"))),
                                    Images = await ParseImages(imagesJson),
                                    Reviews = await ParseReviews(reviewsJson),
                                    Badges = await ParseBadges(badgesJson)
                                };
                                return ResponseWrapper<BrowseProfileDetail>.Success(profile);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, $"Error fetching browse profile for userId={userId}");
                return ResponseWrapper<BrowseProfileDetail>.Fail(ErrorCodes.DatabaseError, "Error fetching profile.");
            }
            return ResponseWrapper<BrowseProfileDetail>.Fail(ErrorCodes.ResourceNotFound, "Profile not found.");
        }

        /// <summary>
        /// Returns all public SEO browse URL components for sitemap generation.
        /// </summary>
        public async Task<ResponseWrapper<SitemapUrls>> SitemapUrlsAsync()
        {
            var countryCodes = new List<string>();
            var provinces = new List<SitemapProvince>();
            var cities = new List<SitemapCity>();
            var profileUserIds = new List<int>();
            var advice = new List<SitemapAdvice>();

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_sitemap_urls", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            // First result set: country codes
                            while (await reader.ReadAsync())
                            {
                                countryCodes.Add(reader.GetString(0));
                            }

                            // Second result set: provinces
                            if (await reader.NextResultAsync())
                            {
                                while (await reader.ReadAsync())
                                {
                                    provinces.Add(new SitemapProvince
                                    {
                                        CountryCode = reader.GetString(0),
                                        Admin1Code = reader.GetString(1)
                                    });
                                }
                            }

                            // Third result set: cities
                            if (await reader.NextResultAsync())
                            {
                                while (await reader.ReadAsync())
                                {
                                    cities.Add(new SitemapCity
                                    {
                                        CountryCode = reader.GetString(0),
                                        Admin1Code = reader.GetString(1),
                                        Geonameid = reader.GetInt32(2)
                                    });
                                }
                            }

                            // Fourth result set: profile user ids
                            if (await reader.NextResultAsync())
                            {
                                while (await reader.ReadAsync())
                                {
                                    profileUserIds.Add(reader.GetInt32(0));
                                }
                            }

                            // Fifth result set: advice articles
                            if (await reader.NextResultAsync())
                            {
                                while (await reader.ReadAsync())
                                {
                                    advice.Add(new SitemapAdvice
                                    {
                                        AdviceId = reader.GetInt32(0),
                                        DateCreated = reader.GetDateTime(1)
                                    });
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching sitemap urls.");
                return ResponseWrapper<SitemapUrls>.Fail(ErrorCodes.DatabaseError, "Error fetching sitemap urls.");
            }

            return ResponseWrapper<SitemapUrls>.Success(new SitemapUrls
            {
                CountryCodes = countryCodes,
                Provinces = provinces,
                Cities = cities,
                ProfileUserIds = profileUserIds,
                Advice = advice
            });
        }

        /// <summary>
        /// Creates a QR-based LINK between two users.
        /// </summary>
        public async Task<ResponseWrapper<LinkedUser>> CreateQrLinkAsync(string loginToken, int targetUserId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<LinkedUser>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_create_qr_link", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@target_user_id", targetUserId);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                var linked = new LinkedUser
                                {
                                    UserId = reader.GetInt32(reader.GetOrdinal("UserId")),
                                    Name = reader.GetString(reader.GetOrdinal("Name")),
                                    ConnectionId = reader.GetInt32(reader.GetOrdinal("ConnectionId")),
                                    LinkType = reader.GetInt32(reader.GetOrdinal("LinkType")),
                                    DateLinked = reader.GetDateTime(reader.GetOrdinal("DateLinked")),
                                    Thumbnail = reader.GetGuid(reader.GetOrdinal("Thumbnail")),
                                    KarmaEarned = reader.GetInt32(reader.GetOrdinal("KarmaEarned"))
                                };
                                return ResponseWrapper<LinkedUser>.Success(linked);
                            }
                        }
                    }
                }
                return ResponseWrapper<LinkedUser>.Fail(ErrorCodes.DatabaseError, "Failed to create QR link.");
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<LinkedUser>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");
            }
            catch (SqlException ex) when (ex.Number >= 500000 && ex.Number <= 500008)
            {
                return ResponseWrapper<LinkedUser>.Fail(ex.Number, ex.Message);
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error creating QR link.");
                return ResponseWrapper<LinkedUser>.Fail(ex.HResult, "Unexpected error creating QR link.");
            }
        }

        /// <summary>
        /// Sends an email LINK invite. Returns the verification code for the email.
        /// </summary>
        public async Task<ResponseWrapper<string>> LinkEmailAsync(string loginToken, string email)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<string>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            email = email.Trim();
            if (!IsValidEmail(email))
                return ResponseWrapper<string>.Fail(ErrorCodes.InvalidInput, "Not a valid email address.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_link_email", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@email", email);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                string verificationCode = reader.IsDBNull(reader.GetOrdinal("verification_code"))
                                    ? null
                                    : reader.GetGuid(reader.GetOrdinal("verification_code")).ToString();
                                return ResponseWrapper<string>.Success(verificationCode);
                            }
                        }
                    }
                }
                return ResponseWrapper<string>.Fail(ErrorCodes.DatabaseError, "Failed to create email link.");
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<string>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");
            }
            catch (SqlException ex) when (ex.Number >= 500000 && ex.Number <= 500008)
            {
                return ResponseWrapper<string>.Fail(ex.Number, ex.Message);
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error creating email link.");
                return ResponseWrapper<string>.Fail(ex.HResult, "Unexpected error creating email link.");
            }
        }

        /// <summary>
        /// Confirms an email LINK via verification code. This never creates a session or
        /// login token; the recipient must log in through the normal login flow.
        /// </summary>
        public async Task<ResponseWrapper<bool>> ConfirmLinkAsync(string verificationCode)
        {
            if (string.IsNullOrWhiteSpace(verificationCode) || !Guid.TryParse(verificationCode, out _))
                return ResponseWrapper<bool>.Fail(ErrorCodes.LinkInvalid, "Invalid verification code.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_confirm_link", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@verification_code", verificationCode);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                string status = reader.GetString(reader.GetOrdinal("status"));
                                if (status == "confirmed")
                                    return ResponseWrapper<bool>.Success(true);
                                if (status == "already_confirmed")
                                    return ResponseWrapper<bool>.Fail(ErrorCodes.LinkAlreadyExists, "This link was already confirmed.");
                            }
                        }
                    }
                }
                return ResponseWrapper<bool>.Fail(ErrorCodes.LinkInvalid, "Invalid verification code.");
            }
            catch (SqlException ex) when (ex.Number >= 500000 && ex.Number <= 500008)
            {
                return ResponseWrapper<bool>.Fail(ex.Number, ex.Message);
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error confirming link.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Unexpected error confirming link.");
            }
        }

        /// <summary>
        /// Rejects an email LINK invite.
        /// </summary>
        public async Task<ResponseWrapper<string>> RejectLinkAsync(string verificationCode)
        {
            if (string.IsNullOrWhiteSpace(verificationCode) || !Guid.TryParse(verificationCode, out _))
                return ResponseWrapper<string>.Fail(ErrorCodes.LinkInvalid, "Invalid verification code.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_reject_link", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@verification_code", verificationCode);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                string status = reader.GetString(reader.GetOrdinal("status"));
                                if (status == "already_confirmed")
                                    return ResponseWrapper<string>.Fail(ErrorCodes.LinkAlreadyExists, "This LINK has already been confirmed.");
                                return ResponseWrapper<string>.Success(status);
                            }
                        }
                    }
                }
                return ResponseWrapper<string>.Fail(ErrorCodes.LinkInvalid, "Invalid verification code.");
            }
            catch (SqlException ex) when (ex.Number >= 500000 && ex.Number <= 500008)
            {
                return ResponseWrapper<string>.Fail(ex.Number, ex.Message);
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error rejecting link.");
                return ResponseWrapper<string>.Fail(ex.HResult, "Unexpected error rejecting link.");
            }
        }

        /// <summary>
        /// Uploads a LINK photo. Returns the image GUID and subject info (for notification).
        /// </summary>
        public async Task<ResponseWrapper<(Guid ImageGuid, int SubjectUserId, string SubjectEmail, string SubjectName)>> UploadLinkPhotoAsync(string loginToken, int connectionId, byte[] imageData)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<(Guid, int, string, string)>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var transaction = conn.BeginTransaction())
                    {
                        try
                        {
                            Guid imageGuid;
                            int subjectUserId;
                            string subjectEmail;
                            string subjectName;
                            using (var cmd = new SqlCommand("cn_upload_link_photo", conn, transaction))
                            {
                                cmd.CommandType = CommandType.StoredProcedure;
                                cmd.Parameters.AddWithValue("@login_token", loginToken);
                                cmd.Parameters.AddWithValue("@connection_id", connectionId);

                                using (var reader = await cmd.ExecuteReaderAsync())
                                {
                                    if (!await reader.ReadAsync())
                                    {
                                        transaction.Rollback();
                                        return ResponseWrapper<(Guid, int, string, string)>.Fail(ErrorCodes.DatabaseError, "Failed to create LINK photo record.");
                                    }
                                    imageGuid = reader.GetGuid(reader.GetOrdinal("image_guid"));
                                    subjectUserId = reader.GetInt32(reader.GetOrdinal("subject_user_id"));
                                    subjectEmail = reader.IsDBNull(reader.GetOrdinal("subject_email")) ? string.Empty : reader.GetString(reader.GetOrdinal("subject_email"));
                                    subjectName = reader.IsDBNull(reader.GetOrdinal("subject_name")) ? string.Empty : reader.GetString(reader.GetOrdinal("subject_name"));
                                    reader.Close();
                                }
                            }

                            bool uploadResult = await UploadBlobToAzureAsync(imageGuid, imageData);
                            if (!uploadResult)
                            {
                                transaction.Rollback();
                                return ResponseWrapper<(Guid, int, string, string)>.Fail(ErrorCodes.ExternalServiceError, "Could not upload photo to storage.");
                            }

                            transaction.Commit();
                            return ResponseWrapper<(Guid, int, string, string)>.Success((imageGuid, subjectUserId, subjectEmail, subjectName));
                        }
                        catch (Exception ex)
                        {
                            transaction.Rollback();
                            ErrorLog.LogErrorException(ex, "LINK photo upload transaction rolled back.");
                            throw;
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<(Guid, int, string, string)>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");
            }
            catch (SqlException ex) when (ex.Number >= 500000 && ex.Number <= 500008)
            {
                return ResponseWrapper<(Guid, int, string, string)>.Fail(ex.Number, ex.Message);
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error uploading LINK photo.");
                return ResponseWrapper<(Guid, int, string, string)>.Fail(ex.HResult, "Unexpected error uploading LINK photo.");
            }
        }

        /// <summary>
        /// Deletes any photo belonging to the authenticated user (self-uploaded or LINK photo
        /// where they are the subject). Reverses LINK karma when applicable.
        /// Returns the image GUID for blob cleanup.
        /// </summary>
        public async Task<ResponseWrapper<Guid>> DeleteUserPhotoAsync(string loginToken, int imageId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<Guid>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                Guid imageGuid;
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_delete_user_photo", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@image_id", imageId);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!await reader.ReadAsync())
                                return ResponseWrapper<Guid>.Fail(ErrorCodes.LinkNotFound, "Photo not found.");
                            imageGuid = reader.GetGuid(reader.GetOrdinal("image_guid"));
                        }
                    }
                }

                // Delete blob from Azure
                bool blobDeleted = await DeleteBlobFromAzureAsync(imageGuid);
                if (!blobDeleted)
                    ErrorLog.LogErrorMessage($"Failed to delete blob {imageGuid} after user photo deletion.");

                return ResponseWrapper<Guid>.Success(imageGuid);
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<Guid>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");
            }
            catch (SqlException ex) when (ex.Number >= 500000 && ex.Number <= 500008)
            {
                return ResponseWrapper<Guid>.Fail(ex.Number, ex.Message);
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error deleting user photo.");
                return ResponseWrapper<Guid>.Fail(ex.HResult, "Unexpected error deleting user photo.");
            }
        }

        /// <summary>
        /// Confirms a LINK photo
        /// </summary>
        public async Task<ResponseWrapper<bool>> ConfirmLinkPhotoAsync(string loginToken, int imageId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_confirm_link_photo", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@image_id", imageId);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                                return ResponseWrapper<bool>.Success(true);
                            return ResponseWrapper<bool>.Fail(ErrorCodes.LinkNotFound, "Photo not found.");
                        }
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");
            }
            catch (SqlException ex) when (ex.Number >= 500000 && ex.Number <= 500008)
            {
                return ResponseWrapper<bool>.Fail(ex.Number, ex.Message);
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error confirming LINK photo.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Unexpected error confirming LINK photo.");
            }
        }

        /// <summary>
        /// Rejects a LINK photo (subject says "that's not me"). Deducts 1 karma from uploader,
        /// deletes the photo, and returns the image GUID for blob cleanup.
        /// </summary>
        public async Task<ResponseWrapper<Guid>> RejectLinkPhotoAsync(string loginToken, int imageId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<Guid>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                Guid imageGuid;
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_reject_link_photo", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);
                        cmd.Parameters.AddWithValue("@image_id", imageId);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (!await reader.ReadAsync())
                                return ResponseWrapper<Guid>.Fail(ErrorCodes.LinkNotFound, "Photo not found.");
                            imageGuid = reader.GetGuid(reader.GetOrdinal("image_guid"));
                        }
                    }
                }

                // Delete blob from Azure
                bool blobDeleted = await DeleteBlobFromAzureAsync(imageGuid);
                if (!blobDeleted)
                    ErrorLog.LogErrorMessage($"Failed to delete blob {imageGuid} after LINK photo rejection.");

                return ResponseWrapper<Guid>.Success(imageGuid);
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<Guid>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");
            }
            catch (SqlException ex) when (ex.Number >= 500000 && ex.Number <= 500008)
            {
                return ResponseWrapper<Guid>.Fail(ex.Number, ex.Message);
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error rejecting LINK photo.");
                return ResponseWrapper<Guid>.Fail(ex.HResult, "Unexpected error rejecting LINK photo.");
            }
        }

        /// <summary>
        /// Returns all confirmed LINK connections for the current user with associated photos.
        /// </summary>
        public async Task<ResponseWrapper<List<LinkedUser>>> GetLinkedUsersAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<LinkedUser>>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                var linkedUsers = new List<LinkedUser>();
                var photosByConnection = new Dictionary<int, List<LinkPhoto>>();

                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_get_linked_users", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            // Result set 1: Linked users
                            while (await reader.ReadAsync())
                            {
                                linkedUsers.Add(new LinkedUser
                                {
                                    UserId = reader.GetInt32(reader.GetOrdinal("UserId")),
                                    Name = reader.GetString(reader.GetOrdinal("Name")),
                                    ConnectionId = reader.GetInt32(reader.GetOrdinal("ConnectionId")),
                                    LinkType = reader.GetInt32(reader.GetOrdinal("LinkType")),
                                    DateLinked = reader.GetDateTime(reader.GetOrdinal("DateLinked")),
                                    Thumbnail = reader.GetGuid(reader.GetOrdinal("Thumbnail")),
                                    KarmaEarned = reader.GetInt32(reader.GetOrdinal("KarmaEarned")),
                                    MyRating = reader.IsDBNull(reader.GetOrdinal("MyRating")) ? null : reader.GetInt32(reader.GetOrdinal("MyRating")),
                                    MyReview = reader.IsDBNull(reader.GetOrdinal("MyReview")) ? null : reader.GetString(reader.GetOrdinal("MyReview")),
                                    MyReviewVisible = reader.GetBoolean(reader.GetOrdinal("MyReviewVisible")),
                                    TheirRating = reader.IsDBNull(reader.GetOrdinal("TheirRating")) ? null : reader.GetInt32(reader.GetOrdinal("TheirRating")),
                                    TheirReview = reader.IsDBNull(reader.GetOrdinal("TheirReview")) ? null : reader.GetString(reader.GetOrdinal("TheirReview")),
                                    TheirReviewVisible = reader.GetBoolean(reader.GetOrdinal("TheirReviewVisible"))
                                });
                            }

                            // Result set 2: Photos
                            if (await reader.NextResultAsync())
                            {
                                while (await reader.ReadAsync())
                                {
                                    int connId = reader.GetInt32(reader.GetOrdinal("ConnectionId"));
                                    var photo = new LinkPhoto
                                    {
                                        ImageId = reader.GetInt32(reader.GetOrdinal("ImageId")),
                                        ImageGuid = reader.GetGuid(reader.GetOrdinal("ImageGuid")),
                                        SubjectUserId = reader.GetInt32(reader.GetOrdinal("SubjectUserId")),
                                        ImageVisible = reader.GetBoolean(reader.GetOrdinal("ImageVisible")),
                                        SubjectConfirmed = reader.GetBoolean(reader.GetOrdinal("SubjectConfirmed")),
                                        IsUploader = reader.GetBoolean(reader.GetOrdinal("IsUploader")),
                                        IsSubject = reader.GetBoolean(reader.GetOrdinal("IsSubject")),
                                        UploaderName = reader.IsDBNull(reader.GetOrdinal("UploaderName")) ? "" : reader.GetString(reader.GetOrdinal("UploaderName")),
                                        Rating = reader.IsDBNull(reader.GetOrdinal("Rating")) ? null : reader.GetInt32(reader.GetOrdinal("Rating")),
                                        Review = reader.IsDBNull(reader.GetOrdinal("Review")) ? null : reader.GetString(reader.GetOrdinal("Review")),
                                        ReviewVisible = reader.GetBoolean(reader.GetOrdinal("ReviewVisible")),
                                        DateCreated = reader.GetDateTime(reader.GetOrdinal("DateCreated"))
                                    };

                                    if (!photosByConnection.ContainsKey(connId))
                                        photosByConnection[connId] = [];
                                    photosByConnection[connId].Add(photo);
                                }
                            }
                        }
                    }
                }

                // Rebuild linked users with their associated photos
                var result = linkedUsers.Select(u => u with
                {
                    Photos = photosByConnection.TryGetValue(u.ConnectionId, out var p) ? p : []
                }).ToList();

                return ResponseWrapper<List<LinkedUser>>.Success(result);
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<List<LinkedUser>>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error fetching linked users.");
                return ResponseWrapper<List<LinkedUser>>.Fail(ex.HResult, "Error fetching linked users.");
            }
        }

        /// <summary>
        /// Sets the visibility of a LINK photo (subject controls visibility).
        /// </summary>
        public async Task<ResponseWrapper<bool>> SetLinkPhotoVisibilityAsync(string loginToken, int imageId, bool visible)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();

                    // Validate login token
                    int userId;
                    using (var validateCmd = new SqlCommand("cn_validate_login_token", conn))
                    {
                        validateCmd.CommandType = CommandType.StoredProcedure;
                        validateCmd.Parameters.AddWithValue("@login_token", loginToken);
                        using (var reader = await validateCmd.ExecuteReaderAsync())
                        {
                            if (!await reader.ReadAsync())
                                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");
                            userId = reader.GetInt32(reader.GetOrdinal("user_id"));
                        }
                    }

                    // Attribute any later error to the account this token resolved to.
                    RequestContext.SetUser(userId, null);

                    // Verify the photo exists and the current user is the subject
                    using (var cmd = new SqlCommand(
                        "UPDATE cn_images SET image_visible = @visible WHERE image_id = @image_id AND user_id = @user_id AND connection_id IS NOT NULL AND subject_confirmed = 1", conn))
                    {
                        cmd.Parameters.AddWithValue("@visible", visible);
                        cmd.Parameters.AddWithValue("@image_id", imageId);
                        cmd.Parameters.AddWithValue("@user_id", userId);

                        int rows = await cmd.ExecuteNonQueryAsync();
                        if (rows == 0)
                            return ResponseWrapper<bool>.Fail(ErrorCodes.LinkNotFound, "Photo not found or you are not the subject.");
                    }

                    return ResponseWrapper<bool>.Success(true);
                }
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error setting LINK photo visibility.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Unexpected error setting photo visibility.");
            }
        }

        /// <summary>
        /// Recalculates karma for all users and returns any desync records.
        /// </summary>
        public async Task<ResponseWrapper<List<KarmaDesync>>> RecalculateKarmaAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<KarmaDesync>>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                var desyncs = new List<KarmaDesync>();
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_recalculate_karma", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.CommandTimeout = 120;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                desyncs.Add(new KarmaDesync
                                {
                                    UserId = reader.GetInt32(reader.GetOrdinal("UserId")),
                                    Name = reader.GetString(reader.GetOrdinal("Name")),
                                    StoredRanking = reader.GetInt32(reader.GetOrdinal("StoredRanking")),
                                    CalculatedRanking = reader.GetInt32(reader.GetOrdinal("CalculatedRanking")),
                                    Delta = reader.GetInt32(reader.GetOrdinal("Delta"))
                                });
                            }
                        }
                    }
                }
                return ResponseWrapper<List<KarmaDesync>>.Success(desyncs);
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<List<KarmaDesync>>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");
            }
            catch (SqlException ex) when (ex.Number == 400000)
            {
                return ResponseWrapper<List<KarmaDesync>>.Fail(ErrorCodes.AdminUnauthorized, "Admin access required.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error recalculating karma.");
                return ResponseWrapper<List<KarmaDesync>>.Fail(ex.HResult, "Unexpected error recalculating karma.");
            }
        }

        /// <summary>
        /// Migrates existing guarantor_user_id references to connection_id. Admin-only, idempotent.
        /// </summary>
        public async Task<ResponseWrapper<GuarantorMigrationResult>> MigrateGuarantorToLinkAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<GuarantorMigrationResult>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_migrate_guarantor_to_link", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.CommandTimeout = 120;
                        cmd.Parameters.AddWithValue("@login_token", loginToken);

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                var result = new GuarantorMigrationResult
                                {
                                    TotalImages = reader.GetInt32(reader.GetOrdinal("TotalImages")),
                                    Migrated = reader.GetInt32(reader.GetOrdinal("Migrated")),
                                    Orphaned = reader.GetInt32(reader.GetOrdinal("Orphaned")),
                                    AlreadyMigrated = reader.GetInt32(reader.GetOrdinal("AlreadyMigrated"))
                                };
                                return ResponseWrapper<GuarantorMigrationResult>.Success(result);
                            }
                        }
                    }
                }
                return ResponseWrapper<GuarantorMigrationResult>.Fail(ErrorCodes.UnknownError, "No result returned from migration.");
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<GuarantorMigrationResult>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");
            }
            catch (SqlException ex) when (ex.Number == 400000)
            {
                return ResponseWrapper<GuarantorMigrationResult>.Fail(ErrorCodes.AdminUnauthorized, "Admin access required.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error running guarantor migration.");
                return ResponseWrapper<GuarantorMigrationResult>.Fail(ex.HResult, "Unexpected error during migration.");
            }
        }

        /// <summary>Creates a user report (flag) for objectionable content.</summary>
        public async Task<ResponseWrapper<ReportResult>> ReportUserAsync(string loginToken, ReportRequest request)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<ReportResult>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_report_user", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@reported_user_id", request.ReportedUserId));
                        cmd.Parameters.Add(new SqlParameter("@report_type", request.ReportType));
                        cmd.Parameters.Add(new SqlParameter("@report_reason", request.ReportReason));
                        cmd.Parameters.Add(new SqlParameter("@report_detail", (object?)request.ReportDetail ?? DBNull.Value));
                        cmd.Parameters.Add(new SqlParameter("@reference_id", (object?)request.ReferenceId ?? DBNull.Value));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            if (await reader.ReadAsync())
                            {
                                int reportId = Convert.ToInt32(reader["report_id"]);
                                return ResponseWrapper<ReportResult>.Success(new ReportResult(reportId));
                            }
                        }
                    }
                }
                return ResponseWrapper<ReportResult>.Fail(ErrorCodes.DatabaseError, "Failed to create report.");
            }
            catch (SqlException ex) when (ex.Number == 100000)
            {
                return ResponseWrapper<ReportResult>.Fail(ErrorCodes.InvalidCredentials, "Invalid or expired login token.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.ReportSelfReport)
            {
                return ResponseWrapper<ReportResult>.Fail(ErrorCodes.ReportSelfReport, "You cannot report yourself.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error reporting user.");
                return ResponseWrapper<ReportResult>.Fail(ex.HResult, "Error creating report.");
            }
        }

        /// <summary>Gets all pending reports (admin only).</summary>
        public async Task<ResponseWrapper<List<PendingReport>>> GetPendingReportsAsync(string loginToken)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<PendingReport>>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                var reports = new List<PendingReport>();
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_get_pending_reports", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));

                        using (var reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                reports.Add(new PendingReport
                                {
                                    ReportId = reader.GetInt32(reader.GetOrdinal("report_id")),
                                    ReporterUserId = reader.GetInt32(reader.GetOrdinal("reporter_user_id")),
                                    ReporterName = reader.GetString(reader.GetOrdinal("reporter_name")),
                                    ReportedUserId = reader.GetInt32(reader.GetOrdinal("reported_user_id")),
                                    ReportedName = reader.GetString(reader.GetOrdinal("reported_name")),
                                    ReportType = reader.GetInt32(reader.GetOrdinal("report_type")),
                                    ReportReason = reader.GetInt32(reader.GetOrdinal("report_reason")),
                                    ReportDetail = reader.IsDBNull(reader.GetOrdinal("report_detail")) ? null : reader.GetString(reader.GetOrdinal("report_detail")),
                                    ReferenceId = reader.IsDBNull(reader.GetOrdinal("reference_id")) ? null : reader.GetInt32(reader.GetOrdinal("reference_id")),
                                    Status = reader.GetInt32(reader.GetOrdinal("status")),
                                    CreatedAt = reader.GetDateTime(reader.GetOrdinal("created_at"))
                                });
                            }
                        }
                    }
                }
                return ResponseWrapper<List<PendingReport>>.Success(reports);
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<List<PendingReport>>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error getting pending reports.");
                return ResponseWrapper<List<PendingReport>>.Fail(ex.HResult, "Error getting pending reports.");
            }
        }

        /// <summary>Resolves a report (admin only).</summary>
        public async Task<ResponseWrapper<bool>> ResolveReportAsync(string loginToken, int reportId, int status)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_resolve_report", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@report_id", reportId));
                        cmd.Parameters.Add(new SqlParameter("@status", status));
                        await cmd.ExecuteNonQueryAsync();
                    }
                }
                return ResponseWrapper<bool>.Success(true);
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error resolving report.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Error resolving report.");
            }
        }

        /// <summary>Sets a user's mute status: muted users cannot send messages (admin only).</summary>
        public async Task<ResponseWrapper<bool>> SetMuteStatusAsync(string loginToken, int targetUserId, bool isMuted)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<bool>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_set_mute_status", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@target_user_id", targetUserId));
                        cmd.Parameters.Add(new SqlParameter("@is_muted", isMuted));
                        await cmd.ExecuteNonQueryAsync();
                    }
                }
                return ResponseWrapper<bool>.Success(true);
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminProfileNotFound)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminProfileNotFound, "User not found.");
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminOperationFailed)
            {
                return ResponseWrapper<bool>.Fail(ErrorCodes.AdminOperationFailed, ex.Message);
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error setting mute status.");
                return ResponseWrapper<bool>.Fail(ex.HResult, "Error setting mute status.");
            }
        }
    }
}

