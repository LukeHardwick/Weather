using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Weather.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddTilePartitioning : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Partitioned tile table (not expressible in EF Core migrations):
            //  * daily partitions by reference_time (old data removed by dropping partitions)
            //  * no foreign keys: deleting a run would otherwise scan every partition, and each COPY row paid key checks
            //  * PK starts with run_id (review item D10): inside a daily partition run_id determines reference_time, so
            //    block DELETEs and lookups by run use the leading prefix; readers still pass reference_time to prune partitions
            //  * exact little-endian float32 values in bytea with explicit lz4 compression per partition
            migrationBuilder.Sql(@"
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
    PRIMARY KEY (run_id, parameter_id, block, tile_y, tile_x, reference_time)
) PARTITION BY RANGE (reference_time);
ALTER TABLE tile ALTER COLUMN data SET COMPRESSION lz4;

-- Creates the daily partition for a timestamp if it does not exist yet (called by the ingester).
-- A transaction-scoped advisory lock serialises concurrent ingests on the same UTC day (review item B2);
-- the second check queries pg_class directly because to_regclass uses the session's catalog cache.
CREATE OR REPLACE FUNCTION ensure_tile_partition(t timestamptz) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    d date := (t AT TIME ZONE 'UTC')::date;
    name text := format('tile_%s', to_char(d, 'YYYYMMDD'));
BEGIN
    IF to_regclass(name) IS NOT NULL THEN
        RETURN;
    END IF;

    PERFORM pg_advisory_xact_lock(hashtext('tile_partition'));
    IF NOT EXISTS (SELECT FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                   WHERE c.relname = name AND n.nspname = current_schema()) THEN
        EXECUTE format('CREATE TABLE IF NOT EXISTS %I PARTITION OF tile FOR VALUES FROM (%L) TO (%L)',
                       name, d::timestamp AT TIME ZONE 'UTC', (d + 1)::timestamp AT TIME ZONE 'UTC');
        EXECUTE format('ALTER TABLE %I ALTER COLUMN data SET COMPRESSION lz4', name);
    END IF;
END $$;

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
            migrationBuilder.Sql(@"
DROP FUNCTION IF EXISTS tile_values(bytea);
DROP FUNCTION IF EXISTS tile_value(bytea, integer);
DROP FUNCTION IF EXISTS ensure_tile_partition(timestamptz);
DROP TABLE IF EXISTS tile;");
        }
    }
}
