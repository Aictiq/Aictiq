using System;
using Aictiq.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.WorkItems.Migrations;

/// <summary>
/// A retro's actions: links from a retro (and the card or group an action came from) to the
/// work item made for it. Deleting the item deletes the link, and deleting the retro deletes
/// its links; the items stay.
/// </summary>
public partial class _20261220063334_RetroActions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "retro_actions",
            schema: "work",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                retro_id = table.Column<Guid>(type: "uuid", nullable: false),
                item_id = table.Column<Guid>(type: "uuid", nullable: false),
                card_id = table.Column<Guid>(type: "uuid", nullable: true),
                group_id = table.Column<Guid>(type: "uuid", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_retro_actions", x => x.id);
                table.CheckConstraint("ck_retro_actions_source", "num_nonnulls(card_id, group_id) <= 1");
                table.ForeignKey(
                    name: "fk_retro_actions_items_item_id",
                    column: x => x.item_id,
                    principalSchema: "work",
                    principalTable: "items",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_retro_actions_retro_cards_card_id",
                    column: x => x.card_id,
                    principalSchema: "work",
                    principalTable: "retro_cards",
                    principalColumn: "id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "fk_retro_actions_retro_groups_group_id",
                    column: x => x.group_id,
                    principalSchema: "work",
                    principalTable: "retro_groups",
                    principalColumn: "id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "fk_retro_actions_retros_retro_id",
                    column: x => x.retro_id,
                    principalSchema: "work",
                    principalTable: "retros",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_retro_actions_card",
            schema: "work",
            table: "retro_actions",
            column: "card_id");

        migrationBuilder.CreateIndex(
            name: "ix_retro_actions_group",
            schema: "work",
            table: "retro_actions",
            column: "group_id");

        migrationBuilder.CreateIndex(
            name: "ix_retro_actions_item",
            schema: "work",
            table: "retro_actions",
            column: "item_id");

        migrationBuilder.CreateIndex(
            name: "ix_retro_actions_retro_id",
            schema: "work",
            table: "retro_actions",
            column: "retro_id");

        migrationBuilder.CreateIndex(
            name: "ux_retro_actions_item",
            schema: "work",
            table: "retro_actions",
            columns: new[] { "organization_id", "retro_id", "item_id" },
            unique: true);

        TenantRls.Enable(migrationBuilder, "work", "retro_actions");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "retro_actions",
            schema: "work");
    }
}
