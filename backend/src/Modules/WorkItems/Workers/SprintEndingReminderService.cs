using Aictiq.Modules.Tenancy;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aictiq.Modules.WorkItems.Workers;

/// <summary>
/// Tells a team its sprint is about to end, with the work still open, by raising
/// <see cref="Contracts.SprintEndingSoon"/> once per sprint. It goes out from 09:00 on the
/// day before the sprint's last day, in the team's time zone (the organization's when the
/// team has none). <c>EndsOn</c> is exclusive, so that day is <c>EndsOn - 2</c>. A sweep that
/// missed it still sends it on the last day, saying so; a sprint that started that same day
/// gets none, since its start notice is still news. The stamp on the sprint and the event's
/// outbox row commit together, so a restart or a second sweep cannot send it twice.
/// </summary>
public sealed class SprintEndingReminderService(IServiceScopeFactory scopes, TimeProvider clock,
    ILogger<SprintEndingReminderService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>The local hour from which a reminder is due: never at midnight.</summary>
    internal const int ReminderHour = 9;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Sprint ending reminder sweep failed");
            }
            try { await Task.Delay(Interval, clock, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    /// <summary>One sweep over every organization, each under its own tenant. Public so tests can drive it.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var now = clock.GetUtcNow();
        foreach (var organization in await services.GetRequiredService<IOrganizationTimeZoneSource>().ListAsync(cancellationToken))
        {
            // One organization's failure must not cost the others their reminders; the next sweep retries it.
            try { await RemindAsync(services, organization, now, cancellationToken); }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                services.GetRequiredService<WorkItemsDbContext>().ChangeTracker.Clear();
                logger.LogError(exception, "Sprint ending reminders failed for organization {OrganizationId}", organization.OrganizationId);
            }
        }
    }

    private static async Task RemindAsync(IServiceProvider services, OrganizationTimeZone organization, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        using var tenantScope = services.GetRequiredService<AmbientCurrentTenant>().Use(organization.OrganizationId);
        var db = services.GetRequiredService<WorkItemsDbContext>();
        // Every zone's today is within a day of UTC's, so this window holds every sprint that can be due.
        var utcToday = DateOnly.FromDateTime(now.UtcDateTime);
        var candidates = await db.Sprints.AsNoTracking()
            .Where(s => s.State == SprintState.Active && s.EndingReminderSentAt == null
                && s.EndsOn >= utcToday.AddDays(-1) && s.EndsOn <= utcToday.AddDays(3))
            .Select(s => new { s.Id, s.TeamId, s.EndsOn, s.StartedAt }).ToListAsync(cancellationToken);
        if (candidates.Count == 0) return;

        var teamIds = candidates.Select(s => s.TeamId).Distinct().ToArray();
        var teams = await services.GetRequiredService<TenancyDbContext>().Teams.AsNoTracking()
            .Where(t => teamIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, cancellationToken);
        Dictionary<Guid, WorkflowStateCategory>? states = null;
        foreach (var candidate in candidates)
        {
            if (!teams.TryGetValue(candidate.TeamId, out var team)) continue;
            var zone = ResolveTimeZone(team.TimeZone ?? organization.TimeZone);
            if (DaysLeft(candidate.EndsOn, candidate.StartedAt, now, zone) is not { } daysLeft) continue;

            states ??= await db.WorkflowStates.AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.Category, cancellationToken);
            var open = (await db.Items.AsNoTracking().Where(i => i.SprintId == candidate.Id)
                    .Select(i => new { i.StateId, i.Points }).ToListAsync(cancellationToken))
                .Where(i => states.GetValueOrDefault(i.StateId) is not (WorkflowStateCategory.Completed or WorkflowStateCategory.Removed))
                .ToList();
            var sprint = await db.Sprints.FirstOrDefaultAsync(s => s.Id == candidate.Id, cancellationToken);
            if (sprint is not { State: SprintState.Active, EndingReminderSentAt: null }) continue;
            sprint.EndingSoon(team.ProjectId, daysLeft, open.Count, open.Sum(i => i.Points ?? 0), now);
            try { await db.SaveChangesAsync(cancellationToken); }
            catch (DbUpdateConcurrencyException)
            {
                // Edited, completed or reminded meanwhile: the next sweep looks at it afresh.
                db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>
    /// How many days are left after today when the reminder is due now (1: the last day is
    /// tomorrow, 0: it is today), or null when it is not.
    /// </summary>
    public static int? DaysLeft(DateOnly endsOn, DateTimeOffset? startedAt, DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var today = DateOnly.FromDateTime(local.DateTime);
        var lastDay = endsOn.AddDays(-1);
        if (today < lastDay.AddDays(-1) || today > lastDay || local.Hour < ReminderHour) return null;
        if (startedAt is { } started && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(started, zone).DateTime) >= today)
            return null;
        return lastDay.DayNumber - today.DayNumber;
    }

    /// <summary>A missing, blank or unknown zone is UTC, as everywhere else that reads one.</summary>
    private static TimeZoneInfo ResolveTimeZone(string? value) =>
        !string.IsNullOrWhiteSpace(value) && TimeZoneInfo.TryFindSystemTimeZoneById(value, out var zone)
            ? zone : TimeZoneInfo.Utc;
}
