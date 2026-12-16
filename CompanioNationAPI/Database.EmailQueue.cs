using CompanioNation.Shared;
using Microsoft.Data.SqlClient;
using System.Data;

namespace CompanioNationAPI
{
    /// <summary>One queued outbound email, already fully rendered and ready to send.</summary>
    public sealed class QueuedEmail
    {
        public long EmailId { get; set; }
        public string Recipient { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public string BodyText { get; set; } = string.Empty;
        public string? BodyHtml { get; set; }
        public string? Headers { get; set; }

        /// <summary>User-facing or internal system/operational alert.</summary>
        public EmailMessageKind MessageKind { get; set; }
        public DateTime DateCreated { get; set; }

        /// <summary>Attempts already completed before this claimed one.</summary>
        public int AttemptCount { get; set; }
        public DateTime ClaimUntil { get; set; }
    }

    /// <summary>
    /// The durable email queue. Four operations, one per step of an email's life:
    /// enqueue it, claim the next due one, record the attempt's outcome, and purge old
    /// rows. Everything else about email (rendering, opt-out, provider) lives elsewhere.
    /// </summary>
    public partial class Database
    {
        /// <summary>
        /// The build version that introduced the email <c>message_kind</c> column and its
        /// queue/admin procedures. Used for the expand-only rollout gate: a build newer than
        /// the deployed schema enqueues without the tag (rows default to UserFacing, the old
        /// behaviour) and refuses the admin queue method softly with DatabaseUpdateInProgress.
        /// </summary>
        public const string MessageKindMinimumSchemaVersion = "26.12.15.23";

        /// <summary>
        /// Adds one fully rendered email to the queue. This is the only database work a
        /// request thread does for an email; the daemon does the sending. The new row id is
        /// deliberately not returned — no caller uses it.
        /// </summary>
        public async Task EnqueueEmailAsync(string recipient, string subject, string bodyText, string? bodyHtml, string? headersJson, EmailMessageKind kind = EmailMessageKind.UserFacing)
        {
            using (var conn = new SqlConnection(_connectionString))
            {
                await conn.OpenAsync();
                using (var cmd = new SqlCommand("cn_email_enqueue", conn))
                {
                    cmd.CommandType = CommandType.StoredProcedure;
                    cmd.Parameters.AddWithValue("@recipient", recipient.Trim());
                    cmd.Parameters.AddWithValue("@subject", subject);
                    cmd.Parameters.AddWithValue("@body_text", bodyText);
                    cmd.Parameters.AddWithValue("@body_html", (object?)bodyHtml ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("@headers", (object?)headersJson ?? DBNull.Value);

                    // Expand-only rollout: the deployed cn_email_enqueue may not accept
                    // @message_kind until this build's DACPAC lands. Until the schema is at
                    // least the introducing version, enqueue without the tag.
                    if (ClientVersion.IsOlderThan(DatabaseUpdateState.CurrentVersion, MessageKindMinimumSchemaVersion))
                    {
                        // Self-heal like RequiresDatabaseUpdate: an instance that missed the
                        // "update complete" signal still holds a stale cached stamp, so re-read
                        // cn_db_version once and refresh before deciding to omit the tag.
                        try
                        {
                            DatabaseUpdateState.SetCurrentVersion(await GetDbSchemaVersionAsync());
                        }
                        catch (Exception)
                        {
                            // Keep the stale cached value and enqueue untagged (UserFacing) — the old behaviour.
                        }
                    }

                    if (!ClientVersion.IsOlderThan(DatabaseUpdateState.CurrentVersion, MessageKindMinimumSchemaVersion))
                        cmd.Parameters.AddWithValue("@message_kind", (byte)kind);

                    await cmd.ExecuteNonQueryAsync();
                }
            }
        }

        /// <summary>
        /// Claims the next due email, or returns null when the queue is idle. The claim
        /// reserves the row for <paramref name="leaseSeconds"/>; if this process dies
        /// mid-send the row becomes due again on its own once that window passes.
        /// </summary>
        public async Task<QueuedEmail?> ClaimEmailAsync(int leaseSeconds, CancellationToken cancellationToken = default)
        {
            using (var conn = new SqlConnection(_connectionString))
            {
                await conn.OpenAsync(cancellationToken);
                using (var cmd = new SqlCommand("cn_email_claim", conn))
                {
                    cmd.CommandType = CommandType.StoredProcedure;
                    cmd.Parameters.AddWithValue("@lease_seconds", leaseSeconds);

                    using (SqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken))
                    {
                        if (!await reader.ReadAsync(cancellationToken))
                        {
                            return null;
                        }

                        return ReadQueuedEmail(reader);
                    }
                }
            }
        }

        /// <summary>
        /// Claims up to <paramref name="maxCount"/> additional due SYSTEM emails for the same
        /// recipient so the daemon can send them combined in one summary message. Same
        /// visibility-timeout contract as <see cref="ClaimEmailAsync"/>.
        /// </summary>
        public async Task<List<QueuedEmail>> ClaimSystemEmailBatchAsync(string recipient, int leaseSeconds, int maxCount, CancellationToken cancellationToken = default)
        {
            var emails = new List<QueuedEmail>();
            if (maxCount < 1)
                return emails;

            using (var conn = new SqlConnection(_connectionString))
            {
                await conn.OpenAsync(cancellationToken);
                using (var cmd = new SqlCommand("cn_email_claim_system_batch", conn))
                {
                    cmd.CommandType = CommandType.StoredProcedure;
                    cmd.Parameters.AddWithValue("@recipient", recipient);
                    cmd.Parameters.AddWithValue("@lease_seconds", leaseSeconds);
                    cmd.Parameters.AddWithValue("@max_count", maxCount);

                    using (SqlDataReader reader = await cmd.ExecuteReaderAsync(cancellationToken))
                    {
                        while (await reader.ReadAsync(cancellationToken))
                        {
                            emails.Add(ReadQueuedEmail(reader));
                        }
                    }
                }
            }

            return emails;
        }

        private static QueuedEmail ReadQueuedEmail(SqlDataReader reader)
        {
            return new QueuedEmail
            {
                EmailId = reader.GetInt64(reader.GetOrdinal("email_id")),
                Recipient = reader.GetString(reader.GetOrdinal("recipient")),
                Subject = reader.GetString(reader.GetOrdinal("subject")),
                BodyText = reader.GetString(reader.GetOrdinal("body_text")),
                BodyHtml = reader.IsDBNull(reader.GetOrdinal("body_html")) ? null : reader.GetString(reader.GetOrdinal("body_html")),
                Headers = reader.IsDBNull(reader.GetOrdinal("headers")) ? null : reader.GetString(reader.GetOrdinal("headers")),
                MessageKind = TryGetOrdinal(reader, "message_kind", out int kindOrdinal) && !reader.IsDBNull(kindOrdinal)
                    ? (EmailMessageKind)Convert.ToInt32(reader.GetValue(kindOrdinal))
                    : EmailMessageKind.UserFacing,
                DateCreated = TryGetOrdinal(reader, "date_created", out int createdOrdinal) && !reader.IsDBNull(createdOrdinal)
                    ? reader.GetDateTime(createdOrdinal)
                    : DateTime.UtcNow,
                AttemptCount = reader.GetInt32(reader.GetOrdinal("attempt_count")),
                ClaimUntil = reader.GetDateTime(reader.GetOrdinal("next_attempt_at"))
            };
        }

        /// <summary>
        /// Records an outcome only if this claim is still current. Returns null for a
        /// stale claim, true for dead-letter, and false for a send or scheduled retry.
        /// </summary>
        public async Task<bool?> CompleteEmailAsync(long emailId, DateTime claimUntil, bool sent, string? error, CancellationToken cancellationToken = default)
        {
            if (error is not null && error.Length > 512)
            {
                error = error.Substring(0, 512);
            }

            using (var conn = new SqlConnection(_connectionString))
            {
                await conn.OpenAsync(cancellationToken);
                using (var cmd = new SqlCommand("cn_email_complete", conn))
                {
                    cmd.CommandType = CommandType.StoredProcedure;
                    cmd.Parameters.AddWithValue("@email_id", emailId);
                    cmd.Parameters.Add("@claim_until", SqlDbType.DateTime).Value = claimUntil;
                    cmd.Parameters.AddWithValue("@sent", sent);
                    cmd.Parameters.AddWithValue("@error", (object?)error ?? DBNull.Value);

                    object? result = await cmd.ExecuteScalarAsync(cancellationToken);
                    if (result is null or DBNull)
                        throw new InvalidOperationException("Email completion returned no result.");
                    int status = Convert.ToInt32(result);
                    return status switch { -1 => null, 0 => false, 1 => true, _ => throw new InvalidOperationException($"Unexpected email completion result: {status}.") };
                }
            }
        }

        /// <summary>
        /// Lists recent outbound email queue rows for the admin Email Queue view, newest
        /// first. Admin-only (enforced by <c>cn_admin_get_email_queue</c>).
        /// </summary>
        public async Task<ResponseWrapper<List<QueuedEmailInfo>>> AdminGetEmailQueueAsync(string loginToken, int? kind, int? status, int limit, long? beforeEmailId)
        {
            if (string.IsNullOrWhiteSpace(loginToken) || !Guid.TryParse(loginToken, out _))
                return ResponseWrapper<List<QueuedEmailInfo>>.Fail(ErrorCodes.InvalidCredentials, "Login token expired.");

            try
            {
                using (var conn = new SqlConnection(_connectionString))
                {
                    await conn.OpenAsync();
                    using (var cmd = new SqlCommand("cn_admin_get_email_queue", conn))
                    {
                        cmd.CommandType = CommandType.StoredProcedure;
                        cmd.Parameters.Add(new SqlParameter("@login_token", loginToken));
                        cmd.Parameters.Add(new SqlParameter("@kind", SqlDbType.TinyInt) { Value = (object?)kind ?? DBNull.Value });
                        cmd.Parameters.Add(new SqlParameter("@status", SqlDbType.TinyInt) { Value = (object?)status ?? DBNull.Value });
                        cmd.Parameters.Add(new SqlParameter("@limit", SqlDbType.Int) { Value = limit });
                        cmd.Parameters.Add(new SqlParameter("@before_email_id", SqlDbType.BigInt) { Value = (object?)beforeEmailId ?? DBNull.Value });

                        var items = new List<QueuedEmailInfo>();
                        using (SqlDataReader reader = await cmd.ExecuteReaderAsync())
                        {
                            while (await reader.ReadAsync())
                            {
                                items.Add(new QueuedEmailInfo
                                {
                                    EmailId = reader.GetInt64(reader.GetOrdinal("email_id")),
                                    Recipient = reader.GetString(reader.GetOrdinal("recipient")),
                                    Subject = reader.GetString(reader.GetOrdinal("subject")),
                                    Kind = (EmailMessageKind)Convert.ToInt32(reader.GetValue(reader.GetOrdinal("message_kind"))),
                                    Status = (EmailQueueStatus)Convert.ToInt32(reader.GetValue(reader.GetOrdinal("status"))),
                                    AttemptCount = reader.GetInt32(reader.GetOrdinal("attempt_count")),
                                    LastError = reader.IsDBNull(reader.GetOrdinal("last_error")) ? null : reader.GetString(reader.GetOrdinal("last_error")),
                                    DateCreated = reader.GetDateTime(reader.GetOrdinal("date_created")),
                                    DateSent = reader.IsDBNull(reader.GetOrdinal("date_sent")) ? null : reader.GetDateTime(reader.GetOrdinal("date_sent")),
                                    NextAttemptAt = reader.GetDateTime(reader.GetOrdinal("next_attempt_at")),
                                    BodyText = reader.GetString(reader.GetOrdinal("body_text")),
                                    HasHtml = Convert.ToInt32(reader.GetValue(reader.GetOrdinal("has_html"))) != 0
                                });
                            }
                        }

                        return ResponseWrapper<List<QueuedEmailInfo>>.Success(items);
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == ErrorCodes.AdminUnauthorized)
            {
                return ResponseWrapper<List<QueuedEmailInfo>>.Fail(ErrorCodes.AdminUnauthorized, "Unauthorized. Admin access required.");
            }
            catch (Exception ex)
            {
                ErrorLog.LogErrorException(ex, "Error listing the email queue for the admin view.");
                return ResponseWrapper<List<QueuedEmailInfo>>.Fail(ErrorCodes.DatabaseError, "Error loading the email queue.");
            }
        }

        /// <summary>
        /// Retention: deletes resolved queue rows older than the given windows. Pending
        /// rows are never touched, so a purge can never lose mail. Returns the row count.
        /// </summary>
        public async Task<int> PurgeEmailQueueAsync(int sentRetentionDays, int deadLetterRetentionDays, CancellationToken cancellationToken = default)
        {
            using (var conn = new SqlConnection(_connectionString))
            {
                await conn.OpenAsync(cancellationToken);
                using (var cmd = new SqlCommand("cn_email_purge", conn))
                {
                    cmd.CommandType = CommandType.StoredProcedure;
                    cmd.Parameters.AddWithValue("@sent_days", sentRetentionDays);
                    cmd.Parameters.AddWithValue("@dead_letter_days", deadLetterRetentionDays);

                    object? result = await cmd.ExecuteScalarAsync(cancellationToken);
                    return result is null or DBNull ? 0 : Convert.ToInt32(result);
                }
            }
        }
    }
}
