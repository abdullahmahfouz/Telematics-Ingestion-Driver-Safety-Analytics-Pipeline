using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TelematicsPipeline.Api.Migrations
{
    /// <inheritdoc />
    public partial class MakeReadingsUnique : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Retries used to be stored twice. Keep the first copy of each reading; the unique
            // index below can't be created while the others exist.
            migrationBuilder.Sql(
                """
                DELETE FROM "TelematicsRecords" later
                USING "TelematicsRecords" earlier
                WHERE later."DeviceId" = earlier."DeviceId"
                  AND later."Timestamp" = earlier."Timestamp"
                  AND later."Id" > earlier."Id";
                """);

            migrationBuilder.DropIndex(
                name: "IX_TelematicsRecords_DeviceId_Timestamp",
                table: "TelematicsRecords");

            migrationBuilder.CreateIndex(
                name: "IX_TelematicsRecords_DeviceId_Timestamp",
                table: "TelematicsRecords",
                columns: new[] { "DeviceId", "Timestamp" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TelematicsRecords_DeviceId_Timestamp",
                table: "TelematicsRecords");

            migrationBuilder.CreateIndex(
                name: "IX_TelematicsRecords_DeviceId_Timestamp",
                table: "TelematicsRecords",
                columns: new[] { "DeviceId", "Timestamp" });
        }
    }
}
