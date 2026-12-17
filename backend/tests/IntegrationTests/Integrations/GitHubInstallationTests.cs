using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Identity.Auth;
using Aictiq.Modules.Identity.Endpoints;
using Aictiq.Modules.Integrations;
using Aictiq.Modules.Integrations.Endpoints;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Aictiq.IntegrationTests.Integrations;

/// <summary>
/// Linking a GitHub App installation, as the database role production uses. The
/// installation id on the callback is whatever the caller typed, so only a GitHub user who
/// administers the installation may link it, and the tokens it yields reach one repository.
/// </summary>
[Trait("Category", "Integrations")]
public sealed class GitHubInstallationTests(PostgresFixture postgres, GarageFixture garage) : IAsyncLifetime
{
    private const long Installation = 7001;
    private const string Setup = "/integrations/github/setup";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeGitHub _github = new();
    private ApiTestContext _context = null!;

    public async ValueTask InitializeAsync()
    {
        _context = await ApiTestContext.CreateAsync(postgres, garage, "github_installation",
            configure: _github.Configure, configureServices: _github.Install, appRole: true);
        _github.Installations[Installation] = [11, 12];
        _github.Users["owner"] = [(Installation, 11, true), (Installation, 12, true)];
    }

    public async ValueTask DisposeAsync() => await _context.DisposeAsync();

    [Fact]
    public async Task a_browser_is_sent_to_authorize_and_then_links_the_installation_it_administers()
    {
        using var browser = await BrowserAsync("ada@test.local", "acme");
        var state = await StateAsync(browser, "acme");

        var authorize = await browser.GetAsync($"{Setup}?installation_id={Installation}&setup_action=install&state={Uri.EscapeDataString(state)}", Ct);

        Assert.Equal(HttpStatusCode.Redirect, authorize.StatusCode);
        Assert.Equal("https://github.com/login/oauth/authorize", authorize.Headers.Location!.GetLeftPart(UriPartial.Path));
        var query = HttpUtility.ParseQueryString(authorize.Headers.Location.Query);
        Assert.Equal("Iv1.client", query["client_id"]);
        Assert.EndsWith(Setup, query["redirect_uri"]);
        Assert.Empty(await InstallationsAsync(browser, "acme"));

        // GitHub names no installation on this leg, and one added to the URL changes nothing.
        var linked = await browser.GetAsync($"{Setup}?code=owner&installation_id=1&state={Uri.EscapeDataString(query["state"]!)}", Ct);

        Assert.Equal(HttpStatusCode.OK, linked.StatusCode);
        Assert.Equal(Installation, Assert.Single(await InstallationsAsync(browser, "acme")).InstallationId);
    }

    [Fact]
    public async Task a_code_that_arrives_with_the_installation_links_it_in_one_step_and_again()
    {
        using var browser = await BrowserAsync("ada@test.local", "acme");

        Assert.Equal(HttpStatusCode.OK, (await LinkAsync(browser, "acme", "owner")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LinkAsync(browser, "acme", "owner")).StatusCode);

        Assert.Single(await InstallationsAsync(browser, "acme"));
    }

    [Fact]
    public async Task an_installation_the_user_does_not_administer_is_refused()
    {
        using var attacker = await BrowserAsync("mallory@test.local", "mallory");
        _github.Users["stranger"] = [(9, 99, true)];
        // GitHub lists the installation to both of these people.
        _github.Users["reader"] = [(Installation, 11, false)];
        _github.Users["one-repo-admin"] = [(Installation, 11, true)];
        _github.Installations[7002] = [];
        _github.Users["empty"] = [(7002, 0, true)];
        _github.Installations[7003] = [31];
        _github.Suspended.Add(7003);
        _github.Users["suspended"] = [(7003, 31, true)];

        foreach (var (code, installation) in new[]
                 {
                     ("stranger", Installation), ("reader", Installation), ("one-repo-admin", Installation),
                     ("owner", 404404), ("empty", 7002), ("suspended", 7003),
                 })
        {
            Assert.Equal((code, HttpStatusCode.Forbidden), (code, (await LinkAsync(attacker, "mallory", code, installation)).StatusCode));
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await LinkAsync(attacker, "mallory", "made-up")).StatusCode);
        var declined = await attacker.GetAsync($"{Setup}?error=access_denied&state={Uri.EscapeDataString(await StateAsync(attacker, "mallory"))}", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, declined.StatusCode);

        Assert.Empty(await InstallationsAsync(attacker, "mallory"));
        Assert.Equal(HttpStatusCode.NotFound,
            (await attacker.GetAsync($"/api/v1/orgs/mallory/github/installations/{Installation}/repositories", Ct)).StatusCode);
    }

    [Fact]
    public async Task an_administrator_of_more_repositories_than_one_page_is_recognized()
    {
        using var browser = await BrowserAsync("ada@test.local", "acme");
        _github.Installations[Installation] = [.. Enumerable.Range(1, 150).Select(x => (long)x)];
        _github.Users["owner"] = [.. Enumerable.Range(1, 150).Select(x => (Installation, (long)x, true))];
        _github.Users["all-but-the-last"] = [.. Enumerable.Range(1, 150).Select(x => (Installation, (long)x, x < 150))];

        Assert.Equal(HttpStatusCode.Forbidden, (await LinkAsync(browser, "acme", "all-but-the-last")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LinkAsync(browser, "acme", "owner")).StatusCode);
    }

    [Fact]
    public async Task an_installation_linked_to_another_organization_is_a_conflict()
    {
        using var first = await BrowserAsync("ada@test.local", "acme");
        using var second = await BrowserAsync("grace@test.local", "globex");
        (await LinkAsync(first, "acme", "owner")).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Conflict, (await LinkAsync(second, "globex", "owner")).StatusCode);

        Assert.Empty(await InstallationsAsync(second, "globex"));
        Assert.Single(await InstallationsAsync(first, "acme"));
    }

    [Fact]
    public async Task a_state_only_works_for_the_person_and_the_organization_it_was_made_for()
    {
        using var ada = await BrowserAsync("ada@test.local", "acme");
        using var mallory = await BrowserAsync("mallory@test.local", "mallory");
        var state = await StateAsync(mallory, "mallory");

        // The lure: someone who does administer the installation opens the attacker's link.
        var lured = await ada.GetAsync($"{Setup}?code=owner&installation_id={Installation}&state={Uri.EscapeDataString(state)}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, lured.StatusCode);

        // A token bound to one organization cannot finish a link for another one.
        var second = await ada.PostAsJsonAsync("/api/v1/orgs", new CreateOrganizationRequest("Second", "second", null, null), Ct);
        var secondId = (await second.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        var token = await ada.PostAsJsonAsync("/api/v1/me/tokens",
            new CreateAccessTokenRequest("bound", [Scopes.Admin], secondId, null), ApiTestContext.Json, Ct);
        using var bound = _context.Anonymous();
        bound.DefaultRequestHeaders.Authorization = new("Bearer",
            (await token.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("secret").GetString());
        var elsewhere = await bound.GetAsync(
            $"{Setup}?code=owner&installation_id={Installation}&state={Uri.EscapeDataString(await StateAsync(ada, "acme"))}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, elsewhere.StatusCode);

        var forged = await ada.GetAsync($"{Setup}?code=owner&installation_id={Installation}&state={Uri.EscapeDataString(state + "x")}", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.DoesNotContain("/login/oauth/access_token", _github.Paths);
        Assert.Empty(await InstallationsAsync(mallory, "mallory"));
    }

    [Fact]
    public async Task a_run_token_reaches_only_the_bound_repository_with_what_a_run_needs()
    {
        using var browser = await BrowserAsync("ada@test.local", "acme");
        (await LinkAsync(browser, "acme", "owner")).EnsureSuccessStatusCode();
        var created = await browser.PostAsJsonAsync("/api/v1/orgs/acme/projects", new { key = "WEB", name = "Web" }, Ct);
        created.EnsureSuccessStatusCode();
        var projectId = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        foreach (var repoId in new[] { 11, 12 })
            (await browser.PostAsJsonAsync("/api/v1/orgs/acme/projects/WEB/github/bindings/", new { repoId }, Ct)).EnsureSuccessStatusCode();
        // Everything so far only listed repositories.
        Assert.All(_github.TokenRequests, x => Assert.Equal("""{"metadata":"read"}""", x.GetProperty("permissions").GetRawText()));

        Assert.NotNull(await CloneTokenAsync(projectId, "acme/repo-11"));
        var first = _github.TokenRequests[^1];
        Assert.Equal("[11]", first.GetProperty("repository_ids").GetRawText());
        Assert.Equal("""{"metadata":"read","contents":"write","pull_requests":"write"}""", first.GetProperty("permissions").GetRawText());

        // The second repository is not served the first one's cached token. The App may also
        // have been granted less than a run would like, which must not refuse the token.
        _github.Granted["contents"] = "read";
        _github.Granted.Remove("pull_requests");
        Assert.NotNull(await CloneTokenAsync(projectId, "acme/repo-12"));
        var second = _github.TokenRequests[^1];
        Assert.Equal("[12]", second.GetProperty("repository_ids").GetRawText());
        Assert.Equal("""{"metadata":"read","contents":"read"}""", second.GetProperty("permissions").GetRawText());

        Assert.Null(await CloneTokenAsync(projectId, "acme/repo-13"));
    }

    [Fact]
    public async Task a_repository_removed_from_the_installation_yields_no_token()
    {
        using var browser = await BrowserAsync("ada@test.local", "acme");
        (await LinkAsync(browser, "acme", "owner")).EnsureSuccessStatusCode();
        var created = await browser.PostAsJsonAsync("/api/v1/orgs/acme/projects", new { key = "WEB", name = "Web" }, Ct);
        var projectId = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        (await browser.PostAsJsonAsync("/api/v1/orgs/acme/projects/WEB/github/bindings/", new { repoId = 11 }, Ct)).EnsureSuccessStatusCode();
        _github.Installations[Installation] = [12];

        Assert.Null(await CloneTokenAsync(projectId, "acme/repo-11"));
    }

    [Fact]
    public async Task without_an_oauth_client_nothing_can_be_linked()
    {
        var github = new FakeGitHub();
        await using var context = await ApiTestContext.CreateAsync(postgres, garage, "github_no_oauth",
            configure: settings => { github.Configure(settings); settings["GitHub:ClientSecret"] = ""; },
            configureServices: github.Install);
        (await context.Admin.PostAsJsonAsync("/api/v1/orgs", new CreateOrganizationRequest("Acme", "acme", null, null), Ct)).EnsureSuccessStatusCode();

        var start = await context.Admin.GetAsync("/api/v1/orgs/acme/github/install-url", Ct);
        Assert.Equal(HttpStatusCode.Conflict, start.StatusCode);
        Assert.Contains("GitHub:ClientSecret", await start.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.Conflict, (await context.Admin.GetAsync($"{Setup}?installation_id={Installation}&state=x", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await context.Admin.GetAsync("/api/v1/orgs/acme/github/installations", Ct)).StatusCode);
    }

    // --------------------------------------------------------------------------- helpers

    /// <summary>A signed-in browser: a session cookie, no organization in the credential, redirects visible.</summary>
    private async Task<HttpClient> BrowserAsync(string email, string orgSlug)
    {
        await _context.RegisterAsync(email);
        var browser = _context.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        browser.DefaultRequestHeaders.Add(AuthCookies.RequestHeaderName, "1");
        (await browser.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, ApiTestContext.DefaultPassword), Ct)).EnsureSuccessStatusCode();
        (await browser.PostAsJsonAsync("/api/v1/orgs", new CreateOrganizationRequest(orgSlug, orgSlug, null, null), Ct)).EnsureSuccessStatusCode();
        return browser;
    }

    private static async Task<string> StateAsync(HttpClient client, string orgSlug)
    {
        var start = await client.GetFromJsonAsync<JsonElement>($"/api/v1/orgs/{orgSlug}/github/install-url", Ct);
        return HttpUtility.ParseQueryString(new Uri(start.GetProperty("url").GetString()!).Query)["state"]!;
    }

    private static async Task<HttpResponseMessage> LinkAsync(HttpClient client, string orgSlug, string code, long installation = Installation) =>
        await client.GetAsync($"{Setup}?code={code}&installation_id={installation}&state={Uri.EscapeDataString(await StateAsync(client, orgSlug))}", Ct);

    private static async Task<List<GitHubInstallationView>> InstallationsAsync(HttpClient client, string orgSlug) =>
        (await client.GetFromJsonAsync<List<GitHubInstallationView>>($"/api/v1/orgs/{orgSlug}/github/installations", ApiTestContext.Json, Ct))!;

    private async Task<string?> CloneTokenAsync(Guid projectId, string fullName)
    {
        await using var scope = _context.Factory.Services.CreateAsyncScope();
        using var connection = new Npgsql.NpgsqlConnection(_context.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new Npgsql.NpgsqlCommand("SELECT id FROM tenancy.organizations WHERE slug = 'acme'", connection);
        var organizationId = (Guid)(await command.ExecuteScalarAsync(Ct))!;
        using var tenant = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(organizationId);
        return await scope.ServiceProvider.GetRequiredService<IRepositoryCredentials>().GetCloneTokenAsync(projectId, fullName, Ct);
    }
}
