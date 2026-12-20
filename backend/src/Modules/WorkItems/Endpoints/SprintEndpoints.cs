using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.WorkItems.Endpoints;

public sealed record SprintProgress(int TotalItems, int CompletedItems, decimal PointsTotal, decimal PointsDone, decimal RemainingHours);
/// <param name="Outcome">Fixed when the sprint starts (committed) and completes (completed, carried over); null before.</param>
public sealed record SprintOutcome(int? CommittedItems, decimal? CommittedPoints, int? CompletedItems, decimal? CompletedPoints,
    int? CarriedOverItems, decimal? CarriedOverPoints);
public sealed record SprintView(Guid Id, Guid TeamId, string Name, string Goal, DateOnly StartsOn, DateOnly EndsOn,
    SprintState State, bool AutoCreateNext, int DaysLeft, SprintProgress Progress, uint Version, SprintOutcome? Outcome = null);
public sealed record CreateSprintRequest(string? Name, string? Goal, DateOnly StartsOn, DateOnly EndsOn, bool AutoCreateNext = false);
public sealed record UpdateSprintRequest(string? Name, string? Goal, DateOnly? StartsOn, DateOnly? EndsOn, bool? AutoCreateNext, uint Version);
/// <summary>
/// Optional dates a sprint takes as it starts, typically "today, same length" when a team starts
/// early or late. Either may be left out to keep the planned one; the body itself is optional.
/// </summary>
public sealed record StartSprintRequest(DateOnly? StartsOn, DateOnly? EndsOn);
/// <param name="MoveUnfinishedToNextSprint">Carry unfinished work into the team's next planned sprint, creating one when there is none.</param>
public sealed record CompleteSprintRequest(Guid? MoveUnfinishedTo, bool MoveUnfinishedToBacklog = false, bool MoveUnfinishedToNextSprint = false);
/// <param name="PullBackCarriedOver">Bring the work the completion carried over back into the sprint, where it is still open and still where it went.</param>
public sealed record ReopenSprintRequest(bool PullBackCarriedOver = false);
public enum SprintItemOutcome { Completed, CarriedOver, Cancelled, RemovedMidSprint, Open }
public sealed record SprintReportItem(Guid Id, string Key, string Title, WorkItemType Type, decimal? Points, WorkflowStateCategory StateCategory,
    SprintItemOutcome Outcome, bool AddedAfterStart, Guid? NowInSprintId);
public sealed record SprintReportView(Guid SprintId, SprintState State, SprintOutcome Outcome, int AddedAfterStartItems, decimal AddedAfterStartPoints,
    int RemovedAfterStartItems, decimal RemovedAfterStartPoints, int CancelledItems, IReadOnlyList<SprintReportItem> Items);
public sealed record SprintCapacityMemberRequest(string? UserId, decimal HoursPerDay, int DaysOff);
public sealed record UpdateSprintCapacityRequest(IReadOnlyList<SprintCapacityMemberRequest>? Members);
public sealed record SprintCapacityMemberView(string UserId, string DisplayName, bool IsAgent, decimal HoursPerDay,
    int DaysOff, int WorkingDays, decimal CapacityHours, decimal AssignedRemainingHours, decimal UtilizationPercent);
public sealed record SprintCapacityView(Guid SprintId, int WorkingDays, decimal CapacityHours, decimal AssignedRemainingHours,
    decimal UtilizationPercent, IReadOnlyList<SprintCapacityMemberView> Members);

public static class SprintEndpoints
{
    public static IEndpointRouteBuilder MapSprintEndpoints(this IEndpointRouteBuilder api)
    {
        var teams = api.MapGroup("/orgs/{orgSlug}/teams").WithTags("Sprints").RequireAuthorization();
        teams.MapGet("/{teamId:guid}/sprints", List).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        teams.MapPost("/{teamId:guid}/sprints", Create).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        var sprints = api.MapGroup("/orgs/{orgSlug}/sprints").WithTags("Sprints").RequireAuthorization();
        sprints.MapGet("/{sprintId:guid}", Get).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        sprints.MapPatch("/{sprintId:guid}", Update).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        sprints.MapDelete("/{sprintId:guid}", Delete).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        sprints.MapGet("/{sprintId:guid}/report", Report).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        sprints.MapPost("/{sprintId:guid}/start", Start).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        sprints.MapPost("/{sprintId:guid}/complete", Complete).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        sprints.MapPost("/{sprintId:guid}/reopen", Reopen).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        sprints.MapGet("/{sprintId:guid}/capacity", Capacity).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        sprints.MapPut("/{sprintId:guid}/capacity", UpdateCapacity).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        return api;
    }

    /// <summary>
    /// Sprint routes name a team or a sprint, not a project, so <c>RequireProjectWritable</c>
    /// cannot run on them; this is the same refusal for the project the team belongs to.
    /// </summary>
    internal static async Task<IResult?> WriteRefusalAsync(HttpContext http, TenancyDbContext tenancy, Guid projectId, CancellationToken ct)
    {
        var project = await tenancy.Projects.AsNoTracking().Where(x => x.Id == projectId)
            .Select(x => new { x.Key, IsArchived = x.ArchivedAt != null }).FirstOrDefaultAsync(ct);
        return project is null ? Results.NotFound() : await AuthorizationFilters.ProjectWriteRefusalAsync(http, project.Key, project.IsArchived);
    }

    /// <summary>
    /// Who may run a team's sprints (create, edit, delete, start, complete, capacity): a
    /// project Admin or the team's lead (<see cref="TeamAuthority"/>, the rule team and board
    /// settings use), and only in a writable project. Someone who cannot see the project gets
    /// 404; anyone else who can see it gets 403. Planning items into a sprint is not managing
    /// it and stays open to Members. The HTTP routes and the MCP tools both ask here, so the
    /// rule lives in one place.
    /// </summary>
    internal static async Task<IResult?> ManageRefusalAsync(HttpContext http, TenancyDbContext tenancy, IProjectAccess access,
        ICurrentUser user, Aictiq.Modules.Tenancy.Domain.Team team, CancellationToken ct)
    {
        if (http.RequestServices.GetRequiredService<ICurrentTenant>().OrganizationId is null
            || await access.GetProjectRoleAsync(user.UserId!, team.ProjectId, ct) is null)
            return Results.NotFound();
        if (!await TeamAuthority.CanManageAsync(tenancy, access, http.RequestServices.GetRequiredService<IAgentIdentities>(), user.UserId, team.ProjectId, team.Id, ct))
            return Results.Problem(title: "Insufficient permissions.", detail: "Only a project admin or the team lead can manage sprints.",
                type: ProblemTypes.InsufficientRole, statusCode: StatusCodes.Status403Forbidden);
        return await WriteRefusalAsync(http, tenancy, team.ProjectId, ct);
    }

    /// <summary>
    /// A sprint named the way agents and the CLI name one, for an item's team: <c>current</c>
    /// (the active sprint), <c>next</c> (the earliest planned one), <c>backlog</c> (no sprint,
    /// returned as null) or a sprint id. An id is only parsed here; whether it is an open
    /// sprint of that team is the move's own check.
    /// </summary>
    internal static async Task<(Guid? SprintId, string? Error)> ResolveSprintAsync(WorkItemsDbContext db, Guid? teamId, string sprint, CancellationToken ct)
    {
        var value = sprint.Trim();
        if (value.Equals("backlog", StringComparison.OrdinalIgnoreCase) || value.Equals("none", StringComparison.OrdinalIgnoreCase)) return (null, null);
        if (Guid.TryParse(value, out var id)) return (id, null);
        var current = value.Equals("current", StringComparison.OrdinalIgnoreCase);
        if (!current && !value.Equals("next", StringComparison.OrdinalIgnoreCase)) return (null, "sprint must be current, next, backlog or a sprint id.");
        if (teamId is null) return (null, "The item has no team, so it has no current or next sprint.");
        var found = current
            ? await db.Sprints.AsNoTracking().Where(x => x.TeamId == teamId && x.State == SprintState.Active).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct)
            : await db.Sprints.AsNoTracking().Where(x => x.TeamId == teamId && x.State == SprintState.Planned).OrderBy(x => x.StartsOn).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
        return found is null ? (null, current ? "The item's team has no active sprint." : "The item's team has no planned sprint; create one first.") : (found, null);
    }

    private static async Task<IResult> List(Guid teamId, WorkItemsDbContext db, TenancyDbContext tenancy, IProjectAccess access, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == teamId, ct);
        if (team is null || await access.GetProjectRoleAsync(user.UserId!, team.ProjectId, ct) is null) return Results.NotFound();
        return Results.Ok(await ViewsAsync(db, await db.Sprints.Where(x => x.TeamId == teamId).OrderByDescending(x => x.StartsOn).ToListAsync(ct), await TeamCalendar.TodayAsync(tenancy, team, clock, ct), ct));
    }

    // A sprint id travels on its own - in a link, a CLI argument, an agent's notes - with
    // no team in hand, so reading one back must not require knowing which team owns it.
    // Visibility is still the project's: a non-member gets 404, never the sprint's name.
    private static async Task<IResult> Get(Guid sprintId, WorkItemsDbContext db, TenancyDbContext tenancy,
        IProjectAccess access, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        var sprint = await db.Sprints.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprintId, ct);
        if (sprint is null) return Results.NotFound();
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprint.TeamId, ct);
        if (team is null || await access.GetProjectRoleAsync(user.UserId!, team.ProjectId, ct) is null) return Results.NotFound();
        return Results.Ok((await ViewsAsync(db, [sprint], await TeamCalendar.TodayAsync(tenancy, team, clock, ct), ct))[0]);
    }

    internal static async Task<IResult> Create(Guid teamId, HttpContext http, CreateSprintRequest request, WorkItemsDbContext db, TenancyDbContext tenancy,
        IProjectAccess access, ICurrentUser user, ICurrentTenant tenant, TimeProvider clock, CancellationToken ct)
    {
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == teamId, ct);
        if (team is null) return Results.NotFound(); if (await ManageRefusalAsync(http, tenancy, access, user, team, ct) is { } refusal) return refusal;
        if (Invalid(request.Name, request.StartsOn, request.EndsOn) is { } invalid) return invalid;
        var sprint = new Sprint { OrganizationId = tenant.OrganizationId!.Value, TeamId = teamId, Name = request.Name!.Trim(), Goal = request.Goal?.Trim() ?? "", StartsOn = request.StartsOn, EndsOn = request.EndsOn, AutoCreateNext = request.AutoCreateNext, State = SprintState.Planned, CreatedAt = clock.GetUtcNow() };
        sprint.Changed(team.ProjectId, user.UserId!);
        db.Sprints.Add(sprint);
        try { await db.SaveChangesAsync(ct); } catch (DbUpdateException ex) when (IsOverlap(ex)) { return Overlap(); }
        return Results.Created($"/api/v1/orgs/{http.Request.RouteValues["orgSlug"]}/sprints/{sprint.Id}", (await ViewsAsync(db, [sprint], await TeamCalendar.TodayAsync(tenancy, team, clock, ct), ct))[0]);
    }

    private static async Task<IResult> Update(Guid sprintId, HttpContext http, UpdateSprintRequest request, WorkItemsDbContext db, TenancyDbContext tenancy,
        IProjectAccess access, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        var sprint = await db.Sprints.FirstOrDefaultAsync(x => x.Id == sprintId, ct); if (sprint is null) return Results.NotFound();
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprint.TeamId, ct);
        if (team is null) return Results.NotFound(); if (await ManageRefusalAsync(http, tenancy, access, user, team, ct) is { } refusal) return refusal;
        if (sprint.Version != request.Version) return Conflict();
        // A running sprint is still a plan: teams rename it, sharpen its goal and move its end
        // (a holiday, a release slip). Its start is history once it started; a completed
        // sprint keeps its dates so its report and burndown stay what they were.
        if (sprint.State != SprintState.Planned && request.StartsOn is { } newStart && newStart != sprint.StartsOn)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["startsOn"] = ["A started sprint keeps its start date."] });
        if (sprint.State == SprintState.Completed && request.EndsOn is { } newEnd && newEnd != sprint.EndsOn)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["endsOn"] = ["A completed sprint keeps its dates."] });
        var starts = request.StartsOn ?? sprint.StartsOn; var ends = request.EndsOn ?? sprint.EndsOn;
        if (Invalid(request.Name ?? sprint.Name, starts, ends) is { } invalid) return invalid;
        db.Entry(sprint).Property(x => x.Version).OriginalValue = request.Version;
        // A moved end gets its own ending reminder: one already sent counted down to the old end.
        if (ends != sprint.EndsOn) sprint.EndingReminderSentAt = null;
        sprint.Name = request.Name?.Trim() ?? sprint.Name; sprint.Goal = request.Goal?.Trim() ?? sprint.Goal; sprint.StartsOn = starts; sprint.EndsOn = ends; sprint.AutoCreateNext = request.AutoCreateNext ?? sprint.AutoCreateNext; sprint.Changed(team.ProjectId, user.UserId!);
        try { await db.SaveChangesAsync(ct); } catch (DbUpdateException ex) when (IsOverlap(ex)) { return Overlap(); }
        return Results.Ok((await ViewsAsync(db, [sprint], await TeamCalendar.TodayAsync(tenancy, team, clock, ct), ct))[0]);
    }

    /// <summary>
    /// Only a planned sprint can go: a started one has history (burndown, scope, velocity).
    /// Its items return to the backlog rather than disappearing with it.
    /// </summary>
    private static async Task<IResult> Delete(Guid sprintId, HttpContext http, WorkItemsDbContext db, TenancyDbContext tenancy,
        IProjectAccess access, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        var sprint = await db.Sprints.FirstOrDefaultAsync(x => x.Id == sprintId, ct); if (sprint is null) return Results.NotFound();
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprint.TeamId, ct);
        if (team is null) return Results.NotFound(); if (await ManageRefusalAsync(http, tenancy, access, user, team, ct) is { } refusal) return refusal;
        if (sprint.State != SprintState.Planned) return Results.Problem("Only a planned sprint can be deleted.", statusCode: 409);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = clock.GetUtcNow();
        foreach (var item in await db.Items.Where(x => x.SprintId == sprintId).ToListAsync(ct))
        {
            item.SprintId = null; item.UpdatedAt = now;
            item.SprintScopeChanged(sprintId, false, now);
        }
        sprint.Changed(team.ProjectId, user.UserId!);
        db.Sprints.Remove(sprint);
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        return Results.NoContent();
    }

    internal static async Task<IResult> Start(Guid sprintId, HttpContext http, StartSprintRequest? request, WorkItemsDbContext db, TenancyDbContext tenancy, IProjectAccess access, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        var sprint = await db.Sprints.FirstOrDefaultAsync(x => x.Id == sprintId, ct); if (sprint is null) return Results.NotFound();
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprint.TeamId, ct);
        if (team is null) return Results.NotFound(); if (await ManageRefusalAsync(http, tenancy, access, user, team, ct) is { } refusal) return refusal;
        var starts = request?.StartsOn ?? sprint.StartsOn; var ends = request?.EndsOn ?? sprint.EndsOn;
        if (Invalid(sprint.Name, starts, ends) is { } invalid) return invalid;
        var now = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        int changed;
        // Two people starting two different planned sprints at once both pass the NOT EXISTS;
        // the one-active-per-team index stops the second, which is a conflict, not a fault.
        try
        {
            changed = await db.Sprints.Where(x => x.Id == sprintId && x.State == SprintState.Planned && !db.Sprints.Any(other => other.TeamId == x.TeamId && other.State == SprintState.Active))
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.State, SprintState.Active).SetProperty(x => x.StartedAt, now), ct);
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation) { changed = 0; }
        if (changed == 0) return Results.Problem("A sprint is already active or this sprint changed.", statusCode: 409);
        db.ChangeTracker.Clear(); var started = await db.Sprints.SingleAsync(x => x.Id == sprintId, ct);
        // New dates land with the start: an overlap with another sprint of the team rolls it all back.
        if (ends != started.EndsOn) started.EndingReminderSentAt = null;
        started.StartsOn = starts; started.EndsOn = ends;
        var items = await OpenScopeAsync(db, sprintId, ct);
        await RebaselineAsync(db, sprintId, items, now, ct);
        started.CommittedItems = items.Count; started.CommittedPoints = items.Sum(x => x.Points ?? 0);
        started.Started(team.ProjectId, user.UserId); started.Changed(team.ProjectId, user.UserId!);
        try { await db.SaveChangesAsync(ct); } catch (DbUpdateException ex) when (IsOverlap(ex)) { return Overlap(); }
        await transaction.CommitAsync(ct);
        return Results.Ok((await ViewsAsync(db, [started], await TeamCalendar.TodayAsync(tenancy, team, clock, ct), ct))[0]);
    }

    internal static async Task<IResult> Complete(Guid sprintId, HttpContext http, CompleteSprintRequest request, WorkItemsDbContext db, TenancyDbContext tenancy,
        IProjectAccess access, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        var sprint = await db.Sprints.FirstOrDefaultAsync(x => x.Id == sprintId, ct); if (sprint is null) return Results.NotFound();
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprint.TeamId, ct);
        if (team is null) return Results.NotFound(); if (await ManageRefusalAsync(http, tenancy, access, user, team, ct) is { } refusal) return refusal;
        if (sprint.State != SprintState.Active) return Results.Problem("Only the active sprint can be completed.", statusCode: 409);
        if (new[] { request.MoveUnfinishedTo is not null, request.MoveUnfinishedToBacklog, request.MoveUnfinishedToNextSprint }.Count(x => x) > 1)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["moveUnfinishedTo"] = ["Choose one place for unfinished work: a sprint, the next sprint or the backlog."] });
        Sprint? target = null;
        if (request.MoveUnfinishedTo is { } targetId) { target = await db.Sprints.FirstOrDefaultAsync(x => x.Id == targetId && x.TeamId == sprint.TeamId && x.Id != sprint.Id && x.State != SprintState.Completed, ct); if (target is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["moveUnfinishedTo"] = ["Choose an open sprint for the same team."] }); }
        var now = clock.GetUtcNow(); await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (request.MoveUnfinishedToNextSprint || (target is null && !request.MoveUnfinishedToBacklog && sprint.AutoCreateNext))
            target = await NextSprintAsync(db, sprint, team, now, await TeamCalendar.ZoneAsync(tenancy, team, ct), ct);
        var states = await db.WorkflowStates.AsNoTracking().Select(x => new { x.Id, x.Category }).ToDictionaryAsync(x => x.Id, x => x.Category, ct);
        var scoped = await db.Items.Where(x => x.SprintId == sprint.Id).ToListAsync(ct);
        // Cancelled (Removed) work is closed, not unfinished: it stays in the sprint it was
        // dropped from instead of following the team from sprint to sprint.
        var done = scoped.Where(x => states.GetValueOrDefault(x.StateId) == WorkflowStateCategory.Completed).ToList();
        var unfinished = scoped.Where(x => states.GetValueOrDefault(x.StateId) is not (WorkflowStateCategory.Completed or WorkflowStateCategory.Removed)).ToList();
        foreach (var item in unfinished) { item.SprintId = target?.Id; item.UpdatedAt = now; await LogScopeAsync(db, item, sprint.Id, target?.Id, now, ct); }
        sprint.CompletedItems = done.Count; sprint.CompletedPoints = done.Sum(x => x.Points ?? 0);
        sprint.CarriedOverItems = unfinished.Count; sprint.CarriedOverPoints = unfinished.Sum(x => x.Points ?? 0);
        sprint.State = SprintState.Completed; sprint.CompletedAt = now; sprint.Complete(team.ProjectId, user.UserId); sprint.Changed(team.ProjectId, user.UserId!);
        if (target is not null) target.Changed(team.ProjectId, user.UserId!);
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        return Results.Ok((await ViewsAsync(db, [sprint], await TeamCalendar.TodayAsync(tenancy, team, clock, ct), ct))[0]);
    }

    /// <summary>
    /// Undoes a completion made by mistake: the sprint is active again and its recorded outcome
    /// (completed, carried over) is cleared, while what it committed to at its start stands.
    /// Only while the team has no other active sprint. The work the completion carried over
    /// stays where it went unless <see cref="ReopenSprintRequest.PullBackCarriedOver"/> brings
    /// it back; either way the scope log keeps both moves, so the report, burndown and
    /// velocity of the second completion read the sprint's whole history.
    /// </summary>
    internal static async Task<IResult> Reopen(Guid sprintId, HttpContext http, ReopenSprintRequest? request, WorkItemsDbContext db, TenancyDbContext tenancy,
        IProjectAccess access, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        var sprint = await db.Sprints.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprintId, ct); if (sprint is null) return Results.NotFound();
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprint.TeamId, ct);
        if (team is null) return Results.NotFound(); if (await ManageRefusalAsync(http, tenancy, access, user, team, ct) is { } refusal) return refusal;
        if (sprint is not { State: SprintState.Completed, CompletedAt: { } closedAt }) return Results.Problem("Only a completed sprint can be reopened.", statusCode: 409);
        var now = clock.GetUtcNow();
        // Only the team's latest sprint reopens: once a later sprint has started, its history
        // (and the work it took over) is built on this completion. A reopen keeps the dates, so
        // an ending reminder already sent still counts down to the same end and is not re-armed.
        if (await db.Sprints.AnyAsync(x => x.TeamId == sprint.TeamId && x.Id != sprint.Id && x.StartedAt > closedAt, ct))
            return Results.Problem("A later sprint of the team has started since; only the latest completed sprint can be reopened.", statusCode: 409);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        int changed;
        // As with Start: two reopens (or a reopen and a start) at once both pass the NOT EXISTS,
        // and the one-active-per-team index turns the second away as a conflict.
        try
        {
            changed = await db.Sprints.Where(x => x.Id == sprintId && x.State == SprintState.Completed && x.CompletedAt == closedAt
                    && !db.Sprints.Any(other => other.TeamId == x.TeamId && (other.State == SprintState.Active || other.Id != x.Id && other.StartedAt > closedAt)))
                .ExecuteUpdateAsync(set =>
                {
                    set.SetProperty(x => x.State, SprintState.Active).SetProperty(x => x.CompletedAt, (DateTimeOffset?)null)
                        .SetProperty(x => x.CompletedItems, (int?)null).SetProperty(x => x.CompletedPoints, (decimal?)null)
                        .SetProperty(x => x.CarriedOverItems, (int?)null).SetProperty(x => x.CarriedOverPoints, (decimal?)null);
                }, ct);
        }
        catch (Npgsql.PostgresException ex) when (ex.SqlState == Npgsql.PostgresErrorCodes.UniqueViolation) { changed = 0; }
        if (changed == 0) return Results.Problem("Another sprint of the team is active, or this sprint changed.", statusCode: 409);
        db.ChangeTracker.Clear(); var reopened = await db.Sprints.SingleAsync(x => x.Id == sprintId, ct);
        var (pulledBack, from) = request?.PullBackCarriedOver == true ? await PullBackAsync(db, reopened, closedAt, now, ct) : (0, []);
        reopened.Reopened(team.ProjectId, user.UserId, pulledBack); reopened.Changed(team.ProjectId, user.UserId!);
        // The sprints the work came back from show it gone.
        foreach (var source in await db.Sprints.Where(x => from.Contains(x.Id)).ToListAsync(ct)) source.Changed(team.ProjectId, user.UserId!);
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        return Results.Ok((await ViewsAsync(db, [reopened], await TeamCalendar.TodayAsync(tenancy, team, clock, ct), ct))[0]);
    }

    /// <summary>
    /// Moves the work a completion carried over back into the reopened sprint: the items its
    /// completion took out (the removals logged at <paramref name="closedAt"/>) that are still
    /// open and still where the completion sent them, in a sprint not completed since or in
    /// the team's backlog. Work moved on, finished or cancelled since stays. A story's tasks
    /// follow it. Returns how many carried-over items came back and the sprints they left.
    /// </summary>
    private static async Task<(int Items, HashSet<Guid> From)> PullBackAsync(WorkItemsDbContext db, Sprint sprint, DateTimeOffset closedAt, DateTimeOffset now, CancellationToken ct)
    {
        var carried = await db.SprintScopeLog.AsNoTracking().Where(x => x.SprintId == sprint.Id && x.At == closedAt && x.Change == SprintScopeChange.Removed)
            .Select(x => x.ItemId).Distinct().ToListAsync(ct);
        if (carried.Count == 0) return (0, []);
        // The completion logged each item's add to the sprint it went to at the same instant;
        // an item sent to the backlog has none.
        var sentTo = (await db.SprintScopeLog.AsNoTracking().Where(x => carried.Contains(x.ItemId) && x.SprintId != sprint.Id && x.At == closedAt && x.Change == SprintScopeChange.Added)
            .Select(x => new { x.ItemId, x.SprintId }).ToListAsync(ct)).DistinctBy(x => x.ItemId).ToDictionary(x => x.ItemId, x => (Guid?)x.SprintId);
        var closedStates = await db.WorkflowStates.Where(x => x.Category == WorkflowStateCategory.Completed || x.Category == WorkflowStateCategory.Removed).Select(x => x.Id).ToListAsync(ct);
        var destinations = sentTo.Values.OfType<Guid>().Distinct().ToArray();
        var openDestinations = (await db.Sprints.Where(x => destinations.Contains(x.Id) && x.State != SprintState.Completed).Select(x => x.Id).ToListAsync(ct)).ToHashSet();
        var items = await db.Items.Where(x => carried.Contains(x.Id) && x.TeamId == sprint.TeamId && !closedStates.Contains(x.StateId)).ToListAsync(ct);
        var from = new HashSet<Guid>();
        // Stories first: their tasks follow them, and a task already moved that way is skipped.
        foreach (var item in items.OrderBy(x => x.Type == WorkItemType.Task))
        {
            var destination = sentTo.GetValueOrDefault(item.Id);
            if (item.SprintId != destination || (destination is { } id && !openDestinations.Contains(id))) continue;
            item.SprintId = sprint.Id; item.UpdatedAt = now;
            await LogScopeAsync(db, item, destination, sprint.Id, now, ct);
            await MoveChildrenAsync(db, item, destination, sprint.Id, now, ct);
            if (destination is { } left) from.Add(left);
        }
        return (items.Count(x => x.SprintId == sprint.Id), from);
    }

    /// <summary>
    /// The sprint unfinished work rolls into: the team's earliest planned sprint, or a new one
    /// starting where this one ends (today in the team's zone, when it overran), of the
    /// team's sprint length.
    /// </summary>
    private static async Task<Sprint> NextSprintAsync(WorkItemsDbContext db, Sprint sprint, Aictiq.Modules.Tenancy.Domain.Team team, DateTimeOffset now, TimeZoneInfo zone, CancellationToken ct)
    {
        var planned = await db.Sprints.Where(x => x.TeamId == sprint.TeamId && x.State == SprintState.Planned).OrderBy(x => x.StartsOn).FirstOrDefaultAsync(ct);
        if (planned is not null) return planned;
        var today = TeamCalendar.Day(now, zone);
        var startsOn = sprint.EndsOn > today ? sprint.EndsOn : today;
        var next = new Sprint { OrganizationId = sprint.OrganizationId, TeamId = sprint.TeamId, Name = NextName(sprint.Name, team.Key, startsOn), StartsOn = startsOn, EndsOn = startsOn.AddDays(Math.Max(1, team.SprintLengthDays)), State = SprintState.Planned, AutoCreateNext = sprint.AutoCreateNext, CreatedAt = now };
        db.Sprints.Add(next);
        return next;
    }

    /// <summary>"Sprint 7" is followed by "Sprint 8"; a name without a trailing number by the team key and date.</summary>
    public static string NextName(string name, string teamKey, DateOnly startsOn)
    {
        var match = System.Text.RegularExpressions.Regex.Match(name, @"^(.*?)(\d+)\s*$");
        if (match.Success && long.TryParse(match.Groups[2].Value, out var number))
        {
            var next = $"{match.Groups[1].Value}{(number + 1).ToString().PadLeft(match.Groups[2].Value.Length, '0')}";
            if (next.Length <= 100) return next;
        }
        return $"{teamKey} {startsOn:yyyy-MM-dd}";
    }

    internal static async Task<IResult> Report(Guid sprintId, WorkItemsDbContext db, TenancyDbContext tenancy,
        IProjectAccess access, ICurrentUser user, CancellationToken ct)
    {
        var sprint = await db.Sprints.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprintId, ct);
        if (sprint is null) return Results.NotFound();
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprint.TeamId, ct);
        if (team is null || await access.GetProjectRoleAsync(user.UserId!, team.ProjectId, ct) is null) return Results.NotFound();
        return Results.Ok(await BuildReportAsync(db, sprint, ct));
    }

    /// <summary>
    /// The sprint's report: every item it was accountable for and what became of it. Decides
    /// nothing about access, so a caller without a person (a retro's summary in Workers) can
    /// build it; <see cref="Report"/> checks the caller can see the sprint's project first.
    /// </summary>
    internal static async Task<SprintReportView> BuildReportAsync(WorkItemsDbContext db, Sprint sprint, CancellationToken ct)
    {
        var sprintId = sprint.Id;
        // A re-estimate logs a removal and an add at the same instant: the removal must sort
        // first, or the item would read as gone from the sprint.
        var log = await db.SprintScopeLog.AsNoTracking().Where(x => x.SprintId == sprintId)
            .OrderBy(x => x.At).ThenByDescending(x => x.Change).ToListAsync(ct);
        var ids = log.Select(x => x.ItemId).Concat(await db.Items.AsNoTracking().Where(x => x.SprintId == sprintId).Select(x => x.Id).ToListAsync(ct)).Distinct().ToArray();
        var items = await db.Items.AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        var states = await db.WorkflowStates.AsNoTracking().Select(x => new { x.Id, x.Category }).ToDictionaryAsync(x => x.Id, x => x.Category, ct);
        var started = sprint.StartedAt;
        // A re-estimate at start is logged as removed-then-added at the same instant; it is
        // not scope that came or went, so only an item's first add and last removal count.
        bool AddedAfterStart(Guid itemId) => started is { } s && log.Where(x => x.ItemId == itemId).OrderBy(x => x.At).FirstOrDefault() is { Change: SprintScopeChange.Added } first && first.At > s;
        var cutoff = sprint.CompletedAt ?? DateTimeOffset.MaxValue;
        var rows = new List<SprintReportItem>();
        foreach (var item in items)
        {
            var category = states.GetValueOrDefault(item.StateId);
            var history = log.Where(x => x.ItemId == item.Id && x.At <= cutoff).ToList();
            var last = history.LastOrDefault();
            // Membership as it stood when the sprint closed (or now, while it is open). An item
            // moved on after completion - a done item reopened later - was still this sprint's.
            // A cancel takes the item's estimate out of the scope but leaves the item in the
            // sprint, so cancelled work still here is this sprint's, whatever the log says.
            var member = (item.SprintId == sprintId && category == WorkflowStateCategory.Removed)
                || (last is null ? item.SprintId == sprintId : last.Change == SprintScopeChange.Added);
            SprintItemOutcome outcome;
            if (member)
                outcome = item.SprintId != sprintId ? SprintItemOutcome.Completed
                    : category switch { WorkflowStateCategory.Completed => SprintItemOutcome.Completed, WorkflowStateCategory.Removed => SprintItemOutcome.Cancelled, _ => SprintItemOutcome.Open };
            else if (sprint.CompletedAt is { } completedAt && last!.At == completedAt) outcome = SprintItemOutcome.CarriedOver;
            else if (started is { } s && last!.At > s) outcome = SprintItemOutcome.RemovedMidSprint;
            else continue; // taken out before the sprint started: never part of it
            rows.Add(new SprintReportItem(item.Id, item.Key, item.Title, item.Type, item.Points, category, outcome, AddedAfterStart(item.Id), item.SprintId));
        }
        rows = rows.OrderBy(row => row.Outcome).ThenBy(row => row.Key, StringComparer.Ordinal).ToList();
        var added = rows.Where(x => x.AddedAfterStart).ToList();
        var removed = rows.Where(x => x.Outcome == SprintItemOutcome.RemovedMidSprint).ToList();
        return new SprintReportView(sprint.Id, sprint.State, Outcome(sprint) ?? new SprintOutcome(null, null, null, null, null, null),
            added.Count, added.Sum(x => x.Points ?? 0), removed.Count, removed.Sum(x => x.Points ?? 0),
            rows.Count(x => x.Outcome == SprintItemOutcome.Cancelled), rows);
    }

    /// <summary>
    /// Finished work in a completed sprint is that sprint's history - its report, burndown and
    /// velocity. It may not be moved to another sprint, the backlog or another team. A done
    /// item that was reopened is open work again and may leave.
    /// </summary>
    internal static async Task<bool> IsSprintHistoryAsync(WorkItemsDbContext db, WorkItem item, CancellationToken ct) =>
        item.SprintId is { } sprintId
        && await db.Sprints.AnyAsync(x => x.Id == sprintId && x.State == SprintState.Completed, ct)
        && await db.WorkflowStates.AnyAsync(x => x.Id == item.StateId && (x.Category == WorkflowStateCategory.Completed || x.Category == WorkflowStateCategory.Removed), ct);

    internal const string SprintHistoryMessage = "This item is finished work of a completed sprint and stays in it.";

    /// <summary>The items a sprint is accountable for: everything in it except cancelled work.</summary>
    private static async Task<List<WorkItem>> OpenScopeAsync(WorkItemsDbContext db, Guid sprintId, CancellationToken ct)
    {
        var removed = await db.WorkflowStates.Where(x => x.Category == WorkflowStateCategory.Removed).Select(x => x.Id).ToListAsync(ct);
        return await db.Items.Where(x => x.SprintId == sprintId && !removed.Contains(x.StateId)).ToListAsync(ct);
    }

    /// <summary>
    /// Teams drag work into a sprint first and estimate it in planning, so the points logged
    /// when an item was added are often missing or stale by the time the sprint starts. The
    /// start re-logs each changed item at its current estimate, which is what was committed.
    /// </summary>
    private static async Task RebaselineAsync(WorkItemsDbContext db, Guid sprintId, IReadOnlyList<WorkItem> items, DateTimeOffset now, CancellationToken ct)
    {
        var ids = items.Select(x => x.Id).ToArray();
        var lastAdded = (await db.SprintScopeLog.AsNoTracking().Where(x => x.SprintId == sprintId && ids.Contains(x.ItemId) && x.Change == SprintScopeChange.Added).ToListAsync(ct))
            .GroupBy(x => x.ItemId).ToDictionary(x => x.Key, x => x.MaxBy(y => y.At)!);
        foreach (var item in items)
        {
            var previous = lastAdded.GetValueOrDefault(item.Id);
            if (previous is not null && previous.Points == item.Points && previous.RemainingHours == item.RemainingHours) continue;
            if (previous is not null) RescopeEntry(db, item, sprintId, false, previous.Points, previous.RemainingHours, now);
            RescopeEntry(db, item, sprintId, true, item.Points, item.RemainingHours, now);
        }
    }

    /// <summary>
    /// Re-estimating the points of an item inside an open sprint changes the sprint's scope:
    /// the old estimate leaves it and the new one enters. Hours are left out on purpose -
    /// burning remaining hours is progress, not a scope change.
    /// </summary>
    internal static async Task RescopePointsAsync(WorkItemsDbContext db, WorkItem item, decimal? oldPoints, DateTimeOffset now, CancellationToken ct)
    {
        if (item.SprintId is not { } sprintId || oldPoints == item.Points) return;
        if (!await db.Sprints.AnyAsync(x => x.Id == sprintId && x.State != SprintState.Completed, ct)) return;
        // A cancelled item's estimate is out of the scope already; a reopen logs the new one.
        if (await db.WasCancelledAsync(item, ct)) return;
        RescopeEntry(db, item, sprintId, false, oldPoints, null, now);
        RescopeEntry(db, item, sprintId, true, item.Points, null, now);
    }

    private static void RescopeEntry(WorkItemsDbContext db, WorkItem item, Guid sprintId, bool added, decimal? points, decimal? hours, DateTimeOffset now)
    {
        db.SprintScopeLog.Add(new SprintScopeLog { OrganizationId = item.OrganizationId, SprintId = sprintId, ItemId = item.Id, Change = added ? SprintScopeChange.Added : SprintScopeChange.Removed, Points = points, RemainingHours = hours, At = now });
        item.SprintScopeChanged(sprintId, added, points, hours, now);
    }

    /// <summary>
    /// A task belongs on the taskboard of the sprint its story is in. When a story or bug
    /// changes sprint, its unfinished tasks that were with it (or unplanned) follow.
    /// </summary>
    internal static async Task<List<WorkItem>> MoveChildrenAsync(WorkItemsDbContext db, WorkItem parent, Guid? oldSprintId, Guid? newSprintId, DateTimeOffset now, CancellationToken ct)
    {
        if (oldSprintId == newSprintId || parent.Type is not (WorkItemType.Story or WorkItemType.Bug)) return [];
        var closed = await db.WorkflowStates.Where(x => x.Category == WorkflowStateCategory.Completed || x.Category == WorkflowStateCategory.Removed).Select(x => x.Id).ToListAsync(ct);
        var children = await db.Items.Where(x => x.ParentId == parent.Id && x.Type == WorkItemType.Task && x.TeamId == parent.TeamId
            && (x.SprintId == oldSprintId || x.SprintId == null) && !closed.Contains(x.StateId)).ToListAsync(ct);
        foreach (var child in children)
        {
            var from = child.SprintId; child.SprintId = newSprintId; child.UpdatedAt = now;
            await LogScopeAsync(db, child, from, newSprintId, now, ct);
        }
        return children;
    }

    private static async Task<IResult> Capacity(Guid sprintId, WorkItemsDbContext db, TenancyDbContext tenancy,
        IProjectAccess access, ICurrentUser user, IUserDirectory directory, CancellationToken ct)
    {
        var sprint = await db.Sprints.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprintId, ct);
        if (sprint is null) return Results.NotFound();
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprint.TeamId, ct);
        if (team is null || await access.GetProjectRoleAsync(user.UserId!, team.ProjectId, ct) is null) return Results.NotFound();
        return Results.Ok(await CapacityViewAsync(db, tenancy, directory, sprint, team, ct));
    }

    private static async Task<IResult> UpdateCapacity(Guid sprintId, HttpContext http, UpdateSprintCapacityRequest request,
        WorkItemsDbContext db, TenancyDbContext tenancy, IProjectAccess access, ICurrentUser user,
        IUserDirectory directory, ICurrentTenant tenant, CancellationToken ct)
    {
        var sprint = await db.Sprints.FirstOrDefaultAsync(x => x.Id == sprintId, ct);
        if (sprint is null) return Results.NotFound();
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprint.TeamId, ct);
        if (team is null) return Results.NotFound(); if (await ManageRefusalAsync(http, tenancy, access, user, team, ct) is { } refusal) return refusal;

        if (sprint.State == SprintState.Completed) return Results.Problem("A completed sprint's capacity is history and cannot change.", statusCode: 409);
        var input = request.Members ?? [];
        var errors = new Dictionary<string, string[]>();
        if (input.Any(x => string.IsNullOrWhiteSpace(x.UserId))) return Results.ValidationProblem(new Dictionary<string, string[]> { ["members"] = ["Every capacity entry needs a userId."] });
        if (input.GroupBy(x => x.UserId!.Trim(), StringComparer.Ordinal).Any(x => x.Count() > 1)) errors["members"] = ["Each user may appear only once."];
        if (input.Any(x => x.HoursPerDay is < 0 or > 24)) errors["hoursPerDay"] = ["A working day is between 0 and 24 hours."];
        if (input.Any(x => x.DaysOff < 0 || x.DaysOff > WorkingDayCount(sprint, team))) errors["daysOff"] = ["Days off must be between zero and the sprint's working days."];
        var userIds = input.Select(x => x.UserId!.Trim()).ToHashSet(StringComparer.Ordinal);
        var members = await tenancy.TeamMembers.Where(x => x.TeamId == sprint.TeamId).ToListAsync(ct);
        if (userIds.Except(members.Select(x => x.UserId), StringComparer.Ordinal).Any()) errors["members"] = ["Capacity can only be set for team members."];
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var existing = await db.SprintCapacities.Where(x => x.SprintId == sprintId).ToListAsync(ct);
        foreach (var capacity in existing.Where(x => !userIds.Contains(x.UserId))) db.SprintCapacities.Remove(capacity);
        foreach (var entry in input)
        {
            var userId = entry.UserId!.Trim();
            var capacity = existing.FirstOrDefault(x => x.UserId == userId);
            if (capacity is null)
            {
                db.SprintCapacities.Add(new SprintCapacity { OrganizationId = tenant.OrganizationId!.Value, SprintId = sprintId, UserId = userId, HoursPerDay = entry.HoursPerDay, DaysOff = entry.DaysOff });
            }
            else
            {
                capacity.HoursPerDay = entry.HoursPerDay;
                capacity.DaysOff = entry.DaysOff;
            }
        }
        // Capacity is on the backlog's sprint headers and the sprint page: tell them to refetch.
        sprint.Changed(team.ProjectId, user.UserId!);
        await db.SaveChangesAsync(ct);
        return Results.Ok(await CapacityViewAsync(db, tenancy, directory, sprint, team, ct));
    }

    private static async Task<SprintCapacityView> CapacityViewAsync(WorkItemsDbContext db, TenancyDbContext tenancy,
        IUserDirectory directory, Sprint sprint, Aictiq.Modules.Tenancy.Domain.Team team, CancellationToken ct)
    {
        var members = await tenancy.TeamMembers.AsNoTracking().Where(x => x.TeamId == sprint.TeamId).ToListAsync(ct);
        var capacities = await db.SprintCapacities.AsNoTracking().Where(x => x.SprintId == sprint.Id).ToDictionaryAsync(x => x.UserId, ct);
        var contacts = await directory.GetAsync([.. members.Select(x => x.UserId)], ct);
        var remaining = await db.Items.AsNoTracking().Where(x => x.SprintId == sprint.Id && x.AssigneeId != null)
            .GroupBy(x => x.AssigneeId!).Select(x => new { UserId = x.Key, Hours = x.Sum(y => y.RemainingHours ?? 0) }).ToDictionaryAsync(x => x.UserId, x => x.Hours, ct);
        var workingDays = WorkingDayCount(sprint, team);
        var rows = members.Select(member =>
        {
            var contact = contacts.GetValueOrDefault(member.UserId);
            var isAgent = contact?.IsAgent ?? false;
            var saved = capacities.GetValueOrDefault(member.UserId);
            // Eight hours is the team's normal human day until a per-member or per-sprint
            // value says otherwise. Agents never inherit it: their zero default prevents
            // a roster of automations from inflating a team's forecast.
            var hoursPerDay = saved?.HoursPerDay ?? member.CapacityHoursPerDay ?? (isAgent ? 0 : 8);
            var daysOff = saved?.DaysOff ?? 0;
            var available = Math.Max(0, workingDays - daysOff) * hoursPerDay;
            var assigned = remaining.GetValueOrDefault(member.UserId);
            return new SprintCapacityMemberView(member.UserId, contact?.DisplayName ?? member.UserId, isAgent,
                hoursPerDay, daysOff, workingDays, available, assigned, available == 0 ? (assigned == 0 ? 0 : 100) : Math.Round(assigned / available * 100, 1));
        }).OrderBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        var totalCapacity = rows.Sum(x => x.CapacityHours);
        var assignedHours = rows.Sum(x => x.AssignedRemainingHours);
        return new SprintCapacityView(sprint.Id, workingDays, totalCapacity, assignedHours,
            totalCapacity == 0 ? (assignedHours == 0 ? 0 : 100) : Math.Round(assignedHours / totalCapacity * 100, 1), rows);
    }

    private static int WorkingDayCount(Sprint sprint, Aictiq.Modules.Tenancy.Domain.Team team) =>
        Enumerable.Range(0, sprint.EndsOn.DayNumber - sprint.StartsOn.DayNumber)
            .Count(offset => team.WorkingDays.Contains((int)sprint.StartsOn.AddDays(offset).DayOfWeek));

    /// <summary>
    /// Logs an item leaving one sprint and joining another. A cancelled item's estimate left
    /// its sprint's scope when it was cancelled (see <see cref="WorkItemsDbContext"/>), so
    /// moving it neither takes it out a second time nor adds it to the sprint it moves to.
    /// </summary>
    internal static async Task LogScopeAsync(WorkItemsDbContext db, WorkItem item, Guid? oldSprintId, Guid? newSprintId, DateTimeOffset now, CancellationToken ct)
    {
        if (oldSprintId == newSprintId) return;
        var cancelled = await db.WasCancelledAsync(item, ct);
        if (oldSprintId is { } oldId && (!cancelled || await db.CountsInScopeAsync(oldId, item.Id, ct)))
        {
            db.SprintScopeLog.Add(new SprintScopeLog { OrganizationId = item.OrganizationId, SprintId = oldId, ItemId = item.Id, Change = SprintScopeChange.Removed, Points = item.Points, RemainingHours = item.RemainingHours, At = now });
            item.SprintScopeChanged(oldId, false, now);
        }
        if (newSprintId is { } newId && !cancelled)
        {
            db.SprintScopeLog.Add(new SprintScopeLog { OrganizationId = item.OrganizationId, SprintId = newId, ItemId = item.Id, Change = SprintScopeChange.Added, Points = item.Points, RemainingHours = item.RemainingHours, At = now });
            item.SprintScopeChanged(newId, true, now);
        }
    }
    private static IResult? Invalid(string? name, DateOnly starts, DateOnly ends) => string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100 ? Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["A sprint name of 1-100 characters is required."] }) : ends <= starts ? Results.ValidationProblem(new Dictionary<string, string[]> { ["endsOn"] = ["The end date must be after the start date."] }) : null;
    private static IResult Conflict() => Results.Problem("The sprint was modified by someone else.", statusCode: 409);
    private static bool IsOverlap(DbUpdateException ex) => ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.ExclusionViolation };
    private static IResult Overlap() => Results.Problem("This sprint overlaps another sprint for the team.", statusCode: 409);
    private static SprintOutcome? Outcome(Sprint s) => s.CommittedItems is null && s.CompletedItems is null ? null
        : new SprintOutcome(s.CommittedItems, s.CommittedPoints, s.CompletedItems, s.CompletedPoints, s.CarriedOverItems, s.CarriedOverPoints);

    /// <param name="today">Today for the sprints' team (<see cref="TeamCalendar"/>): days left count from it.</param>
    private static async Task<List<SprintView>> ViewsAsync(WorkItemsDbContext db, IReadOnlyList<Sprint> sprints, DateOnly today, CancellationToken ct)
    {
        if (sprints.Count == 0) return [];
        var ids = sprints.Select(x => x.Id).ToArray();
        var items = await db.Items.AsNoTracking().Where(x => x.SprintId != null && ids.Contains(x.SprintId.Value)).Select(x => new { x.SprintId, x.Points, x.RemainingHours, x.StateId }).ToListAsync(ct);
        var categories = await db.WorkflowStates.AsNoTracking().Where(x => x.Category == WorkflowStateCategory.Completed || x.Category == WorkflowStateCategory.Removed).Select(x => new { x.Id, x.Category }).ToListAsync(ct);
        var done = categories.Where(x => x.Category == WorkflowStateCategory.Completed).Select(x => x.Id).ToHashSet();
        var cancelled = categories.Where(x => x.Category == WorkflowStateCategory.Removed).Select(x => x.Id).ToHashSet();
        return sprints.Select(s =>
        {
            var scoped = items.Where(x => x.SprintId == s.Id && !cancelled.Contains(x.StateId)).ToList();
            var daysLeft = s.State == SprintState.Completed ? 0 : Math.Max(0, s.EndsOn.DayNumber - Math.Max(today.DayNumber, s.StartsOn.DayNumber));
            return new SprintView(s.Id, s.TeamId, s.Name, s.Goal, s.StartsOn, s.EndsOn, s.State, s.AutoCreateNext, daysLeft,
                new SprintProgress(scoped.Count, scoped.Count(x => done.Contains(x.StateId)), scoped.Sum(x => x.Points ?? 0), scoped.Where(x => done.Contains(x.StateId)).Sum(x => x.Points ?? 0), scoped.Sum(x => x.RemainingHours ?? 0)),
                s.Version, Outcome(s));
        }).ToList();
    }
}
