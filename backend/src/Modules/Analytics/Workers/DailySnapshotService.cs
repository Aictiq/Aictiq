using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Aictiq.Modules.Analytics.Domain;
using Aictiq.Modules.Tenancy;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.Analytics.Workers;

/// <summary>Creates one idempotent state sample per non-removed item and local date.  The
/// date is the item's team's (see <see cref="TeamCalendar"/>), the organization's for an item
/// without a team, so a burndown, which reads its team's days, finds the sample of each day
/// taken just after that team's midnight.  A restart simply revisits the current day; the
/// compound primary key prevents a second row.  The five-minute cadence catches a missed
/// 00:05 run without a scheduler, in every zone.</summary>
public sealed class DailySnapshotService(IServiceScopeFactory scopes, TimeProvider clock,
    ILogger<DailySnapshotService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (Exception exception) { logger.LogError(exception, "Analytics daily snapshot run failed"); }
            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    /// <summary>One sweep over every organization. Public so tests can drive it.</summary>
    public async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var organizations = scope.ServiceProvider.GetRequiredService<IOrganizationTimeZoneSource>();
        foreach (var organization in await organizations.ListAsync(cancellationToken))
        {
            // One organization's bad row or failed page must not cost every other
            // organization its sample for the day; the next cadence retries it.
            try
            {
                var teams = await organizations.ListTeamTimeZonesAsync(organization.OrganizationId, cancellationToken);
                await SnapshotOrganizationAsync(scope.ServiceProvider, organization.OrganizationId,
                    organization.TimeZone, teams, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                scope.ServiceProvider.GetRequiredService<AnalyticsDbContext>().ChangeTracker.Clear();
                logger.LogError(exception, "Analytics daily snapshot failed for organization {OrganizationId}",
                    organization.OrganizationId);
            }
        }
    }

    private async Task SnapshotOrganizationAsync(IServiceProvider services, Guid organizationId,
        string? organizationTimeZone, IReadOnlyDictionary<Guid, string> teamTimeZones, CancellationToken cancellationToken)
    {
        // One clock reading for the sweep, so every item of a team lands on the same day.
        var now = clock.GetUtcNow();
        // By team id, Guid.Empty for the organization's zone: today there, and when it began.
        var today = new Dictionary<Guid, (DateOnly Day, DateTimeOffset Began)?>();
        (DateOnly Day, DateTimeOffset Began)? DayOf(Guid? teamId)
        {
            var key = teamId is { } id && teamTimeZones.ContainsKey(id) ? id : Guid.Empty;
            if (today.TryGetValue(key, out var known)) return known;
            var zone = TeamCalendar.Zone(key == Guid.Empty ? null : teamTimeZones[key], organizationTimeZone);
            var localNow = TimeZoneInfo.ConvertTime(now, zone);
            // The service may start at any time; only write today's sample once local
            // midnight has passed.  The next cadence after 00:05 provides normal timing.
            return today[key] = localNow.TimeOfDay < TimeSpan.FromMinutes(5) ? null
                : (DateOnly.FromDateTime(localNow.DateTime), localNow - localNow.TimeOfDay);
        }
        var tenant = services.GetRequiredService<ICurrentTenant>();
        using var tenantScope = tenant is AmbientCurrentTenant ambient ? ambient.Use(organizationId) : null;
        var source = services.GetRequiredService<IWorkItemSnapshotSource>();
        var db = services.GetRequiredService<AnalyticsDbContext>();
        Guid? after = null;
        while (true)
        {
            var page = await source.ListAsync(organizationId, after, 1000, cancellationToken);
            if (page.Count == 0) break;
            var due = page.Select(item => (Item: item, Today: DayOf(item.TeamId))).Where(x => x.Today is not null)
                .Select(x => (x.Item, x.Today!.Value.Day, x.Today!.Value.Began)).ToList();
            var ids = due.Select(x => x.Item.Id).ToArray();
            var days = due.Select(x => x.Day).Distinct().ToArray();
            var existing = ids.Length == 0 ? [] : (await db.ItemStateDaily.Where(row => days.Contains(row.Day) && ids.Contains(row.ItemId))
                .ToListAsync(cancellationToken)).ToDictionary(row => (row.ItemId, row.Day));
            foreach (var (item, day, began) in due)
            {
                var row = existing.GetValueOrDefault((item.Id, day));
                // A row taken before this day began here was dated on another zone's calendar
                // (the item changed team, or its team changed zone) and is not this day's
                // sample: it is retaken rather than left to stand in for it.
                if (row is not null && row.CapturedAt >= began) continue;
                if (row is null) db.ItemStateDaily.Add(row = new ItemStateDaily { OrganizationId = organizationId, ItemId = item.Id, Day = day });
                row.ProjectId = item.ProjectId; row.StateId = item.StateId; row.SprintId = item.SprintId;
                row.Points = item.Points; row.EstimateHours = item.EstimateHours; row.RemainingHours = item.RemainingHours;
                row.CompletedHours = item.CompletedHours; row.CapturedAt = now;
            }
            await db.SaveChangesAsync(cancellationToken);
            after = page[^1].Id;
            if (page.Count < 1000) break;
        }
    }
}
