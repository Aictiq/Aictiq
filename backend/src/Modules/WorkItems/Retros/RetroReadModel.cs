using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel.Contracts;

namespace Aictiq.Modules.WorkItems.Retros;

public sealed record RetroVotingView(int VotesPerPerson, int MaxPerTarget, int? Remaining, bool TotalsVisible);
public sealed record RetroTimerView(DateTimeOffset EndsAt, int Seconds);
public sealed record RetroCardView(Guid Id, Guid ColumnId, Guid? GroupId, string Text, UserSummary? Author, bool Mine, bool CanEdit,
    int? Votes, int MyVotes, uint Version);
public sealed record RetroColumnView(Guid Id, string Name, int Position, int CardCount, IReadOnlyList<RetroCardView> Cards);
public sealed record RetroGroupView(Guid Id, Guid ColumnId, string Title, int? Votes, int MyVotes, uint Version);
/// <summary>One line of the Discuss ranking: a group or an ungrouped card and its vote total.</summary>
public sealed record RetroRankView(Guid? GroupId, Guid? CardId, int Votes);

/// <summary>
/// A retrospective as one viewer sees it. Its shape is fixed; later phases fill fields that
/// start empty (columns, groups, the timer, the ranking).
/// </summary>
public sealed record RetroBoardView(Guid Id, string ProjectKey, Guid TeamId, Guid SprintId, string SprintName, SprintState SprintState,
    RetroPhase Phase, UserSummary Facilitator, bool IsAnonymous, RetroVotingView Voting, RetroTimerView? Timer, DateTimeOffset ServerNow,
    RetroViewerView Viewer, IReadOnlyList<RetroColumnView> Columns, IReadOnlyList<RetroGroupView> Groups, IReadOnlyList<RetroRankView>? Ranking,
    uint Version, DateTimeOffset CreatedAt);

/// <summary>A team's retro in its list: counts only, never a card.</summary>
public sealed record RetroSummaryView(Guid Id, Guid SprintId, string SprintName, DateOnly SprintStartsOn, DateOnly SprintEndsOn,
    RetroPhase Phase, UserSummary Facilitator, int CardCount, int ActionCount, int OpenActionCount);

/// <summary>
/// The only code that projects a retro's cards, their authors and the votes on them. Every
/// read and every write response is built here, per viewer, so the privacy rules (whose
/// cards a viewer sees in which phase, when an author is named, when vote totals show) live
/// in one place and cannot drift between endpoints.
/// </summary>
public sealed class RetroReadModel(WorkItemsDbContext db, TenancyDbContext tenancy, IUserDirectory directory, RetroAccess access, TimeProvider clock)
{
    /// <param name="viewerId">Whose board this is; null for no person, who sees no card text and may do nothing.</param>
    public async Task<RetroBoardView> BuildAsync(Retro retro, string? viewerId, CancellationToken ct)
    {
        var sprint = await db.Sprints.AsNoTracking().Where(x => x.Id == retro.SprintId)
            .Select(x => new { x.Name, x.State }).SingleAsync(ct);
        var projectKey = await tenancy.Projects.AsNoTracking().Where(x => x.Id == retro.ProjectId).Select(x => x.Key).SingleAsync(ct);
        var facilitator = await PeopleAsync([retro.FacilitatorId], ct);
        var viewer = await access.ViewerAsync(retro, viewerId, ct);
        var voting = new RetroVotingView(retro.VotesPerPerson, retro.MaxVotesPerTarget,
            viewerId is null ? null : retro.VotesPerPerson, retro.Phase >= RetroPhase.Discuss);
        var timer = retro is { TimerEndsAt: { } endsAt, TimerSeconds: { } seconds } ? new RetroTimerView(endsAt, seconds) : null;
        var columns = await db.RetroColumns.AsNoTracking().Where(x => x.RetroId == retro.Id).OrderBy(x => x.Position)
            .Select(x => new RetroColumnView(x.Id, x.Name, x.Position, 0, Array.Empty<RetroCardView>())).ToListAsync(ct);
        return new RetroBoardView(retro.Id, projectKey, retro.TeamId, retro.SprintId, sprint.Name, sprint.State, retro.Phase,
            facilitator[retro.FacilitatorId], retro.IsAnonymous, voting, timer, clock.GetUtcNow(), viewer, columns, [], null,
            retro.Version, retro.CreatedAt);
    }

    /// <summary>A team's retros, newest sprint first.</summary>
    public async Task<List<RetroSummaryView>> ListAsync(Guid teamId, CancellationToken ct)
    {
        var rows = await db.Retros.AsNoTracking().Where(x => x.TeamId == teamId)
            .Join(db.Sprints.AsNoTracking(), retro => retro.SprintId, sprint => sprint.Id, (retro, sprint) => new { Retro = retro, Sprint = sprint })
            .OrderByDescending(x => x.Sprint.StartsOn)
            .Select(x => new { x.Retro.Id, x.Retro.SprintId, x.Sprint.Name, x.Sprint.StartsOn, x.Sprint.EndsOn, x.Retro.Phase, x.Retro.FacilitatorId })
            .ToListAsync(ct);
        var people = await PeopleAsync([.. rows.Select(x => x.FacilitatorId)], ct);
        return rows.Select(x => new RetroSummaryView(x.Id, x.SprintId, x.Name, x.StartsOn, x.EndsOn, x.Phase, people[x.FacilitatorId], 0, 0, 0)).ToList();
    }

    /// <summary>Every id resolved, falling back to a nameless entry for someone who has since left.</summary>
    private async Task<Dictionary<string, UserSummary>> PeopleAsync(IReadOnlyCollection<string> userIds, CancellationToken ct)
    {
        var found = await directory.GetAsync([.. userIds.Distinct(StringComparer.Ordinal)], ct);
        return userIds.Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, id => found.GetValueOrDefault(id) ?? new UserSummary(id, "Former member", null, false), StringComparer.Ordinal);
    }
}
