using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Storage;

namespace Aictiq.Modules.WorkItems.Access;

/// <summary>The attachment download links in Markdown, the form every editor and <c>aictiq attachment upload</c> write.</summary>
internal static partial class AttachmentLinks
{
    [GeneratedRegex(@"(?<before>/api/v1/orgs/[A-Za-z0-9-]+/attachments/)(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/download")]
    internal static partial Regex DownloadLink();

    internal static Guid[] Ids(string? markdown) => string.IsNullOrEmpty(markdown)
        ? []
        : DownloadLink().Matches(markdown).Select(match => Guid.Parse(match.Groups["id"].Value)).Distinct().ToArray();
}

/// <inheritdoc cref="ILinkedUploads"/>
public sealed class WorkItemsLinkedUploads(WorkItemsDbContext db, IProjectAccess access, IWikiPageAccess pages,
    IBlobStorage storage, IOptions<AttachmentsOptions> options, IPlanLimits planLimits, TimeProvider clock) : ILinkedUploads
{
    public async Task<LinkedUploads> CheckAsync(Guid projectId, string userId, string markdown, string? previousMarkdown,
        CancellationToken cancellationToken = default)
    {
        var linked = AttachmentLinks.Ids(markdown);
        if (linked.Length == 0) return LinkedUploads.None;
        var rows = await db.Attachments.AsNoTracking().Where(x => linked.Contains(x.Id))
            .Select(x => new { x.Id, x.Status, x.UploadedBy, x.ProjectId, x.OrganizationId, x.SizeBytes, x.ChatMessageId })
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var earlier = AttachmentLinks.Ids(previousMarkdown).ToHashSet();
        foreach (var id in linked.Where(id => !earlier.Contains(id)))
        {
            // A committed file stays wherever it is: linking another item's design image is fine.
            var problem = rows.GetValueOrDefault(id) switch
            {
                null => $"The body links to attachment {id}, which does not exist. An upload nothing attaches is deleted an hour later; upload the file again with `aictiq attachment upload` and link the new id.",
                { Status: AttachmentStatus.Committed } => null,
                var row when row.UploadedBy != userId => $"The body links to attachment {id}, another person's upload that is not attached yet. Only its uploader can attach it; upload your own copy with `aictiq attachment upload`.",
                var row when row.ProjectId != projectId => $"The body links to attachment {id}, which was uploaded to another project. Upload it to this project with `aictiq attachment upload --item <key>` and link the new id.",
                _ => null,
            };
            if (problem is not null) return new LinkedUploads([], problem);
        }

        var mine = linked.Select(id => rows.GetValueOrDefault(id))
            .Where(row => row is { Status: AttachmentStatus.Pending, ChatMessageId: null } && row.UploadedBy == userId && row.ProjectId == projectId)
            .ToArray();
        if (mine.Length == 0) return LinkedUploads.None;
        // The fast refusal, as at upload: each commit after the save checks again under the lock.
        var plan = await planLimits.CanStoreBytesAsync(mine[0]!.OrganizationId, mine.Sum(x => x!.SizeBytes), cancellationToken);
        return plan.Allowed
            ? new LinkedUploads(mine.Select(x => x!.Id).ToArray())
            : new LinkedUploads([], OverPlan: plan);
    }

    public async Task<IReadOnlyList<string>> CommitAsync(LinkedUploads uploads, string userId, LinkedUploadOwner owner,
        CancellationToken cancellationToken = default)
    {
        if (uploads.ToCommit.Count == 0) return [];
        var request = new CommitAttachmentRequest(owner.ItemId, owner.CommentId, owner.PageId);
        var warnings = new List<string>();
        foreach (var id in uploads.ToCommit)
        {
            var outcome = await AttachmentEndpoints.CommitAsync(id, request, db, userId, access, pages, storage, options.Value,
                planLimits, clock, cancellationToken);
            if (outcome is AttachmentEndpoints.CommitOutcome.Committed) continue;
            warnings.Add($"Attachment {id} was not attached and will be deleted within the hour: {AttachmentEndpoints.Reason(outcome)}.");
        }
        return warnings;
    }
}
