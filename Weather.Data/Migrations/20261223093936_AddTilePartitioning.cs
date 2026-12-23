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
            // Earlier installations ran this SQL as part of InitialProduction.
            // Leave their partition tree and data in place while EF records this migration.
            migrationBuilder.Sql("""
                DO $migration$
                BEGIN
                    IF pg_get_partkeydef(to_regclass(format('%I.tile', current_schema()))) = 'RANGE (valid_time)'
                       AND to_regprocedure(format('%I.ensure_tile_partition(timestamptz)', current_schema())) IS NOT NULL THEN
                        RETURN;
                    END IF;

                    ALTER TABLE static_tile ALTER COLUMN data SET COMPRESSION lz4;

                    CREATE TABLE tile (
                        valid_time timestamptz NOT NULL,
                        reference_time timestamptz NOT NULL,
                        coverage_id smallint NOT NULL,
                        parameter_id smallint NOT NULL,
                        tile_y smallint NOT NULL,
                        tile_x smallint NOT NULL,
                        level_count smallint NOT NULL,
                        data bytea COMPRESSION lz4 NOT NULL,
                        PRIMARY KEY (coverage_id, parameter_id, valid_time, tile_y, tile_x),
                        CONSTRAINT ck_tile CHECK (
                            valid_time >= reference_time AND tile_x >= 0 AND tile_y >= 0 AND level_count > 0
                            AND octet_length(data) IN (2056 * level_count, 4096 * level_count))
                    ) PARTITION BY RANGE (valid_time);

                    CREATE FUNCTION ensure_tile_partition(t timestamptz) RETURNS void LANGUAGE plpgsql AS $$
                    DECLARE
                        d date := (t AT TIME ZONE 'UTC')::date;
                        child text := format('tile_%s', to_char(d, 'YYYYMMDD'));
                    BEGIN
                        IF EXISTS (SELECT FROM pg_inherits WHERE inhparent = 'tile'::regclass
                                   AND inhrelid = to_regclass(child)) THEN
                            RETURN;
                        END IF;
                        -- Serialize parent DDL across coverages, then recheck in the new snapshot.
                        PERFORM pg_advisory_xact_lock(2, hashtext('tile_partition'));
                        IF NOT EXISTS (SELECT FROM pg_inherits WHERE inhparent = 'tile'::regclass
                                       AND inhrelid = to_regclass(child)) THEN
                            EXECUTE format('CREATE TABLE %I PARTITION OF tile FOR VALUES FROM (%L) TO (%L)',
                                child, d::timestamp AT TIME ZONE 'UTC', (d + 1)::timestamp AT TIME ZONE 'UTC');
                            EXECUTE format('ALTER TABLE %I ALTER COLUMN data SET COMPRESSION lz4', child);
                        END IF;
                    END $$;
                END $migration$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP FUNCTION ensure_tile_partition(timestamptz);
                DROP TABLE tile;
                ALTER TABLE static_tile ALTER COLUMN data SET COMPRESSION DEFAULT;
                """);
        }
    }
}
