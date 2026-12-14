using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace tbc.Migrations
{
    public partial class BotBuildQueue : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BotBuildJobs",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    BotId = table.Column<int>(type: "integer", nullable: false),
                    SchemaId = table.Column<int>(type: "integer", nullable: false),
                    SchemaJson = table.Column<string>(type: "jsonb", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    TelegramToken = table.Column<string>(type: "text", nullable: false),
                    AdminId = table.Column<string>(type: "text", nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ClaimId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FailedStage = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                    Error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BotBuildJobs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BotBuildJobs_BotInstances_BotId",
                        column: x => x.BotId,
                        principalTable: "BotInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.CheckConstraint("CK_BotBuildJobs_Kind", "\"Kind\" IN ('Create', 'Start', 'Rebuild')");
                    table.CheckConstraint("CK_BotBuildJobs_Status", "\"Status\" IN ('Queued', 'Generating', 'Building', 'Deploying', 'Completed', 'Failed', 'Cancelled')");
                });

            migrationBuilder.CreateIndex(name: "UX_BotBuildJobs_ActiveBot", table: "BotBuildJobs",
                column: "BotId", unique: true, filter: "\"Status\" IN ('Queued', 'Generating', 'Building', 'Deploying')");
            migrationBuilder.CreateIndex(name: "IX_BotBuildJobs_BotId_CreatedAt", table: "BotBuildJobs",
                columns: new[] { "BotId", "CreatedAt" });
            migrationBuilder.CreateIndex(name: "IX_BotBuildJobs_Status_CreatedAt_Id", table: "BotBuildJobs",
                columns: new[] { "Status", "CreatedAt", "Id" });
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "BotBuildJobs");
        }
    }
}
