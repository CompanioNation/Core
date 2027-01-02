CREATE PROCEDURE [dbo].[cn_browse_provinces]
    @country_code NVARCHAR(2)
AS
BEGIN
    SET NOCOUNT ON;

    -- Every region that has cities is listed, including regions with no companions yet
    -- (profile_count = 0), so every city page stays reachable from the browse hierarchy.
    SELECT 
        c.admin1_code,
        ISNULL(a.name, c.admin1_code) AS admin1_name,
        COUNT(DISTINCT u.user_id) AS profile_count
    FROM cn_geonames_cities c
    LEFT JOIN cn_geonames_admin1 a ON a.country_code = c.country_code AND a.admin1_code = c.admin1_code
    LEFT JOIN cn_users u
        ON u.geonameid = c.geonameid
       AND u.searchable = 1
       AND u.is_deleted = 0
       AND u.name <> ''
       AND EXISTS (
           SELECT 1 FROM cn_images i
           WHERE i.user_id = u.user_id AND i.image_visible = 1
       )
    WHERE c.country_code = @country_code
      AND c.admin1_code IS NOT NULL
    GROUP BY c.admin1_code, a.name
    ORDER BY ISNULL(a.name, c.admin1_code);
END
