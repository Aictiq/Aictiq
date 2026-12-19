namespace Aictiq.SharedKernel.Contracts;

/// <summary>
/// What sprint notices need to know about a team: who is on it, which notices it wants, and
/// whether its estimates are points (an hours team's sprint has no points to report).
/// </summary>
public sealed record TeamSprintNotices(
    Guid TeamId, Guid ProjectId, string Name, bool EstimatesInPoints,
    bool StartNotice, bool EndingReminder, bool CompletionSummary, IReadOnlyList<string> MemberIds);

/// <summary>Teams are Tenancy's; a module that only reads one asks here instead of reaching into its schema.</summary>
public interface ITeamDirectory
{
    /// <summary>Null when the team is gone. Call it within the team's tenant.</summary>
    Task<TeamSprintNotices?> GetSprintNoticesAsync(Guid teamId, CancellationToken cancellationToken = default);
}
