using System.Text.RegularExpressions;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Storage;
using Microsoft.EntityFrameworkCore;

namespace Aictiq.Modules.WorkItems.Access;

/// <summary>
/// Gives a duplicated wiki page its own copies of the files its content shows. Staged and
/// committed like <see cref="ChatAttachmentCopies"/>: pending rows and objects first, then all
/// committed at once under the organization's lock, sum and allowance.
/// </summary>
public sealed partial class WorkItemsWikiPageAttachments(
    WorkItemsDbContext db, IBlobStorage storage, IPlanLimits planLimits, TimeProvider clock) : IWikiPageAttachments
{
    public async Task<WikiAttachmentCopies> CopyAsync(Guid projectId, Guid sourcePageId, Guid targetPageId, string actorId,
        string markdown, CancellationToken cancellationToken = default)
    {
        var linked = DownloadLink().Matches(markdown).Select(match => Guid.Parse(match.Groups["id"].Value)).Distinct().ToArray();
        if (linked.Length == 0) return new WikiAttachmentCopies(markdown);
        var sources = await db.Attachments.AsNoTracking()
            .Where(x => linked.Contains(x.Id) && x.ProjectId == projectId && x.WikiPageId == sourcePageId
                && x.Status == AttachmentStatus.Committed)
            .OrderBy(x => x.CreatedAt).ToListAsync(cancellationToken);
        if (sources.Count == 0) return new WikiAttachmentCopies(markdown);

        var copies = new Dictionary<Guid, Attachment>();
        try
        {
            foreach (var source in sources)
            {
                // A file whose object is gone is already a broken link in the original; the
                // copy keeps the same broken link rather than refusing the whole page.
                var read = await storage.OpenReadAsync(source.ObjectKey, cancellationToken);
                if (read is null) continue;
                await using var content = read.Content;
                var id = Guid.CreateVersion7();
                var copy = new Attachment
                {
                    Id = id, OrganizationId = source.OrganizationId, ProjectId = projectId,
                    FileName = source.FileName, ContentType = source.ContentType, SizeBytes = source.SizeBytes, Sha256 = source.Sha256,
                    UploadedBy = actorId, CreatedAt = clock.GetUtcNow(),
                    ObjectKey = AttachmentEndpoints.ObjectKey(source.OrganizationId, projectId, id, source.FileName),
                };
                // The row first, as at upload: a store write that fails leaves a pending row
                // the sweeper removes, never an object no row knows about.
                db.Attachments.Add(copy);
                await db.SaveChangesAsync(cancellationToken);
                copies[source.Id] = copy;
                using var buffer = new MemoryStream();
                await content.CopyToAsync(buffer, cancellationToken);
                buffer.Position = 0;
                await storage.PutAsync(copy.ObjectKey, buffer, copy.ContentType, cancellationToken);
            }
            if (copies.Count == 0) return new WikiAttachmentCopies(markdown);

            var organizationId = sources[0].OrganizationId;
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await db.Database.ExecuteSqlAsync(
                $"SELECT pg_advisory_xact_lock(hashtext({organizationId.ToString()}))", cancellationToken);
            var plan = await planLimits.CanStoreBytesAsync(organizationId, copies.Values.Sum(x => x.SizeBytes), cancellationToken);
            if (!plan.Allowed)
            {
                await transaction.RollbackAsync(cancellationToken);
                await RemoveAsync(copies.Values);
                return new WikiAttachmentCopies(markdown, plan);
            }
            var now = clock.GetUtcNow();
            foreach (var copy in copies.Values)
            {
                copy.WikiPageId = targetPageId;
                copy.Status = AttachmentStatus.Committed;
                copy.CommittedAt = now;
            }
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await RemoveAsync(copies.Values);
            throw;
        }
        return new WikiAttachmentCopies(DownloadLink().Replace(markdown, match =>
            copies.TryGetValue(Guid.Parse(match.Groups["id"].Value), out var copy)
                ? $"{match.Groups["before"].Value}{copy.Id}/download" : match.Value));
    }

    public async Task DiscardAsync(Guid projectId, Guid pageId, CancellationToken cancellationToken = default) =>
        await RemoveAsync(await db.Attachments.Where(x => x.ProjectId == projectId && x.WikiPageId == pageId).ToListAsync(CancellationToken.None));

    /// <summary>Object first and row second; never cancelled, so a failed duplicate leaves nothing paid for.</summary>
    private async Task RemoveAsync(IEnumerable<Attachment> copies)
    {
        var rows = copies.ToList();
        if (rows.Count == 0) return;
        db.ChangeTracker.Clear();
        foreach (var copy in rows) await storage.DeleteAsync(copy.ObjectKey, CancellationToken.None);
        var ids = rows.Select(x => x.Id).ToArray();
        db.Attachments.RemoveRange(await db.Attachments.Where(x => ids.Contains(x.Id)).ToListAsync(CancellationToken.None));
        await db.SaveChangesAsync(CancellationToken.None);
    }

    [GeneratedRegex(@"(?<before>/api/v1/orgs/[A-Za-z0-9-]+/attachments/)(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/download")]
    private static partial Regex DownloadLink();
}
