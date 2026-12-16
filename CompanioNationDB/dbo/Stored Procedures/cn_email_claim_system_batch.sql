-- =============================================
-- Claims additional due SYSTEM emails for the same recipient as one already-claimed
-- email, so the daemon can send them combined in a SINGLE summary message instead of
-- one email each.
--
-- Same visibility-timeout contract as cn_email_claim: the rows stay status 0 and their
-- next_attempt_at is pushed forward by @lease_seconds. The already-claimed first email
-- is invisible here because its next_attempt_at is already in the future. A claim
-- deliberately does NOT count an attempt.
-- =============================================
CREATE PROCEDURE [dbo].[cn_email_claim_system_batch]
	@recipient     NVARCHAR(255),
	@lease_seconds INT = 120,
	@max_count     INT = 19
AS
BEGIN
	SET NOCOUNT ON;

	IF @lease_seconds IS NULL OR @lease_seconds < 30
		SET @lease_seconds = 30;

	IF @max_count IS NULL OR @max_count < 1
		SET @max_count = 1;

	IF @max_count > 99
		SET @max_count = 99;

	DECLARE @now DATETIME = GETUTCDATE();

	;WITH next_emails AS (
		SELECT TOP (@max_count) *
		FROM cn_email_queue WITH (UPDLOCK, ROWLOCK, READPAST)
		WHERE status = 0
		  AND message_kind = 1
		  AND recipient = @recipient
		  AND next_attempt_at <= @now
		ORDER BY next_attempt_at, email_id
	)
	UPDATE next_emails
	SET next_attempt_at = DATEADD(SECOND, @lease_seconds, @now)
	OUTPUT inserted.email_id,
		   inserted.recipient,
		   inserted.subject,
		   inserted.body_text,
		   inserted.body_html,
		   inserted.headers,
		   inserted.attempt_count,
		   inserted.next_attempt_at,
		   inserted.message_kind,
		   inserted.date_created;
END;
