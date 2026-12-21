CREATE PROCEDURE [dbo].[cn_delete_profile]
    @login_token UNIQUEIDENTIFIER,
    @target_user_id INT = NULL
AS
BEGIN
    SET NOCOUNT ON;
    BEGIN TRY
        BEGIN TRANSACTION;

        DECLARE @caller_user_id INT;
        DECLARE @caller_is_admin BIT;

        -- Validate login token and capture the caller's admin flag
        SELECT @caller_user_id = user_id, @caller_is_admin = is_administrator
        FROM cn_users
        WHERE login_token = @login_token;

        IF (@caller_user_id IS NULL)
        BEGIN;
            THROW 100000, 'Invalid Credentials', 1;
        END;

        DECLARE @target INT = COALESCE(@target_user_id, @caller_user_id);
        DECLARE @target_email NVARCHAR(512);

        -- A caller may delete their own account; anyone else requires admin.
        IF (@target != @caller_user_id AND @caller_is_admin = 0)
        BEGIN;
            THROW 400000, 'Unauthorized. Admin access required.', 1;
        END;

        -- Only an active account can be retired; lock the row so a concurrent
        -- delete/login cannot race the tombstone update.
        SELECT @target_email = email
        FROM cn_users WITH (UPDLOCK, HOLDLOCK)
        WHERE user_id = @target
          AND is_deleted = 0;

        IF @target_email IS NULL
        BEGIN;
            THROW 400001, 'Profile not found.', 1;
        END;

        -- Delete every photo whose subject is the target user (regardless of
        -- uploader). Deleted blob guids are collected and returned in a single
        -- result set for Azure cleanup by the caller. Photo karma is NOT
        -- reversed: the deleted user's ranking is moot, and a confirmed LINK
        -- photo must not dock the surviving linked user's ranking.
        DECLARE @deleted_guids TABLE (image_guid UNIQUEIDENTIFIER);

        INSERT INTO @deleted_guids (image_guid)
        SELECT image_guid
        FROM cn_images
        WHERE user_id = @target;

        DELETE FROM cn_images WHERE user_id = @target;

        -- Return every deleted blob guid in one result set.
        SELECT image_guid FROM @deleted_guids;

        -- Retire the row permanently: preserve its user_id and historical data
        -- (messages, connections, reviews, rankings, badges, advice), scrub
        -- credentials, and move the email to a reserved tombstone address.
        UPDATE cn_users
        SET email                         = @target_email + N'.' + CAST(@target AS NVARCHAR(10)) + N'.invalid',
            [name]                        = N'Deleted User',
            password                      = NULL,
            password_hash                 = NULL,
            password_hash_version         = NULL,
            is_administrator              = 0,
            login_token                   = NULL,
            description                   = N'',
            gender                        = 1,
            bday                          = NULL,
            geonameid                     = NULL,
            new_email                     = NULL,
            old_email                     = NULL,
            verification_code             = NULL,
            verification_code_timestamp   = NULL,
            push_token                    = N'',
            oauth_login                   = 0,
            failed_logins                 = 0,
            verified                      = 0,
            last_login_ip                 = NULL,
            subscription_expiry           = NULL,
            payment_system                = NULL,
            apple_original_transaction_id = NULL,
            apple_sub                     = NULL,
            google_purchase_token         = NULL,
            microsoft_transaction_id      = NULL,
            email_delivery_state          = 0,
            email_delivery_error          = NULL,
            email_delivery_timestamp      = NULL,
            searchable                    = 0,
            is_deleted                    = 1,
            last_login                    = GETUTCDATE()
        WHERE user_id = @target;

        COMMIT TRANSACTION;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
        THROW;
    END CATCH
END

