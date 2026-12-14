using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace tbc.Migrations
{
    public partial class BotImageHistory : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "CurrentImageId", table: "BotInstances", type: "text", nullable: true);
            migrationBuilder.AddColumn<string>(name: "PreviousImageId", table: "BotInstances", type: "text", nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "CurrentImageId", table: "BotInstances");
            migrationBuilder.DropColumn(name: "PreviousImageId", table: "BotInstances");
        }
    }
}
