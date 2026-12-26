-- =============================================
-- Returns every photo (image_id, image_guid, user_id) for admin bulk compliance
-- scanning. Gated on admin credentials so the client-reachable path can never
-- enumerate the whole image table without them.
-- =============================================
CREATE PROCEDURE [dbo].[cn_admin_get_all_photos]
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

	SELECT
		image_id,
		image_guid,
		user_id
	FROM cn_images
	ORDER BY image_id ASC;
END
GO
