using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Weather.Data.Migrations
{
    /// <inheritdoc />
    public partial class RepartitionTileByValidTime : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // PostgreSQL-specific DDL not expressible declaratively in EF Core migrations:
            //  * LZ4 TOAST compression on static_tile.data and tile.data
            //  * range-partitioned tile table keyed by (coverage_id, parameter_id, valid_time, tile_y, tile_x)
            //    with reference_time kept as provenance (newer reference_time wins on overlap)
            //  * daily partitions by UTC day of valid_time so each tile_YYYYMMDD holds exactly 00:00Z..23:00Z
            //  * clears run bookkeeping because the recreated tile table starts empty
            migrationBuilder.Sql(@"
ALTER TABLE static_tile ALTER COLUMN data SET COMPRESSION lz4;

DELETE FROM ingested_file;
DELETE FROM model_run;
DROP TABLE IF EXISTS tile;

CREATE TABLE tile (
    valid_time     timestamptz NOT NULL,
    reference_time timestamptz NOT NULL,
    coverage_id    smallint    NOT NULL,
    parameter_id   smallint    NOT NULL,
    tile_y         smallint    NOT NULL,
    tile_x         smallint    NOT NULL,
    level_count    smallint    NOT NULL,
    data           bytea       NOT NULL,
    PRIMARY KEY (coverage_id, parameter_id, valid_time, tile_y, tile_x)
) PARTITION BY RANGE (valid_time);
ALTER TABLE tile ALTER COLUMN data SET COMPRESSION lz4;

-- Creates the daily valid_time partition for a timestamp if it does not exist yet (called by the ingester).
-- Uses a dedicated advisory lock namespace (2) separate from ingest run locks (1).
CREATE OR REPLACE FUNCTION ensure_tile_partition(t timestamptz) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    d date := (t AT TIME ZONE 'UTC')::date;
    name text := format('tile_%s', to_char(d, 'YYYYMMDD'));
BEGIN
    IF to_regclass(name) IS NOT NULL THEN
        RETURN;
    END IF;

    PERFORM pg_advisory_xact_lock(2, hashtext('tile_partition'));
    IF NOT EXISTS (SELECT FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                   WHERE c.relname = name AND n.nspname = current_schema()) THEN
        EXECUTE format('CREATE TABLE IF NOT EXISTS %I PARTITION OF tile FOR VALUES FROM (%L) TO (%L)',
                       name, d::timestamp AT TIME ZONE 'UTC', (d + 1)::timestamp AT TIME ZONE 'UTC');
        EXECUTE format('ALTER TABLE %I ALTER COLUMN data SET COMPRESSION lz4', name);
    END IF;
END $$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DELETE FROM ingested_file;
DELETE FROM model_run;
DROP TABLE IF EXISTS tile;

CREATE TABLE tile (
    reference_time timestamptz NOT NULL,
    run_id         integer     NOT NULL,
    parameter_id   smallint    NOT NULL,
    lead_minutes   smallint    NOT NULL,
    tile_y         smallint    NOT NULL,
    tile_x         smallint    NOT NULL,
    level_count    smallint    NOT NULL,
    data           bytea       NOT NULL,
    PRIMARY KEY (run_id, parameter_id, lead_minutes, tile_y, tile_x, reference_time)
) PARTITION BY RANGE (reference_time);
ALTER TABLE tile ALTER COLUMN data SET COMPRESSION lz4;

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
END $$;");
        }
    }
}
