using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.Identity.Migrations;

/// <summary>
/// The earliest time a failed outbox message may be claimed again. It lives in the row so
/// retry spacing holds across processor instances and full batches.
/// </summary>
public partial class OutboxRetryBackoff : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "next_attempt_at",
            schema: "shared",
            table: "outbox_messages",
            type: "timestamp with time zone",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "next_attempt_at",
            schema: "shared",
            table: "outbox_messages");
    }
}
