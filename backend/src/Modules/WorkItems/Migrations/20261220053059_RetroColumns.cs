using System;
using Aictiq.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.WorkItems.Migrations;

/// <summary>
/// A retro's own columns, copied from a template when it starts, and the rule that a retro
/// always has 2 to 6 of them.
/// </summary>
public partial class _20261220053059_RetroColumns : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "retro_columns",
            schema: "work",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                retro_id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                position = table.Column<int>(type: "integer", nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_retro_columns", x => x.id);
                table.CheckConstraint("ck_retro_columns_name", "length(btrim(name)) BETWEEN 1 AND 60");
                table.ForeignKey(
                    name: "fk_retro_columns_retros_retro_id",
                    column: x => x.retro_id,
                    principalSchema: "work",
                    principalTable: "retros",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_retro_columns_retro",
            schema: "work",
            table: "retro_columns",
            columns: new[] { "retro_id", "position" });

        TenantRls.Enable(migrationBuilder, "work", "retro_columns");

        // The count is checked at commit (a deferred constraint trigger), so a request can
        // replace a whole list in one transaction and pass through a moment with too few or
        // too many. The lock on the retro row queues two transactions changing the same
        // retro, so the second counts what the first committed. It is FOR NO KEY UPDATE, not
        // FOR UPDATE: inserting a column takes a KEY SHARE lock on its retro (the foreign key),
        // which FOR UPDATE would conflict with, letting two such transactions deadlock.
        migrationBuilder.Sql($"""
            CREATE FUNCTION work.ensure_retro_column_count() RETURNS trigger AS $$
            DECLARE
                target uuid;
                column_count int;
            BEGIN
                FOR target IN SELECT DISTINCT r FROM unnest(ARRAY[OLD.retro_id, NEW.retro_id]) AS r WHERE r IS NOT NULL LOOP
                    PERFORM 1 FROM work.retros WHERE id = target FOR NO KEY UPDATE;
                    -- The retro itself is gone (it was deleted and its columns cascaded):
                    -- there is no board left to keep in shape.
                    CONTINUE WHEN NOT FOUND;
                    SELECT count(*) INTO column_count FROM work.retro_columns WHERE retro_id = target;
                    IF column_count NOT BETWEEN 2 AND 6 THEN
                        -- SQLSTATE P0001 plus this exact text; the API matches on both
                        -- (SharedKernel DatabaseSignals.RetroColumnCount) to answer 409.
                        RAISE EXCEPTION '{DatabaseSignals.RetroColumnCount}' USING ERRCODE = 'P0001';
                    END IF;
                END LOOP;
                RETURN NULL;
            END;
            $$ LANGUAGE plpgsql;

            COMMENT ON FUNCTION work.ensure_retro_column_count() IS
                'Refuses a commit that leaves a retro with fewer than 2 or more than 6 columns.';

            CREATE CONSTRAINT TRIGGER trg_retro_columns_count
            AFTER INSERT OR DELETE OR UPDATE OF retro_id ON work.retro_columns
            DEFERRABLE INITIALLY DEFERRED
            FOR EACH ROW
            EXECUTE FUNCTION work.ensure_retro_column_count();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS trg_retro_columns_count ON work.retro_columns;
            DROP FUNCTION IF EXISTS work.ensure_retro_column_count();
            """);
        migrationBuilder.DropTable(
            name: "retro_columns",
            schema: "work");
    }
}
