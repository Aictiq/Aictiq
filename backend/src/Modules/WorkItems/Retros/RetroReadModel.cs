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
    RetroPhase Phase, UserSummary Facilitator, bool IsAnonymous, bool HideCardsWhileWriting, RetroVotingView Voting, RetroTimerView? Timer, DateTimeOffset ServerNow,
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
/// <remarks>
/// <para>Which cards: none in Setup. In Write, with <see cref="Retro.HideCardsWhileWriting"/> on
/// (the default), only the viewer's own, facilitator and admins included; everyone else's show
/// only in the column's <see cref="RetroColumnView.CardCount"/>. With it off, and from Group on,
/// every card.</para>
/// <para>Whose: in an anonymous retro no card names its author, not even to the author. The
/// query compares author ids in the database and selects none, so
/// <see cref="RetroCardView.Mine"/> is the only trace of authorship, and only ever about the
/// viewer. Anonymous cards are listed in id order, which is random, rather than in the order
/// they were written, and only the viewer's own carry a <see cref="RetroCardView.Version"/>
/// (0 on everyone else's).</para>
/// <para>The filters run in the query, so a hidden card's text never leaves the database for a
/// board. (The card endpoints load the caller's own card to change it; nothing else reads cards.)</para>
/// </remarks>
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
        var counts = await db.RetroCards.AsNoTracking().Where(x => x.RetroId == retro.Id).GroupBy(x => x.ColumnId)
            .Select(x => new { ColumnId = x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.ColumnId, x => x.Count, ct);
        var cards = await CardsAsync(retro, viewerId, viewer, ct);
        var columns = await db.RetroColumns.AsNoTracking().Where(x => x.RetroId == retro.Id).OrderBy(x => x.Position)
            .Select(x => new { x.Id, x.Name, x.Position }).ToListAsync(ct);
        // A group is its cards' column and a title: nothing in it says who grouped or titled it.
        var groups = await db.RetroGroups.AsNoTracking().Where(x => x.RetroId == retro.Id).OrderBy(x => x.Id)
            .Select(x => new RetroGroupView(x.Id, x.ColumnId, x.Title, null, 0, x.Version)).ToListAsync(ct);
        return new RetroBoardView(retro.Id, projectKey, retro.TeamId, retro.SprintId, sprint.Name, sprint.State, retro.Phase,
            facilitator[retro.FacilitatorId], retro.IsAnonymous, retro.HideCardsWhileWriting, voting, timer, clock.GetUtcNow(), viewer,
            [.. columns.Select(x => new RetroColumnView(x.Id, x.Name, x.Position, counts.GetValueOrDefault(x.Id),
                [.. cards.Where(card => card.ColumnId == x.Id)]))],
            groups, null, retro.Version, retro.CreatedAt);
    }

    /// <summary>The cards this viewer may see, in board order, with an author only when the retro is not anonymous.</summary>
    private async Task<List<RetroCardView>> CardsAsync(Retro retro, string? viewerId, RetroViewerView viewer, CancellationToken ct)
    {
        if (retro.Phase == RetroPhase.Setup) return [];
        var onlyOwn = retro.Phase == RetroPhase.Write && retro.HideCardsWhileWriting;
        if (onlyOwn && viewerId is null) return [];
        var query = db.RetroCards.AsNoTracking().Where(x => x.RetroId == retro.Id);
        if (onlyOwn) query = query.Where(x => x.AuthorId == viewerId);
        // An anonymous retro lists cards by their random ids, not in the order they were written,
        // and gives no version for anyone else's card: a version is the row's transaction id,
        // which grows over time, so it would put the cards back in writing order. Someone who
        // sees only their own cards learns nothing from the order they wrote them in.
        query = retro.IsAnonymous && !onlyOwn ? query.OrderBy(x => x.Id) : query.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id);
        var anonymous = retro.IsAnonymous;
        var rows = await query.Select(x => new
        {
            x.Id, x.ColumnId, x.GroupId, x.Text, x.Version,
            Mine = viewerId != null && x.AuthorId == viewerId,
            AuthorId = anonymous ? null : x.AuthorId,
        }).ToListAsync(ct);
        var authors = anonymous ? new Dictionary<string, UserSummary>() : await PeopleAsync([.. rows.Select(x => x.AuthorId!)], ct);
        var canEdit = retro.Phase == RetroPhase.Write && viewer.CanParticipate;
        return [.. rows.Select(x => new RetroCardView(x.Id, x.ColumnId, x.GroupId, x.Text,
            x.AuthorId is null ? null : authors[x.AuthorId], x.Mine, x.Mine && canEdit, null, 0,
            anonymous && !x.Mine ? 0u : x.Version))];
    }

    /// <summary>A team's retros, newest sprint first.</summary>
    public async Task<List<RetroSummaryView>> ListAsync(Guid teamId, CancellationToken ct)
    {
        var rows = await db.Retros.AsNoTracking().Where(x => x.TeamId == teamId)
            .Join(db.Sprints.AsNoTracking(), retro => retro.SprintId, sprint => sprint.Id, (retro, sprint) => new { Retro = retro, Sprint = sprint })
            .OrderByDescending(x => x.Sprint.StartsOn)
            .Select(x => new
            {
                x.Retro.Id, x.Retro.SprintId, x.Sprint.Name, x.Sprint.StartsOn, x.Sprint.EndsOn, x.Retro.Phase, x.Retro.FacilitatorId,
                CardCount = db.RetroCards.Count(card => card.RetroId == x.Retro.Id),
            })
            .ToListAsync(ct);
        var people = await PeopleAsync([.. rows.Select(x => x.FacilitatorId)], ct);
        return rows.Select(x => new RetroSummaryView(x.Id, x.SprintId, x.Name, x.StartsOn, x.EndsOn, x.Phase, people[x.FacilitatorId], x.CardCount, 0, 0)).ToList();
    }

    /// <summary>Every id resolved, falling back to a nameless entry for someone who has since left.</summary>
    private async Task<Dictionary<string, UserSummary>> PeopleAsync(IReadOnlyCollection<string> userIds, CancellationToken ct)
    {
        var found = await directory.GetAsync([.. userIds.Distinct(StringComparer.Ordinal)], ct);
        return userIds.Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, id => found.GetValueOrDefault(id) ?? new UserSummary(id, "Former member", null, false), StringComparer.Ordinal);
    }
}
