using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.Identity.Migrations;

/// <summary>
/// Wakes the outbox processor when a transaction that wrote outbox rows commits, rather than
/// at its next poll. A NOTIFY inside a transaction is delivered on commit and dropped on
/// rollback, so the trigger cannot announce a row nobody will ever see. Once per statement:
/// the processor only needs to know there is work, not how much.
/// </summary>
public partial class OutboxNotifyOnInsert : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE FUNCTION shared.notify_outbox() RETURNS trigger AS $$
            BEGIN
                -- OutboxProcessor.Channel
                PERFORM pg_notify('aictiq_outbox', '');
                RETURN NULL;
            END;
            $$ LANGUAGE plpgsql;

            CREATE TRIGGER trg_outbox_messages_notify
                AFTER INSERT ON shared.outbox_messages
                FOR EACH STATEMENT EXECUTE FUNCTION shared.notify_outbox();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS trg_outbox_messages_notify ON shared.outbox_messages;
            DROP FUNCTION IF EXISTS shared.notify_outbox();
            """);
    }
}
