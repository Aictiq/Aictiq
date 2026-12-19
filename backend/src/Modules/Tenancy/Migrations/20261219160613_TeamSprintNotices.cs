using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.Tenancy.Migrations;

/// <inheritdoc />
public partial class _20261219160613_TeamSprintNotices : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "sprint_completion_summary",
            schema: "tenancy",
            table: "teams",
            type: "boolean",
            nullable: false,
            defaultValue: true);

        migrationBuilder.AddColumn<bool>(
            name: "sprint_ending_reminder",
            schema: "tenancy",
            table: "teams",
            type: "boolean",
            nullable: false,
            defaultValue: true);

        migrationBuilder.AddColumn<bool>(
            name: "sprint_start_notice",
            schema: "tenancy",
            table: "teams",
            type: "boolean",
            nullable: false,
            defaultValue: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "sprint_completion_summary",
            schema: "tenancy",
            table: "teams");

        migrationBuilder.DropColumn(
            name: "sprint_ending_reminder",
            schema: "tenancy",
            table: "teams");

        migrationBuilder.DropColumn(
            name: "sprint_start_notice",
            schema: "tenancy",
            table: "teams");
    }
}
