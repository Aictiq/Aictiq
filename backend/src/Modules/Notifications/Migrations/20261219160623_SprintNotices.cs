using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.Notifications.Migrations;

/// <inheritdoc />
public partial class _20261219160623_SprintNotices : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "sprint_id",
            schema: "notify",
            table: "notifications",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "team_id",
            schema: "notify",
            table: "notifications",
            type: "uuid",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "sprint_id",
            schema: "notify",
            table: "notifications");

        migrationBuilder.DropColumn(
            name: "team_id",
            schema: "notify",
            table: "notifications");
    }
}
