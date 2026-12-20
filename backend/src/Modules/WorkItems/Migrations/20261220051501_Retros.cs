using System;
using Aictiq.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.WorkItems.Migrations;

/// <inheritdoc />
public partial class _20261220051501_Retros : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "retros",
            schema: "work",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                project_id = table.Column<Guid>(type: "uuid", nullable: false),
                team_id = table.Column<Guid>(type: "uuid", nullable: false),
                sprint_id = table.Column<Guid>(type: "uuid", nullable: false),
                facilitator_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                phase = table.Column<short>(type: "smallint", nullable: false, defaultValue: (short)0),
                is_anonymous = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                votes_per_person = table.Column<short>(type: "smallint", nullable: false, defaultValue: (short)5),
                max_votes_per_target = table.Column<short>(type: "smallint", nullable: false, defaultValue: (short)3),
                timer_ends_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                timer_seconds = table.Column<int>(type: "integer", nullable: true),
                phase_changed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                organization_id = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_retros", x => x.id);
                table.CheckConstraint("ck_retros_completed", "(phase = 5) = (completed_at IS NOT NULL)");
                table.CheckConstraint("ck_retros_max_votes_per_target", "max_votes_per_target BETWEEN 1 AND votes_per_person");
                table.CheckConstraint("ck_retros_phase", "phase BETWEEN 0 AND 5");
                table.CheckConstraint("ck_retros_timer", "(timer_ends_at IS NULL AND timer_seconds IS NULL) OR (timer_ends_at IS NOT NULL AND timer_seconds BETWEEN 30 AND 3600)");
                table.CheckConstraint("ck_retros_votes_per_person", "votes_per_person BETWEEN 1 AND 20");
                table.ForeignKey(
                    name: "fk_retros_sprints_sprint_id",
                    column: x => x.sprint_id,
                    principalSchema: "work",
                    principalTable: "sprints",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ix_retros_project",
            schema: "work",
            table: "retros",
            column: "project_id");

        migrationBuilder.CreateIndex(
            name: "ix_retros_sprint_id",
            schema: "work",
            table: "retros",
            column: "sprint_id");

        migrationBuilder.CreateIndex(
            name: "ix_retros_team",
            schema: "work",
            table: "retros",
            columns: new[] { "team_id", "created_at" });

        migrationBuilder.CreateIndex(
            name: "ux_retros_sprint",
            schema: "work",
            table: "retros",
            columns: new[] { "organization_id", "sprint_id" },
            unique: true);

        TenantRls.Enable(migrationBuilder, "work", "retros");
        // A retro goes with its sprint (the foreign key cascades), and a purge names it
        // anyway: a retro keeps the project it was started in, so the purge does not depend
        // on which team its sprint belongs to.
        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION work.purge_project(project uuid, team_ids uuid[])
            RETURNS void LANGUAGE plpgsql AS $$
            BEGIN
                SET LOCAL app.work_purge = 'on';
                DELETE FROM work.items WHERE project_id = project;
                DELETE FROM work.attachments WHERE project_id = project;
                DELETE FROM work.retros WHERE project_id = project;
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
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION work.purge_project(project uuid, team_ids uuid[])
            RETURNS void LANGUAGE plpgsql AS $$
            BEGIN
                SET LOCAL app.work_purge = 'on';
                DELETE FROM work.items WHERE project_id = project;
                DELETE FROM work.attachments WHERE project_id = project;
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
            """);

        migrationBuilder.DropTable(
            name: "retros",
            schema: "work");
    }
}
