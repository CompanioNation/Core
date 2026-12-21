-- =============================================
-- LINK invite confirmation. Code-only confirmation works for non-members, but
-- it NEVER creates a session or a login token: login tokens are minted only by
-- the user-initiated login procedures (cn_login / cn_login_apple). Deleted
-- accounts can never be confirmed.
-- =============================================

CREATE PROCEDURE [dbo].[cn_confirm_link]
    @verification_code UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;
    BEGIN TRY
        BEGIN TRANSACTION;

        DECLARE @user1 INT;
        DECLARE @user2 INT;
        DECLARE @confirmed BIT;
        DECLARE @expires_at DATETIME;

        -- Look up the connection
        SELECT @user1 = user1, @user2 = user2, @confirmed = confirmed, @expires_at = expires_at
        FROM cn_connections
        WHERE verification_code = @verification_code;

        IF @user1 IS NULL
        BEGIN
            THROW 500007, 'Link invitation not found or expired', 1;
        END;

        DECLARE @u1 INT = CASE WHEN @user1 < @user2 THEN @user1 ELSE @user2 END;
        DECLARE @u2 INT = CASE WHEN @user1 < @user2 THEN @user2 ELSE @user1 END;
        DECLARE @lock_result INT, @lock_name NVARCHAR(255) = CONCAT('link:', @u1, ':', @u2);
        EXEC @lock_result = sys.sp_getapplock @Resource = @lock_name, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000;
        IF @lock_result < 0 THROW 50000, 'Unable to lock LINK pair', 1;

        -- Re-read after acquiring the pair lock; another confirmation may have completed.
        SET @user1 = NULL;
        SELECT @user1 = user1, @user2 = user2, @confirmed = confirmed, @expires_at = expires_at
        FROM cn_connections WHERE verification_code = @verification_code;
        IF @user1 IS NULL THROW 500007, 'Link invitation not found or expired', 1;

        -- Check if already confirmed
        IF @confirmed = 1 OR EXISTS (SELECT 1 FROM cn_connections
                                     WHERE user1 = @user2 AND user2 = @user1 AND confirmed = 1)
        BEGIN
            -- Return indication that it was already confirmed
            SELECT 'already_confirmed' AS status, (SELECT name FROM cn_users WHERE user_id = @user1) AS initiator_name;
            COMMIT TRANSACTION;
            RETURN;
        END;

        -- Neither party may be a deleted account. Lock both user rows so a concurrent
        -- deletion cannot slip between this check and the confirmation updates.
        IF NOT EXISTS (SELECT 1 FROM cn_users WITH (UPDLOCK, HOLDLOCK) WHERE user_id = @user1 AND is_deleted = 0)
           OR NOT EXISTS (SELECT 1 FROM cn_users WITH (UPDLOCK, HOLDLOCK) WHERE user_id = @user2 AND is_deleted = 0)
        BEGIN
            THROW 500007, 'Link invitation not found or expired', 1;
        END;

        -- Check expiry
        IF @expires_at IS NOT NULL AND @expires_at < GETUTCDATE()
        BEGIN
            THROW 500000, 'Link invitation has expired', 1;
        END;

        -- Confirm the link
        UPDATE cn_connections
        SET confirmed = 1
        WHERE verification_code = @verification_code;

        -- Apply +2 ranking to both users
        UPDATE cn_users
        SET ranking = ranking + 2
        WHERE user_id IN (@user1, @user2);

        -- Return success without creating or exposing a login token.
        SELECT
            'confirmed' AS status,
            (SELECT name FROM cn_users WHERE user_id = @user1) AS initiator_name;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH;
END
