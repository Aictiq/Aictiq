using System;
using Aictiq.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.WorkItems.Migrations;

/// <summary>
/// A team's or a project's own retro templates: columns and vote limits, held to the same rules
/// as a retro's own, with a name unique per scope ignoring case. Every template goes with its
/// project in a purge.
/// </summary>
public partial class _20261220103456_RetroTemplates : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Before the table: its check constraint calls it. IMMUTABLE is true (it reads only its
        // argument), and a check constraint needs it so. A template's columns are what a retro's
        // columns will be: 1 to 60 characters once trimmed, no two alike ignoring case, and none
        // missing. The count is the constraint's own (cardinality), so this says nothing of it.
        migrationBuilder.Sql("""
            CREATE FUNCTION work.retro_column_names_ok(names text[]) RETURNS boolean
            LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
                SELECT names IS NOT NULL
                   AND coalesce(array_ndims(names), 1) = 1
                   AND NOT EXISTS (SELECT 1 FROM unnest(names) AS n WHERE n IS NULL OR length(btrim(n)) NOT BETWEEN 1 AND 60)
                   AND (SELECT count(DISTINCT lower(btrim(n))) FROM unnest(names) AS n) = cardinality(names)
            $$;

            COMMENT ON FUNCTION work.retro_column_names_ok(text[]) IS
                'Whether every name is 1 to 60 characters once trimmed and no two are alike ignoring case.';
            """);

        migrationBuilder.CreateTable(
            name: "retro_templates",
            schema: "work",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                project_id = table.Column<Guid>(type: "uuid", nullable: false),
                team_id = table.Column<Guid>(type: "uuid", nullable: true),
                name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                columns = table.Column<string[]>(type: "text[]", nullable: false),
                votes_per_person = table.Column<short>(type: "smallint", nullable: false),
                max_votes_per_target = table.Column<short>(type: "smallint", nullable: false),
                created_by = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_retro_templates", x => x.id);
                table.CheckConstraint("ck_retro_templates_columns", "cardinality(columns) BETWEEN 2 AND 6 AND work.retro_column_names_ok(columns)");
                table.CheckConstraint("ck_retro_templates_max_votes_per_target", "max_votes_per_target BETWEEN 1 AND votes_per_person");
                table.CheckConstraint("ck_retro_templates_name", "length(btrim(name)) BETWEEN 1 AND 80");
                table.CheckConstraint("ck_retro_templates_votes_per_person", "votes_per_person BETWEEN 1 AND 20");
            });

        migrationBuilder.CreateIndex(
            name: "ix_retro_templates_project",
            schema: "work",
            table: "retro_templates",
            column: "project_id");

        // One name per scope ignoring case; NULLS NOT DISTINCT makes the project scope (no team)
        // one scope too, rather than letting every project-wide template have the same name.
        // Its leading columns also serve listing a project's templates and a team's.
        migrationBuilder.Sql("""
            CREATE UNIQUE INDEX ux_retro_templates_scope_name
            ON work.retro_templates (organization_id, project_id, team_id, lower(name)) NULLS NOT DISTINCT;
            """);

        TenantRls.Enable(migrationBuilder, "work", "retro_templates");

        migrationBuilder.Sql(PurgeFunctions(withTemplates: true));
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(PurgeFunctions(withTemplates: false));

        migrationBuilder.DropTable(
            name: "retro_templates",
            schema: "work");

        migrationBuilder.Sql("DROP FUNCTION IF EXISTS work.retro_column_names_ok(text[]);");
    }

    /// <summary>The purge functions as the Retros migration left them, plus the templates when asked.</summary>
    private static string PurgeFunctions(bool withTemplates)
    {
        var projectTemplates = withTemplates ? "DELETE FROM work.retro_templates WHERE project_id = project;" : "";
        var organizationTemplates = withTemplates ? "DELETE FROM work.retro_templates WHERE organization_id = org;" : "";
        return $$"""
            CREATE OR REPLACE FUNCTION work.purge_project(project uuid, team_ids uuid[])
            RETURNS void LANGUAGE plpgsql AS $$
            BEGIN
                SET LOCAL app.work_purge = 'on';
                DELETE FROM work.items WHERE project_id = project;
                DELETE FROM work.attachments WHERE project_id = project;
                DELETE FROM work.retros WHERE project_id = project;
                {{projectTemplates}}
                DELETE FROM work.sprints WHERE team_id = ANY(team_ids);
                DELETE FROM work.boards WHERE team_id = ANY(team_ids);
                DELETE FROM work.workflows WHERE project_id = project;
                DELETE FROM work.labels WHERE project_id = project;
                DELETE FROM work.item_templates WHERE project_id = project;
                DELETE FROM work.saved_views WHERE project_id = project;
                DELETE FROM work.csv_import_jobs WHERE project_id = project;
                DELETE FROM work.jira_import_jobs WHERE project_id = project;
                DELETE FROM work.archive_export_jobs WHERE project_id = project;
                DELETE FROM work.project_sequences WHERE project_id = project;
                SET LOCAL app.work_purge = 'off';
            END;
            $$;

            CREATE OR REPLACE FUNCTION work.purge_organization(org uuid)
            RETURNS void LANGUAGE plpgsql AS $$
            BEGIN
                SET LOCAL app.work_purge = 'on';
                DELETE FROM work.items WHERE organization_id = org;
                DELETE FROM work.attachments WHERE organization_id = org;
                DELETE FROM work.sprint_capacity WHERE organization_id = org;
                DELETE FROM work.sprint_scope_log WHERE organization_id = org;
                DELETE FROM work.retros WHERE organization_id = org;
                {{organizationTemplates}}
                DELETE FROM work.sprints WHERE organization_id = org;
                DELETE FROM work.boards WHERE organization_id = org;
                DELETE FROM work.workflows WHERE organization_id = org;
                DELETE FROM work.labels WHERE organization_id = org;
                DELETE FROM work.item_templates WHERE organization_id = org;
                DELETE FROM work.saved_views WHERE organization_id = org;
                DELETE FROM work.csv_import_jobs WHERE organization_id = org;
                DELETE FROM work.jira_import_jobs WHERE organization_id = org;
                DELETE FROM work.archive_export_jobs WHERE organization_id = org;
                DELETE FROM work.archive_import_jobs WHERE organization_id = org;
                DELETE FROM work.project_sequences WHERE organization_id = org;
                SET LOCAL app.work_purge = 'off';
            END;
            $$;
            """;
    }
}
