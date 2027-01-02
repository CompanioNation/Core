CREATE PROCEDURE [dbo].[cn_browse_countries]
AS
BEGIN
    SET NOCOUNT ON;

    -- Every country that has cities is listed, including countries with no companions yet
    -- (profile_count = 0), so every city page stays reachable from the browse hierarchy.
    SELECT 
        ct.ISO AS country_code,
        ct.Country AS country_name,
        ct.Continent AS continent_code,
        COUNT(DISTINCT u.user_id) AS profile_count
    FROM cn_geonames_cities c
    INNER JOIN cn_geonames_countries ct ON c.country_code = ct.ISO
    LEFT JOIN cn_users u
        ON u.geonameid = c.geonameid
       AND u.searchable = 1
       AND u.is_deleted = 0
       AND u.name <> ''
       AND EXISTS (
           SELECT 1 FROM cn_images i
           WHERE i.user_id = u.user_id AND i.image_visible = 1
       )
    GROUP BY ct.ISO, ct.Country, ct.Continent
    ORDER BY ct.Country;
END
