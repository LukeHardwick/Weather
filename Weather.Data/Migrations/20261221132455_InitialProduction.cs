using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Weather.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialProduction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "grid",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    code = table.Column<string>(type: "text", nullable: false),
                    coordinate_reference_system = table.Column<string>(type: "text", nullable: false),
                    longitude_count = table.Column<int>(type: "integer", nullable: false),
                    latitude_count = table.Column<int>(type: "integer", nullable: false),
                    origin_longitude = table.Column<double>(type: "double precision", nullable: false),
                    origin_latitude = table.Column<double>(type: "double precision", nullable: false),
                    longitude_step = table.Column<double>(type: "double precision", nullable: false),
                    latitude_step = table.Column<double>(type: "double precision", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_grid", x => x.id);
                    table.CheckConstraint("ck_grid", "longitude_count > 0 AND latitude_count > 0 AND longitude_step > 0 AND latitude_step > 0");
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
                        name: "fk_dataset_grids_grid_id",
                        column: x => x.grid_id,
                        principalTable: "grid",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "tile_scheme",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    grid_id = table.Column<short>(type: "smallint", nullable: false),
                    tile_width = table.Column<int>(type: "integer", nullable: false),
                    tile_height = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tile_scheme", x => x.id);
                    table.CheckConstraint("ck_tile_scheme", "tile_width = 32 AND tile_height = 32");
                    table.ForeignKey(
                        name: "fk_tile_scheme_grid_grid_id",
                        column: x => x.grid_id,
                        principalTable: "grid",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "coverage",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    dataset_id = table.Column<short>(type: "smallint", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    min_latitude = table.Column<double>(type: "double precision", nullable: false),
                    max_latitude = table.Column<double>(type: "double precision", nullable: false),
                    min_longitude = table.Column<double>(type: "double precision", nullable: false),
                    max_longitude = table.Column<double>(type: "double precision", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_coverage", x => x.id);
                    table.UniqueConstraint("ak_coverage_dataset_id_id", x => new { x.dataset_id, x.id });
                    table.CheckConstraint("ck_coverage", "min_latitude >= -90 AND max_latitude <= 90 AND min_latitude <= max_latitude AND min_longitude >= -180 AND max_longitude <= 180 AND min_longitude <= max_longitude");
                    table.ForeignKey(
                        name: "fk_coverage_datasets_dataset_id",
                        column: x => x.dataset_id,
                        principalTable: "dataset",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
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
                    levels = table.Column<float[]>(type: "real[]", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_parameter", x => x.id);
                    table.UniqueConstraint("ak_parameters_dataset_id_id", x => new { x.dataset_id, x.id });
                    table.CheckConstraint("ck_parameter", "(level_type = 'single' AND cardinality(levels) = 0) OR (level_type IN ('pressure','height') AND cardinality(levels) > 0)");
                    table.ForeignKey(
                        name: "fk_parameter_dataset_dataset_id",
                        column: x => x.dataset_id,
                        principalTable: "dataset",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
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
                    table.UniqueConstraint("ak_model_runs_dataset_id_reference_time_coverage_id", x => new { x.dataset_id, x.reference_time, x.coverage_id });
                    table.CheckConstraint("ck_model_run", "max_lead_hours >= 0 AND status IN ('loading','partial','complete','failed')");
                    table.ForeignKey(
                        name: "fk_model_run_coverage_dataset_id_coverage_id",
                        columns: x => new { x.dataset_id, x.coverage_id },
                        principalTable: "coverage",
                        principalColumns: new[] { "dataset_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_model_run_dataset_dataset_id",
                        column: x => x.dataset_id,
                        principalTable: "dataset",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "static_tile",
                columns: table => new
                {
                    coverage_id = table.Column<short>(type: "smallint", nullable: false),
                    parameter_id = table.Column<short>(type: "smallint", nullable: false),
                    tile_y = table.Column<short>(type: "smallint", nullable: false),
                    tile_x = table.Column<short>(type: "smallint", nullable: false),
                    level_count = table.Column<short>(type: "smallint", nullable: false),
                    reference_time = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    data = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_static_tile", x => new { x.coverage_id, x.parameter_id, x.tile_y, x.tile_x });
                    table.CheckConstraint("ck_static_tile", "tile_x >= 0 AND tile_y >= 0 AND level_count > 0 AND octet_length(data) IN (2056 * level_count, 4096 * level_count)");
                    table.ForeignKey(
                        name: "fk_static_tile_coverage_coverage_id",
                        column: x => x.coverage_id,
                        principalTable: "coverage",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_static_tile_parameter_parameter_id",
                        column: x => x.parameter_id,
                        principalTable: "parameter",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "expected_file",
                columns: table => new
                {
                    run_id = table.Column<int>(type: "integer", nullable: false),
                    file_name = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_expected_file", x => new { x.run_id, x.file_name });
                    table.ForeignKey(
                        name: "fk_expected_file_model_runs_run_id",
                        column: x => x.run_id,
                        principalTable: "model_run",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "field_availability",
                columns: table => new
                {
                    coverage_id = table.Column<short>(type: "smallint", nullable: false),
                    parameter_id = table.Column<short>(type: "smallint", nullable: false),
                    valid_time = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    interval_start = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    interval_end = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    dataset_id = table.Column<short>(type: "smallint", nullable: false),
                    reference_time = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    source_sha256 = table.Column<string>(type: "text", nullable: false),
                    level_count = table.Column<short>(type: "smallint", nullable: false),
                    tile_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_field_availability", x => new { x.coverage_id, x.parameter_id, x.valid_time });
                    table.CheckConstraint("ck_field_availability_metadata", "tile_count > 0 AND level_count > 0 AND source_sha256 ~ '^[0-9A-F]{64}$'");
                    table.CheckConstraint("ck_field_time", "valid_time >= reference_time AND (\n    (interval_start IS NULL AND interval_end IS NULL) OR\n    (interval_start IS NOT NULL AND interval_end IS NOT NULL AND\n     interval_start >= reference_time AND interval_start < interval_end AND interval_end = valid_time))");
                    table.ForeignKey(
                        name: "fk_field_availability_model_runs_dataset_id_reference_time_cov",
                        columns: x => new { x.dataset_id, x.reference_time, x.coverage_id },
                        principalTable: "model_run",
                        principalColumns: new[] { "dataset_id", "reference_time", "coverage_id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_field_availability_parameters_dataset_id_parameter_id",
                        columns: x => new { x.dataset_id, x.parameter_id },
                        principalTable: "parameter",
                        principalColumns: new[] { "dataset_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ingested_file",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    run_id = table.Column<int>(type: "integer", nullable: false),
                    file_name = table.Column<string>(type: "text", nullable: false),
                    source_sha256 = table.Column<string>(type: "text", nullable: true),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    error = table.Column<string>(type: "text", nullable: true),
                    processed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ingested_file", x => x.id);
                    table.CheckConstraint("ck_ingested_file", "size_bytes >= 0 AND ((status = 'failed' AND error IS NOT NULL AND source_sha256 IS NULL) OR (status IN ('ok','superseded') AND error IS NULL AND source_sha256 IS NOT NULL AND source_sha256 ~ '^[0-9A-F]{64}$'))");
                    table.ForeignKey(
                        name: "fk_ingested_file_model_runs_run_id",
                        column: x => x.run_id,
                        principalTable: "model_run",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "static_availability",
                columns: table => new
                {
                    coverage_id = table.Column<short>(type: "smallint", nullable: false),
                    parameter_id = table.Column<short>(type: "smallint", nullable: false),
                    dataset_id = table.Column<short>(type: "smallint", nullable: false),
                    reference_time = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    source_sha256 = table.Column<string>(type: "text", nullable: false),
                    level_count = table.Column<short>(type: "smallint", nullable: false),
                    tile_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_static_availability", x => new { x.coverage_id, x.parameter_id });
                    table.CheckConstraint("ck_static_availability_metadata", "tile_count > 0 AND level_count > 0 AND source_sha256 ~ '^[0-9A-F]{64}$'");
                    table.ForeignKey(
                        name: "fk_static_availability_model_runs_dataset_id_reference_time_co",
                        columns: x => new { x.dataset_id, x.reference_time, x.coverage_id },
                        principalTable: "model_run",
                        principalColumns: new[] { "dataset_id", "reference_time", "coverage_id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_static_availability_parameters_dataset_id_parameter_id",
                        columns: x => new { x.dataset_id, x.parameter_id },
                        principalTable: "parameter",
                        principalColumns: new[] { "dataset_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "grid",
                columns: new[] { "id", "code", "coordinate_reference_system", "latitude_count", "latitude_step", "longitude_count", "longitude_step", "origin_latitude", "origin_longitude" },
                values: new object[] { (short)1, "metoffice-global-10km", "EPSG:4326", 1920, 0.09375, 2560, 0.140625, -89.953125, -179.9296875 });

            migrationBuilder.InsertData(
                table: "dataset",
                columns: new[] { "id", "code", "grid_id", "licence", "name", "provider", "source_uri" },
                values: new object[] { (short)1, "global-deterministic-10km", (short)1, "CC BY-SA 4.0 (British Crown copyright, the Met Office)", "Met Office Global Deterministic 10km", "Met Office", "s3://met-office-atmospheric-model-data/global-deterministic-10km/" });

            migrationBuilder.InsertData(
                table: "tile_scheme",
                columns: new[] { "id", "grid_id", "tile_height", "tile_width" },
                values: new object[] { (short)1, (short)1, 32, 32 });

            migrationBuilder.InsertData(
                table: "coverage",
                columns: new[] { "id", "dataset_id", "max_latitude", "max_longitude", "min_latitude", "min_longitude", "name" },
                values: new object[,]
                {
                    { (short)1, (short)1, 43.0, -32.0, 17.0, -64.0, "MissionLand" },
                    { (short)2, (short)1, 90.0, 180.0, -90.0, -180.0, "World" }
                });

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
                name: "ix_field_availability_dataset_id_parameter_id",
                table: "field_availability",
                columns: new[] { "dataset_id", "parameter_id" });

            migrationBuilder.CreateIndex(
                name: "ix_field_availability_dataset_id_reference_time_coverage_id",
                table: "field_availability",
                columns: new[] { "dataset_id", "reference_time", "coverage_id" });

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
                name: "ix_model_run_coverage_id",
                table: "model_run",
                column: "coverage_id");

            migrationBuilder.CreateIndex(
                name: "ix_model_run_dataset_id_coverage_id",
                table: "model_run",
                columns: new[] { "dataset_id", "coverage_id" });

            migrationBuilder.CreateIndex(
                name: "ix_parameter_dataset_id_code",
                table: "parameter",
                columns: new[] { "dataset_id", "code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_static_availability_dataset_id_parameter_id",
                table: "static_availability",
                columns: new[] { "dataset_id", "parameter_id" });

            migrationBuilder.CreateIndex(
                name: "ix_static_availability_dataset_id_reference_time_coverage_id",
                table: "static_availability",
                columns: new[] { "dataset_id", "reference_time", "coverage_id" });

            migrationBuilder.CreateIndex(
                name: "ix_static_tile_parameter_id",
                table: "static_tile",
                column: "parameter_id");

            migrationBuilder.CreateIndex(
                name: "ix_tile_scheme_grid_id",
                table: "tile_scheme",
                column: "grid_id");

            // EF excludes the partitioned parent. Keep these codec checks aligned with static_tile.
            migrationBuilder.Sql("""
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
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION ensure_tile_partition(timestamptz); DROP TABLE tile;");

            migrationBuilder.DropTable(
                name: "expected_file");

            migrationBuilder.DropTable(
                name: "field_availability");

            migrationBuilder.DropTable(
                name: "ingested_file");

            migrationBuilder.DropTable(
                name: "static_availability");

            migrationBuilder.DropTable(
                name: "static_tile");

            migrationBuilder.DropTable(
                name: "tile_scheme");

            migrationBuilder.DropTable(
                name: "model_run");

            migrationBuilder.DropTable(
                name: "parameter");

            migrationBuilder.DropTable(
                name: "coverage");

            migrationBuilder.DropTable(
                name: "dataset");

            migrationBuilder.DropTable(
                name: "grid");
        }
    }
}
