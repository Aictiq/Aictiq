using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.WorkItems.Endpoints;

/// <param name="Template">The columns to start with; read from the columns story on, ignored before.</param>
public sealed record StartRetroRequest(string? Template = null);
public sealed record HandOffRetroRequest(string? UserId, uint Version);

/// <summary>
/// Sprint retrospectives. Routes follow the sprints': reads need an organization Guest and the
/// read scope, writes a Member and the write scope, and the project-level rules are
/// <see cref="RetroAccess"/>'s. Every board a route returns comes from <see cref="RetroReadModel"/>.
/// </summary>
public static class RetroEndpoints
{
    public static IEndpointRouteBuilder MapRetroEndpoints(this IEndpointRouteBuilder api)
    {
        var sprints = api.MapGroup("/orgs/{orgSlug}/sprints").WithTags("Retrospectives").RequireAuthorization();
        sprints.MapPost("/{sprintId:guid}/retro", Start).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        var teams = api.MapGroup("/orgs/{orgSlug}/teams").WithTags("Retrospectives").RequireAuthorization();
        teams.MapGet("/{teamId:guid}/retros", List).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        var retros = api.MapGroup("/orgs/{orgSlug}/retros").WithTags("Retrospectives").RequireAuthorization();
        retros.MapGet("/{retroId:guid}", Get).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        retros.MapPost("/{retroId:guid}/facilitator", HandOff).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        return api;
    }

    /// <summary>
    /// Starts the sprint's retro with the caller, a person, as facilitator: 201 with the new board, or 200
    /// with the existing one when the sprint already has a retro, however close together two
    /// starts arrive. Only an active or completed sprint has something to look back on.
    /// </summary>
    private static async Task<IResult> Start(Guid sprintId, HttpContext http, StartRetroRequest? request, WorkItemsDbContext db,
        TenancyDbContext tenancy, RetroAccess access, RetroReadModel board, ICurrentUser user, ICurrentTenant tenant, TimeProvider clock, CancellationToken ct)
    {
        var sprint = await db.Sprints.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprintId, ct);
        if (sprint is null) return Results.NotFound();
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprint.TeamId, ct);
        if (team is null || await access.RoleAsync(team.ProjectId, ct) is not { } role) return Results.NotFound();
        if (await access.StartRefusalAsync(http, team.ProjectId, role, ct) is { } refusal) return refusal;
        if (await ExistingAsync(db, sprintId, ct) is { } existing) return Results.Ok(await board.BuildAsync(existing, user.UserId, ct));
        if (sprint.State is not (SprintState.Active or SprintState.Completed))
            return Results.Problem(title: "The sprint has not started.", detail: "A retrospective starts from an active or completed sprint.",
                type: ProblemTypes.Conflict, statusCode: StatusCodes.Status409Conflict);

        var now = clock.GetUtcNow();
        var retro = new Retro
        {
            OrganizationId = tenant.OrganizationId!.Value, ProjectId = team.ProjectId, TeamId = team.Id, SprintId = sprint.Id,
            FacilitatorId = user.UserId!, CreatedBy = user.UserId!, CreatedAt = now, UpdatedAt = now, PhaseChangedAt = now
        };
        retro.Changed();
        db.Retros.Add(retro);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation, ConstraintName: "ux_retros_sprint" })
        {
            // Someone else's start committed first: theirs is the sprint's retro.
            db.ChangeTracker.Clear();
            return Results.Ok(await board.BuildAsync((await ExistingAsync(db, sprintId, ct))!, user.UserId, ct));
        }
        return Results.Created($"/api/v1/orgs/{http.Request.RouteValues["orgSlug"]}/retros/{retro.Id}", await board.BuildAsync(retro, user.UserId, ct));
    }

    private static async Task<IResult> List(Guid teamId, TenancyDbContext tenancy, RetroAccess access, RetroReadModel board, CancellationToken ct)
    {
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == teamId, ct);
        if (team is null || await access.RoleAsync(team.ProjectId, ct) is null) return Results.NotFound();
        return Results.Ok(await board.ListAsync(teamId, ct));
    }

    private static async Task<IResult> Get(Guid retroId, RetroAccess access, RetroReadModel board, ICurrentUser user, CancellationToken ct) =>
        await access.FindAsync(retroId, track: false, ct) is { } visible
            ? Results.Ok(await board.BuildAsync(visible.Retro, user.UserId, ct))
            : Results.NotFound();

    /// <summary>
    /// Makes someone else the facilitator. In any phase, Done included, so a retro's actions
    /// can still be followed up by whoever takes it over.
    /// </summary>
    private static async Task<IResult> HandOff(Guid retroId, HttpContext http, HandOffRetroRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        if (await access.FindAsync(retroId, track: true, ct) is not { } visible) return Results.NotFound();
        if (await access.HandOffRefusalAsync(http, visible, ct) is { } refusal) return refusal;
        var retro = visible.Retro;
        var target = request.UserId?.Trim();
        if (string.IsNullOrEmpty(target) || !await access.MayFacilitateAsync(target, retro.ProjectId, ct))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["userId"] = ["The new facilitator must be a person who is a member of the project."] },
                statusCode: StatusCodes.Status422UnprocessableEntity, type: ProblemTypes.Validation);
        if (retro.Version != request.Version)
            return Results.Problem("The retrospective was changed by someone else.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);
        if (retro.FacilitatorId != target)
        {
            db.Entry(retro).Property(x => x.Version).OriginalValue = request.Version;
            retro.FacilitatorId = target; retro.UpdatedAt = clock.GetUtcNow();
            retro.Changed();
            await db.SaveChangesAsync(ct);
        }
        return Results.Ok(await board.BuildAsync(retro, user.UserId, ct));
    }

    private static Task<Retro?> ExistingAsync(WorkItemsDbContext db, Guid sprintId, CancellationToken ct) =>
        db.Retros.AsNoTracking().FirstOrDefaultAsync(x => x.SprintId == sprintId, ct);
}
