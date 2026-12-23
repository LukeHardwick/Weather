using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Weather.Data.Migrations
{
    /// <inheritdoc />
    public partial class VersionRunSchedule : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Freeze both tables before validation. EF wraps the checks and DDL in one transaction.
            migrationBuilder.Sql("""
                LOCK TABLE model_run, expected_file IN ACCESS EXCLUSIVE MODE;
                DO $$
                BEGIN
                    IF EXISTS (
                        SELECT r.id
                        FROM model_run r LEFT JOIN expected_file e ON e.run_id = r.id
                        GROUP BY r.id
                        HAVING count(e.file_name) <> 305
                            OR encode(sha256(convert_to(string_agg(substr(e.file_name, 15), chr(10)
                                ORDER BY substr(e.file_name, 15) COLLATE "C"), 'UTF8')), 'hex')
                                <> 'd43a8218cb47fd9fce1c8a41e8f2baeeea590298d16a9f3c985adb93921f5357'
                            OR bool_or(left(e.file_name, 14) <> to_char(
                                (r.reference_time AT TIME ZONE 'UTC') + make_interval(hours => substr(e.file_name, 18, 4)::int),
                                'YYYYMMDD"T"HH24MI"Z"'))
                            OR date_trunc('hour', r.reference_time AT TIME ZONE 'UTC') <> r.reference_time AT TIME ZONE 'UTC'
                            OR extract(hour FROM r.reference_time AT TIME ZONE 'UTC') NOT IN (0, 6, 12, 18)
                    ) THEN
                        RAISE EXCEPTION 'Stored expected filenames differ from schedule version 1';
                    END IF;
                END $$;
                ALTER TABLE model_run ADD COLUMN schedule_version integer NOT NULL DEFAULT 1;
                ALTER TABLE model_run ALTER COLUMN schedule_version DROP DEFAULT;
                DROP TABLE expected_file;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new System.NotSupportedException("Restore the pre-upgrade backup to recover the expectation rows.");
    }
}
