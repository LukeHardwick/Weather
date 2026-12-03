using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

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
                    lead_hours = table.Column<short[]>(type: "smallint[]", nullable: false),
                    level_count = table.Column<short>(type: "smallint", nullable: false),
                    scale = table.Column<float>(type: "real", nullable: false),
                    offset = table.Column<float>(type: "real", nullable: false),
                    data = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bench_tile", x => new { x.reference_time, x.run_id, x.parameter_id, x.block, x.tile_y, x.tile_x });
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
                    max_lon = table.Column<double>(type: "double precision", nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false)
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
                    read_ms = table.Column<int>(type: "integer", nullable: false),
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
                columns: new[] { "id", "active", "dataset_id", "max_lat", "max_lon", "min_lat", "min_lon", "name" },
                values: new object[] { (short)1, true, (short)1, 43.0, -32.0, 17.0, -64.0, "MissionLand" });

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

            // Partitioned tile table (not expressible in EF Core migrations). One partition per month of
            // reference_time; old data is removed by dropping a partition instead of DELETE + VACUUM.
            migrationBuilder.Sql(@"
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

-- Creates the monthly partition for a timestamp if it does not exist yet (called by the ingester).
CREATE OR REPLACE FUNCTION ensure_tile_partition(t timestamptz) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    m date := date_trunc('month', t AT TIME ZONE 'UTC')::date;
    name text := format('tile_%s', to_char(m, 'YYYY_MM'));
BEGIN
    EXECUTE format('CREATE TABLE IF NOT EXISTS %I PARTITION OF tile FOR VALUES FROM (%L) TO (%L)',
                   name, m::timestamp AT TIME ZONE 'UTC', (m + interval '1 month')::timestamp AT TIME ZONE 'UTC');
END $$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE IF EXISTS tile; DROP FUNCTION IF EXISTS ensure_tile_partition(timestamptz);");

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
