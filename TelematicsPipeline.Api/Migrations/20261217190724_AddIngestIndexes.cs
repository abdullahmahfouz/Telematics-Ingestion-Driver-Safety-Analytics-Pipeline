using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TelematicsPipeline.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddIngestIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_TelematicsRecords_DeviceId_Timestamp",
                table: "TelematicsRecords",
                columns: new[] { "DeviceId", "Timestamp" });

            migrationBuilder.CreateIndex(
                name: "IX_DeviceApiKeys_KeyHash",
                table: "DeviceApiKeys",
                column: "KeyHash",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TelematicsRecords_DeviceId_Timestamp",
                table: "TelematicsRecords");

            migrationBuilder.DropIndex(
                name: "IX_DeviceApiKeys_KeyHash",
                table: "DeviceApiKeys");
        }
    }
}
