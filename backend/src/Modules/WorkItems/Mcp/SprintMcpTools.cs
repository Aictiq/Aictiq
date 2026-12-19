using System.ComponentModel;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Mcp;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Aictiq.Modules.WorkItems.Mcp;

public sealed record McpSprint(Guid Id, Guid TeamId, string Name, string Goal, SprintState State,
    DateOnly StartsOn, DateOnly EndsOn, int TotalItems, int CompletedItems, decimal PointsTotal, decimal PointsDone,
    decimal RemainingHours, object? Taskboard);

/// <summary>
/// Sprint context deliberately stays compact.  The optional taskboard is a summary
/// rather than every card body, which makes it safe to request in an agent planning loop.
///
/// Managing sprints runs the REST handlers themselves, so an agent gets exactly the rules a
/// person does: who may manage sprints (<see cref="SprintEndpoints.ManageRefusalAsync"/>),
/// archived projects and read-only organizations, overlap and one-active-sprint conflicts,
/// scope logging and where unfinished work goes.
/// </summary>
[McpServerToolType]
public sealed class SprintMcpTools(WorkItemsDbContext db, TenancyDbContext tenancy, ICurrentUser user,
    IProjectAccess access, ICurrentTenant tenant, TimeProvider clock, IHttpContextAccessor http)
{
    private HttpContext Http => http.HttpContext ?? throw new InvalidOperationException("MCP requests require an HTTP context.");

    [McpServerTool(Name = "create_sprint")]
    [Description("Plans a new sprint for a team (its id from get_project or list_sprints). Dates are yyyy-MM-dd; endsOn is exclusive, the day after the sprint's last day, as list_sprints shows it. A team's sprints may not overlap. Returns the sprint with its id.")]
    public async Task<SprintView> CreateSprint(Guid team, string name, DateOnly startsOn, DateOnly endsOn, string? goal = null,
        [Description("When the sprint completes, carry unfinished work into the team's next sprint, creating one if needed.")] bool autoCreateNext = false,
        CancellationToken cancellationToken = default) =>
        await McpHttpResults.RunAsync<SprintView>(() => SprintEndpoints.Create(team, Http, new CreateSprintRequest(name, goal, startsOn, endsOn, autoCreateNext),
            db, tenancy, access, user, tenant, clock, cancellationToken), $"team '{team}' not found or no access");

    [McpServerTool(Name = "start_sprint")]
    [Description("Starts a planned sprint, fixing what it committed to. A team has one active sprint at a time. startsOn and endsOn (yyyy-MM-dd, endsOn exclusive) optionally move its dates as it starts, for example to today with the same length when it starts early or late; left out, the planned dates stay.")]
    public async Task<SprintView> StartSprint(Guid id, DateOnly? startsOn = null, DateOnly? endsOn = null, CancellationToken cancellationToken = default) =>
        await McpHttpResults.RunAsync<SprintView>(() => SprintEndpoints.Start(id, Http, startsOn is null && endsOn is null ? null : new StartSprintRequest(startsOn, endsOn),
            db, tenancy, access, user, clock, cancellationToken), NotFound(id));

    [McpServerTool(Name = "complete_sprint")]
    [Description("Completes the active sprint. Finished and cancelled work stays in it. moveUnfinishedTo decides where unfinished work goes: next (the team's next planned sprint, created when there is none), backlog, or the id of another open sprint of the team. Omitted, it goes to the next sprint when the sprint has autoCreateNext, otherwise to the backlog.")]
    public async Task<SprintView> CompleteSprint(Guid id, string? moveUnfinishedTo = null, CancellationToken cancellationToken = default)
    {
        var value = moveUnfinishedTo?.Trim();
        var request = string.IsNullOrEmpty(value) ? new CompleteSprintRequest(null)
            : value.Equals("next", StringComparison.OrdinalIgnoreCase) ? new CompleteSprintRequest(null, MoveUnfinishedToNextSprint: true)
            : value.Equals("backlog", StringComparison.OrdinalIgnoreCase) ? new CompleteSprintRequest(null, MoveUnfinishedToBacklog: true)
            : Guid.TryParse(value, out var target) ? new CompleteSprintRequest(target)
            : throw new McpException("moveUnfinishedTo must be next, backlog or a sprint id.");
        return await McpHttpResults.RunAsync<SprintView>(() => SprintEndpoints.Complete(id, Http, request, db, tenancy, access, user, clock, cancellationToken), NotFound(id));
    }

    [McpServerTool(Name = "reopen_sprint")]
    [Description("Reopens the team's latest completed sprint when it was completed by mistake, while the team has no active sprint and no later sprint has started. Its recorded outcome is cleared; what it committed to at its start stands. Work the completion carried over stays where it went unless pullBackCarriedOver is true, which brings back the items still open and still where they were sent, with their tasks.")]
    public async Task<SprintView> ReopenSprint(Guid id, bool pullBackCarriedOver = false, CancellationToken cancellationToken = default) =>
        await McpHttpResults.RunAsync<SprintView>(() => SprintEndpoints.Reopen(id, Http, new ReopenSprintRequest(pullBackCarriedOver), db, tenancy, access, user, clock, cancellationToken), NotFound(id));

    [McpServerTool(Name = "get_sprint_report", ReadOnly = true)]
    [Description("The sprint report: what was committed, completed and carried over, scope added or removed after the start, and each item's outcome.")]
    public async Task<SprintReportView> GetSprintReport(Guid id, CancellationToken cancellationToken = default) =>
        await McpHttpResults.RunAsync<SprintReportView>(() => SprintEndpoints.Report(id, db, tenancy, access, user, cancellationToken), NotFound(id));

    private static string NotFound(Guid id) => $"sprint '{id}' not found or no access";

    [McpServerTool(Name = "list_sprints", ReadOnly = true)]
    [Description("Lists sprints for a visible team id.")]
    public async Task<IReadOnlyList<McpSprint>> ListSprints(Guid team, CancellationToken cancellationToken = default)
    {
        var visible = await TeamAsync(team, cancellationToken); if (visible is null) return [];
        var sprints = await db.Sprints.AsNoTracking().Where(x => x.TeamId == team).OrderByDescending(x => x.StartsOn).ToListAsync(cancellationToken);
        return await ViewsAsync(sprints, false, cancellationToken);
    }

    [McpServerTool(Name = "get_sprint", ReadOnly = true)]
    [Description("Gets a sprint, optionally with compact taskboard totals by workflow state.")]
    public async Task<McpSprint?> GetSprint(Guid id, bool includeTaskboard = false, CancellationToken cancellationToken = default)
    {
        var sprint = await db.Sprints.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
        if (sprint is null || await TeamAsync(sprint.TeamId, cancellationToken) is null) throw new McpAnswerException($"sprint '{id}' not found or no access");
        return (await ViewsAsync([sprint], includeTaskboard, cancellationToken)).Single();
    }

    private async Task<Team?> TeamAsync(Guid teamId, CancellationToken ct)
    {
        var team = await tenancy.Teams.AsNoTracking().SingleOrDefaultAsync(x => x.Id == teamId, ct);
        return team is not null && await access.GetProjectRoleAsync(user.UserId!, team.ProjectId, ct) is not null ? team : null;
    }

    private async Task<IReadOnlyList<McpSprint>> ViewsAsync(IReadOnlyList<Sprint> sprints, bool includeTaskboard, CancellationToken ct)
    {
        if (sprints.Count == 0) return [];
        var ids = sprints.Select(x => x.Id).ToArray();
        var work = await db.Items.AsNoTracking().Where(x => x.SprintId != null && ids.Contains(x.SprintId.Value))
            .Select(x => new { x.SprintId, x.StateId, x.Points, x.RemainingHours }).ToListAsync(ct);
        var states = await db.WorkflowStates.AsNoTracking().Where(x => work.Select(i => i.StateId).Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        return sprints.Select(sprint =>
        {
            var scoped = work.Where(x => x.SprintId == sprint.Id).ToList();
            var done = scoped.Where(x => states.GetValueOrDefault(x.StateId)?.Category == WorkflowStateCategory.Completed).ToList();
            object? taskboard = includeTaskboard ? scoped.GroupBy(x => states.GetValueOrDefault(x.StateId)?.Name ?? "Unknown")
                .OrderBy(x => x.Key).Select(x => new { state = x.Key, items = x.Count(), remainingHours = x.Sum(i => i.RemainingHours ?? 0) }).ToList() : null;
            return new McpSprint(sprint.Id, sprint.TeamId, sprint.Name, sprint.Goal, sprint.State, sprint.StartsOn, sprint.EndsOn,
                scoped.Count, done.Count, scoped.Sum(x => x.Points ?? 0), done.Sum(x => x.Points ?? 0), scoped.Sum(x => x.RemainingHours ?? 0), taskboard);
        }).ToList();
    }
}
