using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel.Contracts;

namespace Aictiq.Modules.WorkItems.Retros;

/// <summary>
/// One comment on a discussion entry. <paramref name="Author"/> and <paramref name="CreatedAt"/>
/// are null in an anonymous retro, for everyone, the author included. There is no version:
/// a comment is never edited, only deleted by its author.
/// </summary>
/// <param name="Mine">Whether the viewer wrote it: the only trace of authorship, and only ever about the viewer.</param>
/// <param name="CanDelete">Whether the viewer may delete it now: their own, while discussing.</param>
public sealed record RetroCommentView(Guid Id, string Text, UserSummary? Author, bool Mine, bool CanDelete, DateTimeOffset? CreatedAt);

/// <summary>One emoji on a discussion entry.</summary>
/// <param name="Users">Who reacted, by name; null in an anonymous retro, where only the count and the viewer's own reaction show.</param>
public sealed record RetroReactionView(string Emoji, int Count, bool ReactedByMe, IReadOnlyList<UserSummary>? Users);

/// <summary>What was said about one discussion entry: a group or an ungrouped card, exactly one of them.</summary>
public sealed record RetroThreadView(Guid? CardId, Guid? GroupId, IReadOnlyList<RetroCommentView> Comments, IReadOnlyList<RetroReactionView> Reactions);

/// <summary>
/// A retro's discussion as one viewer sees it: the comments and reactions on its groups and
/// ungrouped cards. Only entries that have any are listed.
/// </summary>
/// <param name="CanWrite">Whether the viewer may comment and react now: someone who can take part, while discussing.</param>
public sealed record RetroDiscussionView(Guid RetroId, RetroPhase Phase, bool IsAnonymous, bool CanWrite, IReadOnlyList<RetroThreadView> Threads);

/// <remarks>
/// <para>The discussion follows the retro's anonymity, as its cards do. In an anonymous retro a
/// comment names no author and carries no time, for anyone: the query compares author ids in
/// the database and selects none, so <see cref="RetroCommentView.Mine"/> is the only trace of
/// authorship, and only ever about the viewer. Its id is random (v4). Reactions there are
/// counted in the database: rows naming who reacted are never read, beyond whether the viewer
/// is among them.</para>
/// <para>In a named retro a comment names its author and when it was written, and a reaction
/// lists who reacted, as an item comment's does.</para>
/// <para>Comments are listed in the order they were written, in every retro: a conversation read
/// out of order makes no sense, and everyone in the meeting saw them arrive in that order.</para>
/// </remarks>
public sealed partial class RetroReadModel
{
    /// <param name="viewerId">Whose discussion this is; null for no person, who may do nothing.</param>
    public async Task<RetroDiscussionView> DiscussionAsync(Retro retro, string? viewerId, CancellationToken ct)
    {
        var viewer = await access.ViewerAsync(retro, viewerId, ct);
        var canWrite = viewer.CanParticipate && retro.Phase == RetroPhase.Discuss;
        // Before Discuss there is nothing (the database takes no comment or reaction then).
        if (retro.Phase < RetroPhase.Discuss) return new RetroDiscussionView(retro.Id, retro.Phase, retro.IsAnonymous, canWrite, []);

        var comments = await CommentsAsync(retro, viewerId, canWrite, ct);
        var reactions = await ReactionsAsync(retro, viewerId, ct);
        var threads = comments.Keys.Union(reactions.Keys)
            .Select(target => new RetroThreadView(target.CardId, target.GroupId,
                comments.GetValueOrDefault(target) ?? [], reactions.GetValueOrDefault(target) ?? []))
            .OrderBy(x => x.GroupId ?? x.CardId)
            .ToList();
        return new RetroDiscussionView(retro.Id, retro.Phase, retro.IsAnonymous, canWrite, threads);
    }

    /// <summary>A discussion entry: a group or an ungrouped card, exactly one of them.</summary>
    private readonly record struct DiscussionTarget(Guid? CardId, Guid? GroupId);

    private async Task<Dictionary<DiscussionTarget, List<RetroCommentView>>> CommentsAsync(Retro retro, string? viewerId, bool canWrite,
        CancellationToken ct)
    {
        var anonymous = retro.IsAnonymous;
        var rows = await db.RetroComments.AsNoTracking().Where(x => x.RetroId == retro.Id)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .Select(x => new
            {
                x.Id, x.CardId, x.GroupId, x.Text,
                Mine = viewerId != null && x.AuthorId == viewerId,
                AuthorId = anonymous ? null : x.AuthorId,
                CreatedAt = anonymous ? (DateTimeOffset?)null : x.CreatedAt,
            }).ToListAsync(ct);
        var authors = anonymous ? new Dictionary<string, UserSummary>() : await PeopleAsync([.. rows.Select(x => x.AuthorId!)], ct);
        return rows.GroupBy(x => new DiscussionTarget(x.CardId, x.GroupId)).ToDictionary(x => x.Key, x => x
            .Select(row => new RetroCommentView(row.Id, row.Text, row.AuthorId is null ? null : authors[row.AuthorId], row.Mine,
                row.Mine && canWrite, row.CreatedAt))
            .ToList());
    }

    private async Task<Dictionary<DiscussionTarget, List<RetroReactionView>>> ReactionsAsync(Retro retro, string? viewerId, CancellationToken ct)
    {
        var all = db.RetroReactions.AsNoTracking().Where(x => x.RetroId == retro.Id);
        List<(DiscussionTarget Target, RetroReactionView Reaction)> views;
        if (retro.IsAnonymous)
        {
            // Counted in the database: who reacted never leaves it, beyond whether the viewer did.
            var counted = await all.GroupBy(x => new { x.CardId, x.GroupId, x.Emoji })
                .Select(x => new { x.Key.CardId, x.Key.GroupId, x.Key.Emoji, Count = x.Count(), Mine = x.Count(row => row.UserId == viewerId) })
                .ToListAsync(ct);
            views = [.. counted.Select(x => (new DiscussionTarget(x.CardId, x.GroupId), new RetroReactionView(x.Emoji, x.Count, x.Mine > 0, null)))];
        }
        else
        {
            var rows = await all.Select(x => new { x.CardId, x.GroupId, x.Emoji, x.UserId }).ToListAsync(ct);
            var people = await PeopleAsync([.. rows.Select(x => x.UserId)], ct);
            views = [.. rows.GroupBy(x => (new DiscussionTarget(x.CardId, x.GroupId), x.Emoji)).Select(x => (x.Key.Item1,
                new RetroReactionView(x.Key.Emoji, x.Count(), x.Any(row => row.UserId == viewerId),
                    [.. x.Select(row => people[row.UserId]).OrderBy(person => person.DisplayName, StringComparer.CurrentCulture)])))];
        }
        // The picker's order, so an entry's reactions do not move around as they are added.
        return views.GroupBy(x => x.Target).ToDictionary(x => x.Key, x => x.Select(y => y.Reaction)
            .OrderBy(reaction => IndexOfEmoji(reaction.Emoji)).ToList());
    }

    private static int IndexOfEmoji(string emoji)
    {
        for (var i = 0; i < CommentReaction.AllowedEmoji.Count; i++)
            if (CommentReaction.AllowedEmoji[i] == emoji) return i;
        return int.MaxValue;
    }
}
