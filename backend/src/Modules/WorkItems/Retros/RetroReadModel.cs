using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel.Contracts;

namespace Aictiq.Modules.WorkItems.Retros;

/// <param name="Remaining">The viewer's votes not yet cast; null for a viewer who cannot take part.</param>
/// <param name="TotalsVisible">Whether the cards and groups carry vote totals: from Discuss on, for everyone.</param>
public sealed record RetroVotingView(int VotesPerPerson, int MaxPerTarget, int? Remaining, bool TotalsVisible);
public sealed record RetroTimerView(DateTimeOffset EndsAt, int Seconds);
public sealed record RetroCardView(Guid Id, Guid ColumnId, Guid? GroupId, string Text, UserSummary? Author, bool Mine, bool CanEdit,
    int? Votes, int MyVotes, uint Version);
public sealed record RetroColumnView(Guid Id, string Name, int Position, int CardCount, IReadOnlyList<RetroCardView> Cards);
public sealed record RetroGroupView(Guid Id, Guid ColumnId, string Title, int? Votes, int MyVotes, uint Version);
/// <summary>One line of the Discuss ranking: a group or an ungrouped card (exactly one is set) and its vote total.</summary>
public sealed record RetroRankView(Guid? GroupId, Guid? CardId, int Votes);

/// <summary>
/// A retrospective as one viewer sees it. Its shape is fixed; later phases fill fields that
/// start empty (columns, groups, the timer, the ranking).
/// </summary>
/// <param name="MoodCheck">Whether the retro has a mood check; its state is <see cref="MoodAsync"/>'s, never on the board.</param>
public sealed record RetroBoardView(Guid Id, string ProjectKey, Guid TeamId, Guid SprintId, string SprintName, SprintState SprintState,
    RetroPhase Phase, UserSummary Facilitator, bool IsAnonymous, bool HideCardsWhileWriting, bool MoodCheck, RetroVotingView Voting, RetroTimerView? Timer, DateTimeOffset ServerNow,
    RetroViewerView Viewer, IReadOnlyList<RetroColumnView> Columns, IReadOnlyList<RetroGroupView> Groups, IReadOnlyList<RetroRankView>? Ranking,
    uint Version, DateTimeOffset CreatedAt)
{
    /// <summary>When the retro moved to Done; null before. The page uses it to know whether its wiki summary is still on its way.</summary>
    public DateTimeOffset? CompletedAt { get; init; }
}

/// <summary>A team's retro in its list: counts only, never a card.</summary>
/// <param name="OpenActionCount">Actions whose item is neither completed nor removed, counted when the list is read.</param>
/// <param name="CompletedAt">When it moved to Done; null while it runs.</param>
public sealed record RetroSummaryView(Guid Id, Guid SprintId, string SprintName, DateOnly SprintStartsOn, DateOnly SprintEndsOn,
    RetroPhase Phase, UserSummary Facilitator, int CardCount, int ActionCount, int OpenActionCount, DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt);

/// <summary>A retro's action as the retro shows it: the item's live key, title, state and assignee.</summary>
/// <param name="CardId">The card it was made from; null for a group.</param>
/// <param name="GroupId">The group it was made from; null for a card.</param>
public sealed record RetroActionView(Guid Id, Guid ItemId, string ItemKey, WorkItemType Type, string Title, string StateName,
    WorkflowStateCategory StateCategory, UserSummary? Assignee, DateOnly? DueDate, Guid? SprintId, Guid? CardId, Guid? GroupId, DateTimeOffset CreatedAt);
/// <summary>The team's most recent retro whose sprint started before this retro's sprint.</summary>
public sealed record RetroPreviousView(Guid Id, Guid SprintId, string SprintName);
/// <summary>
/// A retro's actions, oldest first, and what is still open from the team's previous retro:
/// <paramref name="Previous"/> lists that retro's actions whose item is not completed or
/// removed, as they are now. <paramref name="PreviousRetro"/> is null for a team's first retro.
/// </summary>
public sealed record RetroActionsView(IReadOnlyList<RetroActionView> Actions, RetroPreviousView? PreviousRetro, IReadOnlyList<RetroActionView> Previous);
/// <summary>What an action is made from: a group's title (null for a card) and its cards' texts, or one card's text. Never an author.</summary>
public sealed record RetroActionSource(string? GroupTitle, IReadOnlyList<string> Texts);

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
/// <para>Votes: from Vote on, <c>MyVotes</c> and <see cref="RetroVotingView.Remaining"/> are the
/// viewer's own. Totals (<c>Votes</c>) stay null for everyone, the facilitator included, until
/// Discuss; from then on they are filled and <see cref="RetroBoardView.Ranking"/> lists the groups
/// and ungrouped cards by them. No board says who voted for what: other people's votes only
/// ever leave the database summed per target, and only once voting is over.</para>
/// <para>Partial: a feature's projections (its own view of the same retro) live in files of
/// their own beside this one, <c>RetroReadModel.&lt;Feature&gt;.cs</c>, under the same rules.</para>
/// </remarks>
public sealed partial class RetroReadModel(WorkItemsDbContext db, TenancyDbContext tenancy, IUserDirectory directory, RetroAccess access, TimeProvider clock)
{
    /// <param name="viewerId">Whose board this is; null for no person, who sees no card text and may do nothing.</param>
    public Task<RetroBoardView> BuildAsync(Retro retro, string? viewerId, CancellationToken ct) => BuildAsync(retro, viewerId, authors: true, ct);

    /// <param name="authors">
    /// False names no card's author, whatever the retro's setting, and its query selects no
    /// author id: for what people read later rather than on the board (the retro's summary).
    /// </param>
    internal async Task<RetroBoardView> BuildAsync(Retro retro, string? viewerId, bool authors, CancellationToken ct)
    {
        var sprint = await db.Sprints.AsNoTracking().Where(x => x.Id == retro.SprintId)
            .Select(x => new { x.Name, x.State }).SingleAsync(ct);
        var projectKey = await tenancy.Projects.AsNoTracking().Where(x => x.Id == retro.ProjectId).Select(x => x.Key).SingleAsync(ct);
        var facilitator = await PeopleAsync([retro.FacilitatorId], ct);
        var viewer = await access.ViewerAsync(retro, viewerId, ct);
        var votes = await VotesAsync(retro, viewerId, ct);
        var voting = new RetroVotingView(retro.VotesPerPerson, retro.MaxVotesPerTarget,
            viewer.CanParticipate ? retro.VotesPerPerson - votes.Mine.Values.Sum() : null, votes.Totals is not null);
        var timer = retro is { TimerEndsAt: { } endsAt, TimerSeconds: { } seconds } ? new RetroTimerView(endsAt, seconds) : null;
        var counts = await db.RetroCards.AsNoTracking().Where(x => x.RetroId == retro.Id).GroupBy(x => x.ColumnId)
            .Select(x => new { ColumnId = x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.ColumnId, x => x.Count, ct);
        var cards = await CardsAsync(retro, viewerId, viewer, votes, authors, ct);
        var columns = await db.RetroColumns.AsNoTracking().Where(x => x.RetroId == retro.Id).OrderBy(x => x.Position)
            .Select(x => new { x.Id, x.Name, x.Position }).ToListAsync(ct);
        // A group is its cards' column and a title: nothing in it says who grouped or titled it.
        var groups = (await db.RetroGroups.AsNoTracking().Where(x => x.RetroId == retro.Id).OrderBy(x => x.Id)
                .Select(x => new { x.Id, x.ColumnId, x.Title, x.Version }).ToListAsync(ct))
            .Select(x => new RetroGroupView(x.Id, x.ColumnId, x.Title, votes.Total(x.Id), votes.Mine.GetValueOrDefault(x.Id), x.Version)).ToList();
        return new RetroBoardView(retro.Id, projectKey, retro.TeamId, retro.SprintId, sprint.Name, sprint.State, retro.Phase,
            facilitator[retro.FacilitatorId], retro.IsAnonymous, retro.HideCardsWhileWriting, retro.MoodCheck, voting, timer, clock.GetUtcNow(), viewer,
            [.. columns.Select(x => new RetroColumnView(x.Id, x.Name, x.Position, counts.GetValueOrDefault(x.Id),
                [.. cards.Where(card => card.ColumnId == x.Id)]))],
            groups, votes.Totals is null ? null : Ranking(cards, groups, columns.ToDictionary(x => x.Id, x => x.Position)),
            retro.Version, retro.CreatedAt) { CompletedAt = retro.CompletedAt };
    }

    /// <summary>
    /// The votes a viewer may know about, by target (a card's or a group's id; the two never
    /// collide). <see cref="Mine"/> is empty before Vote; <see cref="Totals"/> is null before Discuss.
    /// </summary>
    private sealed record Votes(Dictionary<Guid, int> Mine, Dictionary<Guid, int>? Totals)
    {
        /// <summary>The target's total once totals show (0 for one nobody voted for), null before.</summary>
        public int? Total(Guid target) => Totals is null ? null : Totals.GetValueOrDefault(target);
    }

    private async Task<Votes> VotesAsync(Retro retro, string? viewerId, CancellationToken ct)
    {
        var all = db.RetroVotes.AsNoTracking().Where(x => x.RetroId == retro.Id);
        var mine = retro.Phase < RetroPhase.Vote || viewerId is null
            ? []
            : await all.Where(x => x.VoterId == viewerId)
                .Select(x => new { Target = x.CardId ?? x.GroupId, Count = (int)x.Count })
                .ToDictionaryAsync(x => x.Target!.Value, x => x.Count, ct);
        // Summed in the database: rows naming a voter are never read for anyone but that voter.
        var totals = retro.Phase < RetroPhase.Discuss
            ? null
            : await all.GroupBy(x => x.CardId ?? x.GroupId)
                .Select(x => new { Target = x.Key, Count = x.Sum(vote => (int)vote.Count) })
                .ToDictionaryAsync(x => x.Target!.Value, x => x.Count, ct);
        return new Votes(mine, totals);
    }

    /// <summary>
    /// Groups and ungrouped cards, most votes first. A tie keeps the board's own order: by column,
    /// then where the entry stands in it (a group where its first card is). That order is the
    /// cards' writing order, or their random ids in an anonymous retro, so a tie never sorts
    /// anonymous cards by when they were written.
    /// </summary>
    internal static List<RetroRankView> Ranking(List<RetroCardView> cards, List<RetroGroupView> groups, Dictionary<Guid, int> columnPositions)
    {
        var known = groups.ToDictionary(x => x.Id);
        var entries = new List<(RetroRankView Rank, int Column, int Place)>();
        var placed = new HashSet<Guid>();
        foreach (var (card, place) in cards.Select((card, place) => (card, place)))
        {
            if (card.GroupId is { } groupId && known.TryGetValue(groupId, out var group))
            {
                if (placed.Add(groupId)) entries.Add((new RetroRankView(groupId, null, group.Votes ?? 0), columnPositions[card.ColumnId], place));
            }
            else entries.Add((new RetroRankView(null, card.Id, card.Votes ?? 0), columnPositions[card.ColumnId], place));
        }
        return [.. entries.OrderByDescending(x => x.Rank.Votes).ThenBy(x => x.Column).ThenBy(x => x.Place).Select(x => x.Rank)];
    }

    /// <summary>
    /// The cards this viewer may see, in board order, with an author only when the retro is not
    /// anonymous and <paramref name="authors"/> asks for them.
    /// </summary>
    private async Task<List<RetroCardView>> CardsAsync(Retro retro, string? viewerId, RetroViewerView viewer, Votes votes, bool authors,
        CancellationToken ct)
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
        var named = !anonymous && authors;
        var rows = await query.Select(x => new
        {
            x.Id, x.ColumnId, x.GroupId, x.Text, x.Version,
            Mine = viewerId != null && x.AuthorId == viewerId,
            AuthorId = named ? x.AuthorId : null,
        }).ToListAsync(ct);
        var people = named ? await PeopleAsync([.. rows.Select(x => x.AuthorId!)], ct) : new Dictionary<string, UserSummary>();
        var canEdit = retro.Phase == RetroPhase.Write && viewer.CanParticipate;
        return [.. rows.Select(x => new RetroCardView(x.Id, x.ColumnId, x.GroupId, x.Text,
            x.AuthorId is null ? null : people[x.AuthorId], x.Mine, x.Mine && canEdit, votes.Total(x.Id), votes.Mine.GetValueOrDefault(x.Id),
            anonymous && !x.Mine ? 0u : x.Version))];
    }

    /// <summary>
    /// The text an action carries into its item: the card's, or the group's title and its cards'
    /// texts, in board order. Null when the retro holds no such card or group, and before Discuss:
    /// only from then on is every card shown to everyone who can see the retro. Who wrote a card
    /// is never read here.
    /// </summary>
    public async Task<RetroActionSource?> ActionSourceAsync(Retro retro, Guid? cardId, Guid? groupId, CancellationToken ct)
    {
        if (retro.Phase < RetroPhase.Discuss) return null;
        if (cardId is { } card)
        {
            var text = await db.RetroCards.AsNoTracking().Where(x => x.Id == card && x.RetroId == retro.Id).Select(x => x.Text).FirstOrDefaultAsync(ct);
            return text is null ? null : new RetroActionSource(null, [text]);
        }
        var group = await db.RetroGroups.AsNoTracking().Where(x => x.Id == groupId && x.RetroId == retro.Id).Select(x => new { x.Title }).FirstOrDefaultAsync(ct);
        if (group is null) return null;
        var cards = db.RetroCards.AsNoTracking().Where(x => x.RetroId == retro.Id && x.GroupId == groupId);
        // The board's order: random ids when anonymous, so not the order they were written in.
        cards = retro.IsAnonymous ? cards.OrderBy(x => x.Id) : cards.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id);
        return new RetroActionSource(group.Title, await cards.Select(x => x.Text).ToListAsync(ct));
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
                x.Retro.CreatedAt, x.Retro.CompletedAt,
                CardCount = db.RetroCards.Count(card => card.RetroId == x.Retro.Id),
                ActionCount = db.RetroActions.Count(action => action.RetroId == x.Retro.Id),
                OpenActionCount = db.RetroActions.Count(action => action.RetroId == x.Retro.Id && db.Items.Any(item => item.Id == action.ItemId
                    && db.WorkflowStates.Any(state => state.Id == item.StateId
                        && state.Category != WorkflowStateCategory.Completed && state.Category != WorkflowStateCategory.Removed))),
            })
            .ToListAsync(ct);
        var people = await PeopleAsync([.. rows.Select(x => x.FacilitatorId)], ct);
        return rows.Select(x => new RetroSummaryView(x.Id, x.SprintId, x.Name, x.StartsOn, x.EndsOn, x.Phase, people[x.FacilitatorId],
            x.CardCount, x.ActionCount, x.OpenActionCount, x.CreatedAt, x.CompletedAt)).ToList();
    }

    /// <summary>
    /// The retro's actions, and the open ones of the team's previous retro, each as its item
    /// stands now. Nothing here names who wrote the card an action came from.
    /// </summary>
    public async Task<RetroActionsView> ActionsAsync(Retro retro, CancellationToken ct)
    {
        var actions = await ActionViewsAsync(retro.Id, actionId: null, openOnly: false, ct);
        var previous = await PreviousRetroAsync(retro, ct);
        return new RetroActionsView(actions, previous,
            previous is null ? [] : await ActionViewsAsync(previous.Id, actionId: null, openOnly: true, ct));
    }

    /// <summary>The retro's own actions, oldest first, as <see cref="ActionsAsync"/> shows them, without the previous retro's.</summary>
    public Task<List<RetroActionView>> ActionListAsync(Retro retro, CancellationToken ct) =>
        ActionViewsAsync(retro.Id, actionId: null, openOnly: false, ct);

    /// <summary>One of the retro's actions, as <see cref="ActionsAsync"/> shows it.</summary>
    public async Task<RetroActionView> ActionAsync(Retro retro, Guid actionId, CancellationToken ct) =>
        (await ActionViewsAsync(retro.Id, actionId, openOnly: false, ct)).Single();

    /// <summary>
    /// The team's most recent retro whose sprint started before this retro's sprint (a sprint
    /// without a retro is skipped). A team's
    /// sprints cannot overlap, so no two of them start on the same day; the sprint id only makes
    /// the order total should that ever change. Same team means same project and organization,
    /// and the project is checked as well, so a retro never shows another project's actions.
    /// </summary>
    private async Task<RetroPreviousView?> PreviousRetroAsync(Retro retro, CancellationToken ct)
    {
        // A retro's own sprint never starts before itself, so the date filter also leaves this retro out.
        var startsOn = db.Sprints.Where(x => x.Id == retro.SprintId).Select(x => x.StartsOn);
        return await db.Retros.AsNoTracking().Where(x => x.TeamId == retro.TeamId && x.ProjectId == retro.ProjectId)
            .Join(db.Sprints.AsNoTracking(), other => other.SprintId, sprint => sprint.Id, (other, sprint) => new { other.Id, SprintId = sprint.Id, sprint.Name, sprint.StartsOn })
            .Where(x => startsOn.Any(start => x.StartsOn < start))
            .OrderByDescending(x => x.StartsOn).ThenByDescending(x => x.SprintId)
            .Select(x => new RetroPreviousView(x.Id, x.SprintId, x.Name))
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// A retro's actions (or one of them), oldest first, each as its item stands now: key, title,
    /// state, assignee and due date are read from the item, never copied. <paramref name="openOnly"/>
    /// leaves out those whose item is completed or removed.
    /// </summary>
    private async Task<List<RetroActionView>> ActionViewsAsync(Guid retroId, Guid? actionId, bool openOnly, CancellationToken ct)
    {
        var actions = db.RetroActions.AsNoTracking().Where(x => x.RetroId == retroId);
        if (actionId is { } id) actions = actions.Where(x => x.Id == id);
        var rows = await actions
            .Join(db.Items.AsNoTracking(), action => action.ItemId, item => item.Id, (action, item) => new { Action = action, Item = item })
            .Join(db.WorkflowStates.AsNoTracking(), x => x.Item.StateId, state => state.Id, (x, state) => new
            {
                x.Action.Id, x.Action.ItemId, x.Item.ProjectKey, x.Item.Number, x.Item.Type, x.Item.Title, StateName = state.Name, state.Category,
                x.Item.AssigneeId, x.Item.DueDate, x.Item.SprintId, x.Action.CardId, x.Action.GroupId, x.Action.CreatedAt,
            })
            .Where(x => !openOnly || (x.Category != WorkflowStateCategory.Completed && x.Category != WorkflowStateCategory.Removed))
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .ToListAsync(ct);
        var people = await PeopleAsync([.. rows.Where(x => x.AssigneeId is not null).Select(x => x.AssigneeId!)], ct);
        return [.. rows.Select(x => new RetroActionView(x.Id, x.ItemId, $"{x.ProjectKey}-{x.Number}", x.Type, x.Title, x.StateName,
            x.Category, x.AssigneeId is null ? null : people[x.AssigneeId], x.DueDate, x.SprintId, x.CardId, x.GroupId, x.CreatedAt))];
    }

    /// <summary>Every id resolved, falling back to a nameless entry for someone who has since left.</summary>
    private async Task<Dictionary<string, UserSummary>> PeopleAsync(IReadOnlyCollection<string> userIds, CancellationToken ct)
    {
        var found = await directory.GetAsync([.. userIds.Distinct(StringComparer.Ordinal)], ct);
        return userIds.Distinct(StringComparer.Ordinal)
            .ToDictionary(id => id, id => found.GetValueOrDefault(id) ?? new UserSummary(id, "Former member", null, false), StringComparer.Ordinal);
    }
}
