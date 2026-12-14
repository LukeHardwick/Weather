using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Weather.Data.Migrations
{
    /// <inheritdoc />
    public partial class SwitchToValidTimeAndStaticTiles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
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

            migrationBuilder.CreateIndex(
                name: "ix_static_tile_parameter_id",
                table: "static_tile",
                column: "parameter_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "static_tile");
        }
    }
}
