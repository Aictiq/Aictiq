using System;
using Aictiq.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.WorkItems.Migrations;

/// <summary>
/// A retro's discussion: comments and emoji reactions on its groups and ungrouped cards, in
/// tables of their own rather than the item comments' (whose events reach webhooks with their
/// author). The database takes them only while discussing, and only on a target that can be
/// discussed.
/// </summary>
public partial class _20261220103618_RetroDiscussion : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "retro_comments",
            schema: "work",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                retro_id = table.Column<Guid>(type: "uuid", nullable: false),
                card_id = table.Column<Guid>(type: "uuid", nullable: true),
                group_id = table.Column<Guid>(type: "uuid", nullable: true),
                author_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                text = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_retro_comments", x => x.id);
                table.CheckConstraint("ck_retro_comments_target", "num_nonnulls(card_id, group_id) = 1");
                table.CheckConstraint("ck_retro_comments_text", "length(btrim(text)) BETWEEN 1 AND 1000");
                table.ForeignKey(
                    name: "fk_retro_comments_retro_cards_card_id",
                    column: x => x.card_id,
                    principalSchema: "work",
                    principalTable: "retro_cards",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_retro_comments_retro_groups_group_id",
                    column: x => x.group_id,
                    principalSchema: "work",
                    principalTable: "retro_groups",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_retro_comments_retros_retro_id",
                    column: x => x.retro_id,
                    principalSchema: "work",
                    principalTable: "retros",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "retro_reactions",
            schema: "work",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                retro_id = table.Column<Guid>(type: "uuid", nullable: false),
                card_id = table.Column<Guid>(type: "uuid", nullable: true),
                group_id = table.Column<Guid>(type: "uuid", nullable: true),
                user_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                emoji = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_retro_reactions", x => x.id);
                table.CheckConstraint("ck_retro_reactions_emoji", "emoji IN ('👍', '👎', '❤️', '🎉', '👀', '✅')");
                table.CheckConstraint("ck_retro_reactions_target", "num_nonnulls(card_id, group_id) = 1");
                table.ForeignKey(
                    name: "fk_retro_reactions_retro_cards_card_id",
                    column: x => x.card_id,
                    principalSchema: "work",
                    principalTable: "retro_cards",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_retro_reactions_retro_groups_group_id",
                    column: x => x.group_id,
                    principalSchema: "work",
                    principalTable: "retro_groups",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_retro_reactions_retros_retro_id",
                    column: x => x.retro_id,
                    principalSchema: "work",
                    principalTable: "retros",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_retro_comments_card",
            schema: "work",
            table: "retro_comments",
            column: "card_id");

        migrationBuilder.CreateIndex(
            name: "ix_retro_comments_group",
            schema: "work",
            table: "retro_comments",
            column: "group_id");

        migrationBuilder.CreateIndex(
            name: "ix_retro_comments_retro",
            schema: "work",
            table: "retro_comments",
            columns: new[] { "retro_id", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ix_retro_reactions_card",
            schema: "work",
            table: "retro_reactions",
            column: "card_id");

        migrationBuilder.CreateIndex(
            name: "ix_retro_reactions_group",
            schema: "work",
            table: "retro_reactions",
            column: "group_id");

        migrationBuilder.CreateIndex(
            name: "ix_retro_reactions_retro",
            schema: "work",
            table: "retro_reactions",
            column: "retro_id");

        migrationBuilder.CreateIndex(
            name: "ux_retro_reactions_card",
            schema: "work",
            table: "retro_reactions",
            columns: new[] { "organization_id", "retro_id", "card_id", "user_id", "emoji" },
            unique: true,
            filter: "card_id IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "ux_retro_reactions_group",
            schema: "work",
            table: "retro_reactions",
            columns: new[] { "organization_id", "retro_id", "group_id", "user_id", "emoji" },
            unique: true,
            filter: "group_id IS NOT NULL");

        TenantRls.Enable(migrationBuilder, "work", "retro_comments", "retro_reactions");

        // Comments and reactions are written and deleted only in Discuss (phase 4), whoever
        // writes them: before it there is nothing to discuss, and Done keeps what was said. A
        // new or changed row is on a group or an ungrouped card of its own retro, as the
        // discussion lists them. The retro row is locked FOR SHARE, for the reason the mood
        // trigger gives: moving to Done waits for a comment in flight, and one waiting behind
        // the move reads Done. A deleted row whose retro is gone is let go: that is the retro's
        // own delete (or its sprint's, or a purge) cascading, after the retro row is deleted.
        migrationBuilder.Sql($"""
            CREATE FUNCTION work.check_retro_discussion() RETURNS trigger AS $$
            DECLARE
                target record;
                current_phase smallint;
            BEGIN
                IF TG_OP = 'DELETE' THEN target := OLD; ELSE target := NEW; END IF;
                SELECT r.phase INTO current_phase
                FROM work.retros r WHERE r.id = target.retro_id AND r.organization_id = target.organization_id
                FOR SHARE;
                IF NOT FOUND AND TG_OP = 'DELETE' THEN
                    RETURN OLD;
                END IF;
                -- SQLSTATE P0001 plus one of these exact texts; the API matches on both
                -- (SharedKernel DatabaseSignals). A retro this organization cannot see counts as
                -- one not open for discussion. Phase 4 is Discuss (RetroPhase.Discuss).
                IF NOT FOUND OR current_phase <> 4 THEN
                    RAISE EXCEPTION '{DatabaseSignals.RetroPhase}' USING ERRCODE = 'P0001';
                END IF;
                IF TG_OP = 'DELETE' THEN
                    RETURN OLD;
                END IF;
                -- No target or two targets: leave it to ck_<table>_target, which says so.
                IF num_nonnulls(NEW.card_id, NEW.group_id) <> 1 THEN
                    RETURN NEW;
                END IF;
                IF NEW.card_id IS NOT NULL THEN
                    PERFORM 1 FROM work.retro_cards WHERE id = NEW.card_id AND retro_id = NEW.retro_id AND group_id IS NULL;
                ELSE
                    PERFORM 1 FROM work.retro_groups WHERE id = NEW.group_id AND retro_id = NEW.retro_id;
                END IF;
                IF NOT FOUND THEN
                    RAISE EXCEPTION '{DatabaseSignals.RetroDiscussionTarget}' USING ERRCODE = 'P0001';
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;

            COMMENT ON FUNCTION work.check_retro_discussion() IS
                'Refuses a retro comment or reaction outside the Discuss phase, or on a grouped card or another retro''s target.';

            CREATE TRIGGER trg_retro_comments_check
            BEFORE INSERT OR UPDATE OR DELETE ON work.retro_comments
            FOR EACH ROW
            EXECUTE FUNCTION work.check_retro_discussion();

            CREATE TRIGGER trg_retro_reactions_check
            BEFORE INSERT OR UPDATE OR DELETE ON work.retro_reactions
            FOR EACH ROW
            EXECUTE FUNCTION work.check_retro_discussion();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS trg_retro_comments_check ON work.retro_comments;
            DROP TRIGGER IF EXISTS trg_retro_reactions_check ON work.retro_reactions;
            DROP FUNCTION IF EXISTS work.check_retro_discussion();
            """);
        migrationBuilder.DropTable(
            name: "retro_comments",
            schema: "work");

        migrationBuilder.DropTable(
            name: "retro_reactions",
            schema: "work");
    }
}
