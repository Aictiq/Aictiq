using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Contracts;

namespace Aictiq.Modules.WorkItems.Retros;

/// <summary>
/// A done retro's summary (<see cref="IRetroSummarySource"/>): what its wiki page says and what
/// a chat message may count. It is read by Workers, with no person to see it for, and later by
/// anyone who can read the page, so it is built from a board for no viewer whose query selects
/// no card author (<see cref="BuildAsync(Retro, string?, bool, CancellationToken)"/> with
/// <c>authors: false</c>): in any retro, named or anonymous, the summary names nobody who wrote
/// a card. Totals are there because a done retro shows them to everyone.
/// </summary>
public sealed partial class RetroReadModel : IRetroSummarySource
{
    public async Task<RetroSummary?> GetAsync(Guid retroId, CancellationToken cancellationToken = default)
    {
        var ct = cancellationToken;
        var retro = await db.Retros.AsNoTracking().FirstOrDefaultAsync(x => x.Id == retroId, ct);
        if (retro is not { Phase: RetroPhase.Done }) return null;
        var board = await BuildAsync(retro, viewerId: null, authors: false, ct);
        var actions = await ActionListAsync(retro, ct);
        var team = await tenancy.Teams.AsNoTracking().Where(x => x.Id == retro.TeamId)
            .Select(x => new { x.Name, x.EstimationUnit }).FirstOrDefaultAsync(ct);
        var slug = await tenancy.Organizations.AsNoTracking().Where(x => x.Id == retro.OrganizationId).Select(x => x.Slug).SingleAsync(ct);
        var sprint = await db.Sprints.AsNoTracking().SingleAsync(x => x.Id == retro.SprintId, ct);
        var report = await SprintEndpoints.BuildReportAsync(db, sprint, ct);
        var mood = await SummaryMoodAsync(retro, ct);

        var teamName = team?.Name ?? "";
        var path = $"p/{Uri.EscapeDataString(board.ProjectKey)}/teams/{retro.TeamId}/retros/{retro.Id}";
        var ranked = RetroEntries.Ranked(board);
        var facts = new RetroSummaryFacts(teamName, sprint.StartsOn, sprint.EndsOn, retro.CompletedAt, board.Facilitator.DisplayName,
            board.Columns.Sum(x => x.CardCount), board.IsAnonymous, mood, team?.EstimationUnit != EstimationUnit.Hours, report);
        var title = RetroSummaryMarkdown.Title(board.SprintName, teamName);
        var markdown = RetroSummaryMarkdown.Page(board, ranked, actions, facts, $"/o/{Uri.EscapeDataString(slug)}/{path}");
        return new RetroSummary(retro.Id, retro.ProjectId, retro.TeamId, teamName, board.SprintName, path,
            facts.CardCount, ranked.Count, actions.Count,
            actions.Count(x => x.StateCategory is not (WorkflowStateCategory.Completed or WorkflowStateCategory.Removed)),
            mood, title, markdown);
    }

    /// <summary>
    /// The mood check's result for the summary, exactly when the retro shows one
    /// (<see cref="MoodResultsAsync"/>: the check closed and enough people scored), and only its
    /// average and how many scored.
    /// </summary>
    private async Task<RetroSummaryMood?> SummaryMoodAsync(Retro retro, CancellationToken ct) =>
        await MoodResultsAsync(retro, ct) is { } results ? new RetroSummaryMood(results.Voters, (decimal)results.Average) : null;
}
