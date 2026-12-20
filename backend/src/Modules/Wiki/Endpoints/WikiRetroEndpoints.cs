using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;

namespace Aictiq.Modules.Wiki.Endpoints;

/// <summary>Where a done retro's summary page is, so the retro can link to it.</summary>
public static class WikiRetroEndpoints
{
    public static IEndpointRouteBuilder MapWikiRetroEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGroup("/orgs/{orgSlug}/projects/{projectKey}/wiki").WithTags("Wiki").RequireAuthorization()
            .MapGet("/retros/{retroId:guid}", RetroPage).RequireProjectRole(ProjectRole.Guest).RequireScope(Scopes.Read);
        return api;
    }

    /// <summary>
    /// The project's page for this retro, as the tree lists it; 404 when there is none (yet: Workers
    /// write it shortly after the retro is done) or the caller may not read it.
    /// </summary>
    private static async Task<IResult> RetroPage(Guid retroId, HttpContext http, WikiDbContext db, ICurrentUser user, IWikiPageAccess access,
        CancellationToken ct)
    {
        var projectId = http.ResolvedProjectId()!.Value;
        var page = await db.Pages.AsNoTracking().Where(x => x.ProjectId == projectId && x.SourceRetroId == retroId)
            .Select(x => new WikiTreePageView(x.Id, x.Slug, x.Title, x.ParentId, x.Position, x.UpdatedAt)).FirstOrDefaultAsync(ct);
        return page is not null && await access.CanReadAsync(page.Id, projectId, user.UserId!, ct) ? Results.Ok(page) : Results.NotFound();
    }
}
