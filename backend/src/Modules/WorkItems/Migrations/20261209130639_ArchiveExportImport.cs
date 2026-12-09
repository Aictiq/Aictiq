using System;
using Aictiq.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.WorkItems.Migrations
{
    /// <inheritdoc />
    public partial class ArchiveExportImport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "archive_export_jobs",
                schema: "work",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    scope = table.Column<short>(type: "smallint", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: true),
                    project_key = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: true),
                    organization_slug = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    requested_by = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    status = table.Column<short>(type: "smallint", nullable: false),
                    total_steps = table.Column<int>(type: "integer", nullable: false),
                    processed_steps = table.Column<int>(type: "integer", nullable: false),
                    items = table.Column<int>(type: "integer", nullable: false),
                    attachments = table.Column<int>(type: "integer", nullable: false),
                    missing_attachments = table.Column<int>(type: "integer", nullable: false),
                    object_key = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    file_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    size_bytes = table.Column<long>(type: "bigint", nullable: true),
                    error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    heartbeat_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_archive_export_jobs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "archive_import_jobs",
                schema: "work",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_slug = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    requested_by = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    scope = table.Column<short>(type: "smallint", nullable: false),
                    file_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    object_key = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    source_organization = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    exported_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    schema_version = table.Column<int>(type: "integer", nullable: false),
                    projects = table.Column<string>(type: "jsonb", nullable: false),
                    status = table.Column<short>(type: "smallint", nullable: false),
                    total_steps = table.Column<int>(type: "integer", nullable: false),
                    processed_steps = table.Column<int>(type: "integer", nullable: false),
                    failures = table.Column<string>(type: "jsonb", nullable: false),
                    error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    heartbeat_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    organization_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_archive_import_jobs", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_archive_export_jobs_expires_at",
                schema: "work",
                table: "archive_export_jobs",
                column: "expires_at",
                filter: "object_key IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_archive_export_jobs_organization_id_requested_by_created_at",
                schema: "work",
                table: "archive_export_jobs",
                columns: new[] { "organization_id", "requested_by", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_archive_export_jobs_status_created_at",
                schema: "work",
                table: "archive_export_jobs",
                columns: new[] { "status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_archive_import_jobs_organization_id_created_at",
                schema: "work",
                table: "archive_import_jobs",
                columns: new[] { "organization_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_archive_import_jobs_status_created_at",
                schema: "work",
                table: "archive_import_jobs",
                columns: new[] { "status", "created_at" });

            TenantRls.Enable(migrationBuilder, "work", "archive_export_jobs", "archive_import_jobs");
            // A deleted project takes its exports with it; a deleted organization its imports too.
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
                DELETE FROM work.project_sequences WHERE organization_id = org;
                SET LOCAL app.work_purge = 'off';
            END;
            $$;
            """);

            migrationBuilder.DropTable(
                name: "archive_export_jobs",
                schema: "work");

            migrationBuilder.DropTable(
                name: "archive_import_jobs",
                schema: "work");
        }
    }
}
