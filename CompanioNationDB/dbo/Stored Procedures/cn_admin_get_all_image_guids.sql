-- =============================================
-- Returns every image_guid for the admin orphan-image scan (blob vs database
-- comparison). Gated on admin credentials.
-- =============================================
CREATE PROCEDURE [dbo].[cn_admin_get_all_image_guids]
	@login_token UNIQUEIDENTIFIER
AS
BEGIN
	SET NOCOUNT ON;

	DECLARE @caller_user_id INT;
	SELECT @caller_user_id = user_id
	FROM cn_users
	WHERE login_token = @login_token AND is_administrator = 1;

	IF (@caller_user_id IS NULL)
	BEGIN;
		THROW 400000, 'Unauthorized. Admin access required.', 1;
	END;

	SELECT image_guid
	FROM cn_images;
END
GO
