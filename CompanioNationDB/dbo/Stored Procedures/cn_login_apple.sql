-- =============================================
-- Apple Sign-In login path, keyed by the signed "sub" claim.
--
-- The id_token's "sub" claim is always present and cryptographically signed by
-- Apple, so it is the trustworthy identity anchor — even when the "email" claim
-- is absent from a response. Email is treated as profile data, not identity.
--
-- Two trust levels arrive through @email_is_trusted:
--   1 = email came from Apple's signed id_token  -> may link an existing account
--       and auto-verifies (mirrors the old cn_login OAuth behaviour).
--   0 = email came from the forgeable form_post  -> may ONLY create a brand-new
--       account; never looks up / attaches to an existing one, and never
--       auto-verifies. This is what makes the handoff safe: forging it can at
--       worst create an unverified email-squat account, never take one over.
--
-- Deleted accounts are never reactivated; only active rows match.
-- =============================================
CREATE PROCEDURE [dbo].[cn_login_apple]
	@apple_sub NVARCHAR(255),
	@email NVARCHAR(255) = NULL,
	@email_is_trusted BIT = 0,
	@ip_address VARCHAR(50),
	-- 1 when this call CREATED a brand-new account. 0 for an ordinary sign-in to
	-- an existing active account.
	@is_new_account BIT = 0 OUTPUT
AS
BEGIN
	SET NOCOUNT ON;

	DECLARE @user_id INT;

	-- 1) Resolve by the stable Apple subject identifier.
	SELECT TOP 1 @user_id = user_id
	FROM cn_users
	WHERE apple_sub = @apple_sub AND is_deleted = 0;

	-- 2) Only a TRUSTED email may claim an existing active account.
	IF @user_id IS NULL AND @email IS NOT NULL AND @email_is_trusted = 1
	BEGIN
		SELECT TOP 1 @user_id = user_id
		FROM cn_users
		WHERE email = @email AND is_deleted = 0;
	END

	-- 3) No active match -> create a fresh account. cn_create_new_user throws
	--    100005 if the email belongs to an active account, which is the safe
	--    behaviour for an untrusted email (never attach to someone else's).
	IF @user_id IS NULL
	BEGIN
		IF @email IS NULL
		BEGIN
			;THROW 100000, 'Apple sign-in did not provide an email address.', 1;
		END

		EXEC cn_create_new_user
			@email = @email,
			@password = NULL,
			@ip_address = @ip_address,
			@oauth_login = 1,
			@is_new_account = @is_new_account OUTPUT;

		SET @user_id = (SELECT TOP 1 user_id FROM cn_users WHERE email = @email AND is_deleted = 0);
	END

	-- 4) Bind the subject so future sign-ins resolve by it even if Apple omits the
	--    email claim. Never steal a subject already bound to a different account.
	IF NOT EXISTS (SELECT 1 FROM cn_users WHERE apple_sub = @apple_sub AND is_deleted = 0 AND user_id <> @user_id)
		UPDATE cn_users SET apple_sub = @apple_sub WHERE user_id = @user_id AND is_deleted = 0;

	-- 5) Issue a fresh session (mirrors cn_login). Only a trusted email auto-verifies.
	DECLARE @guid UNIQUEIDENTIFIER = CAST(CRYPT_GEN_RANDOM(16) AS UNIQUEIDENTIFIER);

	UPDATE cn_users
	SET login_token   = @guid,
		failed_logins = 0,
		last_login    = GETUTCDATE(),
		last_login_ip = @ip_address,
		push_token    = '',
		verified      = CASE WHEN @email_is_trusted = 1 THEN 1 ELSE verified END
	WHERE user_id = @user_id
	  AND is_deleted = 0;

	IF @@ROWCOUNT = 0
	BEGIN;
		;THROW 100000, 'Invalid Credentials', 1;
	END

	EXEC cn_get_user @user_id;
END
