-- =============================================
-- Sets whether a user may receive optional CompanioNation email.
-- Used by the unsubscribe deep link / Gmail one-click endpoint.
--
-- Both @user_id and @email are required and must identify the same active account:
-- a stale token from a deleted account can never affect a later account that reuses
-- the same email. A no-op for ids/addresses that match no user (must never error).
-- =============================================
CREATE PROCEDURE [dbo].[cn_set_email_enabled]
	@user_id        INT,
	@email          NVARCHAR(512),
	@emails_enabled BIT
AS
BEGIN
	SET NOCOUNT ON;

	IF @user_id IS NULL OR @email IS NULL OR LTRIM(RTRIM(@email)) = ''
		RETURN;

	UPDATE cn_users
	SET emails_enabled = @emails_enabled
	WHERE user_id = @user_id
	  AND email = LTRIM(RTRIM(@email))
	  AND is_deleted = 0;
END;
