using System.Text.RegularExpressions;
using Aictiq.Modules.WorkItems.Contracts;
using Aictiq.SharedKernel.Domain;
using Markdig;
using NpgsqlTypes;

namespace Aictiq.Modules.WorkItems.Domain;

/// <summary>A tenant-scoped discussion entry. Deletion is deliberately a tombstone.</summary>
public sealed class Comment : TenantEntity
{
    public Guid ItemId { get; init; }
    /// <summary>
    /// The thread this comment answers, or null for a comment that starts one. Threads are one
    /// level deep: a reply to a reply is filed under the thread's first comment, so the
    /// parent is always a root.
    /// </summary>
    public Guid? ParentCommentId { get; init; }
    public required string AuthorId { get; init; }
    public required string BodyMarkdown { get; set; }
    public required string BodyHtml { get; set; }
    public string[] MentionedUserIds { get; set; } = [];
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? EditedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    /// <summary>
    /// The integration event that produced a system comment, when one did - a run
    /// outcome, for instance. The (item_id, event_id) unique index is what makes the event handler's
    /// write idempotent under the outbox's at-least-once delivery. Comments written by
    /// people leave it null.
    /// </summary>
    public Guid? EventId { get; init; }
    /// <summary>Database-generated full-text document; it is never set by application code.</summary>
    public NpgsqlTsVector Search { get; private set; } = null!;

    /// <param name="thread">The thread's first comment, when this one replies to it.</param>
    public void Added(WorkItem item, IReadOnlyList<string> mentionedUserIds, Comment? thread, DateTimeOffset now)
    {
        Raise(new CommentAdded(OrganizationId, item.ProjectId, ItemId, Id, AuthorId, mentionedUserIds)
        {
            OccurredAt = now, ParentCommentId = ParentCommentId, ThreadAuthorId = thread?.AuthorId, InvolvedUserIds = Involved(thread),
            ProjectKey = item.ProjectKey, ItemKey = item.Key, ItemTitle = item.Title, Excerpt = Excerpt(BodyMarkdown)
        });
        Raise(new RealtimeCommentAdded(item.ProjectId, ItemId, item.Key, Id, AuthorId) { OccurredAt = now });
    }

    /// <summary>People an edit tagged who were not tagged before; only they hear about it.</summary>
    /// <remarks>Call it once <see cref="MentionedUserIds"/> holds the edit's tags.</remarks>
    public void Mentioned(WorkItem item, IReadOnlyList<string> newlyMentionedUserIds, Comment? thread, DateTimeOffset now)
    {
        if (newlyMentionedUserIds.Count == 0) return;
        Raise(new CommentMentionsAdded(OrganizationId, item.ProjectId, ItemId, Id, AuthorId, newlyMentionedUserIds)
        {
            OccurredAt = now, InvolvedUserIds = Involved(thread), ProjectKey = item.ProjectKey, ItemKey = item.Key, ItemTitle = item.Title, Excerpt = Excerpt(BodyMarkdown)
        });
    }

    private string[] Involved(Comment? thread) =>
        [.. new[] { AuthorId }.Concat(MentionedUserIds)
            .Concat(thread is null ? [] : [thread.AuthorId, .. thread.MentionedUserIds]).Distinct(StringComparer.Ordinal)];

    private static readonly MarkdownPipeline PlainText = new MarkdownPipelineBuilder().UseAdvancedExtensions().DisableHtml().Build();

    /// <summary>Enough of the text to decide whether to open the email, not the whole comment.
    /// An email shows it as text, so the Markdown is read rather than quoted: "**Friday**"
    /// arrives as "Friday", a link as its words, an image as its alt text.</summary>
    internal static string Excerpt(string markdown)
    {
        const int limit = 600;
        var text = Regex.Replace(Markdig.Markdown.ToPlainText(markdown, PlainText), @"\n{3,}", "\n\n").Trim();
        return text.Length <= limit ? text : text[..limit].TrimEnd() + "…";
    }
}

/// <summary>Immutable pre-edit body. The database trigger, not this type, makes it append-only.</summary>
public sealed class CommentRevision : EntityBase
{
    public Guid CommentId { get; init; }
    public required string BodyMarkdown { get; init; }
    public required string BodyHtml { get; init; }
    public required string EditedBy { get; init; }
    public DateTimeOffset EditedAt { get; init; }
}

/// <summary>One user may add a given emoji to a comment once.</summary>
public sealed class CommentReaction : TenantEntity
{
    public Guid CommentId { get; init; }
    public required string UserId { get; init; }
    public required string Emoji { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    /// <summary>Keep the first addition after removal so toggling cannot notify twice.</summary>
    public DateTimeOffset? RemovedAt { get; set; }

    public static readonly IReadOnlyList<string> AllowedEmoji = Array.AsReadOnly(new[] { "👍", "👎", "❤️", "🎉", "👀", "✅" });

    public void Added(Comment comment, WorkItem item, DateTimeOffset now)
    {
        Raise(new CommentReactionAdded(OrganizationId, item.ProjectId, item.Id, CommentId,
            comment.AuthorId, UserId, Emoji)
        {
            OccurredAt = now, ProjectKey = item.ProjectKey, ItemKey = item.Key,
            ItemTitle = item.Title, Excerpt = Comment.Excerpt(comment.BodyMarkdown)
        });
    }
}
