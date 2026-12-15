using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicPlatform.API.Migrations
{
    /// <inheritdoc />
    public partial class AddBulkImportItemsAndLicensing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ImportJobs_DiscoveredSongs_DiscoveredSongId",
                table: "ImportJobs");

            migrationBuilder.AddColumn<bool>(
                name: "IsPublished",
                table: "Songs",
                type: "bit",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "DiscoveredSongId",
                table: "ImportJobs",
                type: "uniqueidentifier",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier");

            migrationBuilder.AddColumn<string>(
                name: "BatchName",
                table: "ImportJobs",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "CancelledItems",
                table: "ImportJobs",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "CompletedItems",
                table: "ImportJobs",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "FailedItems",
                table: "ImportJobs",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "TotalItems",
                table: "ImportJobs",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "IsDownloadPermitted",
                table: "DiscoveredSongs",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "MissingMetadataFields",
                table: "DiscoveredSongs",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProviderStreamingUrl",
                table: "DiscoveredSongs",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ImportJobItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ImportJobId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DiscoveredSongId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Status = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    StageStatus = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    ProgressPercent = table.Column<int>(type: "int", nullable: false),
                    CurrentStep = table.Column<string>(type: "nvarchar(150)", maxLength: 150, nullable: false),
                    AttemptCount = table.Column<int>(type: "int", nullable: false),
                    MaxRetries = table.Column<int>(type: "int", nullable: false),
                    ErrorMessage = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ResultSongId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CancellationRequested = table.Column<bool>(type: "bit", nullable: false),
                    QueuedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ImportJobItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ImportJobItems_DiscoveredSongs_DiscoveredSongId",
                        column: x => x.DiscoveredSongId,
                        principalTable: "DiscoveredSongs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ImportJobItems_ImportJobs_ImportJobId",
                        column: x => x.ImportJobId,
                        principalTable: "ImportJobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "LicenseRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DiscoveredSongId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    SongId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ProviderName = table.Column<string>(type: "nvarchar(150)", maxLength: 150, nullable: false),
                    LicenseType = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    LicenseReference = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    AuthorizedDownloadUrl = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    ProviderStreamingUrl = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    IsDownloadPermitted = table.Column<bool>(type: "bit", nullable: false),
                    IsRedistributionPermitted = table.Column<bool>(type: "bit", nullable: false),
                    VerifiedByAdmin = table.Column<string>(type: "nvarchar(150)", maxLength: 150, nullable: true),
                    VerifiedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Notes = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LicenseRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LicenseRecords_DiscoveredSongs_DiscoveredSongId",
                        column: x => x.DiscoveredSongId,
                        principalTable: "DiscoveredSongs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Songs_IsPublished",
                table: "Songs",
                column: "IsPublished");

            migrationBuilder.CreateIndex(
                name: "IX_ImportJobItems_DiscoveredSongId",
                table: "ImportJobItems",
                column: "DiscoveredSongId");

            migrationBuilder.CreateIndex(
                name: "IX_ImportJobItems_ImportJobId",
                table: "ImportJobItems",
                column: "ImportJobId");

            migrationBuilder.CreateIndex(
                name: "IX_ImportJobItems_Status",
                table: "ImportJobItems",
                column: "Status");

            migrationBuilder.CreateIndex(
                name: "IX_LicenseRecords_DiscoveredSongId",
                table: "LicenseRecords",
                column: "DiscoveredSongId");

            migrationBuilder.AddForeignKey(
                name: "FK_ImportJobs_DiscoveredSongs_DiscoveredSongId",
                table: "ImportJobs",
                column: "DiscoveredSongId",
                principalTable: "DiscoveredSongs",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ImportJobs_DiscoveredSongs_DiscoveredSongId",
                table: "ImportJobs");

            migrationBuilder.DropTable(
                name: "ImportJobItems");

            migrationBuilder.DropTable(
                name: "LicenseRecords");

            migrationBuilder.DropIndex(
                name: "IX_Songs_IsPublished",
                table: "Songs");

            migrationBuilder.DropColumn(
                name: "IsPublished",
                table: "Songs");

            migrationBuilder.DropColumn(
                name: "BatchName",
                table: "ImportJobs");

            migrationBuilder.DropColumn(
                name: "CancelledItems",
                table: "ImportJobs");

            migrationBuilder.DropColumn(
                name: "CompletedItems",
                table: "ImportJobs");

            migrationBuilder.DropColumn(
                name: "FailedItems",
                table: "ImportJobs");

            migrationBuilder.DropColumn(
                name: "TotalItems",
                table: "ImportJobs");

            migrationBuilder.DropColumn(
                name: "IsDownloadPermitted",
                table: "DiscoveredSongs");

            migrationBuilder.DropColumn(
                name: "MissingMetadataFields",
                table: "DiscoveredSongs");

            migrationBuilder.DropColumn(
                name: "ProviderStreamingUrl",
                table: "DiscoveredSongs");

            migrationBuilder.AlterColumn<Guid>(
                name: "DiscoveredSongId",
                table: "ImportJobs",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uniqueidentifier",
                oldNullable: true);

            migrationBuilder.AddForeignKey(
                name: "FK_ImportJobs_DiscoveredSongs_DiscoveredSongId",
                table: "ImportJobs",
                column: "DiscoveredSongId",
                principalTable: "DiscoveredSongs",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
