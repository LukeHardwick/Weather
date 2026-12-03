using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Weather.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddBenchPointLayout : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "bench_latitude",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false),
                    value = table.Column<float>(type: "real", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bench_latitude", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "bench_longitude",
                columns: table => new
                {
                    id = table.Column<short>(type: "smallint", nullable: false),
                    value = table.Column<float>(type: "real", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bench_longitude", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "bench_point",
                columns: table => new
                {
                    latitude_id = table.Column<short>(type: "smallint", nullable: false),
                    longitude_id = table.Column<short>(type: "smallint", nullable: false),
                    valid_time = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    wind_speed = table.Column<float>(type: "real", nullable: false),
                    wind_direction = table.Column<float>(type: "real", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_bench_point", x => new { x.latitude_id, x.longitude_id, x.valid_time });
                    table.ForeignKey(
                        name: "fk_bench_point_bench_latitude_latitude_id",
                        column: x => x.latitude_id,
                        principalTable: "bench_latitude",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_bench_point_bench_longitude_longitude_id",
                        column: x => x.longitude_id,
                        principalTable: "bench_longitude",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_bench_point_longitude_id",
                table: "bench_point",
                column: "longitude_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "bench_point");

            migrationBuilder.DropTable(
                name: "bench_latitude");

            migrationBuilder.DropTable(
                name: "bench_longitude");
        }
    }
}
