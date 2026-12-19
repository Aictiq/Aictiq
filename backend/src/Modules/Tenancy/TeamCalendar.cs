using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.Tenancy.Domain;

namespace Aictiq.Modules.Tenancy;

/// <summary>
/// Which calendar day it is for a team. A sprint's dates are days in the team's time zone,
/// or the organization's when the team has none, so days left, health, burndown and the
/// daily sample must all ask here rather than take the UTC date, or a team far from UTC
/// sees them disagree for part of every day.
/// </summary>
public static class TeamCalendar
{
    /// <summary>The team's zone, else the organization's, else UTC. A blank or unknown id is skipped.</summary>
    public static TimeZoneInfo Zone(string? teamTimeZone, string? organizationTimeZone) =>
        Find(teamTimeZone) ?? Find(organizationTimeZone) ?? TimeZoneInfo.Utc;

    /// <summary>The team's zone; reads the organization's only when the team does not override it.</summary>
    public static async Task<TimeZoneInfo> ZoneAsync(TenancyDbContext tenancy, Team team, CancellationToken ct)
    {
        if (Find(team.TimeZone) is { } own) return own;
        var organization = await tenancy.Organizations.AsNoTracking().Where(org => org.Id == team.OrganizationId)
            .Select(org => org.Settings.TimeZone).FirstOrDefaultAsync(ct);
        return Zone(null, organization);
    }

    /// <summary>Today in the team's zone, by the app's clock.</summary>
    public static async Task<DateOnly> TodayAsync(TenancyDbContext tenancy, Team team, TimeProvider clock, CancellationToken ct) =>
        Day(clock.GetUtcNow(), await ZoneAsync(tenancy, team, ct));

    /// <summary>The calendar day an instant falls on in a zone.</summary>
    public static DateOnly Day(DateTimeOffset at, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);

    private static TimeZoneInfo? Find(string? id) =>
        !string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : null;
}
