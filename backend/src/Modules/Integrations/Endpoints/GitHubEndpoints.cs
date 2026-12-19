using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Aictiq.Modules.Integrations.Contracts;
using Aictiq.Modules.Integrations.Domain;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Email;
using Aictiq.SharedKernel.Outbox;
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.Integrations.Endpoints;

public sealed record GitHubInstallationView(long InstallationId, string AccountLogin, string AccountType,
    GitHubInstallationStatus Status, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
public sealed record GitHubRepositoryView(long Id, string FullName, long InstallationId);
public sealed record RepoBindingView(Guid Id, long RepoId, long InstallationId, string FullName,
    Guid? OnPullRequestOpenedStateId, Guid? OnPullRequestMergedStateId, DateTimeOffset CreatedAt);
public sealed record BindRepositoryRequest(long RepoId);
public sealed record UpdatePullRequestRulesRequest(Guid? OnPullRequestOpenedStateId, Guid? OnPullRequestMergedStateId);
public sealed record GitHubDeliveryView(string DeliveryId, long? InstallationId, string EventType, string? Action,
    string Status, DateTimeOffset ReceivedAt, DateTimeOffset? ProcessedAt, string? LastError);

public static class GitHubEndpoints
{
    private const string SetupPath = "/integrations/github/setup";

    /// <summary>Maps versioned, authenticated organization/project routes.</summary>
    public static IEndpointRouteBuilder MapGitHubApiEndpoints(this IEndpointRouteBuilder api)
    {
        var orgs = api.MapGroup("/orgs/{orgSlug}/github").WithTags("GitHub").RequireAuthorization();
        orgs.MapGet("/install-url", InstallUrl).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Admin);
        orgs.MapGet("/installations", ListInstallations).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Read);
        orgs.MapGet("/installations/{installationId:long}/repositories", ListRepositories)
            .RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Read);
        orgs.MapDelete("/installations/{installationId:long}", Disconnect).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Admin);
        orgs.MapGet("/deliveries", ListDeliveries).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Read);
        orgs.MapPost("/deliveries/{deliveryId}/reprocess", Reprocess).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Admin);

        var projects = api.MapGroup("/orgs/{orgSlug}/projects/{projectKey}/github/bindings")
            .WithTags("GitHub").RequireAuthorization();
        projects.MapGet("/", ListBindings).RequireProjectRole(ProjectRole.Guest).RequireScope(Scopes.Read);
        projects.MapPost("/", Bind).RequireProjectRole(ProjectRole.Admin).RequireProjectWritable().RequireScope(Scopes.Write);
        projects.MapPut("/{repoId:long}/pull-request-rules", UpdatePullRequestRules).RequireProjectRole(ProjectRole.Admin).RequireProjectWritable().RequireScope(Scopes.Write);
        projects.MapDelete("/{repoId:long}", Unbind).RequireProjectRole(ProjectRole.Admin).RequireProjectWritable().RequireScope(Scopes.Write);
        return api;
    }

    /// <summary>
    /// Maps the unversioned redirect endpoint, which is both the GitHub App's setup URL and
    /// its user authorization callback. It must not be inside an organization route: the
    /// signed state carries the organization selected before leaving Aictiq.
    /// </summary>
    public static IEndpointRouteBuilder MapGitHubSetupEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(SetupPath, Setup).WithTags("GitHub").RequireAuthorization().RequireScope(Scopes.Admin);
        return endpoints;
    }

    /// <summary>Maps GitHub's public webhook URL, outside the versioned API prefix.</summary>
    public static IEndpointRouteBuilder MapGitHubWebhookEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/webhooks/github", ReceiveWebhook).WithTags("GitHub").AllowAnonymous();
        return endpoints;
    }

    private static IResult InstallUrl(ICurrentTenant tenant, ICurrentUser user, IOptions<GitHubOptions> options, TimeProvider clock)
    {
        var configured = options.Value;
        if (!configured.IsConfigured || user.UserId is not { } userId) return Results.NotFound();
        if (!configured.CanAuthorizeUsers) return CannotAuthorizeUsers();
        var state = GitHubInstallState.Create(new(tenant.OrganizationId!.Value, userId, null), configured.WebhookSecret!, clock);
        return Results.Ok(new { url = $"https://github.com/apps/{configured.AppSlug}/installations/new?state={Uri.EscapeDataString(state)}" });
    }

    /// <summary>
    /// Links an installation to the organization in the signed state. The installation_id on
    /// the URL is only a claim - GitHub documents that it can be spoofed - so nothing is
    /// linked until a GitHub user token shows that this person administers it. GitHub sends
    /// the code for that token along when the App requests user authorization during
    /// installation; when it does not, the browser goes back once to ask for it.
    /// </summary>
    private static async Task<IResult> Setup(
        long? installation_id,
        string? code,
        string? error,
        string? state,
        HttpContext http,
        IntegrationsDbContext db,
        AmbientCurrentTenant tenant,
        ICurrentUser user,
        IProjectAccess access,
        GitHubAppClient github,
        IOptions<GitHubOptions> options,
        IOptions<EmailOptions> email,
        TimeProvider clock,
        CancellationToken ct)
    {
        var configured = options.Value;
        if (!configured.IsConfigured) return Results.NotFound();
        if (!configured.CanAuthorizeUsers) return CannotAuthorizeUsers();
        if (GitHubInstallState.Read(state, configured.WebhookSecret!, clock) is not { } started)
            return Results.BadRequest(new { error = "Invalid or expired GitHub installation state." });
        var organizationId = started.OrganizationId;
        // Only the person who started can finish, and a token bound to one organization
        // cannot link an installation to another.
        if (user.UserId is not { } userId || userId != started.UserId
            || (user.OrganizationId is { } bound && bound != organizationId)
            || await access.GetOrgRoleAsync(userId, organizationId, ct) is not { } role || !role.Satisfies(OrgRole.Admin))
            return Results.NotFound();
        if (!string.IsNullOrEmpty(error)) return InstallationRefused();
        // The signed id wins: it is the one the authorization was requested for.
        if ((started.InstallationId ?? installation_id) is not { } installationId || installationId <= 0)
            return Results.BadRequest(new { error = "GitHub did not name an installation." });

        if (string.IsNullOrEmpty(code))
        {
            var next = GitHubInstallState.Create(started with { InstallationId = installationId }, configured.WebhookSecret!, clock);
            var origin = string.IsNullOrWhiteSpace(email.Value.BaseUrl)
                ? $"{http.Request.Scheme}://{http.Request.Host}"
                : email.Value.BaseUrl.TrimEnd('/');
            return Results.Redirect("https://github.com/login/oauth/authorize"
                + $"?client_id={Uri.EscapeDataString(configured.ClientId!)}"
                + $"&redirect_uri={Uri.EscapeDataString($"{origin}{SetupPath}")}"
                + $"&state={Uri.EscapeDataString(next)}");
        }

        GitHubAccount? account;
        try
        {
            if (await github.ExchangeUserCodeAsync(code, ct) is not { Length: > 0 } userToken)
                return Results.BadRequest(new { error = "Invalid or expired GitHub authorization code." });
            account = await github.FindAdministeredInstallationAsync(userToken, installationId, ct);
        }
        catch (HttpRequestException)
        {
            return Results.Problem(title: "GitHub could not be reached.",
                detail: "The installation was not linked. Connect GitHub again.",
                statusCode: StatusCodes.Status502BadGateway);
        }
        if (account is null) return InstallationRefused();

        // A browser callback has no organization route, so nothing has set the tenant yet.
        using var scope = tenant.Use(organizationId);
        var installation = await db.GitHubInstallations.SingleOrDefaultAsync(x => x.InstallationId == installationId, ct);
        var now = clock.GetUtcNow();
        if (installation is null)
        {
            db.GitHubInstallations.Add(new GitHubInstallation
            {
                OrganizationId = organizationId,
                InstallationId = installationId,
                AccountLogin = account.Login,
                AccountType = account.Type,
                Status = GitHubInstallationStatus.Active,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
        else
        {
            installation.AccountLogin = account.Login;
            installation.AccountType = account.Type;
            installation.Status = GitHubInstallationStatus.Active;
            installation.UpdatedAt = now;
        }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // An installation belongs to one Aictiq organization, and another one's row is
            // invisible here: only the unique index can tell.
            return Results.Conflict(new { error = "This GitHub installation is already linked to another organization." });
        }
        return Results.Ok(new { installationId, accountLogin = account.Login });
    }

    /// <summary>One answer for "no such installation" and "not yours", so ids cannot be probed.</summary>
    private static IResult InstallationRefused() => Results.Problem(
        title: "This GitHub installation cannot be linked.",
        detail: "GitHub did not confirm that you administer every repository in this installation. "
            + "Ask an owner of the GitHub account to connect it.",
        statusCode: StatusCodes.Status403Forbidden);

    private static IResult CannotAuthorizeUsers() => Results.Problem(
        title: "GitHub user authorization is not configured.",
        detail: "Set GitHub:ClientId and GitHub:ClientSecret on this instance to connect GitHub accounts.",
        statusCode: StatusCodes.Status409Conflict);

    private static async Task<IResult> ListInstallations(IntegrationsDbContext db, CancellationToken ct) =>
        Results.Ok(await db.GitHubInstallations.AsNoTracking().OrderBy(x => x.AccountLogin)
            .Select(x => new GitHubInstallationView(x.InstallationId, x.AccountLogin, x.AccountType, x.Status, x.CreatedAt, x.UpdatedAt))
            .ToListAsync(ct));

    private static async Task<IResult> ListRepositories(long installationId, IntegrationsDbContext db, GitHubAppClient github, CancellationToken ct)
    {
        if (!await db.GitHubInstallations.AnyAsync(x => x.InstallationId == installationId && x.Status == GitHubInstallationStatus.Active, ct))
            return Results.NotFound();
        var repositories = await github.ListRepositoriesAsync(installationId, ct);
        return Results.Ok(repositories.Select(x => new GitHubRepositoryView(x.Id, x.FullName, x.InstallationId)));
    }

    private static async Task<IResult> Disconnect(long installationId, IntegrationsDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var installation = await db.GitHubInstallations.SingleOrDefaultAsync(x => x.InstallationId == installationId, ct);
        if (installation is null) return Results.NotFound();
        // GitHub will independently send its installation.deleted webhook. Marking this
        // locally first immediately makes bindings unusable without dropping their audit history.
        installation.Status = GitHubInstallationStatus.Deleted;
        installation.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> ListDeliveries(IntegrationsDbContext db, ICurrentTenant tenant, int page = 1, int pageSize = 50, CancellationToken ct = default)
    {
        page = Math.Max(1, page); pageSize = Math.Clamp(pageSize, 1, 100);
        var organizationId = tenant.OrganizationId!.Value;
        var rows = await db.GitHubDeliveries.AsNoTracking().Where(x => x.OrganizationId == organizationId).OrderByDescending(x => x.ReceivedAt).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new GitHubDeliveryView(x.DeliveryId, x.InstallationId, x.EventType, null, "received", x.ReceivedAt, null, null)).ToListAsync(ct);
        return Results.Ok(rows);
    }

    private static async Task<IResult> Reprocess(string deliveryId, IntegrationsDbContext db, ICurrentTenant tenant, CancellationToken ct)
    {
        var organizationId = tenant.OrganizationId!.Value;
        if (!await db.GitHubDeliveries.AnyAsync(x => x.DeliveryId == deliveryId && x.OrganizationId == organizationId, ct)) return Results.NotFound();
        db.Set<OutboxMessage>().Add(OutboxMessage.From(new GitHubDeliveryReceived(deliveryId, organizationId)));
        await db.SaveChangesAsync(ct);
        return Results.Accepted();
    }

    private static async Task<IResult> ListBindings(HttpContext http, IntegrationsDbContext db, CancellationToken ct)
    {
        var projectId = http.ResolvedProjectId()!.Value;
        return Results.Ok(await db.RepoBindings.AsNoTracking().Where(x => x.ProjectId == projectId)
            .OrderBy(x => x.FullName).Select(x => ToView(x)).ToListAsync(ct));
    }

    private static async Task<IResult> Bind(BindRepositoryRequest request, HttpContext http, IntegrationsDbContext db,
        GitHubAppClient github, ICurrentTenant tenant, TimeProvider clock, CancellationToken ct)
    {
        if (request.RepoId <= 0) return Results.ValidationProblem(new Dictionary<string, string[]> { ["repoId"] = ["A GitHub repository id is required."] });
        var projectId = http.ResolvedProjectId()!.Value;
        if (await db.RepoBindings.AnyAsync(x => x.ProjectId == projectId && x.RepoId == request.RepoId, ct))
            return Results.Conflict(new { error = "This repository is already bound to the project." });

        var installations = await db.GitHubInstallations.AsNoTracking()
            .Where(x => x.Status == GitHubInstallationStatus.Active).Select(x => x.InstallationId).ToListAsync(ct);
        GitHubRepository? repository = null;
        foreach (var installationId in installations)
        {
            repository = (await github.ListRepositoriesAsync(installationId, ct)).FirstOrDefault(x => x.Id == request.RepoId);
            if (repository is not null) break;
        }
        if (repository is null) return Results.NotFound();

        var binding = new RepoBinding
        {
            OrganizationId = tenant.OrganizationId!.Value,
            ProjectId = projectId,
            InstallationId = repository.InstallationId,
            RepoId = repository.Id,
            FullName = repository.FullName,
            CreatedAt = clock.GetUtcNow(),
        };
        db.RepoBindings.Add(binding);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return Results.Conflict(new { error = "This repository is already bound to the project." }); }
        return Results.Created($"{http.Request.Path}/{binding.RepoId}", ToView(binding));
    }

    private static async Task<IResult> Unbind(long repoId, HttpContext http, IntegrationsDbContext db, CancellationToken ct)
    {
        var binding = await db.RepoBindings.SingleOrDefaultAsync(x => x.ProjectId == http.ResolvedProjectId()!.Value && x.RepoId == repoId, ct);
        if (binding is null) return Results.NotFound();
        db.RepoBindings.Remove(binding);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> UpdatePullRequestRules(UpdatePullRequestRulesRequest request, long repoId, HttpContext http,
        IntegrationsDbContext db, CancellationToken ct)
    {
        var binding = await db.RepoBindings.SingleOrDefaultAsync(x => x.ProjectId == http.ResolvedProjectId()!.Value && x.RepoId == repoId, ct);
        if (binding is null) return Results.NotFound();
        binding.OnPullRequestOpenedStateId = request.OnPullRequestOpenedStateId;
        binding.OnPullRequestMergedStateId = request.OnPullRequestMergedStateId;
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToView(binding));
    }

    private static async Task<IResult> ReceiveWebhook(HttpRequest request, IntegrationsDbContext db, AmbientCurrentTenant tenant,
        IOptions<GitHubOptions> options, TimeProvider clock, CancellationToken ct)
    {
        var configured = options.Value;
        if (!configured.IsConfigured) return Results.NotFound();
        var deliveryId = request.Headers["X-GitHub-Delivery"].ToString();
        var eventType = request.Headers["X-GitHub-Event"].ToString();
        if (string.IsNullOrWhiteSpace(deliveryId) || string.IsNullOrWhiteSpace(eventType)) return Results.BadRequest();
        using var payload = new MemoryStream();
        await request.Body.CopyToAsync(payload, ct);
        if (!GitHubWebhookSignature.IsValid(request.Headers["X-Hub-Signature-256"], payload.GetBuffer().AsSpan(0, checked((int)payload.Length)), configured.WebhookSecret))
            return Results.Unauthorized();

        long? installationId = null;
        string? action = null;
        try
        {
            using var json = JsonDocument.Parse(payload.ToArray());
            if (json.RootElement.TryGetProperty("action", out var actionNode)) action = actionNode.GetString();
            if (json.RootElement.TryGetProperty("installation", out var installation) && installation.TryGetProperty("id", out var installationIdNode))
                installationId = installationIdNode.GetInt64();
        }
        catch (JsonException) { return Results.BadRequest(); }

        // One of the sanctioned pre-tenant reads: the signed installation id decides the
        // tenant, and RLS admits exactly that row while the capability is in the session.
        Guid? owner = null;
        if (installationId is { } id)
        {
            using (tenant.UseGitHubInstallation(id))
                owner = await db.GitHubInstallations.IgnoreQueryFilters().Where(x => x.InstallationId == id)
                    .Select(x => (Guid?)x.OrganizationId).SingleOrDefaultAsync(ct);
        }
        // Nobody could see or process a delivery of an installation no organization linked.
        // Not storing it also lets GitHub's redelivery work once the installation is linked.
        if (owner is not { } organizationId) return Results.Ok();

        using var scope = tenant.Use(organizationId);
        if (eventType == "installation")
        {
            var status = action switch
            {
                "deleted" => GitHubInstallationStatus.Deleted,
                "suspend" or "suspended" => GitHubInstallationStatus.Suspended,
                "unsuspend" => GitHubInstallationStatus.Active,
                _ => (GitHubInstallationStatus?)null,
            };
            if (status is { } nextStatus)
            {
                // Disconnecting in Aictiq is final until someone connects again, so a
                // suspension lifted on GitHub must not bring the installation back.
                var installation = await db.GitHubInstallations.SingleOrDefaultAsync(
                    x => x.InstallationId == installationId && x.Status != GitHubInstallationStatus.Deleted, ct);
                if (installation is not null)
                {
                    installation.Status = nextStatus;
                    installation.UpdatedAt = clock.GetUtcNow();
                }
            }
        }
        db.GitHubDeliveries.Add(new GitHubDelivery
        {
            DeliveryId = deliveryId,
            InstallationId = installationId,
            OrganizationId = organizationId,
            EventType = eventType,
            Payload = Encoding.UTF8.GetString(payload.GetBuffer(), 0, checked((int)payload.Length)),
            ReceivedAt = clock.GetUtcNow(),
        });
        db.Set<OutboxMessage>().Add(OutboxMessage.From(new GitHubDeliveryReceived(deliveryId, organizationId)));
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // GitHub redelivers on any ambiguous response. DeliveryId is the inbox PK,
            // therefore a replay has already been durably accepted and is a 200 no-op.
            return Results.Ok();
        }
        return Results.Accepted();
    }

    private static RepoBindingView ToView(RepoBinding binding) =>
        new(binding.Id, binding.RepoId, binding.InstallationId, binding.FullName,
            binding.OnPullRequestOpenedStateId, binding.OnPullRequestMergedStateId, binding.CreatedAt);
}
