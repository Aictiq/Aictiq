using System.Globalization;
using System.Text;
using Aictiq.SharedKernel.Text;

namespace Aictiq.Modules.WorkItems.Retros;

/// <summary>
/// A retro as CSV, one row per card the board shows, built only from the board its viewer
/// sees. Every cell goes through <see cref="CsvCell.Escape"/>, so a card starting with
/// <c>=</c> opens as text, not as a formula.
/// </summary>
/// <remarks>
/// Columns: <c>column, group, card, card_votes, group_votes, rank, card_actions, group_actions</c>,
/// then <c>author</c> only when the retro is not anonymous (an anonymous retro's file has no such
/// column at all). Votes and rank are empty until Discuss, as on the board; <c>rank</c> is the
/// place of the card's group, or of the card on its own, in the Discuss list. Actions are the
/// item keys made from the card and from its group, separated by <c>; </c>.
/// </remarks>
public static class RetroCsv
{
    public static string Board(RetroBoardView board, IReadOnlyList<RetroActionView> actions)
    {
        var csv = new StringBuilder();
        string[] header = ["column", "group", "card", "card_votes", "group_votes", "rank", "card_actions", "group_actions"];
        Row(csv, board.IsAnonymous ? header : [.. header, "author"]);
        foreach (var entry in RetroEntries.InBoardOrder(board))
            foreach (var card in entry.Cards)
            {
                string?[] cells =
                [
                    entry.Column.Name,
                    entry.Group is null ? null : entry.Title,
                    card.Text,
                    Number(card.Votes),
                    Number(entry.Group?.Votes),
                    Number(entry.Rank),
                    Keys(actions.Where(x => x.CardId == card.Id)),
                    entry.Group is null ? null : Keys(actions.Where(x => x.GroupId == entry.Group.Id)),
                ];
                Row(csv, board.IsAnonymous ? cells : [.. cells, card.Author?.DisplayName]);
            }
        return csv.ToString();
    }

    private static void Row(StringBuilder csv, IEnumerable<string?> cells) =>
        csv.Append(string.Join(',', cells.Select(CsvCell.Escape))).Append("\r\n");

    private static string? Number(int? value) => value?.ToString(CultureInfo.InvariantCulture);

    private static string Keys(IEnumerable<RetroActionView> actions) => string.Join("; ", actions.Select(x => x.ItemKey));
}
