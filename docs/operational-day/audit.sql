-- Run with search_path set to the isolated MissionLand benchmark schema.
-- Compare each valid time to the expected reference run, including absent hours.
WITH hours AS (
    SELECT h,
           timestamptz '2026-12-02 00:00Z' + h * interval '1 hour' AS valid_time,
           timestamptz '2026-12-02 00:00Z' + ((h - 1) / 6) * interval '6 hours' AS expected_ref,
           CASE WHEN h % 3 = 0 THEN 52 ELSE 50 END AS expected_fields
    FROM generate_series(1, 24) AS g(h)
), fields AS (
    SELECT valid_time, reference_time, parameter_id, tableoid::regclass AS partition_name,
           count(*) AS tiles, sum(level_count) * 1024 AS cells,
           count(*) FILTER (WHERE octet_length(data) = level_count * 4096) AS raw,
           count(*) FILTER (WHERE octet_length(data) = level_count * 2056) AS packed
    FROM tile
    WHERE coverage_id = 1
    GROUP BY valid_time, reference_time, parameter_id, tableoid
)
SELECT to_char(valid_time AT TIME ZONE 'UTC', 'YYYYMMDD"T"HH24MI"Z"') AS valid_time,
       to_char(reference_time AT TIME ZONE 'UTC', 'HH24') AS reference_hour,
       partition_name AS partition, count(parameter_id) AS fields,
       sum(tiles) AS tiles, sum(cells) AS values, sum(raw) AS raw, sum(packed) AS packed,
       coalesce(reference_time = expected_ref AND count(parameter_id) = expected_fields
           AND bool_and(tiles = 80 AND raw + packed = tiles)
           AND partition_name::text = to_char(valid_time AT TIME ZONE 'UTC', '"tile_"YYYYMMDD'),
           false) AS valid
FROM hours FULL JOIN fields USING (valid_time)
GROUP BY valid_time, reference_time, partition_name, expected_ref, expected_fields
ORDER BY 1;
