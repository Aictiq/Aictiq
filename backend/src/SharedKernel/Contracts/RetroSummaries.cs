using Aictiq.SharedKernel.Domain;

namespace Aictiq.SharedKernel.Contracts;

/// <summary>
/// A done retro's summary should be (re)published: its wiki page written, and with
/// <paramref name="PostToChat"/> a short message posted to the organization's shared chat
/// channels. Raised by WorkItems as the retro moves to Done (with chat), and when an action is
/// added to or removed from a done retro or its facilitator asks for an update (without).
/// </summary>
/// <remarks>
/// The one retro event that is an integration event, and it carries ids only: no card, group,
/// author or text. Every handler reads the summary when it runs, through
/// <see cref="IRetroSummarySource"/>, so a replay publishes what the retro holds now. It is not
/// a webhook event (<c>WebhookFanoutHandler</c> has no name for it). It lives here because Wiki
/// may not reference WorkItems.
/// </remarks>
/// <param name="ActorId">The facilitator who closed or updated it: the wiki revision's author.</param>
public sealed record RetroSummaryRequested(Guid OrganizationId, Guid ProjectId, Guid RetroId, Guid TeamId, Guid SprintId,
    string ActorId, bool PostToChat) : DomainEvent, IIntegrationEvent;

/// <summary>The mood check's result as a summary shows it: only when the retro showed it too.</summary>
public sealed record RetroSummaryMood(int Voters, decimal Average);

/// <summary>
/// A done retro as other people read it later, never per viewer: no card names its author, in
/// any retro. <see cref="Markdown"/> is the wiki page; the counts, <see cref="Mood"/> and
/// <see cref="Path"/> are all a chat message may say (no card text, no group title).
/// </summary>
/// <param name="Path">The retro's page under its organization, e.g. <c>p/WEB/teams/{teamId}/retros/{retroId}</c>.</param>
/// <param name="TopicCount">Entries discussed: groups and cards on their own.</param>
/// <param name="Title">The wiki page's title.</param>
/// <param name="Markdown">The wiki page's content, a pure function of the retro (no clock), so an unchanged retro renders the same text.</param>
public sealed record RetroSummary(Guid RetroId, Guid ProjectId, Guid TeamId, string TeamName, string SprintName, string Path,
    int CardCount, int TopicCount, int ActionCount, int OpenActionCount, RetroSummaryMood? Mood, string Title, string Markdown);

/// <summary>
/// Reads a done retro's summary, answered by WorkItems, so Wiki and Notifications can publish
/// it without WorkItems' tables. Call it within the retro's tenant.
/// </summary>
public interface IRetroSummarySource
{
    /// <summary>The summary of a retro that is done; null when there is no such retro or it is not done.</summary>
    Task<RetroSummary?> GetAsync(Guid retroId, CancellationToken cancellationToken = default);
}

/// <summary>No WorkItems module means no retro, so nothing is published.</summary>
public sealed class NullRetroSummarySource : IRetroSummarySource
{
    public Task<RetroSummary?> GetAsync(Guid retroId, CancellationToken cancellationToken = default) =>
        Task.FromResult<RetroSummary?>(null);
}
