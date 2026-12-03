using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Weather.Data.Migrations
{
    /// <inheritdoc />
    public partial class TilePartitionLock : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Review item B2: two ingests on the same UTC day could both see no partition and both run CREATE TABLE;
            // the second failed with 42P07 and left its run "loading". A transaction-scoped advisory lock makes them
            // take turns, and the check runs again once the lock is held. That second check reads pg_class with a
            // query: to_regclass uses the session's catalog cache, which taking an advisory lock doesn't refresh, so
            // it would still miss a partition another session has just committed (PartitionTests caught this).
            migrationBuilder.Sql(@"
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

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
CREATE OR REPLACE FUNCTION ensure_tile_partition(t timestamptz) RETURNS void LANGUAGE plpgsql AS $$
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
        }
    }
}
