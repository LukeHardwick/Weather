using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Weather.Benchmarks.Migrations
{
    /// <inheritdoc />
    public partial class BenchTileValidTime : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "pk_bench_tile",
                table: "bench_tile");

            migrationBuilder.DropColumn(
                name: "run_id",
                table: "bench_tile");

            migrationBuilder.RenameColumn(
                name: "lead_minutes",
                table: "bench_tile",
                newName: "coverage_id");

            migrationBuilder.AddColumn<DateTime>(
                name: "valid_time",
                table: "bench_tile",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddPrimaryKey(
                name: "pk_bench_tile",
                table: "bench_tile",
                columns: new[] { "coverage_id", "parameter_id", "valid_time", "tile_y", "tile_x" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropPrimaryKey(
                name: "pk_bench_tile",
                table: "bench_tile");

            migrationBuilder.DropColumn(
                name: "valid_time",
                table: "bench_tile");

            migrationBuilder.RenameColumn(
                name: "coverage_id",
                table: "bench_tile",
                newName: "lead_minutes");

            migrationBuilder.AddColumn<int>(
                name: "run_id",
                table: "bench_tile",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddPrimaryKey(
                name: "pk_bench_tile",
                table: "bench_tile",
                columns: new[] { "run_id", "parameter_id", "lead_minutes", "tile_y", "tile_x", "reference_time" });
        }
    }
}
