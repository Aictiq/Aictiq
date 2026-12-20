using Aictiq.SharedKernel.Domain;

namespace Aictiq.Modules.WorkItems.Contracts;

/// <summary>Durable transition feed for analytics, notifications, and integrations.</summary>
public sealed record WorkItemTransitioned(
    Guid OrganizationId, Guid ProjectId, Guid ItemId, string Key,
    Guid FromStateId, Guid ToStateId, string ActorId, Guid? SprintId = null) : DomainEvent, IIntegrationEvent
{
    // Optional snapshots keep older outbox payloads readable and preserve the item as it
    // was when it moved, even if it is edited before Workers delivers the notification.
    public string? ItemTitle { get; init; }
    public string? ItemExcerpt { get; init; }
    public string? ItemType { get; init; }
    public string? ItemPriority { get; init; }
    public TransitionRun? Run { get; init; }
}

/// <summary>The public result of the exact run that moved the item. No prompts or logs.</summary>
public sealed record TransitionRun(Guid Id, string Outcome, string? Summary, string? PullRequestUrl);

/// <summary>A new assignee's durable notification input, committed with the item change.</summary>
public sealed record WorkItemAssigned(
    Guid OrganizationId, Guid ProjectId, Guid ItemId, string Key, string AssigneeId, string ActorId)
    : DomainEvent, IIntegrationEvent
{
    public string? ItemTitle { get; init; }
    public Guid StateId { get; init; }
    public string? ItemPriority { get; init; }
    public DateOnly? DueDate { get; init; }
}

/// <summary>Post-commit item update pushed to project subscribers.</summary>
/// <remarks>Carries the organization because it is an integration event: webhook fan-out
/// must be able to say whose event this is without a tenant in scope.</remarks>
public sealed record ItemChanged(Guid OrganizationId, Guid ProjectId, Guid ItemId, string Key, string ActorId,
    IReadOnlyList<string> ChangedFields) : DomainEvent, IIntegrationEvent;

/// <summary>Post-commit comment notification, kept separate from its durable notification input.</summary>
public sealed record RealtimeCommentAdded(Guid ProjectId, Guid ItemId, string ItemKey, Guid CommentId, string AuthorId) : DomainEvent;

/// <summary>Post-commit board ordering notification.</summary>
public sealed record BoardMoved(Guid ProjectId, Guid ItemId, string Key, string ActorId) : DomainEvent;

/// <summary>Post-commit sprint notification. Team/project resolution happens at the endpoint.</summary>
public sealed record SprintChanged(Guid ProjectId, Guid SprintId, Guid TeamId, string ActorId) : DomainEvent;

/// <summary>
/// Post-commit retrospective notification: a plain domain event, never an integration event,
/// so nothing about a retro reaches the outbox or webhooks. It names no actor: on a card
/// write the actor would be the card's author.
/// </summary>
public sealed record RetroChanged(Guid ProjectId, Guid RetroId, Guid TeamId, Guid SprintId) : DomainEvent;

/// <summary>Durable notification input; recipients are resolved by Notifications/watchers.</summary>
/// <remarks>The item and excerpt fields are what an email needs to say something useful
/// without Notifications reaching into WorkItems' schema. They are init-only so an outbox
/// row written before they existed still deserializes; its email falls back to less detail.</remarks>
public sealed record CommentAdded(
    Guid OrganizationId, Guid ProjectId, Guid ItemId, Guid CommentId,
    string AuthorId, IReadOnlyList<string> MentionedUserIds) : DomainEvent, IIntegrationEvent
{
    /// <summary>The root of the thread this comment replies to; null for a new thread.</summary>
    public Guid? ParentCommentId { get; init; }
    /// <summary>Who started that thread: the one person a reply is addressed to.</summary>
    public string? ThreadAuthorId { get; init; }
    /// <summary>
    /// Everyone the comment and its thread's first comment were written by or tag. An agent
    /// among them hides the comment from whoever may not operate the factory, so they are not
    /// told about it either. Empty on an outbox row written before it existed.
    /// </summary>
    public IReadOnlyList<string> InvolvedUserIds { get; init; } = [];
    public string? ProjectKey { get; init; }
    public string? ItemKey { get; init; }
    public string? ItemTitle { get; init; }
    public string? Excerpt { get; init; }
}

/// <summary>An edit tagged people the comment did not tag before. Only they are told.</summary>
public sealed record CommentMentionsAdded(
    Guid OrganizationId, Guid ProjectId, Guid ItemId, Guid CommentId,
    string AuthorId, IReadOnlyList<string> MentionedUserIds) : DomainEvent, IIntegrationEvent
{
    /// <summary>
    /// Everyone the comment and its thread's first comment were written by or tag. An agent
    /// among them hides the comment from whoever may not operate the factory, so they are not
    /// told about it either. Empty on an outbox row written before it existed.
    /// </summary>
    public IReadOnlyList<string> InvolvedUserIds { get; init; } = [];
    public string? ProjectKey { get; init; }
    public string? ItemKey { get; init; }
    public string? ItemTitle { get; init; }
    public string? Excerpt { get; init; }
}

/// <summary>The metadata transaction has removed an attachment; blob deletion is retried by the outbox.</summary>
public sealed record AttachmentDeleted(string ObjectKey) : DomainEvent, IIntegrationEvent;

/// <summary>One durable summary for a completed bulk action, regardless of its partial failures.</summary>
public sealed record ItemsBulkUpdated(
    Guid OrganizationId, Guid ProjectId, IReadOnlyList<string> Keys, string ActorId) : DomainEvent, IIntegrationEvent;

/// <param name="At">When the item joined or left the sprint, which an import dates at the source; the event's
/// own OccurredAt stays the moment it was raised, so a replayed history never jumps the outbox queue.
/// Null in events written before it existed.</param>
public sealed record SprintScopeChanged(Guid OrganizationId, Guid SprintId, Guid ItemId, bool Added, decimal? Points = null, decimal? RemainingHours = null,
    DateTimeOffset? At = null) : DomainEvent, IIntegrationEvent;
/// <summary><see cref="Name"/> and <see cref="ProjectId"/> let shared notification channels name and link the
/// sprint, and the rest is what the team's notice says; events written before they existed carry nulls.</summary>
public sealed record SprintStarted(Guid OrganizationId, Guid SprintId, Guid TeamId) : DomainEvent, IIntegrationEvent
{
    public string? Name { get; init; }
    public Guid? ProjectId { get; init; }
    /// <summary>Who started it: they are not told what they just did.</summary>
    public string? ActorId { get; init; }
    public string? Goal { get; init; }
    /// <summary>The sprint's last day (its exclusive end minus one).</summary>
    public DateOnly? LastDay { get; init; }
    public int? CommittedItems { get; init; }
    public decimal? CommittedPoints { get; init; }
}

/// <summary>The outcome snapshot the sprint took as it completed. <inheritdoc cref="SprintStarted"/></summary>
public sealed record SprintCompleted(Guid OrganizationId, Guid SprintId, Guid TeamId) : DomainEvent, IIntegrationEvent
{
    public string? Name { get; init; }
    public Guid? ProjectId { get; init; }
    public string? ActorId { get; init; }
    public string? Goal { get; init; }
    public int? CommittedItems { get; init; }
    public decimal? CommittedPoints { get; init; }
    public int? CompletedItems { get; init; }
    public decimal? CompletedPoints { get; init; }
    public int? CarriedOverItems { get; init; }
    public decimal? CarriedOverPoints { get; init; }
}

/// <summary>
/// A completed sprint made active again: its recorded outcome is cleared and its commitment
/// stands. Not a start, so it sends no "sprint started" notice. <inheritdoc cref="SprintStarted"/>
/// </summary>
public sealed record SprintReopened(Guid OrganizationId, Guid SprintId, Guid TeamId) : DomainEvent, IIntegrationEvent
{
    public string? Name { get; init; }
    public Guid? ProjectId { get; init; }
    public string? ActorId { get; init; }
    public DateOnly? LastDay { get; init; }
    public int? CommittedItems { get; init; }
    public decimal? CommittedPoints { get; init; }
    /// <summary>How many carried-over items the reopen brought back into the sprint.</summary>
    public int PulledBackItems { get; init; }
}

/// <summary>
/// An active sprint is about to end, raised once per sprint by the reminder sweep with the
/// work still open at that moment. <see cref="DaysLeft"/> is 1 when the last day is
/// tomorrow and 0 when it is today (a sweep that missed the day before).
/// </summary>
public sealed record SprintEndingSoon(Guid OrganizationId, Guid SprintId, Guid TeamId, Guid ProjectId, string Name,
    DateOnly LastDay, int DaysLeft, int OpenItems, decimal OpenPoints) : DomainEvent, IIntegrationEvent;
public sealed record ClaimReleased(Guid OrganizationId, Guid ProjectId, Guid ItemId, string Key) : DomainEvent, IIntegrationEvent;

/// <summary>The first addition of this user's emoji to this comment, never a re-addition.</summary>
public sealed record CommentReactionAdded(
    Guid OrganizationId, Guid ProjectId, Guid ItemId, Guid CommentId,
    string CommentAuthorId, string ActorId, string Emoji) : DomainEvent, IIntegrationEvent
{
    public string? ProjectKey { get; init; }
    public string? ItemKey { get; init; }
    public string? ItemTitle { get; init; }
    public string? Excerpt { get; init; }
}
