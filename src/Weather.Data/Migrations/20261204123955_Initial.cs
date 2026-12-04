using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Weather.Data.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "bench_tile",
                columns: table => new
                {
                    reference_time = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    run_id = table.Column<int>(type: "integer", nullable: false),
                    parameter_id = table.Column<short>(type: "smallint", nullable: false),
                    block = table.Column<short>(type: "smallint", nullable: false),
                    tile_y = table.Column<short>(type: "smallint", nullable: false),
                    tile_x = table.Column<short>(type: "smallint", nullable: false),
                    lead_minutes = table.Column<int[]>(type: "integer[]", nullable: false),
                    level_count = table.Column<short>(type: "smallint", nullable: false),
                    data = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bench_tile", x => new { x.run_id, x.parameter_id, x.block, x.tile_y, x.tile_x, x.reference_time });
                });

            migrationBuilder.CreateTable(
                name: "bench_value",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    run_id = table.Column<int>(type: "integer", nullable: false),
                    parameter_id = table.Column<short>(type: "smallint", nullable: false),
                    lead_hour = table.Column<short>(type: "smallint", nullable: false),
                    cell_i = table.Column<short>(type: "smallint", nullable: false),
                    cell_j = table.Column<short>(type: "smallint", nullable: false),
                    value = table.Column<float>(type: "real", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bench_value", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "coverage",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    dataset_id = table.Column<short>(type: "smallint", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    min_lat = table.Column<double>(type: "double precision", nullable: false),
                    max_lat = table.Column<double>(type: "double precision", nullable: false),
                    min_lon = table.Column<double>(type: "double precision", nullable: false),
                    max_lon = table.Column<double>(type: "double precision", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_coverage", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "grid",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    code = table.Column<string>(type: "text", nullable: false),
                    crs = table.Column<string>(type: "text", nullable: false),
                    nx = table.Column<int>(type: "integer", nullable: false),
                    ny = table.Column<int>(type: "integer", nullable: false),
                    lon0 = table.Column<double>(type: "double precision", nullable: false),
                    lat0 = table.Column<double>(type: "double precision", nullable: false),
                    d_lon = table.Column<double>(type: "double precision", nullable: false),
                    d_lat = table.Column<double>(type: "double precision", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_grid", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "ingested_file",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    run_id = table.Column<int>(type: "integer", nullable: false),
                    file_name = table.Column<string>(type: "text", nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    error = table.Column<string>(type: "text", nullable: true),
                    processed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ingested_file", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "model_run",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    dataset_id = table.Column<short>(type: "smallint", nullable: false),
                    reference_time = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    coverage_id = table.Column<short>(type: "smallint", nullable: false),
                    max_lead_hours = table.Column<int>(type: "integer", nullable: false),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_model_run", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "parameter",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    dataset_id = table.Column<short>(type: "smallint", nullable: false),
                    code = table.Column<string>(type: "text", nullable: false),
                    variable_name = table.Column<string>(type: "text", nullable: false),
                    standard_name = table.Column<string>(type: "text", nullable: true),
                    units = table.Column<string>(type: "text", nullable: false),
                    cell_methods = table.Column<string>(type: "text", nullable: true),
                    level_type = table.Column<string>(type: "text", nullable: false),
                    levels = table.Column<float[]>(type: "real[]", nullable: false),
                    is_derived = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_parameter", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "tile_scheme",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    grid_id = table.Column<short>(type: "smallint", nullable: false),
                    tile_nx = table.Column<int>(type: "integer", nullable: false),
                    tile_ny = table.Column<int>(type: "integer", nullable: false),
                    block_steps = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tile_scheme", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "dataset",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    code = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    provider = table.Column<string>(type: "text", nullable: false),
                    licence = table.Column<string>(type: "text", nullable: false),
                    source_uri = table.Column<string>(type: "text", nullable: false),
                    grid_id = table.Column<short>(type: "smallint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dataset", x => x.id);
                    table.ForeignKey(
                        name: "fk_dataset_grid_grid_id",
                        column: x => x.grid_id,
                        principalTable: "grid",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "coverage",
                columns: new[] { "id", "dataset_id", "max_lat", "max_lon", "min_lat", "min_lon", "name" },
                values: new object[,]
                {
                    { (short)1, (short)1, 43.0, -32.0, 17.0, -64.0, "MissionLand" },
                    { (short)2, (short)1, 90.0, 180.0, -90.0, -180.0, "World" }
                });

            migrationBuilder.InsertData(
                table: "grid",
                columns: new[] { "id", "code", "crs", "d_lat", "d_lon", "lat0", "lon0", "nx", "ny" },
                values: new object[] { (short)1, "metoffice-global-10km", "EPSG:4326", 0.09375, 0.140625, -89.953125, -179.9296875, 2560, 1920 });

            migrationBuilder.InsertData(
                table: "tile_scheme",
                columns: new[] { "id", "block_steps", "grid_id", "tile_nx", "tile_ny" },
                values: new object[] { (short)1, 6, (short)1, 16, 16 });

            migrationBuilder.InsertData(
                table: "dataset",
                columns: new[] { "id", "code", "grid_id", "licence", "name", "provider", "source_uri" },
                values: new object[] { (short)1, "global-deterministic-10km", (short)1, "CC BY-SA 4.0 (British Crown copyright, the Met Office)", "Met Office Global Deterministic 10km", "Met Office", "s3://met-office-atmospheric-model-data/global-deterministic-10km/" });

            migrationBuilder.CreateIndex(
                name: "ix_bench_value_run_id_parameter_id_lead_hour_cell_i_cell_j",
                table: "bench_value",
                columns: new[] { "run_id", "parameter_id", "lead_hour", "cell_i", "cell_j" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_coverage_dataset_id_name",
                table: "coverage",
                columns: new[] { "dataset_id", "name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_dataset_code",
                table: "dataset",
                column: "code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_dataset_grid_id",
                table: "dataset",
                column: "grid_id");

            migrationBuilder.CreateIndex(
                name: "ix_grid_code",
                table: "grid",
                column: "code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_ingested_file_run_id_file_name",
                table: "ingested_file",
                columns: new[] { "run_id", "file_name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_model_run_dataset_id_reference_time_coverage_id",
                table: "model_run",
                columns: new[] { "dataset_id", "reference_time", "coverage_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_parameter_dataset_id_code",
                table: "parameter",
                columns: new[] { "dataset_id", "code" },
                unique: true);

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

            migrationBuilder.DropTable(
                name: "bench_tile");

            migrationBuilder.DropTable(
                name: "bench_value");

            migrationBuilder.DropTable(
                name: "coverage");

            migrationBuilder.DropTable(
                name: "dataset");

            migrationBuilder.DropTable(
                name: "ingested_file");

            migrationBuilder.DropTable(
                name: "model_run");

            migrationBuilder.DropTable(
                name: "parameter");

            migrationBuilder.DropTable(
                name: "tile_scheme");

            migrationBuilder.DropTable(
                name: "grid");
        }
    }
}
