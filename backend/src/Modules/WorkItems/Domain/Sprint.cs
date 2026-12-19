using Aictiq.SharedKernel.Domain;
using Aictiq.Modules.WorkItems.Contracts;

namespace Aictiq.Modules.WorkItems.Domain;

public enum SprintState : short { Planned, Active, Completed }
public enum SprintScopeChange : short { Added, Removed }

public sealed class Sprint : TenantEntity
{
    public Guid TeamId { get; init; }
    public required string Name { get; set; }
    public string Goal { get; set; } = "";
    public DateOnly StartsOn { get; set; }
    public DateOnly EndsOn { get; set; }
    public SprintState State { get; set; }
    public bool AutoCreateNext { get; set; }
    /// <summary>The sprint this one was imported from, e.g. <c>jira:acme.atlassian.net:42</c>, so a retried import reuses it.</summary>
    public string? ExternalRef { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public uint Version { get; private set; }

    // The sprint report's fixed points. Committed is taken when the sprint starts and the
    // outcome when it completes: unfinished items leave a completed sprint, so its live
    // contents can no longer say what was promised, done or carried over.
    public int? CommittedItems { get; set; }
    public decimal? CommittedPoints { get; set; }
    public int? CompletedItems { get; set; }
    public decimal? CompletedPoints { get; set; }
    public int? CarriedOverItems { get; set; }
    public decimal? CarriedOverPoints { get; set; }

    public void Complete(Guid? projectId = null) => Raise(new SprintCompleted(OrganizationId, Id, TeamId) { Name = Name, ProjectId = projectId });
    public void Started(Guid? projectId = null) => Raise(new SprintStarted(OrganizationId, Id, TeamId) { Name = Name, ProjectId = projectId });
    public void Changed(Guid projectId, string actorId) => Raise(new SprintChanged(projectId, Id, TeamId, actorId));
    /// <summary>A scope change replayed from an import, at the time it happened at the source.</summary>
    public void ScopeChanged(Guid itemId, bool added, decimal? points, decimal? remainingHours, DateTimeOffset at) =>
        Raise(new SprintScopeChanged(OrganizationId, Id, itemId, added, points, remainingHours, at));
}

/// <summary>Append-only history of what counts in a sprint's scope, with the scope metrics at
/// that instant: an item joining or leaving the sprint, a re-estimate, or a cancel or reopen
/// of an item that stays in it.</summary>
public sealed class SprintScopeLog : TenantEntity
{
    public Guid SprintId { get; init; }
    public Guid ItemId { get; init; }
    public SprintScopeChange Change { get; init; }
    public decimal? Points { get; init; }
    public decimal? RemainingHours { get; init; }
    public DateTimeOffset At { get; init; }
}

/// <summary>
/// The availability a particular person committed to for one sprint. This deliberately
/// lives beside the sprint rather than on the team: holidays and part-time weeks are a
/// property of a timebox, while a team member's normal daily capacity remains the useful
/// default for future sprints.
/// </summary>
public sealed class SprintCapacity : TenantEntity
{
    public Guid SprintId { get; init; }
    public required string UserId { get; init; }
    public decimal HoursPerDay { get; set; }
    public int DaysOff { get; set; }
}
