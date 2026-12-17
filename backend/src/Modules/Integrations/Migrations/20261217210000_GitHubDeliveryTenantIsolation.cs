using Aictiq.Modules.Integrations;
using Aictiq.SharedKernel.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aictiq.Modules.Integrations.Migrations;

[DbContext(typeof(IntegrationsDbContext))]
[Migration("20261217210000_GitHubDeliveryTenantIsolation")]
public partial class GitHubDeliveryTenantIsolation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Deliveries used to be stored without an organization, and every tenant could read
        // those. Give them to the organization that had the installation linked when they
        // arrived; the rest belong to nobody and no tenant sees them any more. FORCE binds
        // the table owner too, so it is lifted for the backfill.
        migrationBuilder.Sql("""
            ALTER TABLE integrations.github_deliveries NO FORCE ROW LEVEL SECURITY;
            ALTER TABLE integrations.github_installations NO FORCE ROW LEVEL SECURITY;
            UPDATE integrations.github_deliveries delivery
                SET organization_id = installation.organization_id
                FROM integrations.github_installations installation
                WHERE delivery.organization_id IS NULL
                  AND installation.installation_id = delivery.installation_id
                  AND delivery.received_at >= installation.created_at;
            ALTER TABLE integrations.github_installations FORCE ROW LEVEL SECURITY;
            """);
        TenantRls.Enable(migrationBuilder, "integrations", "github_deliveries");
        migrationBuilder.Sql("""
            CREATE POLICY aictiq_github_installation_lookup ON integrations.github_installations
                FOR SELECT TO aictiq_app
                USING (installation_id = NULLIF(current_setting('app.github_installation_id', true), '')::bigint);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP POLICY IF EXISTS aictiq_github_installation_lookup ON integrations.github_installations;");
        TenantRls.EnableNullableTenant(migrationBuilder, "integrations", "github_deliveries");
    }
}
