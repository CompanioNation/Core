CREATE PROCEDURE cn_create_new_user
    @N int = 5,
    @T int = 10,
    @email nvarchar(1024),
    @password nvarchar(1024) = NULL,
    @password_hash nvarchar(512) = NULL,
    @password_hash_version int = NULL,
    @ip_address varchar(50),
    @oauth_login bit = 0,
    -- 1 when this call CREATED a brand-new account. 0 when an active account
    -- already exists (or no account was created).
    @is_new_account BIT = 0 OUTPUT
AS
BEGIN
    SET NOCOUNT ON;

    SET @email = LTRIM(RTRIM(@email));
    IF @email IS NULL OR @email = N'' OR LEN(@email) > 255 OR @email LIKE N'%.invalid'
    BEGIN
        ;THROW 50001, 'Invalid email format.', 1;
    END;

    -- Any existing row with this email blocks reuse. The email column's UNIQUE
    -- constraint is the real backstop; this check returns a clean error instead of
    -- a raw key violation. Deleted accounts hold a tombstone address (.<id>.invalid),
    -- so their original address is free for a brand-new account. Legacy soft-deleted
    -- rows are migrated by a one-time script, never handled here.
    IF EXISTS (SELECT 1 FROM cn_users WHERE email = @email)
    BEGIN
        ;THROW 100005, 'An account with this email address already exists.', 1;
    END

    -- Check if the IP address has created more than N accounts within the last T minutes
    IF (SELECT COUNT(*) FROM cn_users WHERE ip_address = @ip_address AND date_created > DATEADD(MINUTE, -@T, GETUTCDATE())) >= @N
    BEGIN
        ;THROW 100004, 'Too many accounts created from this IP address. Please try again later.', 1;
    END

    -- Insert the new user into the cn_users table
    INSERT INTO cn_users (email, password, password_hash, password_hash_version, ip_address, oauth_login)
    VALUES (@email, @password, @password_hash, @password_hash_version, @ip_address, @oauth_login);

    -- Set the initial group id to match the user id, so that the user exists in his own little island until verified by someone else
    UPDATE cn_users SET group_id = SCOPE_IDENTITY() WHERE user_id = SCOPE_IDENTITY();

    SET @is_new_account = 1;

    IF @oauth_login = 0 
    BEGIN
        -- Return the verification code first so older callers using ExecuteScalar keep
        -- working, then the new account id for callers that need it. OAUTH creation comes
        -- from cn_login, which returns the user data instead.
        SELECT [verification_code], user_id FROM cn_users WHERE user_id = SCOPE_IDENTITY();
    END;

END;
