SET NOCOUNT ON;

IF OBJECT_ID(N'dbo.cn_users', N'U') IS NOT NULL
BEGIN
    DECLARE @max_user_id INT = (SELECT ISNULL(MAX(user_id), 0) FROM dbo.cn_users);
    DECLARE @current_identity INT = ISNULL(IDENT_CURRENT('dbo.cn_users'), 0);

    -- Keep existing legacy IDs untouched; only lift the next generated ID above
    -- the reserved 0-1000 range when no user has already crossed it. Reseed to
    -- 1001 (not 1000) so the next generated ID is 1001, outside the reserved range.
    IF @max_user_id < 1001 AND @current_identity < 1001
    BEGIN
        DBCC CHECKIDENT ('dbo.cn_users', RESEED, 1001) WITH NO_INFOMSGS;
    END
END
