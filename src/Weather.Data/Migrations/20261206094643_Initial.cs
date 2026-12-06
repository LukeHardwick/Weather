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
                    latitude_index = table.Column<short>(type: "smallint", nullable: false),
                    longitude_index = table.Column<short>(type: "smallint", nullable: false),
                    value = table.Column<float>(type: "real", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bench_value", x => x.id);
                });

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
                    tile_height = table.Column<int>(type: "integer", nullable: false),
                    block_hours = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tile_scheme", x => x.id);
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
                    table.ForeignKey(
                        name: "fk_model_run_coverage_coverage_id",
                        column: x => x.coverage_id,
                        principalTable: "coverage",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_model_run_dataset_dataset_id",
                        column: x => x.dataset_id,
                        principalTable: "dataset",
                        principalColumn: "id",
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
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    error = table.Column<string>(type: "text", nullable: true),
                    processed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ingested_file", x => x.id);
                    table.ForeignKey(
                        name: "fk_ingested_file_model_runs_run_id",
                        column: x => x.run_id,
                        principalTable: "model_run",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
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
                columns: new[] { "id", "block_hours", "grid_id", "tile_height", "tile_width" },
                values: new object[] { (short)1, 6, (short)1, 16, 16 });

            migrationBuilder.InsertData(
                table: "coverage",
                columns: new[] { "id", "dataset_id", "max_latitude", "max_longitude", "min_latitude", "min_longitude", "name" },
                values: new object[,]
                {
                    { (short)1, (short)1, 43.0, -32.0, 17.0, -64.0, "MissionLand" },
                    { (short)2, (short)1, 90.0, 180.0, -90.0, -180.0, "World" }
                });

            migrationBuilder.CreateIndex(
                name: "ix_bench_value_run_id_parameter_id_lead_hour_latitude_index_lo",
                table: "bench_value",
                columns: new[] { "run_id", "parameter_id", "lead_hour", "latitude_index", "longitude_index" },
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
                name: "ix_model_run_coverage_id",
                table: "model_run",
                column: "coverage_id");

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

            migrationBuilder.CreateIndex(
                name: "ix_tile_scheme_grid_id",
                table: "tile_scheme",
                column: "grid_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "bench_tile");

            migrationBuilder.DropTable(
                name: "bench_value");

            migrationBuilder.DropTable(
                name: "ingested_file");

            migrationBuilder.DropTable(
                name: "parameter");

            migrationBuilder.DropTable(
                name: "tile_scheme");

            migrationBuilder.DropTable(
                name: "model_run");

            migrationBuilder.DropTable(
                name: "coverage");

            migrationBuilder.DropTable(
                name: "dataset");

            migrationBuilder.DropTable(
                name: "grid");
        }
    }
}
