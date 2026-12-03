using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Weather.Data.Migrations
{
    /// <inheritdoc />
    public partial class TileFormatV2 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // New tile format: lead minutes instead of hours, fixed time blocks. Old tiles
            // cannot be converted in SQL, so the table is recreated and its runs must be loaded again.
            // Changes to the table itself:
            //  * no foreign keys: deleting a run would otherwise scan every partition (no index starts with
            //    run_id), and each COPY row paid two key checks. The ingester owns these ids.
            //  * one partition per day of reference_time (monthly partitions are too big to drop at world scale).
            //  * lz4 set on every partition explicitly rather than relying on the server's default_toast_compression.
            migrationBuilder.Sql(@"
DROP TABLE IF EXISTS tile;
DROP FUNCTION IF EXISTS ensure_tile_partition(timestamptz);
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

-- Creates the daily partition for a timestamp if it does not exist yet (called by the ingester).
CREATE FUNCTION ensure_tile_partition(t timestamptz) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    d date := (t AT TIME ZONE 'UTC')::date;
    name text := format('tile_%s', to_char(d, 'YYYYMMDD'));
BEGIN
    IF to_regclass(name) IS NULL THEN
        EXECUTE format('CREATE TABLE %I PARTITION OF tile FOR VALUES FROM (%L) TO (%L)',
                       name, d::timestamp AT TIME ZONE 'UTC', (d + 1)::timestamp AT TIME ZONE 'UTC');
        EXECUTE format('ALTER TABLE %I ALTER COLUMN data SET COMPRESSION lz4', name);
    END IF;
END $$;");

            migrationBuilder.DropColumn(
                name: "active",
                table: "coverage");

            migrationBuilder.DropColumn(
                name: "lead_hours",
                table: "bench_tile");

            migrationBuilder.AddColumn<int[]>(
                name: "lead_minutes",
                table: "bench_tile",
                type: "integer[]",
                nullable: false,
                defaultValue: new int[0]);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Back to the Initial layout. Tiles in the new format cannot be converted, so they are dropped.
            migrationBuilder.Sql(@"
DROP TABLE IF EXISTS tile;
DROP FUNCTION IF EXISTS ensure_tile_partition(timestamptz);
DELETE FROM ingested_file;
DELETE FROM model_run;
TRUNCATE bench_tile;

CREATE TABLE tile (
    reference_time timestamptz NOT NULL,
    run_id         integer     NOT NULL REFERENCES model_run(id) ON DELETE CASCADE,
    parameter_id   smallint    NOT NULL REFERENCES parameter(id),
    block          smallint    NOT NULL,
    tile_y         smallint    NOT NULL,
    tile_x         smallint    NOT NULL,
    lead_hours     smallint[]  NOT NULL,
    level_count    smallint    NOT NULL,
    scale          real        NOT NULL,
    ""offset""     real        NOT NULL,
    data           bytea       NOT NULL,
    PRIMARY KEY (reference_time, run_id, parameter_id, block, tile_y, tile_x)
) PARTITION BY RANGE (reference_time);
ALTER TABLE tile ALTER COLUMN data SET COMPRESSION lz4;

CREATE FUNCTION ensure_tile_partition(t timestamptz) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    m date := date_trunc('month', t AT TIME ZONE 'UTC')::date;
    name text := format('tile_%s', to_char(m, 'YYYY_MM'));
BEGIN
    EXECUTE format('CREATE TABLE IF NOT EXISTS %I PARTITION OF tile FOR VALUES FROM (%L) TO (%L)',
                   name, m::timestamp AT TIME ZONE 'UTC', (m + interval '1 month')::timestamp AT TIME ZONE 'UTC');
END $$;");

            migrationBuilder.DropColumn(
                name: "lead_minutes",
                table: "bench_tile");

            migrationBuilder.AddColumn<bool>(
                name: "active",
                table: "coverage",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<short[]>(
                name: "lead_hours",
                table: "bench_tile",
                type: "smallint[]",
                nullable: false,
                defaultValue: new short[0]);

            migrationBuilder.UpdateData(
                table: "coverage",
                keyColumn: "id",
                keyValue: (short)1,
                column: "active",
                value: true);

            migrationBuilder.UpdateData(
                table: "coverage",
                keyColumn: "id",
                keyValue: (short)2,
                column: "active",
                value: true);
        }
    }
}
