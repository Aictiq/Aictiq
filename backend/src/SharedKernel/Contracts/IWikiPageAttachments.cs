namespace Aictiq.SharedKernel.Contracts;

/// <summary>
/// What copying a page's files came to: the Markdown with every copied file's link pointing at
/// its copy, or the storage allowance that refused them all.
/// </summary>
public sealed record WikiAttachmentCopies(string Markdown, PlanLimitDecision? Refusal = null);

/// <summary>
/// The files of a wiki page, for a page that is being duplicated. Implemented by WorkItems,
/// which owns attachments; asked by Wiki, which owns the page. A copy, not a shared object:
/// deleting a page deletes its attachments, so a duplicate that only linked the original's
/// files would lose its images the day the original goes.
/// </summary>
public interface IWikiPageAttachments
{
    /// <summary>
    /// Copies the files of <paramref name="sourcePageId"/> that <paramref name="markdown"/>
    /// links to onto <paramref name="targetPageId"/>, as attachments uploaded by
    /// <paramref name="actorId"/>, under the same storage allowance as any upload. All or
    /// nothing: a refusal or a failure leaves no copy behind. Links to anything else - another
    /// page's file, an item's - are left as they are.
    /// </summary>
    Task<WikiAttachmentCopies> CopyAsync(Guid projectId, Guid sourcePageId, Guid targetPageId, string actorId,
        string markdown, CancellationToken cancellationToken = default);

    /// <summary>Removes the copies again, for a duplicate that was not saved after all.</summary>
    Task DiscardAsync(Guid projectId, Guid pageId, CancellationToken cancellationToken = default);
}

/// <summary>No WorkItems module means no attachments, so there is nothing to copy.</summary>
public sealed class NullWikiPageAttachments : IWikiPageAttachments
{
    public Task<WikiAttachmentCopies> CopyAsync(Guid projectId, Guid sourcePageId, Guid targetPageId, string actorId,
        string markdown, CancellationToken cancellationToken = default) => Task.FromResult(new WikiAttachmentCopies(markdown));

    public Task DiscardAsync(Guid projectId, Guid pageId, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
