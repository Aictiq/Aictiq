using Aictiq.Modules.Wiki.Domain;
using Aictiq.Modules.Wiki.Endpoints;
using Aictiq.SharedKernel.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Aictiq.Modules.Wiki;

/// <summary>
/// Writes a done retro's summary page under the project's Retros section, one page per retro
/// (<see cref="WikiPage.SourceRetroId"/>). The summary is WorkItems' (<see cref="IRetroSummarySource"/>);
/// this only decides where it goes and whether anything changed.
/// </summary>
/// <remarks>
/// <para>Idempotent: a page whose current revision already holds the summary gets no new
/// revision, so an outbox replay, or an update that changes nothing, leaves the page as it is.</para>
/// <para>Safe under races, because the page is read before the summary and written as a
/// compare-and-swap on the page's version: a publication that read an older summary than one
/// committed since fails and is tried again, so the page ends with the newest. Two first
/// publications of one retro meet on <c>ux_pages_source_retro</c>, two first sections of one
/// project on <c>ux_pages_project_id_retros_section</c>: the loser's save fails, and its retry
/// finds the winner's rows. <see cref="PublishAsync"/> is one attempt; the caller retries.</para>
/// <para>The page is the retro's: an update rewrites its content, whatever was edited by hand
/// since. Its title and place are left as they are, so a link to it keeps working.</para>
/// </remarks>
public sealed class WikiRetroPages(WikiDbContext db, IWikiPageAccess access, IWorkItemLookup items, IRetroSummarySource summaries,
    TimeProvider clock)
{
    internal const string SectionTitle = "Retros";
    private const string SectionMarkdown = "# Retros\n\nOne page for each team retrospective, written when the retro is done.";

    /// <summary>
    /// Writes the retro's page from its summary now. Null when there is nothing to publish: the
    /// retro is gone, not done, or not in this project.
    /// </summary>
    /// <exception cref="DbUpdateException">Someone else wrote the page or the section meanwhile: clear the context and try again.</exception>
    public async Task<Guid?> PublishAsync(Guid organizationId, Guid projectId, Guid retroId, string actorId, CancellationToken ct)
    {
        // The page first, then the summary: see the remarks.
        var page = await db.Pages.FirstOrDefaultAsync(x => x.ProjectId == projectId && x.SourceRetroId == retroId, ct);
        var current = page is null ? null : await db.PageRevisions.AsNoTracking()
            .Where(x => x.PageId == page.Id).OrderByDescending(x => x.Number).FirstOrDefaultAsync(ct);
        if (await summaries.GetAsync(retroId, ct) is not { } summary || summary.ProjectId != projectId) return null;
        var now = clock.GetUtcNow();

        if (page is not null)
        {
            if (current is not null && current.Id == page.CurrentRevisionId && current.ContentMarkdown == summary.Markdown) return page.Id;
            var revision = WikiPageEndpoints.NewRevision(page, (current?.Number ?? 0) + 1, summary.Markdown, actorId, now, "Updated from the retro");
            page.CurrentRevisionId = revision.Id;
            page.UpdatedAt = now;
            page.Updated(actorId, "updated");
            db.PageRevisions.Add(revision);
            await WikiPageEndpoints.ReplaceItemLinksAsync(db, page, revision, items, ct);
            await db.SaveChangesAsync(ct);
            return page.Id;
        }

        var section = await SectionAsync(organizationId, projectId, actorId, now, ct);
        page = new WikiPage
        {
            OrganizationId = organizationId, ProjectId = projectId, ParentId = section.Id, Title = summary.Title,
            Slug = await WikiPageEndpoints.UniqueSlugAsync(db, projectId, section.Id, summary.Title, null, ct),
            Position = await NextPositionAsync(projectId, section.Id, ct), SourceRetroId = retroId,
            CreatedBy = actorId, CreatedAt = now, UpdatedAt = now,
        };
        var first = WikiPageEndpoints.NewRevision(page, 1, summary.Markdown, actorId, now, null);
        page.CurrentRevisionId = first.Id;
        page.Updated(actorId, "created");
        db.Pages.Add(page);
        db.PageRevisions.Add(first);
        await WikiPageEndpoints.ReplaceItemLinksAsync(db, page, first, items, ct);
        await db.SaveChangesAsync(ct);
        // Access is cached per person for the whole tree, and a page it has never seen reads as invisible.
        await access.InvalidateAsync(projectId, ct);
        return page.Id;
    }

    /// <summary>The project's Retros section, added as a top-level page when it has none.</summary>
    private async Task<WikiPage> SectionAsync(Guid organizationId, Guid projectId, string actorId, DateTimeOffset now, CancellationToken ct)
    {
        var section = await db.Pages.FirstOrDefaultAsync(x => x.ProjectId == projectId && x.IsRetrosSection, ct);
        if (section is not null) return section;
        section = new WikiPage
        {
            OrganizationId = organizationId, ProjectId = projectId, ParentId = null, Title = SectionTitle,
            Slug = await WikiPageEndpoints.UniqueSlugAsync(db, projectId, null, SectionTitle, null, ct),
            Position = await NextPositionAsync(projectId, null, ct), IsRetrosSection = true,
            CreatedBy = actorId, CreatedAt = now, UpdatedAt = now,
        };
        var revision = WikiPageEndpoints.NewRevision(section, 1, SectionMarkdown, actorId, now, null);
        section.CurrentRevisionId = revision.Id;
        section.Updated(actorId, "created");
        db.Pages.Add(section);
        db.PageRevisions.Add(revision);
        return section;
    }

    private async Task<int> NextPositionAsync(Guid projectId, Guid? parentId, CancellationToken ct) =>
        (await db.Pages.Where(x => x.ProjectId == projectId && x.ParentId == parentId).Select(x => (int?)x.Position).MaxAsync(ct) ?? -1) + 1;
}
