using System.Globalization;
using System.Text;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Contracts;

namespace Aictiq.Modules.WorkItems.Retros;

/// <summary>What a retro's summary says beyond its board: the team, the sprint's dates and outcome, the mood.</summary>
/// <param name="SprintEndsOn">The sprint's exclusive end: its last day is the day before.</param>
/// <param name="CompletedAt">When the retro moved to Done.</param>
/// <param name="Points">Whether the team estimates in points; a team that estimates in hours gets counts only.</param>
internal sealed record RetroSummaryFacts(string TeamName, DateOnly SprintStartsOn, DateOnly SprintEndsOn, DateTimeOffset? CompletedAt,
    string FacilitatorName, int CardCount, bool IsAnonymous, RetroSummaryMood? Mood, bool Points, SprintReportView Report);

/// <summary>
/// A done retro's wiki page, put together from <see cref="RetroMarkdown"/>'s pieces: its facts,
/// the sprint's, the <see cref="TopTopics"/> most voted groups and cards with their actions,
/// every action, and a link back to the retro. No card is ever followed by its author, in any
/// retro (the board it is given names none either). A pure function of its input, with no
/// clock, so an unchanged retro renders the same page and publishing it again adds no revision.
/// </summary>
internal static class RetroSummaryMarkdown
{
    /// <summary>How many of the Discuss list's entries the page lists.</summary>
    public const int TopTopics = 5;

    private const int MaxTitleLength = 500;

    /// <summary>"Retro: Sprint 12 (Platform)": the team too, since two teams of a project often name sprints alike.</summary>
    public static string Title(string sprintName, string teamName)
    {
        var title = string.IsNullOrWhiteSpace(teamName) ? $"Retro: {OneLine(sprintName)}" : $"Retro: {OneLine(sprintName)} ({OneLine(teamName)})";
        return title.Length <= MaxTitleLength ? title : title[..MaxTitleLength].TrimEnd();
    }

    /// <summary>A page title is plain text, not Markdown: only line breaks need to go.</summary>
    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    /// <param name="ranked">The whole Discuss list (<see cref="RetroEntries.Ranked"/>); the page lists its first <see cref="TopTopics"/>.</param>
    /// <param name="link">The retro's page, as a link from the wiki.</param>
    public static string Page(RetroBoardView board, IReadOnlyList<RetroEntry> ranked, IReadOnlyList<RetroActionView> actions,
        RetroSummaryFacts facts, string link)
    {
        var md = new StringBuilder();
        md.Append("# Retro: ").Append(RetroMarkdown.EscapeOneLine(board.SprintName)).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(facts.TeamName)) Fact(md, "Team", RetroMarkdown.EscapeOneLine(facts.TeamName));
        Fact(md, "Sprint", $"{Day(facts.SprintStartsOn)} to {Day(facts.SprintEndsOn.AddDays(-1))}");
        Fact(md, "Facilitator", RetroMarkdown.EscapeOneLine(facts.FacilitatorName));
        if (facts.CompletedAt is { } completed) Fact(md, "Done", Day(DateOnly.FromDateTime(completed.UtcDateTime)));
        Fact(md, "Cards", Count(facts.CardCount, "card", "cards") + (facts.IsAnonymous ? ", anonymous" : ""));
        if (facts.Mood is { } mood)
            Fact(md, "Mood", $"{mood.Average.ToString("0.0", CultureInfo.InvariantCulture)} of 5, from {Count(mood.Voters, "person", "people")}");

        md.Append("\n## Sprint\n\n");
        SprintFacts(md, facts);

        md.Append("\n## Most votes\n\n");
        if (ranked.Count == 0) md.Append("No cards.\n");
        else
        {
            RetroMarkdown.AppendEntries(md, ranked.Take(TopTopics), actions, new RetroMarkdownOptions(Authors: false));
            if (ranked.Count > TopTopics)
                md.Append('\n').Append(Count(ranked.Count - TopTopics, "more topic", "more topics")).Append(" in the retro.\n");
        }

        md.Append("\n## Actions\n\n");
        if (actions.Count == 0) md.Append("No actions.\n");
        else RetroMarkdown.AppendActions(md, actions);

        md.Append("\n[Open the retro](").Append(link).Append(")\n");
        return md.ToString();
    }

    /// <summary>
    /// The sprint's outcome as its report has it. A completed sprint has what it committed,
    /// completed and carried over; one still running has what is done and still open so far.
    /// Scope that came or went after the start, and cancelled work, when there was any.
    /// </summary>
    private static void SprintFacts(StringBuilder md, RetroSummaryFacts facts)
    {
        var report = facts.Report;
        var outcome = report.Outcome;
        var rows = report.Items;
        if (outcome.CommittedItems is { } committed) Fact(md, "Committed", Amount(committed, outcome.CommittedPoints, facts.Points));
        var done = rows.Where(x => x.Outcome == SprintItemOutcome.Completed).ToList();
        Fact(md, "Completed", outcome.CompletedItems is { } completed
            ? Amount(completed, outcome.CompletedPoints, facts.Points)
            : Amount(done.Count, done.Sum(x => x.Points ?? 0), facts.Points));
        if (outcome.CarriedOverItems is { } carried) Fact(md, "Carried over", Amount(carried, outcome.CarriedOverPoints, facts.Points));
        else
        {
            var open = rows.Where(x => x.Outcome == SprintItemOutcome.Open).ToList();
            if (open.Count > 0) Fact(md, "Still open", Amount(open.Count, open.Sum(x => x.Points ?? 0), facts.Points));
        }
        if (report.AddedAfterStartItems > 0) Fact(md, "Added after the start", Amount(report.AddedAfterStartItems, report.AddedAfterStartPoints, facts.Points));
        if (report.RemovedAfterStartItems > 0) Fact(md, "Removed during the sprint", Amount(report.RemovedAfterStartItems, report.RemovedAfterStartPoints, facts.Points));
        if (report.CancelledItems > 0) Fact(md, "Cancelled", Count(report.CancelledItems, "item", "items"));
    }

    /// <param name="value">Already Markdown: escaped text, or words and numbers of our own.</param>
    private static void Fact(StringBuilder md, string label, string value) =>
        md.Append("- **").Append(label).Append(":** ").Append(value).Append('\n');

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>"2 items, 5 points", or "2 items" when the team estimates in hours or nothing was estimated.</summary>
    private static string Amount(int items, decimal? points, bool usesPoints)
    {
        var count = Count(items, "item", "items");
        if (!usesPoints || points is not { } value) return count;
        return $"{count}, {value.ToString("0.##", CultureInfo.InvariantCulture)} {(value == 1 ? "point" : "points")}";
    }

    private static string Count(int count, string one, string many) =>
        $"{count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? one : many)}";
}
