using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Aictiq.Modules.Analytics.Domain;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.WorkItems;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Tenancy;
using AnalyticsScopeLog = Aictiq.Modules.Analytics.Domain.SprintScopeLog;

namespace Aictiq.Modules.Analytics.Endpoints;

public enum BurndownUnit { Points, Hours }

public sealed record ScopeChangeAnnotation(Guid ItemId, bool Added, decimal Value, DateTimeOffset At);
/// <param name="Day">The days run from the sprint's first day to its (exclusive) end date. A past
/// day's point is its daily sample, where the day before it ended, so the end date's point closes
/// the sprint's last day. Today's point is read live.</param>
/// <param name="Remaining">Null for a day that has not happened yet or has no daily sample, so a
/// chart draws no line there rather than a drop to zero.</param>
public sealed record BurndownDay(DateOnly Day, decimal Scope, decimal? Remaining, decimal? Completed,
    decimal IdealRemaining, IReadOnlyList<ScopeChangeAnnotation> ScopeChanges);
public sealed record SprintBurndownView(Guid SprintId, BurndownUnit Unit, IReadOnlyList<BurndownDay> Days);
public sealed record SprintVelocity(Guid SprintId, string SprintName, DateOnly StartsOn, DateOnly EndsOn,
    decimal CommittedPoints, decimal CompletedPoints);
public sealed record VelocityForecast(Guid SprintId, string SprintName, decimal ScopePoints, decimal Velocity,
    decimal DifferencePoints);
public sealed record TeamVelocityView(IReadOnlyList<SprintVelocity> Sprints, decimal AverageVelocity,
    decimal RollingAverageVelocity, VelocityForecast? Forecast);
public sealed record SprintHealthView(Guid SprintId, decimal PercentDone, int DaysElapsed, int WorkingDays,
    DateOnly? ProjectedCompletionOn, int BlockedCount, int UnestimatedCount, int UnassignedCount,
    decimal AgentSharePercent);

/// <summary>Read models backed by Analytics' append-only mirrors. Authorization and current
/// operational state stay at the HTTP boundary; Analytics owns the historical facts.</summary>
public static class SprintMetricsEndpoints
{
    private static readonly HybridCacheEntryOptions CacheForOneMinute = new() { Expiration = TimeSpan.FromSeconds(60) };

    public static IEndpointRouteBuilder MapSprintMetricsEndpoints(this IEndpointRouteBuilder api)
    {
        var teams = api.MapGroup("/orgs/{orgSlug}/teams").WithTags("Analytics").RequireAuthorization();
        teams.MapGet("/{teamId:guid}/velocity", Velocity).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        var sprints = api.MapGroup("/orgs/{orgSlug}/sprints").WithTags("Analytics").RequireAuthorization();
        sprints.MapGet("/{sprintId:guid}/burndown", Burndown).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        sprints.MapGet("/{sprintId:guid}/health", Health).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        return api;
    }

    public static string SprintCacheTag(Guid sprintId) => $"analytics:sprint:{sprintId}";

    private static async Task<IResult> Burndown(Guid sprintId, string? unit, AnalyticsDbContext analytics,
        WorkItemsDbContext work, TenancyDbContext tenancy, IProjectAccess access, ICurrentUser user,
        ICurrentTenant tenant, HybridCache cache, TimeProvider clock, CancellationToken ct)
    {
        if (!TryUnit(unit, out var selected))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["unit"] = ["Choose points or hours."] });
        var visible = await FindVisibleSprintAsync(sprintId, work, tenancy, access, user, ct);
        if (visible is null) return Results.NotFound();
        var (sprint, team) = visible.Value;
        var zone = await TeamCalendar.ZoneAsync(tenancy, team, ct);
        var key = $"analytics:burndown:{tenant.OrganizationId}:{sprintId}:{selected}";
        var value = await cache.GetOrCreateAsync(key, (analytics, work, sprint, team, zone, selected, clock),
            static (state, token) => new ValueTask<SprintBurndownView>(BuildBurndownAsync(state.analytics, state.work,
                state.sprint, state.team, state.zone, state.selected, state.clock, token)), CacheForOneMinute, tags: [SprintCacheTag(sprintId)], cancellationToken: ct);
        return Results.Ok(value);
    }

    private static async Task<IResult> Velocity(Guid teamId, AnalyticsDbContext analytics, WorkItemsDbContext work,
        TenancyDbContext tenancy, IProjectAccess access, ICurrentUser user, int last = 6, CancellationToken ct = default)
    {
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == teamId, ct);
        if (team is null || await access.GetProjectRoleAsync(user.UserId!, team.ProjectId, ct) is null) return Results.NotFound();
        return Results.Ok(await BuildVelocityAsync(analytics, work, teamId, last, ct));
    }

    internal static async Task<TeamVelocityView> BuildVelocityAsync(AnalyticsDbContext analytics, WorkItemsDbContext work,
        Guid teamId, int last, CancellationToken ct)
    {
        var sprints = await work.Sprints.AsNoTracking().Where(x => x.TeamId == teamId && x.State == SprintState.Completed)
            .OrderByDescending(x => x.CompletedAt).Take(Math.Clamp(last, 1, 24)).ToListAsync(ct);
        var sprintIds = sprints.Select(x => x.Id).ToArray();
        var scope = sprintIds.Length == 0 ? [] : await analytics.SprintScopeLog.AsNoTracking()
            .Where(x => sprintIds.Contains(x.SprintId)).ToListAsync(ct);
        var completedStateIds = await work.WorkflowStates.AsNoTracking().Where(x => x.Category == WorkflowStateCategory.Completed)
            .Select(x => x.Id).ToListAsync(ct);
        var completions = sprintIds.Length == 0 ? [] : await analytics.ItemTransitions.AsNoTracking()
            .Where(x => x.SprintId != null && sprintIds.Contains(x.SprintId.Value) && completedStateIds.Contains(x.ToStateId))
            .Select(x => new { SprintId = x.SprintId!.Value, x.ItemId, x.At }).ToListAsync(ct);

        var velocity = sprints.Select(sprint =>
        {
            var entries = scope.Where(x => x.SprintId == sprint.Id).OrderBy(x => x.At).ToList();
            var committed = entries.Where(x => sprint.StartedAt is not null && x.At <= sprint.StartedAt.Value)
                .Sum(x => x.Added ? x.Points ?? 0 : -(x.Points ?? 0));
            var completed = completions.Where(x => x.SprintId == sprint.Id).GroupBy(x => x.ItemId).Sum(group =>
                LatestScopePoints(entries, group.Key, group.Min(x => x.At)) ?? 0);
            // Sprints completed since the outcome is recorded on the sprint use it: it holds the
            // estimates as they were at start and at completion, not as first dragged in.
            return new SprintVelocity(sprint.Id, sprint.Name, sprint.StartsOn, sprint.EndsOn,
                sprint.CommittedPoints ?? committed, sprint.CompletedPoints ?? completed);
        }).ToList();
        var average = velocity.Count == 0 ? 0 : velocity.Average(x => x.CompletedPoints);
        var rolling = velocity.Take(3).ToList();
        // The forecast is for the sprint being planned; the active one only when nothing is.
        // A stale planned sprint dated before the active one is leftover, not the next sprint.
        var open = await work.Sprints.AsNoTracking().Where(x => x.TeamId == teamId && x.State != SprintState.Completed)
            .OrderBy(x => x.StartsOn).ToListAsync(ct);
        var active = open.FirstOrDefault(x => x.State == SprintState.Active);
        var next = open.FirstOrDefault(x => x.State == SprintState.Planned && (active is null || x.StartsOn >= active.StartsOn)) ?? active ?? open.FirstOrDefault();
        VelocityForecast? forecast = null;
        if (next is not null)
        {
            var scopePoints = await work.Items.AsNoTracking().Where(x => x.SprintId == next.Id).SumAsync(x => x.Points ?? 0, ct);
            forecast = new VelocityForecast(next.Id, next.Name, scopePoints, average, average - scopePoints);
        }
        return new TeamVelocityView(velocity, average, rolling.Count == 0 ? 0 : rolling.Average(x => x.CompletedPoints), forecast);
    }

    private static async Task<IResult> Health(Guid sprintId, WorkItemsDbContext work, TenancyDbContext tenancy,
        IProjectAccess access, ICurrentUser user, TimeProvider clock, HybridCache cache, ICurrentTenant tenant,
        IUserDirectory directory, CancellationToken ct)
    {
        var visible = await FindVisibleSprintAsync(sprintId, work, tenancy, access, user, ct);
        if (visible is null) return Results.NotFound();
        var (sprint, team) = visible.Value;
        var zone = await TeamCalendar.ZoneAsync(tenancy, team, ct);
        var key = $"analytics:health:{tenant.OrganizationId}:{sprintId}";
        var value = await cache.GetOrCreateAsync(key, (work, sprint, team, zone, clock, directory),
            static (state, token) => new ValueTask<SprintHealthView>(BuildHealthAsync(state.work, state.sprint,
                state.team, state.zone, state.clock, state.directory, token)), CacheForOneMinute,
            tags: [SprintCacheTag(sprintId)], cancellationToken: ct);
        return Results.Ok(value);
    }

    /// <param name="zone">The team's zone (<see cref="TeamCalendar.ZoneAsync"/>): its days are the sprint's days.</param>
    internal static async Task<SprintBurndownView> BuildBurndownAsync(AnalyticsDbContext analytics, WorkItemsDbContext work,
        Sprint sprint, Team team, TimeZoneInfo zone, BurndownUnit unit, TimeProvider clock, CancellationToken ct)
    {
        // A re-estimate logs a removal and an add at the same instant: the removal sorts first.
        var log = await analytics.SprintScopeLog.AsNoTracking().Where(x => x.SprintId == sprint.Id)
            .OrderBy(x => x.At).ThenBy(x => x.Added).ToListAsync(ct);
        // Completing the sprint takes its unfinished work out of it. That is where the sprint
        // ended, not a change of what it set out to do, so the scope stops at completion.
        var scope = sprint.CompletedAt is { } completedAt ? log.Where(entry => entry.At < completedAt).ToList() : log;
        // The sample for day D is taken just after D's midnight and shows where D-1 ended, so
        // the one on EndsOn (exclusive) is the close of the sprint's last day: the final point.
        var snapshots = await analytics.ItemStateDaily.AsNoTracking().Where(x => x.SprintId == sprint.Id
            && x.Day >= sprint.StartsOn && x.Day <= sprint.EndsOn).ToListAsync(ct);
        var closedStates = await work.WorkflowStates.AsNoTracking()
            .Where(x => x.Category == WorkflowStateCategory.Completed || x.Category == WorkflowStateCategory.Removed)
            .Select(x => new { x.Id, x.Category }).ToListAsync(ct);
        var completedStates = closedStates.Where(x => x.Category == WorkflowStateCategory.Completed).Select(x => x.Id).ToHashSet();
        // Cancelled work is out of the scope (its cancel is logged as a removal), so it is out
        // of what remains too; otherwise it would read as done.
        var cancelledStates = closedStates.Where(x => x.Category == WorkflowStateCategory.Removed).Select(x => x.Id).ToHashSet();
        var workingDays = Enumerable.Range(0, sprint.EndsOn.DayNumber - sprint.StartsOn.DayNumber)
            .Count(offset => team.WorkingDays.Contains((int)sprint.StartsOn.AddDays(offset).DayOfWeek));
        // The daily sample is taken just after midnight, so on its own it cannot show work
        // finished today and says nothing about days still ahead. Today is therefore read
        // from the items as they stand, and a future day without a sample has no value.
        var today = LocalDay(clock.GetUtcNow(), zone);
        var live = (await work.Items.AsNoTracking().Where(x => x.SprintId == sprint.Id)
            .Select(x => new { x.StateId, x.Points, x.RemainingHours }).ToListAsync(ct))
            .Where(x => !cancelledStates.Contains(x.StateId))
            .Select(x => (x.StateId, x.Points, x.RemainingHours)).ToList();
        // Once the sprint is completed its unfinished work has moved on, and samples or live
        // reads taken after that no longer see it. It was still left when the sprint closed:
        // its completion entries hold what it was then.
        var carriedOver = sprint.CompletedAt is { } closedAt
            ? (await work.SprintScopeLog.AsNoTracking().Where(x => x.SprintId == sprint.Id && x.At == closedAt && x.Change == SprintScopeChange.Removed)
                .Select(x => new { x.Points, x.RemainingHours }).ToListAsync(ct))
                .Sum(x => unit == BurndownUnit.Points ? x.Points ?? 0 : x.RemainingHours ?? 0)
            : 0;
        decimal Left(IEnumerable<(Guid StateId, decimal? Points, decimal? RemainingHours)> items) => unit == BurndownUnit.Hours
            ? items.Sum(item => item.RemainingHours ?? 0)
            : items.Where(item => !completedStates.Contains(item.StateId)).Sum(item => item.Points ?? 0);
        // What the sprint committed to, as velocity counts it: the scope once it was started.
        // A sprint started after its first day was usually planned that day, not before it.
        var baseline = sprint.StartedAt is { } started && LocalDay(started, zone) > sprint.StartsOn ? LocalDay(started, zone) : sprint.StartsOn;
        var initialScope = scope.Where(entry => LocalDay(entry.At, zone) <= baseline)
            .Sum(entry => entry.Added ? Value(entry, unit) : -Value(entry, unit));
        var days = new List<BurndownDay>();
        for (var day = sprint.StartsOn; day <= sprint.EndsOn; day = day.AddDays(1))
        {
            // A past day's point is its sample, taken as the day began, so it counts the scope
            // logged before that day; today's live point counts today's changes too. A point's
            // annotations are the changes since the point before it.
            bool Counted(AnalyticsScopeLog entry, DateOnly point) => point < today ? LocalDay(entry.At, zone) < point : LocalDay(entry.At, zone) <= point;
            var dayScope = scope.Where(entry => Counted(entry, day)).ToList();
            var changes = scope.Where(entry => Counted(entry, day) && !Counted(entry, day.AddDays(-1)))
                .Select(entry => new ScopeChangeAnnotation(entry.ItemId, entry.Added, Value(entry, unit), entry.At)).ToList();
            var totalScope = dayScope.Sum(entry => entry.Added ? Value(entry, unit) : -Value(entry, unit));
            var sampled = snapshots.Where(snapshot => snapshot.Day == day).ToList();
            var state = sampled.Where(snapshot => !cancelledStates.Contains(snapshot.StateId))
                .Select(snapshot => (snapshot.StateId, snapshot.Points, snapshot.RemainingHours)).ToList();
            // A sample taken after the completion no longer sees the work carried over.
            var afterClose = sprint.CompletedAt is { } closedBy && sampled.Any(snapshot => snapshot.CapturedAt >= closedBy);
            // The sweep does not sample cancelled work, so a day whose every planned item had
            // been cancelled has no rows but nothing left: zero, not a gap.
            var emptied = day < today && dayScope.Count > 0
                && dayScope.GroupBy(entry => entry.ItemId).All(item => item.Sum(entry => entry.Added ? 1 : -1) <= 0);
            // A day with no sample at all (the sweep did not run, or the work was only moved
            // in when a late sprint started) has no value rather than a drop to zero.
            decimal? remaining = day == today ? Left(live) + (sprint.CompletedAt is null ? 0 : carriedOver)
                : sampled.Count > 0 ? Left(state) + (afterClose ? carriedOver : 0)
                : emptied ? 0
                : null;
            var elapsedWorkingDays = Enumerable.Range(0, day.DayNumber - sprint.StartsOn.DayNumber)
                .Count(offset => team.WorkingDays.Contains((int)sprint.StartsOn.AddDays(offset).DayOfWeek));
            var ideal = workingDays == 0 ? initialScope : Math.Max(0, initialScope * (workingDays - elapsedWorkingDays) / workingDays);
            days.Add(new BurndownDay(day, totalScope, remaining, remaining is null ? null : Math.Max(0, totalScope - remaining.Value), ideal, changes));
        }
        return new SprintBurndownView(sprint.Id, unit, days);
    }

    /// <param name="zone">The team's zone (<see cref="TeamCalendar.ZoneAsync"/>): its days are the sprint's days.</param>
    internal static async Task<SprintHealthView> BuildHealthAsync(WorkItemsDbContext work, Sprint sprint, Team team,
        TimeZoneInfo zone, TimeProvider clock, IUserDirectory directory, CancellationToken ct)
    {
        var states = await work.WorkflowStates.AsNoTracking()
            .Where(x => x.Category == WorkflowStateCategory.Completed || x.Category == WorkflowStateCategory.Removed)
            .Select(x => new { x.Id, x.Category }).ToListAsync(ct);
        var completedStates = states.Where(x => x.Category == WorkflowStateCategory.Completed).Select(x => x.Id).ToHashSet();
        var cancelledStates = states.Where(x => x.Category == WorkflowStateCategory.Removed).Select(x => x.Id).ToHashSet();
        // The sprint's scope, as its progress bar and report count it: cancelled work is out of it.
        var items = (await work.Items.AsNoTracking().Where(x => x.SprintId == sprint.Id)
            .Select(x => new HealthItem(x.Id, x.StateId, x.Points, x.EstimateHours, x.AssigneeId)).ToListAsync(ct))
            .Where(item => !cancelledStates.Contains(item.StateId)).ToList();
        var completed = items.Count(item => completedStates.Contains(item.StateId));
        var total = items.Count;
        if (sprint.CompletedAt is { } closedAt)
        {
            // Completing the sprint moved its unfinished work on; it was still the sprint's
            // when it closed. Its completion entries say which items those were and their
            // points then; who has them and their hour estimates are read as they stand.
            var carried = await work.SprintScopeLog.AsNoTracking()
                .Where(x => x.SprintId == sprint.Id && x.At == closedAt && x.Change == SprintScopeChange.Removed)
                .Select(x => new { x.ItemId, x.Points }).ToListAsync(ct);
            var carriedIds = carried.Select(x => x.ItemId).ToArray();
            var current = carriedIds.Length == 0 ? [] : await work.Items.AsNoTracking().Where(x => carriedIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => new { x.EstimateHours, x.AssigneeId }, ct);
            items.AddRange(carried.Where(x => items.All(item => item.Id != x.ItemId)).Select(x => new HealthItem(x.ItemId, Guid.Empty, x.Points,
                current.GetValueOrDefault(x.ItemId)?.EstimateHours, current.GetValueOrDefault(x.ItemId)?.AssigneeId)));
            // Done is the outcome recorded at completion, as the sprint report and progress bar
            // show it: completed items out of completed plus carried over. Work reopened since,
            // or moved, does not rewrite it. A sprint closed before outcomes were recorded
            // counts its done items now plus the ones carried over.
            (completed, total) = sprint is { CompletedItems: { } done, CarriedOverItems: { } over }
                ? (done, done + over) : (completed, items.Count);
        }
        var percentDone = total == 0 ? 0 : Math.Round((decimal)completed / total * 100, 1);
        // A completed sprint's health is where it stood when it closed, not where today would put it.
        var today = LocalDay(sprint.CompletedAt ?? clock.GetUtcNow(), zone);
        var elapsed = Math.Clamp(today.DayNumber - sprint.StartsOn.DayNumber, 0, sprint.EndsOn.DayNumber - sprint.StartsOn.DayNumber);
        var workingDays = Enumerable.Range(0, sprint.EndsOn.DayNumber - sprint.StartsOn.DayNumber)
            .Count(offset => team.WorkingDays.Contains((int)sprint.StartsOn.AddDays(offset).DayOfWeek));
        DateOnly? projected = percentDone == 0 || elapsed == 0 ? null : sprint.StartsOn.AddDays((int)Math.Ceiling(elapsed * 100 / percentDone));
        var itemIds = items.Select(item => item.Id).ToArray();
        var blocked = itemIds.Length == 0 ? 0 : await work.ItemRelations.AsNoTracking()
            .CountAsync(relation => relation.Kind == ItemRelationKind.Blocks && itemIds.Contains(relation.TargetId), ct);
        var unestimated = team.EstimationUnit == EstimationUnit.Points
            ? items.Count(item => item.Points is null)
            : items.Count(item => item.EstimateHours is null);
        var assignees = items.Where(item => item.AssigneeId is not null).Select(item => item.AssigneeId!).Distinct().ToArray();
        var agents = await directory.FilterAgentsAsync(assignees, ct);
        var agentShare = items.Count == 0 ? 0 : Math.Round((decimal)items.Count(item => item.AssigneeId is not null && agents.Contains(item.AssigneeId)) / items.Count * 100, 1);
        return new SprintHealthView(sprint.Id, percentDone, elapsed, workingDays, projected, blocked, unestimated,
            items.Count(item => item.AssigneeId is null), agentShare);
    }

    private sealed record HealthItem(Guid Id, Guid StateId, decimal? Points, decimal? EstimateHours, string? AssigneeId);

    private static async Task<(Sprint Sprint, Team Team)?> FindVisibleSprintAsync(Guid sprintId, WorkItemsDbContext work,
        TenancyDbContext tenancy, IProjectAccess access, ICurrentUser user, CancellationToken ct)
    {
        var sprint = await work.Sprints.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprintId, ct);
        if (sprint is null) return null;
        var team = await tenancy.Teams.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sprint.TeamId, ct);
        return team is null || await access.GetProjectRoleAsync(user.UserId!, team.ProjectId, ct) is null ? null : (sprint, team);
    }

    private static decimal Value(AnalyticsScopeLog row, BurndownUnit unit) => unit == BurndownUnit.Points ? row.Points ?? 0 : row.RemainingHours ?? 0;
    private static decimal? LatestScopePoints(IEnumerable<AnalyticsScopeLog> entries, Guid itemId, DateTimeOffset at) => entries
        .Where(entry => entry.ItemId == itemId && entry.Added && entry.At <= at).OrderByDescending(entry => entry.At)
        .Select(entry => entry.Points).FirstOrDefault();
    private static bool TryUnit(string? raw, out BurndownUnit unit)
    {
        unit = raw?.ToLowerInvariant() switch { null or "points" => BurndownUnit.Points, "hours" => BurndownUnit.Hours, _ => BurndownUnit.Points };
        return raw is null || string.Equals(raw, "points", StringComparison.OrdinalIgnoreCase) || string.Equals(raw, "hours", StringComparison.OrdinalIgnoreCase);
    }
    private static DateOnly LocalDay(DateTimeOffset at, TimeZoneInfo zone) => TeamCalendar.Day(at, zone);
}
