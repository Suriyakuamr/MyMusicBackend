using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MusicPlatform.API.Migrations
{
    /// <inheritdoc />
    public partial class AddYouTubeEmbedSupport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExternalVideoId",
                table: "Songs",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PlaybackType",
                table: "Songs",
                type: "nvarchar(30)",
                maxLength: 30,
                nullable: false,
                defaultValue: "R2Audio");

            migrationBuilder.AddColumn<string>(
                name: "ExternalVideoId",
                table: "DiscoveredSongs",
                type: "nvarchar(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsEmbedPublishPermitted",
                table: "DiscoveredSongs",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "PlaybackType",
                table: "DiscoveredSongs",
                type: "nvarchar(30)",
                maxLength: 30,
                nullable: false,
                defaultValue: "R2Audio");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ExternalVideoId",
                table: "Songs");

            migrationBuilder.DropColumn(
                name: "PlaybackType",
                table: "Songs");

            migrationBuilder.DropColumn(
                name: "ExternalVideoId",
                table: "DiscoveredSongs");

            migrationBuilder.DropColumn(
                name: "IsEmbedPublishPermitted",
                table: "DiscoveredSongs");

            migrationBuilder.DropColumn(
                name: "PlaybackType",
                table: "DiscoveredSongs");
        }
    }
}
