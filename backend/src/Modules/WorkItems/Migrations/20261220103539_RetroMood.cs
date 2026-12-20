using System;
using Aictiq.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.WorkItems.Migrations;

/// <summary>
/// The optional mood check: a retro setting, off for every retro, and one score of 1 to 5 per
/// person, which the database takes only while the check is open.
/// </summary>
public partial class _20261220103539_RetroMood : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "mood_check",
            schema: "work",
            table: "retros",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "retro_moods",
            schema: "work",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                retro_id = table.Column<Guid>(type: "uuid", nullable: false),
                voter_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                score = table.Column<short>(type: "smallint", nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_retro_moods", x => x.id);
                table.CheckConstraint("ck_retro_moods_score", "score BETWEEN 1 AND 5");
                table.ForeignKey(
                    name: "fk_retro_moods_retros_retro_id",
                    column: x => x.retro_id,
                    principalSchema: "work",
                    principalTable: "retros",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_retro_moods_retro",
            schema: "work",
            table: "retro_moods",
            column: "retro_id");

        migrationBuilder.CreateIndex(
            name: "ux_retro_moods_voter",
            schema: "work",
            table: "retro_moods",
            columns: new[] { "organization_id", "retro_id", "voter_id" },
            unique: true);

        TenantRls.Enable(migrationBuilder, "work", "retro_moods");

        // A score is taken only while the retro has its mood check on and is in Setup or Write,
        // whoever writes it. The retro row is locked FOR SHARE: a phase move or the setting being
        // turned off is an UPDATE of that row, so it waits for a score in flight, and a score
        // waiting behind it reads the new row. FOR SHARE, unlike the vote trigger's FOR NO KEY
        // UPDATE, because nothing here is summed: scores need not queue behind each other, and
        // an endpoint holding the retro's share lock (RetroAccess.LockAsync(exclusive: false))
        // takes the same lock again rather than upgrading it. A delete is not checked: scores
        // go with their retro, or are cleared when the check is turned off before writing.
        migrationBuilder.Sql($"""
            CREATE FUNCTION work.check_retro_mood() RETURNS trigger AS $$
            DECLARE
                retro record;
            BEGIN
                SELECT phase, mood_check INTO retro
                FROM work.retros WHERE id = NEW.retro_id AND organization_id = NEW.organization_id
                FOR SHARE;
                -- SQLSTATE P0001 plus this exact text; the API matches on both
                -- (SharedKernel DatabaseSignals.RetroMoodClosed). A retro this organization
                -- cannot see counts as one taking no scores.
                IF NOT FOUND THEN
                    RAISE EXCEPTION '{DatabaseSignals.RetroMoodClosed}' USING ERRCODE = 'P0001';
                END IF;
                -- Phase 1 is Write (RetroPhase.Write).
                IF NOT retro.mood_check OR retro.phase > 1 THEN
                    RAISE EXCEPTION '{DatabaseSignals.RetroMoodClosed}' USING ERRCODE = 'P0001';
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;

            COMMENT ON FUNCTION work.check_retro_mood() IS
                'Refuses a mood score unless the retro has its mood check on and is in Setup or Write.';

            CREATE TRIGGER trg_retro_moods_check
            BEFORE INSERT OR UPDATE ON work.retro_moods
            FOR EACH ROW
            EXECUTE FUNCTION work.check_retro_mood();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS trg_retro_moods_check ON work.retro_moods;
            DROP FUNCTION IF EXISTS work.check_retro_mood();
            """);
        migrationBuilder.DropTable(
            name: "retro_moods",
            schema: "work");

        migrationBuilder.DropColumn(
            name: "mood_check",
            schema: "work",
            table: "retros");
    }
}
