using Aictiq.Modules.Wiki.Domain;
using Aictiq.Modules.Wiki.Endpoints;
using Aictiq.SharedKernel.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Aictiq.Modules.Wiki;

/// <summary>
/// The wiki half of a project archive. An export holds only what its requester may read, so an
/// archive is never a way around a page's rules; a restore keeps the rules it is given, and a
/// page whose every rule named someone the new organization does not have stays closed to all
/// but the project's admins rather than opening up.
/// </summary>
internal sealed class WikiArchive(WikiDbContext db, IWikiPageAccess access, IWorkItemLookup items, TimeProvider clock) : IWikiArchive
{
    public async Task<IReadOnlyList<WikiArchivePage>> ExportAsync(Guid projectId, string userId, CancellationToken cancellationToken = default)
    {
        var visible = await access.VisiblePageIdsAsync(projectId, userId, write: false, cancellationToken);
        var pages = await db.Pages.AsNoTracking().Where(page => page.ProjectId == projectId)
            .GroupJoin(db.PageRevisions.AsNoTracking(), page => page.CurrentRevisionId, revision => revision.Id,
                (page, revisions) => new { page, revisions })
            .SelectMany(x => x.revisions.DefaultIfEmpty(), (x, revision) => new { x.page, Markdown = revision == null ? "" : revision.ContentMarkdown })
            .ToListAsync(cancellationToken);
        var rules = (await db.PagePermissions.AsNoTracking()
                .Where(rule => db.Pages.Any(page => page.Id == rule.PageId && page.ProjectId == projectId)).ToListAsync(cancellationToken))
            .ToLookup(rule => rule.PageId);

        // A page is exported only with every page above it, so the tree it is restored into is whole.
        var byId = pages.ToDictionary(x => x.page.Id);
        bool Included(Guid id)
        {
            for (Guid? cursor = id; cursor is { } current; cursor = byId.TryGetValue(current, out var row) ? row.page.ParentId : null)
                if (!visible.Contains(current) || !byId.ContainsKey(current)) return false;
            return true;
        }

        var result = new List<WikiArchivePage>();
        void Visit(Guid? parentId)
        {
            foreach (var row in pages.Where(x => x.page.ParentId == parentId).OrderBy(x => x.page.Position).ThenBy(x => x.page.CreatedAt))
            {
                if (!Included(row.page.Id)) continue;
                result.Add(new WikiArchivePage(row.page.Id, row.page.ParentId, row.page.Slug, row.page.Title, row.page.Position,
                    row.page.IsFactorySection, row.Markdown, row.page.CreatedBy, row.page.CreatedAt, row.page.UpdatedAt,
                    rules[row.page.Id].Select(rule => new WikiArchivePermission(
                        rule.SubjectKind switch { WikiPermissionSubjectKind.Team => WikiArchiveSubject.Team, WikiPermissionSubjectKind.User => WikiArchiveSubject.User, _ => WikiArchiveSubject.ProjectRole },
                        rule.SubjectId, rule.Access == WikiPermissionAccess.Write)).ToList())
                {
                    IsRetrosSection = row.page.IsRetrosSection,
                });
                Visit(row.page.Id);
            }
        }
        Visit(null);
        return result;
    }

    public async Task<IReadOnlyDictionary<Guid, Guid>> ImportAsync(
        Guid organizationId, Guid projectId, string actorId, IReadOnlyList<WikiArchivePage> pages,
        CancellationToken cancellationToken = default)
    {
        var map = new Dictionary<Guid, Guid>();
        var now = clock.GetUtcNow();
        var existing = await db.Pages.Where(page => page.ProjectId == projectId).ToListAsync(cancellationToken);
        var written = new List<(WikiPage Page, WikiPageRevision Revision)>();
        foreach (var source in pages)
        {
            Guid? parentId = null;
            if (source.ParentId is { } archivedParent)
            {
                // Its parent was not in the archive: it is kept, at the top of the tree.
                if (map.TryGetValue(archivedParent, out var mapped)) parentId = mapped;
            }
            var title = source.Title.Trim().Length is > 0 and <= 500 ? source.Title.Trim() : "Untitled";
            var markdown = source.Markdown.Length <= WikiPageEndpoints.MaxMarkdownLength ? source.Markdown : source.Markdown[..WikiPageEndpoints.MaxMarkdownLength];
            var page = existing.FirstOrDefault(x => x.ParentId == parentId && string.Equals(x.Slug, source.Slug, StringComparison.OrdinalIgnoreCase)
                && x.IsFactorySection == source.IsFactorySection && x.IsRetrosSection == source.IsRetrosSection && !map.ContainsValue(x.Id))
                ?? (source.IsFactorySection ? existing.FirstOrDefault(x => x.IsFactorySection) : null)
                ?? (source.IsRetrosSection ? existing.FirstOrDefault(x => x.IsRetrosSection) : null);
            WikiPageRevision revision;
            if (page is not null)
            {
                var number = await db.PageRevisions.Where(x => x.PageId == page.Id).Select(x => (int?)x.Number).MaxAsync(cancellationToken) ?? 0;
                page.Title = title;
                page.Position = source.Position;
                page.UpdatedAt = now;
                revision = WikiPageEndpoints.NewRevision(page, number + 1, markdown, actorId, now, "Imported from an Aictiq archive");
                page.CurrentRevisionId = revision.Id;
                page.Updated(actorId, "updated");
            }
            else
            {
                var used = existing.Where(x => x.ParentId == parentId).Select(x => x.Slug).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var stem = string.IsNullOrWhiteSpace(source.Slug) ? WikiPageEndpoints.Slugify(title) : source.Slug.Trim().ToLowerInvariant();
                if (stem.Length > 150) stem = stem[..150];
                var slug = stem;
                for (var n = 2; used.Contains(slug); n++) slug = $"{stem}-{n}";
                page = new WikiPage
                {
                    OrganizationId = organizationId, ProjectId = projectId, ParentId = parentId, Slug = slug, Title = title,
                    // A retro's page comes back as an ordinary page (an archive does not say which
                    // retro it summarised), its section as the section.
                    Position = source.Position, IsFactorySection = source.IsFactorySection, IsRetrosSection = source.IsRetrosSection,
                    CreatedBy = actorId,
                    CreatedAt = source.CreatedAt, UpdatedAt = now,
                };
                revision = WikiPageEndpoints.NewRevision(page, 1, markdown, actorId, now, "Imported from an Aictiq archive");
                page.CurrentRevisionId = revision.Id;
                page.Updated(actorId, "created");
                db.Pages.Add(page);
                existing.Add(page);
            }
            db.PageRevisions.Add(revision);
            map[source.Id] = page.Id;
            written.Add((page, revision));

            db.PagePermissions.RemoveRange(db.PagePermissions.Where(x => x.PageId == page.Id));
            var rules = source.Permissions.Where(rule => !string.IsNullOrWhiteSpace(rule.SubjectId) && rule.SubjectId.Length <= 64)
                .DistinctBy(rule => (rule.Subject, rule.SubjectId)).ToList();
            foreach (var rule in rules)
                db.PagePermissions.Add(new WikiPagePermission
                {
                    OrganizationId = organizationId, PageId = page.Id, SubjectId = rule.SubjectId,
                    SubjectKind = rule.Subject switch { WikiArchiveSubject.Team => WikiPermissionSubjectKind.Team, WikiArchiveSubject.User => WikiPermissionSubjectKind.User, _ => WikiPermissionSubjectKind.ProjectRole },
                    Access = rule.Write ? WikiPermissionAccess.Write : WikiPermissionAccess.Read,
                });
            // Pages are saved one by one: a child's parent must exist before it does.
            await db.SaveChangesAsync(cancellationToken);
        }

        // Item references resolve once every page exists, the items having been restored first.
        foreach (var (page, revision) in written)
            await WikiPageEndpoints.ReplaceItemLinksAsync(db, page, revision, items, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await access.InvalidateAsync(projectId, cancellationToken);
        return map;
    }
}
