CREATE PROCEDURE [dbo].[cn_browse_nearby_profiles]
	@geonameid INT,
	@offset INT = 0,
	@page_size INT = 20
AS
BEGIN
	SET NOCOUNT ON;

	-- Origin city coordinates. When the city is unknown or has no coordinates the
	-- distance is NULL and the fallback degrades to ranking-only ordering.
	DECLARE @latitude DECIMAL(9,6);
	DECLARE @longitude DECIMAL(9,6);
	SELECT @latitude = c.latitude, @longitude = c.longitude
	FROM cn_geonames_cities c
	WHERE c.geonameid = @geonameid;

	-- Scale longitude so a degree of longitude is the same ground distance as a
	-- degree of latitude at the origin's latitude (same math as cn_get_nearest_city).
	DECLARE @longitude_scaling_factor DECIMAL(9,6) =
		CASE WHEN @latitude IS NULL
			 THEN NULL
			 ELSE 1 / COS(@latitude * PI() / 180.0)
		END;

	-- Materialize the nearby candidate set once so both the count and the page read
	-- the same rows (a CTE is only visible to the single statement that follows it).
	SELECT
			u.user_id,
			u.name,
			u.gender,
			u.description,
			u.ranking,
			u.seo_clicks,
			u.bday,
			c.name AS city_name,
			a.name AS admin1_name,
			ct.Country AS country_name,
			bs.badge_score,
			CASE
				WHEN @latitude IS NULL OR @longitude IS NULL
					 OR c.latitude IS NULL OR c.longitude IS NULL
					 OR @longitude_scaling_factor IS NULL
					THEN NULL
				ELSE (c.latitude - @latitude) * (c.latitude - @latitude)
					 + ((c.longitude - @longitude) / @longitude_scaling_factor)
					   * ((c.longitude - @longitude) / @longitude_scaling_factor)
			END AS distance_sq
	INTO #nearby
	FROM cn_users u
		INNER JOIN cn_geonames_cities c ON u.geonameid = c.geonameid
		LEFT JOIN cn_geonames_countries ct ON c.country_code = ct.ISO
		LEFT JOIN cn_geonames_admin1 a ON c.country_code = a.country_code AND c.admin1_code = a.admin1_code
		-- Signed badge contribution folded into the ranking score.
		CROSS APPLY (
			SELECT ISNULL(SUM(b.search_weight), 0) AS badge_score
			FROM cn_user_badges ub
			INNER JOIN cn_event_badges b ON b.badge_id = ub.badge_id
			WHERE ub.user_id = u.user_id AND b.is_active = 1
		) bs
		WHERE u.geonameid <> @geonameid
		  AND u.searchable = 1
		  AND u.is_deleted = 0
		  AND u.name <> ''
		  AND EXISTS (
			  SELECT 1 FROM cn_images i
			  WHERE i.user_id = u.user_id AND i.image_visible = 1
		  );
	-- Also return the origin city's name so an empty city page can show it instead of
	-- falling back to the raw geonameid (cn_browse_cities only lists cities with profiles).
	SELECT
		COUNT(*) AS total_count,
		(SELECT c.name FROM cn_geonames_cities c WHERE c.geonameid = @geonameid) AS origin_city_name
	FROM #nearby;

	SELECT
		n.user_id,
		n.name,
		n.gender,
		n.description,
		n.ranking,
		n.seo_clicks,
		n.bday,
		(
			SELECT TOP (1) image_guid
			FROM cn_images
			WHERE user_id = n.user_id AND image_visible = 1
			ORDER BY image_id DESC
		) AS thumbnail,
		COALESCE(n.city_name, '') AS city_name,
		COALESCE(n.admin1_name, '') AS admin1_name,
		COALESCE(n.country_name, '') AS country_name
	FROM #nearby n
	-- Deterministic per-city variation (SEO): empty cities clustered together would
	-- otherwise all fall back to the same nearest-20 companions, producing near-identical
	-- pages. Shuffle the candidate set with a seed derived from the origin city so each
	-- empty city shows a distinct, stable sample. The seed is the city id (not the page
	-- number), so ?page=N pagination stays consistent. Known-coordinate companions still
	-- lead; ranking/badge score then break any hash ties.
	ORDER BY
		CASE WHEN n.distance_sq IS NULL THEN 1 ELSE 0 END ASC,
		CHECKSUM(CAST(n.user_id AS INT), @geonameid) DESC,
		(n.ranking + n.seo_clicks + n.badge_score) DESC,
		n.user_id DESC
	OFFSET @offset ROWS FETCH NEXT @page_size ROWS ONLY;
END
