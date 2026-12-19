namespace Aictiq.SharedKernel.Contracts;

/// <summary>Read-only WorkItems projection used by Analytics snapshots.  Analytics never
/// reaches into the <c>work</c> schema directly; this contract is its bounded seam.</summary>
/// <param name="TeamId">Whose day the sample belongs to: the sprint's team for an item in a sprint
/// (an import can leave the item's own team different), else the item's team.</param>
public sealed record WorkItemSnapshot(
    Guid Id, Guid OrganizationId, Guid ProjectId, Guid? TeamId, Guid StateId, Guid? SprintId,
    decimal? Points, decimal? EstimateHours, decimal? RemainingHours, decimal? CompletedHours,
    DateTimeOffset UpdatedAt);

public interface IWorkItemSnapshotSource
{
    Task<IReadOnlyList<WorkItemSnapshot>> ListAsync(Guid organizationId, Guid? afterId, int take,
        CancellationToken cancellationToken = default);
}

/// <summary>Organization- and team-local days are owned by Tenancy.  Workers use this small
/// projection instead of reading tenancy tables from Analytics.</summary>
public sealed record OrganizationTimeZone(Guid OrganizationId, string? TimeZone);

public interface IOrganizationTimeZoneSource
{
    Task<IReadOnlyList<OrganizationTimeZone>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>The organization's teams that keep their own time zone, by team id. A team
    /// not listed follows the organization's.</summary>
    Task<IReadOnlyDictionary<Guid, string>> ListTeamTimeZonesAsync(Guid organizationId,
        CancellationToken cancellationToken = default);
}
