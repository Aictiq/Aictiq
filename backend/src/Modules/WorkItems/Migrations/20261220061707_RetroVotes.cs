using System;
using Aictiq.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.WorkItems.Migrations;

/// <summary>
/// Dot votes on a retro's ungrouped cards and groups, and the trigger that keeps them within
/// the retro's limits whoever writes them.
/// </summary>
public partial class _20261220061707_RetroVotes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "retro_votes",
            schema: "work",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                retro_id = table.Column<Guid>(type: "uuid", nullable: false),
                voter_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                card_id = table.Column<Guid>(type: "uuid", nullable: true),
                group_id = table.Column<Guid>(type: "uuid", nullable: true),
                count = table.Column<short>(type: "smallint", nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_retro_votes", x => x.id);
                table.CheckConstraint("ck_retro_votes_count", "count BETWEEN 1 AND 20");
                table.CheckConstraint("ck_retro_votes_target", "num_nonnulls(card_id, group_id) = 1");
                table.ForeignKey(
                    name: "fk_retro_votes_retro_cards_card_id",
                    column: x => x.card_id,
                    principalSchema: "work",
                    principalTable: "retro_cards",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_retro_votes_retro_groups_group_id",
                    column: x => x.group_id,
                    principalSchema: "work",
                    principalTable: "retro_groups",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "fk_retro_votes_retros_retro_id",
                    column: x => x.retro_id,
                    principalSchema: "work",
                    principalTable: "retros",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_retro_votes_card",
            schema: "work",
            table: "retro_votes",
            column: "card_id");

        migrationBuilder.CreateIndex(
            name: "ix_retro_votes_group",
            schema: "work",
            table: "retro_votes",
            column: "group_id");

        migrationBuilder.CreateIndex(
            name: "ix_retro_votes_voter",
            schema: "work",
            table: "retro_votes",
            columns: new[] { "retro_id", "voter_id" });

        migrationBuilder.CreateIndex(
            name: "ux_retro_votes_card",
            schema: "work",
            table: "retro_votes",
            columns: new[] { "organization_id", "retro_id", "voter_id", "card_id" },
            unique: true,
            filter: "card_id IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "ux_retro_votes_group",
            schema: "work",
            table: "retro_votes",
            columns: new[] { "organization_id", "retro_id", "voter_id", "group_id" },
            unique: true,
            filter: "group_id IS NOT NULL");

        TenantRls.Enable(migrationBuilder, "work", "retro_votes");

        // Every limit is checked here, so the API cannot be raced past it and raw SQL cannot
        // skip it: only while the retro is in the Vote phase, only on an ungrouped card or a
        // group of the same retro, at most max_votes_per_target on one target and
        // votes_per_person in all.
        //
        // The lock on the retro row is what makes the voter's total exact. It is FOR NO KEY
        // UPDATE because that lock conflicts with itself, so two votes of one retro queue one
        // behind the other and the second sums what the first committed (each statement of a
        // read-committed function reads afresh). FOR SHARE would not do: two holders do not
        // wait for each other, so both would pass with the last votes left. FOR UPDATE would
        // also conflict with the KEY SHARE lock every foreign key to the retro takes (this
        // row's own, a card's, a column's), so two transactions could deadlock upgrading; NO
        // KEY UPDATE leaves key-share alone. The phase change is an UPDATE of the same row,
        // so it waits for a vote in flight, and a vote waiting behind it reads the new phase.
        //
        // The voter's other votes are summed without this row's own target, so an upsert that
        // conflicts and becomes an update is not counted twice in its insert attempt.
        migrationBuilder.Sql($"""
            CREATE FUNCTION work.check_retro_vote() RETURNS trigger AS $$
            DECLARE
                retro record;
                total int;
            BEGIN
                SELECT phase, votes_per_person, max_votes_per_target INTO retro
                FROM work.retros WHERE id = NEW.retro_id AND organization_id = NEW.organization_id
                FOR NO KEY UPDATE;
                -- SQLSTATE P0001 plus one of these exact texts; the API matches on both
                -- (SharedKernel DatabaseSignals) to answer with the matching problem. A retro
                -- this organization cannot see counts as one not open for votes.
                IF NOT FOUND THEN
                    RAISE EXCEPTION '{DatabaseSignals.RetroPhase}' USING ERRCODE = 'P0001';
                END IF;
                -- Phase 3 is Vote (RetroPhase.Vote).
                IF retro.phase <> 3 THEN
                    RAISE EXCEPTION '{DatabaseSignals.RetroPhase}' USING ERRCODE = 'P0001';
                END IF;
                IF NEW.card_id IS NOT NULL THEN
                    PERFORM 1 FROM work.retro_cards WHERE id = NEW.card_id AND retro_id = NEW.retro_id AND group_id IS NULL;
                ELSE
                    PERFORM 1 FROM work.retro_groups WHERE id = NEW.group_id AND retro_id = NEW.retro_id;
                END IF;
                IF NOT FOUND THEN
                    RAISE EXCEPTION '{DatabaseSignals.RetroVoteTarget}' USING ERRCODE = 'P0001';
                END IF;
                IF NEW.count > retro.max_votes_per_target THEN
                    RAISE EXCEPTION '{DatabaseSignals.RetroVoteLimit}' USING ERRCODE = 'P0001';
                END IF;
                SELECT coalesce(sum(count), 0) INTO total FROM work.retro_votes
                WHERE retro_id = NEW.retro_id AND voter_id = NEW.voter_id AND id <> NEW.id
                  AND NOT (card_id IS NOT DISTINCT FROM NEW.card_id AND group_id IS NOT DISTINCT FROM NEW.group_id);
                IF total + NEW.count > retro.votes_per_person THEN
                    RAISE EXCEPTION '{DatabaseSignals.RetroVoteLimit}' USING ERRCODE = 'P0001';
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;

            COMMENT ON FUNCTION work.check_retro_vote() IS
                'Refuses a retro vote outside the Vote phase, on a grouped card or another retro''s target, or over the retro''s limits.';

            CREATE TRIGGER trg_retro_votes_check
            BEFORE INSERT OR UPDATE ON work.retro_votes
            FOR EACH ROW
            EXECUTE FUNCTION work.check_retro_vote();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS trg_retro_votes_check ON work.retro_votes;
            DROP FUNCTION IF EXISTS work.check_retro_vote();
            """);
        migrationBuilder.DropTable(
            name: "retro_votes",
            schema: "work");
    }
}
