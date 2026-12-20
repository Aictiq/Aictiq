using System;
using Aictiq.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.WorkItems.Migrations;

/// <summary>
/// Retro cards, with their author always stored (and never shown for an anonymous retro), and
/// the retro's "hide cards while writing" setting, on by default and for every existing retro.
/// </summary>
public partial class _20261220054339_RetroCards : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "hide_cards_while_writing",
            schema: "work",
            table: "retros",
            type: "boolean",
            nullable: false,
            defaultValue: true);

        migrationBuilder.AddUniqueConstraint(
            name: "ak_retro_columns_retro_id_id",
            schema: "work",
            table: "retro_columns",
            columns: new[] { "retro_id", "id" });

        migrationBuilder.CreateTable(
            name: "retro_cards",
            schema: "work",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                retro_id = table.Column<Guid>(type: "uuid", nullable: false),
                column_id = table.Column<Guid>(type: "uuid", nullable: false),
                author_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                text = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_retro_cards", x => x.id);
                table.CheckConstraint("ck_retro_cards_text", "length(btrim(text)) BETWEEN 1 AND 500");
                table.ForeignKey(
                    name: "fk_retro_cards_retro_columns_retro_id_column_id",
                    columns: x => new { x.retro_id, x.column_id },
                    principalSchema: "work",
                    principalTable: "retro_columns",
                    principalColumns: new[] { "retro_id", "id" },
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_retro_cards_retros_retro_id",
                    column: x => x.retro_id,
                    principalSchema: "work",
                    principalTable: "retros",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_retro_cards_author",
            schema: "work",
            table: "retro_cards",
            columns: new[] { "retro_id", "author_id" });

        migrationBuilder.CreateIndex(
            name: "ix_retro_cards_column",
            schema: "work",
            table: "retro_cards",
            columns: new[] { "retro_id", "column_id" });

        TenantRls.Enable(migrationBuilder, "work", "retro_cards");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "retro_cards",
            schema: "work");

        migrationBuilder.DropUniqueConstraint(
            name: "ak_retro_columns_retro_id_id",
            schema: "work",
            table: "retro_columns");

        migrationBuilder.DropColumn(
            name: "hide_cards_while_writing",
            schema: "work",
            table: "retros");
    }
}
