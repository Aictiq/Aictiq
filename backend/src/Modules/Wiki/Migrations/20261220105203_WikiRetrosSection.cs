using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.Wiki.Migrations;

/// <summary>
/// The project's Retros section (a flag, at most one per project, like the Factory section) and
/// the retro a summary page was written for (at most one page per retro, the arbiter when two
/// publications of the same retro race). No backfill: no retro has published a page yet.
/// </summary>
public partial class _20261220105203_WikiRetrosSection : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "is_retros_section",
            schema: "wiki",
            table: "pages",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<Guid>(
            name: "source_retro_id",
            schema: "wiki",
            table: "pages",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "ux_pages_project_id_retros_section",
            schema: "wiki",
            table: "pages",
            column: "project_id",
            unique: true,
            filter: "is_retros_section");

        migrationBuilder.CreateIndex(
            name: "ux_pages_source_retro",
            schema: "wiki",
            table: "pages",
            columns: new[] { "organization_id", "project_id", "source_retro_id" },
            unique: true,
            filter: "source_retro_id IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ux_pages_project_id_retros_section",
            schema: "wiki",
            table: "pages");

        migrationBuilder.DropIndex(
            name: "ux_pages_source_retro",
            schema: "wiki",
            table: "pages");

        migrationBuilder.DropColumn(
            name: "is_retros_section",
            schema: "wiki",
            table: "pages");

        migrationBuilder.DropColumn(
            name: "source_retro_id",
            schema: "wiki",
            table: "pages");
    }
}
