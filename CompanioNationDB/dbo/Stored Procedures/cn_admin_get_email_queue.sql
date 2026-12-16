-- =============================================
-- Lists outbound email queue rows for the admin Email Queue view, newest first.
--
-- Every individual queued message is visible here, including system emails that the
-- daemon sent combined into a single summary message (each row is marked Sent).
--
-- @kind            NULL = all, 0 = UserFacing, 1 = System
-- @status          NULL = all, 0 = Pending, 1 = Sent, 2 = DeadLettered
-- @before_email_id Pagination cursor: return rows with email_id < this value
-- =============================================
CREATE PROCEDURE [dbo].[cn_admin_get_email_queue]
	@login_token     UNIQUEIDENTIFIER,
	@kind            TINYINT = NULL,
	@status          TINYINT = NULL,
	@limit           INT = 100,
	@before_email_id BIGINT = NULL
AS
BEGIN
	SET NOCOUNT ON;

	-- Validate admin
	DECLARE @user_id INT;
	SELECT @user_id = user_id FROM cn_users WHERE login_token = @login_token AND is_administrator = 1;
	IF @user_id IS NULL
	BEGIN; THROW 400000, 'Unauthorized', 1; END;

	IF @limit IS NULL OR @limit < 1
		SET @limit = 100;

	IF @limit > 200
		SET @limit = 200;

	SELECT TOP (@limit)
		   email_id,
		   recipient,
		   subject,
		   message_kind,
		   status,
		   attempt_count,
		   last_error,
		   date_created,
		   date_sent,
		   next_attempt_at,
		   body_text,
		   CASE WHEN body_html IS NULL THEN 0 ELSE 1 END AS has_html
	FROM cn_email_queue
	WHERE (@kind IS NULL OR message_kind = @kind)
	  AND (@status IS NULL OR status = @status)
	  AND (@before_email_id IS NULL OR email_id < @before_email_id)
	ORDER BY email_id DESC;
END;
