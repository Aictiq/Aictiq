using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Integrations;
using Aictiq.Modules.Integrations.Endpoints;
using Aictiq.Modules.Tenancy.Endpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Aictiq.IntegrationTests.Integrations;

/// <summary>
/// The GitHub webhook inbox, as the database role production uses. A delivery names an
/// installation, the installation names the organization, and only that organization's
/// Admins may list or reprocess the delivery.
/// </summary>
[Trait("Category", "Integrations")]
public sealed class GitHubDeliveryTests(PostgresFixture postgres, GarageFixture garage) : IAsyncLifetime
{
    private const string Secret = "webhook-secret";
    private const long AcmeInstallation = 7001;
    private const long GlobexInstallation = 7002;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ApiTestContext _context = null!;
    private HttpClient _acme = null!;
    private HttpClient _globex = null!;

    public async ValueTask InitializeAsync()
    {
        _context = await ApiTestContext.CreateAsync(postgres, garage, "github_delivery", appRole: true, configure: settings =>
        {
            settings["GitHub:AppId"] = "1234";
            settings["GitHub:AppSlug"] = "aictiq-test";
            settings["GitHub:PrivateKey"] = "unused";
            settings["GitHub:WebhookSecret"] = Secret;
        });
        _acme = await OrganizationAsync("acme", AcmeInstallation);
        _globex = await OrganizationAsync("globex", GlobexInstallation);
    }

    public async ValueTask DisposeAsync()
    {
        _acme?.Dispose();
        _globex?.Dispose();
        await _context.DisposeAsync();
    }

    [Fact]
    public async Task a_delivery_is_listed_and_reprocessed_only_by_the_organization_of_its_installation()
    {
        Assert.Equal(HttpStatusCode.Accepted, await DeliverAsync("d-acme", "push", AcmeInstallation));
        Assert.Equal(HttpStatusCode.Accepted, await DeliverAsync("d-globex", "push", GlobexInstallation));

        Assert.Equal(["d-acme"], await DeliveriesAsync(_acme, "acme"));
        Assert.Equal(["d-globex"], await DeliveriesAsync(_globex, "globex"));

        Assert.Equal(HttpStatusCode.NotFound, await ReprocessAsync(_globex, "globex", "d-acme"));
        Assert.Equal(HttpStatusCode.Accepted, await ReprocessAsync(_acme, "acme", "d-acme"));
        // One event from the webhook and one from the reprocess, none from the refused one.
        Assert.Equal(2L, await AdminScalarAsync("SELECT count(*) FROM shared.outbox_messages WHERE payload::text LIKE '%d-acme%'"));
    }

    [Fact]
    public async Task a_delivery_without_an_organization_reaches_nobody()
    {
        await AdminAsync("""
            INSERT INTO integrations.github_deliveries (delivery_id, installation_id, organization_id, event_type, payload, received_at)
            VALUES ('d-legacy', 9999, NULL, 'push', '{}', now())
            """);

        Assert.Empty(await DeliveriesAsync(_acme, "acme"));
        Assert.Equal(HttpStatusCode.NotFound, await ReprocessAsync(_acme, "acme", "d-legacy"));

        // Not the endpoint's filter alone: the app role cannot read or write such a row.
        await using var app = await AppConnectionAsync(await OrganizationIdAsync("acme"), "");
        Assert.Equal(0L, await ScalarAsync(app, "SELECT count(*) FROM integrations.github_deliveries"));
        var refused = await Assert.ThrowsAsync<PostgresException>(() => ScalarAsync(app, """
            INSERT INTO integrations.github_deliveries (delivery_id, event_type, payload, received_at) VALUES ('d-null', 'push', '{}', now())
            """));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
    }

    [Fact]
    public async Task an_unlinked_installations_delivery_is_not_kept_and_works_when_redelivered_after_linking()
    {
        Assert.Equal(HttpStatusCode.OK, await DeliverAsync("d-early", "push", 7003));
        Assert.Equal(HttpStatusCode.OK, await DeliverAsync("d-ping", "ping", null));
        Assert.Equal(0L, await AdminScalarAsync("SELECT count(*) FROM integrations.github_deliveries"));

        await LinkAsync("acme", 7003);
        Assert.Equal(HttpStatusCode.Accepted, await DeliverAsync("d-early", "push", 7003));
        // GitHub's next redelivery of the same id is a no-op.
        Assert.Equal(HttpStatusCode.OK, await DeliverAsync("d-early", "push", 7003));

        Assert.Equal(["d-early"], await DeliveriesAsync(_acme, "acme"));
        Assert.Equal(1L, await AdminScalarAsync("SELECT count(*) FROM shared.outbox_messages WHERE payload::text LIKE '%d-early%'"));
    }

    [Fact]
    public async Task installation_events_change_only_their_own_installation_and_cannot_undo_a_disconnect()
    {
        await DeliverAsync("d-1", "installation", AcmeInstallation, "suspend");
        Assert.Equal(["suspended"], await StatusesAsync(_acme, "acme"));
        Assert.Equal(["active"], await StatusesAsync(_globex, "globex"));

        await DeliverAsync("d-2", "installation", AcmeInstallation, "unsuspend");
        Assert.Equal(["active"], await StatusesAsync(_acme, "acme"));

        (await _acme.DeleteAsync($"/api/v1/orgs/acme/github/installations/{AcmeInstallation}", Ct)).EnsureSuccessStatusCode();
        await DeliverAsync("d-3", "installation", AcmeInstallation, "suspend");
        await DeliverAsync("d-4", "installation", AcmeInstallation, "unsuspend");
        Assert.Equal(["deleted"], await StatusesAsync(_acme, "acme"));

        await DeliverAsync("d-5", "installation", GlobexInstallation, "deleted");
        Assert.Equal(["deleted"], await StatusesAsync(_globex, "globex"));
    }

    [Fact]
    public async Task an_unsigned_delivery_is_refused()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, await DeliverAsync("d-forged", "push", AcmeInstallation, secret: "guess"));
        Assert.Empty(await DeliveriesAsync(_acme, "acme"));
    }

    [Fact]
    public async Task the_installation_capability_reads_exactly_its_own_row()
    {
        await using (var none = await AppConnectionAsync(null, ""))
            Assert.Equal(0L, await ScalarAsync(none, "SELECT count(*) FROM integrations.github_installations"));

        await using var app = await AppConnectionAsync(null, AcmeInstallation.ToString());
        Assert.Equal(1L, await ScalarAsync(app, "SELECT count(*) FROM integrations.github_installations"));
        Assert.Equal(AcmeInstallation, await ScalarAsync(app, "SELECT installation_id FROM integrations.github_installations"));
        // It opens no other table, and cannot change the row it finds.
        Assert.Equal(0L, await ScalarAsync(app, "SELECT count(*) FROM integrations.repo_bindings"));
        await using var update = new NpgsqlCommand("UPDATE integrations.github_installations SET account_login = 'hijacked'", app);
        Assert.Equal(0, await update.ExecuteNonQueryAsync(Ct));
    }

    [Fact]
    public async Task the_migration_gives_old_deliveries_to_the_organization_that_had_the_installation()
    {
        // An external cluster's owner is no superuser, so FORCE ROW LEVEL SECURITY binds it.
        var connectionString = await postgres.CreateDatabaseAsync("github_delivery_backfill");
        var owner = $"aictiq_owner_{Guid.NewGuid():N}";
        var database = new NpgsqlConnectionStringBuilder(connectionString).Database;
        await ExecuteAsync(connectionString, $"""
            CREATE ROLE "{owner}" LOGIN PASSWORD 'owner-test-password';
            ALTER DATABASE "{database}" OWNER TO "{owner}";
            """);
        var ownerConnectionString = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Username = owner, Password = "owner-test-password", Pooling = false,
        }.ConnectionString;
        try
        {
            await using var db = new IntegrationsDbContext(new DbContextOptionsBuilder<IntegrationsDbContext>()
                .UseNpgsql(ownerConnectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", "integrations"))
                .UseSnakeCaseNamingConvention().Options);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20260914100006_RlsTenantIsolation", Ct);
            var organization = Guid.NewGuid();
            await ExecuteAsync(connectionString, $"""
                INSERT INTO integrations.github_installations
                    (id, installation_id, account_login, account_type, status, created_at, updated_at, organization_id)
                VALUES (gen_random_uuid(), 1, 'acme', 'Organization', 0, '2026-10-01', '2026-10-01', '{organization}');
                INSERT INTO integrations.github_deliveries (delivery_id, installation_id, event_type, payload, received_at)
                VALUES ('before-link', 1, 'push', '{"{}"}', '2026-09-30'),
                       ('linked', 1, 'push', '{"{}"}', '2026-10-02'),
                       ('stranger', 2, 'push', '{"{}"}', '2026-10-02');
                """);

            await migrator.MigrateAsync(cancellationToken: Ct);

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(Ct);
            Assert.Equal("linked", await ScalarAsync(connection,
                $"SELECT string_agg(delivery_id, ',') FROM integrations.github_deliveries WHERE organization_id = '{organization}'"));
            Assert.Equal(2L, await ScalarAsync(connection, "SELECT count(*) FROM integrations.github_deliveries WHERE organization_id IS NULL"));
            Assert.Equal(2L, await ScalarAsync(connection, """
                SELECT count(*) FROM pg_class WHERE relforcerowsecurity
                AND oid IN ('integrations.github_deliveries'::regclass, 'integrations.github_installations'::regclass)
                """));
        }
        finally
        {
            await postgres.DropDatabaseAsync(connectionString);
            await using var admin = new NpgsqlConnection(_context.ConnectionString);
            await admin.OpenAsync(CancellationToken.None);
            await using var drop = new NpgsqlCommand($"DROP ROLE IF EXISTS \"{owner}\"", admin);
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    // --------------------------------------------------------------------------- helpers

    private async Task<HttpClient> OrganizationAsync(string slug, long installation)
    {
        var client = _context.ClientFor(await _context.RegisterAsync($"{slug}@test.local"));
        (await client.PostAsJsonAsync("/api/v1/orgs", new CreateOrganizationRequest(slug, slug, null, null), Ct)).EnsureSuccessStatusCode();
        await LinkAsync(slug, installation);
        return client;
    }

    private async Task LinkAsync(string slug, long installation) => await AdminAsync($"""
        INSERT INTO integrations.github_installations
            (id, installation_id, account_login, account_type, status, created_at, updated_at, organization_id)
        VALUES (gen_random_uuid(), {installation}, '{slug}', 'Organization', 0, now(), now(), '{await OrganizationIdAsync(slug)}')
        """);

    private async Task<Guid> OrganizationIdAsync(string slug) =>
        (Guid)(await AdminScalarAsync($"SELECT id FROM tenancy.organizations WHERE slug = '{slug}'"))!;

    private async Task<HttpStatusCode> DeliverAsync(string id, string eventType, long? installation, string action = "none", string secret = Secret)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(installation is { } value
            ? (object)new { action, installation = new { id = value } }
            : new { action });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/github") { Content = new ByteArrayContent(body) };
        request.Headers.Add("X-GitHub-Delivery", id);
        request.Headers.Add("X-GitHub-Event", eventType);
        request.Headers.Add("X-Hub-Signature-256", $"sha256={Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body))}");
        using var github = _context.Anonymous();
        return (await github.SendAsync(request, Ct)).StatusCode;
    }

    private static async Task<string[]> DeliveriesAsync(HttpClient client, string slug) =>
        [.. (await client.GetFromJsonAsync<List<GitHubDeliveryView>>($"/api/v1/orgs/{slug}/github/deliveries", ApiTestContext.Json, Ct))!.Select(x => x.DeliveryId)];

    private static async Task<HttpStatusCode> ReprocessAsync(HttpClient client, string slug, string deliveryId) =>
        (await client.PostAsync($"/api/v1/orgs/{slug}/github/deliveries/{deliveryId}/reprocess", null, Ct)).StatusCode;

    private static async Task<string[]> StatusesAsync(HttpClient client, string slug) =>
        [.. (await client.GetFromJsonAsync<JsonElement>($"/api/v1/orgs/{slug}/github/installations", Ct)).EnumerateArray().Select(x => x.GetProperty("status").GetString()!)];

    /// <summary>A hand-written connection as the API's own database login.</summary>
    private async Task<NpgsqlConnection> AppConnectionAsync(Guid? organizationId, string installation)
    {
        var connection = await _context.Factory.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(Ct);
        await using var set = new NpgsqlCommand(
            "SELECT set_config('app.org_id', @org, false), set_config('app.github_installation_id', @installation, false)", connection);
        set.Parameters.AddWithValue("org", organizationId?.ToString() ?? "");
        set.Parameters.AddWithValue("installation", installation);
        await set.ExecuteNonQueryAsync(Ct);
        return connection;
    }

    private Task AdminAsync(string sql) => ExecuteAsync(_context.ConnectionString, sql);

    private async Task<object?> AdminScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_context.ConnectionString);
        await connection.OpenAsync(Ct);
        return await ScalarAsync(connection, sql);
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
