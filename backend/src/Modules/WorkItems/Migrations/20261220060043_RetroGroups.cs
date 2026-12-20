using System;
using Aictiq.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.WorkItems.Migrations;

/// <summary>
/// Retro groups: cards of one column put together while grouping, under an editable title.
/// The database keeps a card's group in the card's own column.
/// </summary>
public partial class _20261220060043_RetroGroups : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "group_id",
            schema: "work",
            table: "retro_cards",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "retro_groups",
            schema: "work",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                retro_id = table.Column<Guid>(type: "uuid", nullable: false),
                column_id = table.Column<Guid>(type: "uuid", nullable: false),
                title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false, defaultValue: ""),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_retro_groups", x => x.id);
                table.UniqueConstraint("ak_retro_groups_id_column_id", x => new { x.id, x.column_id });
                table.ForeignKey(
                    name: "fk_retro_groups_retro_columns_retro_id_column_id",
                    columns: x => new { x.retro_id, x.column_id },
                    principalSchema: "work",
                    principalTable: "retro_columns",
                    principalColumns: new[] { "retro_id", "id" },
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_retro_groups_retros_retro_id",
                    column: x => x.retro_id,
                    principalSchema: "work",
                    principalTable: "retros",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_retro_cards_group",
            schema: "work",
            table: "retro_cards",
            column: "group_id");

        migrationBuilder.CreateIndex(
            name: "ix_retro_groups_column",
            schema: "work",
            table: "retro_groups",
            columns: new[] { "retro_id", "column_id" });

        TenantRls.Enable(migrationBuilder, "work", "retro_groups");

        // A card points to its group through its own column, so a group can only ever hold
        // cards of one column, however the rows are written. Deleting a group (dissolving it)
        // frees its cards: only group_id is nulled, column_id is the card's own and stays.
        migrationBuilder.Sql("""
            ALTER TABLE work.retro_cards
                ADD CONSTRAINT fk_retro_cards_retro_groups_group_id_column_id
                FOREIGN KEY (group_id, column_id) REFERENCES work.retro_groups (id, column_id)
                ON DELETE SET NULL (group_id);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER TABLE work.retro_cards DROP CONSTRAINT IF EXISTS fk_retro_cards_retro_groups_group_id_column_id;");

        migrationBuilder.DropTable(
            name: "retro_groups",
            schema: "work");

        migrationBuilder.DropIndex(
            name: "ix_retro_cards_group",
            schema: "work",
            table: "retro_cards");

        migrationBuilder.DropColumn(
            name: "group_id",
            schema: "work",
            table: "retro_cards");
    }
}
