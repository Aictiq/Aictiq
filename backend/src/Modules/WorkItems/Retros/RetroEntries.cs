namespace Aictiq.Modules.WorkItems.Retros;

/// <summary>
/// One thing a retro discusses: a group with its cards, or a card on its own. Built only from
/// a <see cref="RetroBoardView"/>, so it holds exactly what that board's viewer was shown and
/// never more: an author only where the board names one, totals only from Discuss on.
/// </summary>
/// <param name="Group">The group; null for a card on its own, which is then <see cref="Cards"/>' only card.</param>
/// <param name="Cards">The group's cards in board order, or the one card.</param>
/// <param name="Rank">Where it stands in the Discuss list, from 1; null before Discuss.</param>
/// <param name="Votes">Its vote total; null before Discuss.</param>
public sealed record RetroEntry(RetroColumnView Column, RetroGroupView? Group, IReadOnlyList<RetroCardView> Cards, int? Rank, int? Votes)
{
    public const string UntitledGroup = "Untitled group";

    /// <summary>What to call it: the group's title (or <see cref="UntitledGroup"/>), or the card's text.</summary>
    public string Title => Group is null ? Cards[0].Text : string.IsNullOrWhiteSpace(Group.Title) ? UntitledGroup : Group.Title;

    /// <summary>The actions made from it: from its group or from one of its cards, oldest first.</summary>
    public IReadOnlyList<RetroActionView> ActionsOf(IEnumerable<RetroActionView> actions) =>
        [.. actions.Where(x => (Group is not null && x.GroupId == Group.Id) || (x.CardId is { } card && Cards.Any(c => c.Id == card)))];
}

/// <summary>
/// A board laid out the way the retro page lays it out, for anything that renders a retro
/// outside the page (exports, summaries). Pure functions of the board, so two renderings of
/// the same board are the same text.
/// </summary>
public static class RetroEntries
{
    /// <summary>
    /// Board order: by column, then where the entry stands in it, a group where its first card
    /// is. That is the cards' writing order, or their random ids in an anonymous retro. A card
    /// whose group the board does not list stands on its own, as in the ranking.
    /// </summary>
    public static IReadOnlyList<RetroEntry> InBoardOrder(RetroBoardView board)
    {
        var groups = board.Groups.ToDictionary(x => x.Id);
        var ranks = new Dictionary<Guid, (int Rank, int Votes)>();
        foreach (var (rank, place) in (board.Ranking ?? []).Select((rank, place) => (rank, place)))
            ranks[rank.GroupId ?? rank.CardId!.Value] = (place + 1, rank.Votes);

        var entries = new List<RetroEntry>();
        foreach (var column in board.Columns.OrderBy(x => x.Position))
        {
            var placed = new Dictionary<Guid, List<RetroCardView>>();
            var order = new List<(RetroGroupView? Group, List<RetroCardView> Cards)>();
            foreach (var card in column.Cards)
            {
                if (card.GroupId is { } groupId && groups.TryGetValue(groupId, out var group))
                {
                    if (placed.TryGetValue(groupId, out var cards)) cards.Add(card);
                    else { placed[groupId] = cards = [card]; order.Add((group, cards)); }
                }
                else order.Add((null, [card]));
            }
            foreach (var (group, cards) in order)
            {
                var key = group?.Id ?? cards[0].Id;
                var ranked = ranks.TryGetValue(key, out var found) ? found : ((int Rank, int Votes)?)null;
                entries.Add(new RetroEntry(column, group, cards, ranked?.Rank, ranked?.Votes ?? (group is null ? cards[0].Votes : group.Votes)));
            }
        }
        return entries;
    }

    /// <summary>The Discuss list: most votes first, ties in board order. Empty before Discuss.</summary>
    public static IReadOnlyList<RetroEntry> Ranked(RetroBoardView board) =>
        board.Ranking is null ? [] : [.. InBoardOrder(board).Where(x => x.Rank is not null).OrderBy(x => x.Rank)];
}
