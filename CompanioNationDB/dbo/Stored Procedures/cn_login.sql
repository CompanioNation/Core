-- =============================================
-- Single universal login path.
-- Password verification happens in C# (PBKDF2) before this procedure is called
-- for password logins; the caller passes the verified @user_id so a deleted and
-- recreated account with the same email can never receive the old account's
-- session. OAuth logins create a brand-new account here when no active account
-- exists. Deleted accounts are never reactivated.
-- =============================================
CREATE PROCEDURE [dbo].[cn_login]
	@email NVARCHAR(1024),
	@ip_address VARCHAR(50),
	@oauth_login BIT = 0,
	@user_id INT = NULL,
	-- 1 when this call CREATED a brand-new account. 0 for an ordinary login to
	-- an existing active account.
	@is_new_account BIT = 0 OUTPUT
AS
BEGIN
	SET NOCOUNT ON;
	SET @email = LTRIM(RTRIM(@email));

	IF @user_id IS NOT NULL
	BEGIN
		-- Password login: the verified account id must still be the active row
		-- with this email. If it was deleted (or replaced) in the meantime, fail.
		IF NOT EXISTS (SELECT 1 FROM cn_users WHERE user_id = @user_id AND email = @email AND is_deleted = 0)
		BEGIN
			;THROW 100000, 'Invalid Credentials', 1;
		END
	END
	ELSE
	BEGIN
		SELECT @user_id = user_id
		FROM cn_users
		WHERE email = @email AND is_deleted = 0;

		IF @user_id IS NULL
		BEGIN
			IF @oauth_login = 1
			BEGIN
				DECLARE @created BIT = 0;

				EXEC cn_create_new_user
					@email = @email,
					@password = NULL,
					@ip_address = @ip_address,
					@oauth_login = 1,
					@is_new_account = @created OUTPUT;

				SET @user_id = (SELECT user_id FROM cn_users WHERE email = @email AND is_deleted = 0);
				SET @is_new_account = @created;
			END
			ELSE
			BEGIN
				;THROW 100000, 'Invalid Credentials', 1;
			END
		END
	END

	DECLARE @guid UNIQUEIDENTIFIER = CAST(CRYPT_GEN_RANDOM(16) AS UNIQUEIDENTIFIER);

	-- A fresh login invalidates any prior session on another device, so clear
	-- push_token; the newly logged-in device re-uploads its own token via
	-- cn_update_push_token as soon as its client resubscribes. OAuth logins are
	-- always email-verified.
	UPDATE cn_users
	SET login_token   = @guid,
		failed_logins = 0,
		last_login    = GETUTCDATE(),
		last_login_ip = @ip_address,
		push_token    = '',
		verified      = CASE WHEN @oauth_login = 1 THEN 1 ELSE verified END
	WHERE user_id = @user_id
	  AND is_deleted = 0;

	IF @@ROWCOUNT = 0
	BEGIN;
		;THROW 100000, 'Invalid Credentials', 1;
	END

	-- Return the user details
	EXEC cn_get_user @user_id
END

