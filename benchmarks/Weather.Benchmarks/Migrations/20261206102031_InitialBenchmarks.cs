using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Weather.Benchmarks.Migrations
{
    /// <inheritdoc />
    public partial class InitialBenchmarks : Migration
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

            migrationBuilder.CreateIndex(
                name: "ix_bench_value_run_id_parameter_id_lead_hour_latitude_index_lo",
                table: "bench_value",
                columns: new[] { "run_id", "parameter_id", "lead_hour", "latitude_index", "longitude_index" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "bench_tile");

            migrationBuilder.DropTable(
                name: "bench_value");
        }
    }
}
