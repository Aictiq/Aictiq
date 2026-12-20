using System.Globalization;
using System.Text;
using Aictiq.Modules.WorkItems.Domain;

namespace Aictiq.Modules.WorkItems.Retros;

/// <summary>How <see cref="RetroMarkdown.AppendEntries"/> writes entries.</summary>
/// <param name="Authors">
/// Name a card's author where the board names one (never in an anonymous retro, whose board
/// names nobody). Off for anything other people read later, such as a summary page.
/// </param>
/// <param name="Cards">List a group's cards under its title; off for a group's title only.</param>
/// <param name="Columns">Say which column each entry is in, for a list that mixes columns.</param>
public sealed record RetroMarkdownOptions(bool Authors = true, bool Cards = true, bool Columns = true);

/// <summary>
/// A retro as Markdown, built only from the view models <see cref="RetroReadModel"/> returns, so
/// it never shows more than the board it is given. Every piece of text a person wrote (cards,
/// group titles, column, sprint and team names, item titles, display names) goes through
/// <see cref="Escape"/>: Markdown in a card stays text, and a line of it cannot become a
/// heading, a list, a link or HTML, nor maths, a superscript, a marked or inserted span or a
/// container in the wiki's extended Markdown. A bare URL still links.
/// </summary>
/// <remarks>
/// The output is a pure function of its input (no clock, no ids), so rendering an unchanged
/// retro twice gives the same text. <see cref="Board"/> is the full export; a shorter document,
/// such as a summary, is put together from <see cref="Escape"/>, <see cref="AppendEntries"/>,
/// <see cref="AppendActions"/> and <see cref="ActionLine"/>, with the entries from
/// <see cref="RetroEntries"/>.
/// </remarks>
public static class RetroMarkdown
{
    /// <summary>
    /// Characters that format text wherever they stand, in CommonMark or in the wiki's extensions
    /// (Markdig's advanced set and maths): <c>$</c> starts maths, <c>^</c> a superscript or
    /// footnote, <c>~</c> a subscript or strikethrough.
    /// </summary>
    private const string InlineSpecials = "\\`*_[]<>#|~&$^";

    /// <summary>
    /// Characters that format only when doubled: <c>++inserted++</c> and <c>==marked==</c>. A
    /// single one stays as written, so <c>a+b</c> and a link's <c>?a=b</c> are left alone.
    /// </summary>
    private const string DoubledSpecials = "+=";

    /// <summary>
    /// Text a person wrote, made literal for a paragraph or a list item (a heading takes <see cref="EscapeOneLine"/>). Each line
    /// is trimmed, blank lines are dropped, and lines are joined with hard line breaks whose
    /// continuation is indented by <paramref name="indent"/> spaces, so multi-line text stays
    /// inside the list item it starts in.
    /// </summary>
    /// <param name="indent">The list item's content offset: 2 under <c>- </c>, 3 under <c>1. </c>.</param>
    public static string Escape(string? text, int indent = 0)
    {
        var lines = (text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return string.Join("\\\n" + new string(' ', indent), lines.Select(EscapeLine));
    }

    /// <summary>
    /// <see cref="Escape"/> on one line: line breaks become spaces, for a heading or a fact,
    /// where a hard break would end the heading or split the line.
    /// </summary>
    public static string EscapeOneLine(string? text) =>
        Escape((text ?? "").Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' '));

    private static string EscapeLine(string line)
    {
        var text = new StringBuilder(line.Length + 8);
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (InlineSpecials.Contains(c, StringComparison.Ordinal)
                || (DoubledSpecials.Contains(c, StringComparison.Ordinal)
                    && ((i > 0 && line[i - 1] == c) || (i + 1 < line.Length && line[i + 1] == c))))
                text.Append('\\');
            text.Append(c);
        }
        // What only counts at the start of a line: a list item, a setext underline, an ordered
        // list, and a definition or a custom container (`:`, `:::`).
        if (text.Length > 0 && text[0] is '-' or '+' or '=' or ':') text.Insert(0, '\\');
        var digits = 0;
        while (digits < text.Length && char.IsAsciiDigit(text[digits])) digits++;
        if (digits is > 0 and <= 9 && digits < text.Length && text[digits] is '.' or ')') text.Insert(digits, '\\');
        return text.ToString();
    }

    /// <summary>What the retro page calls a phase.</summary>
    public static string PhaseName(RetroPhase phase) => phase switch
    {
        RetroPhase.Setup => "Prepare",
        _ => phase.ToString(),
    };

    /// <summary>
    /// The whole board as its viewer sees it: the retro's facts, then from Discuss on the
    /// Discuss list (every group and card, most votes first, with its totals and actions), or
    /// before it the board by column. Then the retro's actions.
    /// </summary>
    /// <param name="teamName">The team's name; null leaves it out.</param>
    public static string Board(RetroBoardView board, IReadOnlyList<RetroActionView> actions, string? teamName)
    {
        var md = new StringBuilder();
        md.Append("# Retro: ").Append(EscapeOneLine(board.SprintName)).Append("\n\n");
        Fact(md, "Project", board.ProjectKey);
        if (teamName is not null) Fact(md, "Team", teamName);
        Fact(md, "Sprint", board.SprintName);
        Fact(md, "Phase", PhaseName(board.Phase));
        Fact(md, "Facilitator", board.Facilitator.DisplayName);
        Fact(md, "Cards", board.IsAnonymous ? "anonymous" : "named");
        Fact(md, "Votes", $"{board.Voting.VotesPerPerson} per person, at most {board.Voting.MaxPerTarget} on one card or group");

        if (board.Ranking is not null)
        {
            md.Append("\n## Discussion, most votes first\n\n");
            var ranked = RetroEntries.Ranked(board);
            if (ranked.Count == 0) md.Append("No cards.\n");
            else AppendEntries(md, ranked, actions, new RetroMarkdownOptions());
        }
        else
        {
            md.Append("\n## Board\n");
            var entries = RetroEntries.InBoardOrder(board);
            foreach (var column in board.Columns.OrderBy(x => x.Position))
            {
                md.Append("\n### ").Append(EscapeOneLine(column.Name)).Append("\n\n");
                var inColumn = entries.Where(x => x.Column.Id == column.Id).ToList();
                var hidden = column.CardCount - column.Cards.Count;
                if (inColumn.Count == 0 && hidden <= 0) md.Append("No cards.\n");
                AppendEntries(md, inColumn, actions, new RetroMarkdownOptions(Columns: false));
                if (hidden > 0)
                    md.Append(inColumn.Count == 0 ? Count(hidden, "card", "cards") : "\n" + Count(hidden, "more card", "more cards"))
                        .Append(" hidden until the cards are revealed.\n");
            }
        }

        if (board.Phase >= RetroPhase.Discuss || actions.Count > 0)
        {
            md.Append("\n## Actions\n\n");
            if (actions.Count == 0) md.Append("No actions.\n");
            else AppendActions(md, actions);
        }
        return md.ToString();
    }

    /// <summary>
    /// Entries as a list: numbered by their rank when they have one (the Discuss list),
    /// bulleted otherwise. A group is its title in bold with its cards under it; each entry
    /// carries its total once there is one, and the actions made from it.
    /// </summary>
    public static void AppendEntries(StringBuilder md, IEnumerable<RetroEntry> entries, IReadOnlyList<RetroActionView> actions, RetroMarkdownOptions options)
    {
        foreach (var entry in entries)
        {
            var marker = entry.Rank is { } rank ? $"{rank.ToString(CultureInfo.InvariantCulture)}. " : "- ";
            var indent = new string(' ', marker.Length);
            var details = new List<string>();
            if (options.Columns) details.Add(EscapeOneLine(entry.Column.Name));
            if (entry.Votes is { } votes) details.Add(Count(votes, "vote", "votes"));
            md.Append(marker);
            if (entry.Group is null)
            {
                var card = entry.Cards[0];
                if (options.Authors && card.Author is { } author) details.Add("by " + EscapeOneLine(author.DisplayName));
                md.Append(Escape(card.Text, marker.Length));
            }
            else
            {
                md.Append("**").Append(Escape(entry.Title, marker.Length)).Append("**");
                details.Insert(options.Columns ? 1 : 0, "group of " + Count(entry.Cards.Count, "card", "cards"));
            }
            if (details.Count > 0) md.Append(" (").Append(string.Join(", ", details)).Append(')');
            md.Append('\n');
            if (entry.Group is not null && options.Cards)
                foreach (var card in entry.Cards)
                {
                    md.Append(indent).Append("- ").Append(Escape(card.Text, marker.Length + 2));
                    if (options.Authors && card.Author is { } author) md.Append(" (by ").Append(EscapeOneLine(author.DisplayName)).Append(')');
                    md.Append('\n');
                }
            const string actionMarker = "- Action: ";
            foreach (var action in entry.ActionsOf(actions))
                md.Append(indent).Append(actionMarker).Append(ActionLine(action, indent.Length + actionMarker.Length)).Append('\n');
        }
    }

    /// <summary>Actions as a bulleted list, one <see cref="ActionLine"/> each.</summary>
    public static void AppendActions(StringBuilder md, IEnumerable<RetroActionView> actions)
    {
        foreach (var action in actions) md.Append("- ").Append(ActionLine(action, 2)).Append('\n');
    }

    /// <summary>An action as the retro shows it: its key and title, its state, owner and due date as the item is now.</summary>
    /// <param name="indent">Where the line's text starts, so a multi-line title continues inside its list item: 2 under <c>- </c>.</param>
    public static string ActionLine(RetroActionView action, int indent)
    {
        var details = new List<string> { EscapeOneLine(action.StateName) };
        if (action.Assignee is { } owner) details.Add("owner " + EscapeOneLine(owner.DisplayName));
        if (action.DueDate is { } due) details.Add("due " + due.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return $"{EscapeOneLine(action.ItemKey)} {Escape(action.Title, indent)} ({string.Join(", ", details)})";
    }

    private static void Fact(StringBuilder md, string label, string value) =>
        md.Append("- **").Append(label).Append(":** ").Append(EscapeOneLine(value)).Append('\n');

    private static string Count(int count, string one, string many) =>
        $"{count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? one : many)}";
}
