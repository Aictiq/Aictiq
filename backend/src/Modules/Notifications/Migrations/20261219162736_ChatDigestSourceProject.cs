using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.Notifications.Migrations;

/// <inheritdoc />
public partial class _20261219162736_ChatDigestSourceProject : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "source_project_id",
            schema: "notify",
            table: "chat_digest_entries",
            type: "uuid",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "source_project_id",
            schema: "notify",
            table: "chat_digest_entries");
    }
}
