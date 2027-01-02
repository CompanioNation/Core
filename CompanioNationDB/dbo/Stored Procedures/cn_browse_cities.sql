CREATE PROCEDURE [dbo].[cn_browse_cities]
    @country_code NVARCHAR(2),
    @admin1_code NVARCHAR(20)
AS
BEGIN
    SET NOCOUNT ON;

    -- Every city in the region is listed, including cities with no companions yet (profile_count = 0),
    -- so the city page's nearby-companions fallback is reachable from the browse hierarchy.
    SELECT 
        c.geonameid,
        c.name AS city_name,
        COUNT(DISTINCT u.user_id) AS profile_count
    FROM cn_geonames_cities c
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
      AND c.admin1_code = @admin1_code
    GROUP BY c.geonameid, c.name, c.population
    ORDER BY COUNT(DISTINCT u.user_id) DESC, c.population DESC, c.name;
END
