using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.WorkItems.Endpoints;

/// <summary>Where a retro template comes from: built into Aictiq, kept for a whole project, or kept for one team.</summary>
public enum RetroTemplateScope { BuiltIn, Project, Team }

/// <summary>
/// One template a retro can start from. A built-in one has a <paramref name="Key"/> and no id or
/// version; a saved one has an <paramref name="Id"/> and a <paramref name="Version"/> to echo back
/// when it is changed or deleted.
/// </summary>
/// <param name="TeamId">The team a team template belongs to; null for the others.</param>
/// <param name="CanManage">Whether the caller may rename, change or delete it: never for a built-in one.</param>
public sealed record RetroTemplateView(Guid? Id, string? Key, RetroTemplateScope Scope, Guid? TeamId, string Name,
    IReadOnlyList<string> Columns, int VotesPerPerson, int MaxVotesPerTarget, bool CanManage, uint? Version);

/// <summary>The templates a team's retro can start from: built-in first, then the team's, then the project's, each by name.</summary>
/// <param name="CanCreateTeamTemplate">Whether the caller may save templates for this team: a project Admin or the team's lead.</param>
/// <param name="CanCreateProjectTemplate">Whether the caller may save templates for every team of the project: a project Admin.</param>
public sealed record RetroTemplatesView(IReadOnlyList<RetroTemplateView> Templates, bool CanCreateTeamTemplate, bool CanCreateProjectTemplate);

/// <param name="TeamId">The team it is for, a team of this project; absent for one every team of the project may use.</param>
/// <param name="Name">1 to 80 characters once trimmed, unique within its team or project ignoring case.</param>
/// <param name="Columns">2 to 6 column names, each 1 to 60 characters once trimmed, no two alike ignoring case.</param>
/// <param name="VotesPerPerson">1 to 20; absent means 5.</param>
/// <param name="MaxVotesPerTarget">1 to <paramref name="VotesPerPerson"/>; absent means 3.</param>
public sealed record CreateRetroTemplateRequest(Guid? TeamId, string? Name, IReadOnlyList<string>? Columns, int? VotesPerPerson = null,
    int? MaxVotesPerTarget = null);

/// <summary>A template's new name, columns or vote limits; an absent field is left as it is. Its team or project never changes.</summary>
public sealed record UpdateRetroTemplateRequest(string? Name, IReadOnlyList<string>? Columns, int? VotesPerPerson, int? MaxVotesPerTarget,
    uint Version);

/// <summary>What a retro starts with: its columns, in order, and its vote limits.</summary>
internal sealed record RetroStartTemplate(IReadOnlyList<string> Columns, short VotesPerPerson, short MaxVotesPerTarget);

/// <summary>
/// A team's and a project's own retro templates (<see cref="RetroTemplate"/>), beside the built-in
/// ones. Anyone who can see the project lists them; a team's are managed by whoever manages the
/// team (a project Admin or its lead, <see cref="TeamAuthority"/>), a project's by a project Admin.
/// </summary>
/// <remarks>
/// A template is only ever copied: a retro started from it takes its columns and vote limits
/// and keeps them, so changing or deleting a template never reaches a retro. Writes refuse in
/// the retro order: 404 for a template whose project the caller cannot see, 403 for one they
/// may not manage, 409 for an archived project or a read-only organization, then a
/// compare-and-swap on the template's version.
/// </remarks>
public static class RetroTemplateEndpoints
{
    public static IEndpointRouteBuilder MapRetroTemplateEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGroup("/orgs/{orgSlug}/teams").WithTags("Retrospectives").RequireAuthorization()
            .MapGet("/{teamId:guid}/retro-templates", List).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        // A team template is a team lead's to save, so the project role only has to let them write;
        // who may save which template is the handler's check, after this one.
        api.MapGroup("/orgs/{orgSlug}/projects/{projectKey}/retro-templates").WithTags("Retrospectives").RequireAuthorization()
            .MapPost("/", Create).RequireProjectRole(ProjectRole.Member).RequireProjectWritable().RequireScope(Scopes.Write);
        var templates = api.MapGroup("/orgs/{orgSlug}/retro-templates").WithTags("Retrospectives").RequireAuthorization();
        templates.MapPatch("/{templateId:guid}", Update).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        templates.MapDelete("/{templateId:guid}", Delete).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        return api;
    }

    /// <summary>
    /// The template a retro starts from, as <see cref="StartRetroRequest"/> names it: a built-in
    /// key, or the id of a template of the retro's own team or of its project as a whole. Any
    /// other id, another team's or another project's, is refused exactly like one that does not
    /// exist, so the answer says nothing about templates the caller cannot use.
    /// </summary>
    internal static async Task<(RetroStartTemplate? Template, IResult? Refusal)> ForStartAsync(WorkItemsDbContext db,
        StartRetroRequest? request, Guid projectId, Guid teamId, CancellationToken ct)
    {
        if (request?.TemplateId is { } templateId)
        {
            if (!string.IsNullOrWhiteSpace(request.Template))
                return (null, RetroEndpoints.Invalid("templateId", "Choose a built-in template or a saved one, not both."));
            var saved = await db.RetroTemplates.AsNoTracking()
                .Where(x => x.Id == templateId && x.ProjectId == projectId && (x.TeamId == null || x.TeamId == teamId))
                .Select(x => new RetroStartTemplate(x.Columns, x.VotesPerPerson, x.MaxVotesPerTarget)).FirstOrDefaultAsync(ct);
            return saved is null
                ? (null, RetroEndpoints.Invalid("templateId", "The template must be one of this team's or this project's."))
                : (saved, null);
        }
        if (BuiltInRetroTemplates.Find(request?.Template) is not { } builtIn)
            return (null, RetroEndpoints.Invalid("template", $"Choose one of: {string.Join(", ", BuiltInRetroTemplates.All.Select(x => x.Key))}."));
        return (new RetroStartTemplate(builtIn.Columns, RetroTemplate.DefaultVotesPerPerson, RetroTemplate.DefaultMaxVotesPerTarget), null);
    }

    /// <remarks>
    /// The <c>canManage</c> flags mean "may change it now", as a team's do: an archived project or
    /// a read-only organization refuses every change, so none is offered.
    /// </remarks>
    private static async Task<IResult> List(Guid teamId, HttpContext http, WorkItemsDbContext db, TenancyDbContext tenancy,
        IProjectAccess projects, IAgentIdentities agents, ICurrentUser user, CancellationToken ct)
    {
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == teamId, ct);
        if (team is null || user.UserId is not { } userId || await projects.GetProjectRoleAsync(userId, team.ProjectId, ct) is not { } role)
            return Results.NotFound();
        var writable = await SprintEndpoints.WriteRefusalAsync(http, tenancy, team.ProjectId, ct) is null;
        var manageTeam = writable && await TeamAuthority.CanManageAsync(tenancy, projects, agents, userId, team.ProjectId, team.Id, ct);
        var manageProject = writable && role == ProjectRole.Admin;

        var saved = await db.RetroTemplates.AsNoTracking()
            .Where(x => x.ProjectId == team.ProjectId && (x.TeamId == null || x.TeamId == teamId)).ToListAsync(ct);
        var builtIns = BuiltInRetroTemplates.All.Select(x => new RetroTemplateView(null, x.Key, RetroTemplateScope.BuiltIn, null, x.Name,
            x.Columns, RetroTemplate.DefaultVotesPerPerson, RetroTemplate.DefaultMaxVotesPerTarget, false, null));
        var own = saved.Select(x => ToView(x, x.TeamId is null ? manageProject : manageTeam))
            .OrderBy(x => x.Scope == RetroTemplateScope.Team ? 0 : 1).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase);
        return Results.Ok(new RetroTemplatesView([.. builtIns, .. own], manageTeam, manageProject));
    }

    private static async Task<IResult> Create(CreateRetroTemplateRequest request, HttpContext http, WorkItemsDbContext db,
        TenancyDbContext tenancy, IProjectAccess projects, IAgentIdentities agents, ICurrentUser user, ICurrentTenant tenant, TimeProvider clock,
        CancellationToken ct)
    {
        var project = http.ResolvedProject()!;
        if (request.TeamId is { } teamId && !await tenancy.Teams.AsNoTracking().AnyAsync(x => x.Id == teamId && x.ProjectId == project.Id, ct))
            return RetroEndpoints.Invalid("teamId", "The team must be a team of this project.");
        if (!await MayManageAsync(tenancy, projects, agents, user.UserId!, project.Id, request.TeamId, ct))
            return Forbidden(request.TeamId);
        var (valid, invalid) = Validate(request.Name, request.Columns ?? [], request.VotesPerPerson ?? RetroTemplate.DefaultVotesPerPerson,
            request.MaxVotesPerTarget ?? RetroTemplate.DefaultMaxVotesPerTarget);
        if (invalid is not null) return invalid;

        var now = clock.GetUtcNow();
        var template = new RetroTemplate
        {
            OrganizationId = tenant.OrganizationId!.Value, ProjectId = project.Id, TeamId = request.TeamId, Name = valid!.Name,
            Columns = [.. valid.Columns], VotesPerPerson = valid.VotesPerPerson, MaxVotesPerTarget = valid.MaxVotesPerTarget,
            CreatedBy = user.UserId!, CreatedAt = now, UpdatedAt = now,
        };
        db.RetroTemplates.Add(template);
        if (await SaveAsync(db, ct) is { } taken) return taken;
        return Results.Created((string?)null, ToView(template, canManage: true));
    }

    private static async Task<IResult> Update(Guid templateId, UpdateRetroTemplateRequest request, HttpContext http, WorkItemsDbContext db,
        TenancyDbContext tenancy, IProjectAccess projects, IAgentIdentities agents, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        var template = await db.RetroTemplates.FirstOrDefaultAsync(x => x.Id == templateId, ct);
        if (template is null) return Results.NotFound();
        if (await ManageRefusalAsync(http, tenancy, projects, agents, user, template, ct) is { } refusal) return refusal;
        var (valid, invalid) = Validate(request.Name ?? template.Name, request.Columns ?? template.Columns,
            request.VotesPerPerson ?? template.VotesPerPerson, request.MaxVotesPerTarget ?? template.MaxVotesPerTarget);
        if (invalid is not null) return invalid;
        if (template.Version != request.Version) return Stale();

        db.Entry(template).Property(x => x.Version).OriginalValue = request.Version;
        template.Name = valid!.Name;
        template.Columns = [.. valid.Columns];
        template.VotesPerPerson = valid.VotesPerPerson;
        template.MaxVotesPerTarget = valid.MaxVotesPerTarget;
        template.UpdatedAt = clock.GetUtcNow();
        if (await SaveAsync(db, ct) is { } taken) return taken;
        return Results.Ok(ToView(template, canManage: true));
    }

    /// <summary>Deletes a template, a compare-and-swap on <paramref name="version"/>. Retros started from it keep their columns.</summary>
    private static async Task<IResult> Delete(Guid templateId, uint? version, HttpContext http, WorkItemsDbContext db, TenancyDbContext tenancy,
        IProjectAccess projects, IAgentIdentities agents, ICurrentUser user, CancellationToken ct)
    {
        var template = await db.RetroTemplates.FirstOrDefaultAsync(x => x.Id == templateId, ct);
        if (template is null) return Results.NotFound();
        if (await ManageRefusalAsync(http, tenancy, projects, agents, user, template, ct) is { } refusal) return refusal;
        if (version is null) return RetroEndpoints.Invalid("version", "Send the template's version, as it was read.");
        if (template.Version != version) return Stale();

        db.Entry(template).Property(x => x.Version).OriginalValue = version.Value;
        db.RetroTemplates.Remove(template);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <summary>404 when the caller cannot see the template's project, 403 when they may not manage it, 409 when the project is read-only.</summary>
    private static async Task<IResult?> ManageRefusalAsync(HttpContext http, TenancyDbContext tenancy, IProjectAccess projects,
        IAgentIdentities agents, ICurrentUser user, RetroTemplate template, CancellationToken ct)
    {
        if (user.UserId is not { } userId || await projects.GetProjectRoleAsync(userId, template.ProjectId, ct) is null) return Results.NotFound();
        if (!await MayManageAsync(tenancy, projects, agents, userId, template.ProjectId, template.TeamId, ct)) return Forbidden(template.TeamId);
        return await SprintEndpoints.WriteRefusalAsync(http, tenancy, template.ProjectId, ct);
    }

    /// <summary>A team's templates are whoever manages the team's; a project's are a project Admin's.</summary>
    private static async Task<bool> MayManageAsync(TenancyDbContext tenancy, IProjectAccess projects, IAgentIdentities agents, string userId,
        Guid projectId, Guid? teamId, CancellationToken ct) =>
        teamId is { } team
            ? await TeamAuthority.CanManageAsync(tenancy, projects, agents, userId, projectId, team, ct)
            : await projects.GetProjectRoleAsync(userId, projectId, ct) == ProjectRole.Admin;

    private sealed record ValidTemplate(string Name, IReadOnlyList<string> Columns, short VotesPerPerson, short MaxVotesPerTarget);

    /// <summary>
    /// The template's fields trimmed, or a 422 naming the first rule they break. The same rules
    /// <c>ck_retro_templates_*</c> hold in the database, which is the guarantee.
    /// </summary>
    private static (ValidTemplate? Valid, IResult? Refusal) Validate(string? name, IReadOnlyList<string?> columns, int perPerson, int perTarget)
    {
        if (name?.Trim() is not { Length: > 0 and <= RetroTemplate.MaxNameLength } trimmed)
            return (null, RetroEndpoints.Invalid("name", $"A template needs a name of 1 to {RetroTemplate.MaxNameLength} characters."));
        if (columns.Count is < RetroColumn.MinPerRetro or > RetroColumn.MaxPerRetro)
            return (null, RetroEndpoints.Invalid("columns", $"A template has {RetroColumn.MinPerRetro} to {RetroColumn.MaxPerRetro} columns."));
        var names = columns.Select(x => x?.Trim() ?? "").ToList();
        if (names.Any(x => x.Length is 0 or > RetroColumn.MaxNameLength))
            return (null, RetroEndpoints.Invalid("columns", $"Every column needs a name of 1 to {RetroColumn.MaxNameLength} characters."));
        // Alike as the database's work.retro_column_names_ok() sees it: lower(), not upper-case folding.
        if (names.Select(x => x.ToLowerInvariant()).Distinct(StringComparer.Ordinal).Count() != names.Count)
            return (null, RetroEndpoints.Invalid("columns", "Two columns cannot have the same name."));
        if (perPerson is < Retro.MinVotesPerPerson or > Retro.MaxVotesPerPerson)
            return (null, RetroEndpoints.Invalid("votesPerPerson", $"Each person has {Retro.MinVotesPerPerson} to {Retro.MaxVotesPerPerson} votes."));
        if (perTarget < 1 || perTarget > perPerson)
            return (null, RetroEndpoints.Invalid("maxVotesPerTarget", "The most votes on one card or group is 1 to the votes each person has."));
        return (new ValidTemplate(trimmed, names, (short)perPerson, (short)perTarget), null);
    }

    /// <summary>
    /// Saves, answering a taken name as a 422 on <c>name</c>, where a form shows it, and a column
    /// list the endpoint's own checks passed but the database refuses (trimming and case rules
    /// differ at the edges, for unusual whitespace or letters) as a 422 on <c>columns</c>.
    /// </summary>
    private static async Task<IResult?> SaveAsync(WorkItemsDbContext db, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_retro_templates_scope_name" })
        {
            return RetroEndpoints.Invalid("name", "Another template of this team or project already has this name.");
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.CheckViolation, ConstraintName: "ck_retro_templates_columns" })
        {
            return RetroEndpoints.Invalid("columns", "Every column needs a name of 1 to 60 characters, and no two can be alike.");
        }
        return null;
    }

    private static RetroTemplateView ToView(RetroTemplate template, bool canManage) => new(template.Id, null,
        template.TeamId is null ? RetroTemplateScope.Project : RetroTemplateScope.Team, template.TeamId, template.Name, template.Columns,
        template.VotesPerPerson, template.MaxVotesPerTarget, canManage, template.Version);

    private static IResult Forbidden(Guid? teamId) => Results.Problem(title: "Insufficient permissions.",
        detail: teamId is null
            ? "Only a project admin can manage the project's retro templates."
            : "Only a project admin or the team lead can manage the team's retro templates.",
        type: ProblemTypes.InsufficientRole, statusCode: StatusCodes.Status403Forbidden);

    private static IResult Stale() =>
        Results.Problem("The template was changed by someone else.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);
}
