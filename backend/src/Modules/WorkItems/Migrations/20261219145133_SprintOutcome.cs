using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.WorkItems.Migrations;

/// <inheritdoc />
public partial class SprintOutcome : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "carried_over_items",
            schema: "work",
            table: "sprints",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "carried_over_points",
            schema: "work",
            table: "sprints",
            type: "numeric(10,2)",
            precision: 10,
            scale: 2,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "committed_items",
            schema: "work",
            table: "sprints",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "committed_points",
            schema: "work",
            table: "sprints",
            type: "numeric(10,2)",
            precision: 10,
            scale: 2,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "completed_items",
            schema: "work",
            table: "sprints",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "completed_points",
            schema: "work",
            table: "sprints",
            type: "numeric(10,2)",
            precision: 10,
            scale: 2,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "carried_over_items",
            schema: "work",
            table: "sprints");

        migrationBuilder.DropColumn(
            name: "carried_over_points",
            schema: "work",
            table: "sprints");

        migrationBuilder.DropColumn(
            name: "committed_items",
            schema: "work",
            table: "sprints");

        migrationBuilder.DropColumn(
            name: "committed_points",
            schema: "work",
            table: "sprints");

        migrationBuilder.DropColumn(
            name: "completed_items",
            schema: "work",
            table: "sprints");

        migrationBuilder.DropColumn(
            name: "completed_points",
            schema: "work",
            table: "sprints");
    }
}
