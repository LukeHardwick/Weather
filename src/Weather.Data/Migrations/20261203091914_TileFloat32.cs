using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Weather.Data.Migrations
{
    /// <inheritdoc />
    public partial class TileFloat32 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Tiles now hold float32 values exactly as read (little-endian, 4 bytes each, in bytea) instead of
            // 16-bit codes with a per-tile scale and offset. Old tiles can't be converted back to the original
            // values, so the table is recreated and its runs must be loaded again. ensure_tile_partition is unchanged.
            // bytea rather than real[]: same size, 1.5-1.8x faster COPY and 3.6-7.8x faster reads (TileFormatBenchmarks).
            // tile_value and tile_values decode it in SQL.
            migrationBuilder.Sql(@"
DROP TABLE IF EXISTS tile;
DELETE FROM ingested_file;
DELETE FROM model_run;
TRUNCATE bench_tile;

CREATE TABLE tile (
    reference_time timestamptz NOT NULL,
    run_id         integer     NOT NULL,
    parameter_id   smallint    NOT NULL,
    block          smallint    NOT NULL,
    tile_y         smallint    NOT NULL,
    tile_x         smallint    NOT NULL,
    lead_minutes   integer[]   NOT NULL,
    level_count    smallint    NOT NULL,
    data           bytea       NOT NULL,
    PRIMARY KEY (reference_time, run_id, parameter_id, block, tile_y, tile_x)
) PARTITION BY RANGE (reference_time);
ALTER TABLE tile ALTER COLUMN data SET COMPRESSION lz4;

ALTER TABLE bench_tile DROP COLUMN scale, DROP COLUMN ""offset"";

-- One value from a tile's data; i is 0-based, ((lead_index * level_count + level) * 16 + y) * 16 + x.
-- substring() decompresses only as far as it needs, so this is cheap for a single value.
-- Exact: every float32 is exactly representable in float8. -0, subnormals, NaN and +-Infinity are kept.
CREATE FUNCTION tile_value(data bytea, i integer) RETURNS real
LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE AS $$
  SELECT CASE
           WHEN e = 255 AND m <> 0 THEN 'NaN'::real
           WHEN e = 255 THEN CASE WHEN s = 1 THEN '-Infinity'::real ELSE 'Infinity'::real END
           WHEN e = 0 AND m = 0 THEN CASE WHEN s = 1 THEN '-0'::real ELSE 0::real END
           WHEN e = 0 THEN ((1 - 2 * s) * m * 2.0::float8 ^ -149)::real
           ELSE ((1 - 2 * s) * (8388608 + m) * 2.0::float8 ^ (e - 150))::real
         END
  FROM (SELECT (b >> 31) & 1 AS s, (b >> 23) & 255 AS e, b & 8388607 AS m
        FROM (SELECT get_byte(v, 0)::bigint
                   | (get_byte(v, 1)::bigint << 8)
                   | (get_byte(v, 2)::bigint << 16)
                   | (get_byte(v, 3)::bigint << 24) AS b
              FROM (SELECT substring(data FROM 4 * i + 1 FOR 4) AS v) x) y) z
$$;
COMMENT ON FUNCTION tile_value(bytea, integer) IS 'Value i (0-based) of a tile''s little-endian float32 data.';

-- Every value of a tile, in [lead][level][y][x] order (array subscript = index + 1). About 20 ms for a
-- 37-level pressure tile. The tile is copied into d once: reading a stored (compressed) value byte by byte
-- would otherwise decompress the whole tile again on every read. For bulk work, TileData.Values in C# is faster.
CREATE FUNCTION tile_values(data bytea) RETURNS real[]
LANGUAGE plpgsql IMMUTABLE STRICT PARALLEL SAFE AS $$
DECLARE
    d bytea := data || ''::bytea;
    n integer := length(d) / 4;
    r real[] := array_fill(0::real, ARRAY[n]);
    b bigint; s integer; e integer; m integer;
BEGIN
    FOR i IN 0 .. n - 1 LOOP
        b := get_byte(d, 4 * i)::bigint | (get_byte(d, 4 * i + 1)::bigint << 8)
           | (get_byte(d, 4 * i + 2)::bigint << 16) | (get_byte(d, 4 * i + 3)::bigint << 24);
        s := (b >> 31) & 1; e := (b >> 23) & 255; m := b & 8388607;
        r[i + 1] := CASE
            WHEN e = 255 AND m <> 0 THEN 'NaN'::real
            WHEN e = 255 THEN CASE WHEN s = 1 THEN '-Infinity'::real ELSE 'Infinity'::real END
            WHEN e = 0 AND m = 0 THEN CASE WHEN s = 1 THEN '-0'::real ELSE 0::real END
            WHEN e = 0 THEN ((1 - 2 * s) * m * 2.0::float8 ^ -149)::real
            ELSE ((1 - 2 * s) * (8388608 + m) * 2.0::float8 ^ (e - 150))::real
        END;
    END LOOP;
    RETURN r;
END $$;
COMMENT ON FUNCTION tile_values(bytea) IS 'All values of a tile''s little-endian float32 data, as real[].';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Back to 16-bit tiles (TileFormatV2). float32 tiles aren't converted, so they are dropped.
            migrationBuilder.Sql(@"
DROP FUNCTION IF EXISTS tile_values(bytea);
DROP FUNCTION IF EXISTS tile_value(bytea, integer);
DROP TABLE IF EXISTS tile;
DELETE FROM ingested_file;
DELETE FROM model_run;
TRUNCATE bench_tile;

CREATE TABLE tile (
    reference_time timestamptz NOT NULL,
    run_id         integer     NOT NULL,
    parameter_id   smallint    NOT NULL,
    block          smallint    NOT NULL,
    tile_y         smallint    NOT NULL,
    tile_x         smallint    NOT NULL,
    lead_minutes   integer[]   NOT NULL,
    level_count    smallint    NOT NULL,
    scale          real        NOT NULL,
    ""offset""     real        NOT NULL,
    data           bytea       NOT NULL,
    PRIMARY KEY (reference_time, run_id, parameter_id, block, tile_y, tile_x)
) PARTITION BY RANGE (reference_time);
ALTER TABLE tile ALTER COLUMN data SET COMPRESSION lz4;

ALTER TABLE bench_tile ADD COLUMN scale real NOT NULL, ADD COLUMN ""offset"" real NOT NULL;");
        }
    }
}
