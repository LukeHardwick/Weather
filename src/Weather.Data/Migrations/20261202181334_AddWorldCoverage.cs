using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Weather.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWorldCoverage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.InsertData(
                table: "coverage",
                columns: new[] { "id", "active", "dataset_id", "max_lat", "max_lon", "min_lat", "min_lon", "name" },
                values: new object[] { (short)2, true, (short)1, 90.0, 180.0, -90.0, -180.0, "World" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                table: "coverage",
                keyColumn: "id",
                keyValue: (short)2);
        }
    }
}
