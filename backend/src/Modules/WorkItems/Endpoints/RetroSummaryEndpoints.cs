using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;

namespace Aictiq.Modules.WorkItems.Endpoints;

/// <summary>
/// A done retro's summary. Moving a retro to Done publishes it (a wiki page in the project's
/// Retros section and a message to the shared chat channels that listen for it); adding or
/// removing an action afterwards rewrites the page. This route is the facilitator's "Update
/// summary", which rewrites the page from what the retro and its actions' items hold now.
/// </summary>
public static class RetroSummaryEndpoints
{
    public static IEndpointRouteBuilder MapRetroSummaryEndpoints(this IEndpointRouteBuilder api)
    {
        api.MapGroup("/orgs/{orgSlug}/retros").WithTags("Retrospectives").RequireAuthorization()
            .MapPost("/{retroId:guid}/summary", Republish).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        return api;
    }

    /// <summary>
    /// 202: the page is written by Workers, from the retro as it is when they get to it, into the
    /// same page as before (one page per retro, never a second). No chat message: the channels
    /// heard once, when the retro was closed. Only the facilitator, only once the retro is done
    /// (409 <c>retro-phase</c> before), and not in an archived project or a read-only organization.
    /// </summary>
    private static async Task<IResult> Republish(Guid retroId, HttpContext http, WorkItemsDbContext db, RetroAccess access,
        ICurrentUser user, CancellationToken ct)
    {
        if (await access.FindAsync(retroId, track: true, ct) is not { } visible) return Results.NotFound();
        if (await access.FacilitateRefusalAsync(http, visible, ct) is { } refusal) return refusal;
        var retro = visible.Retro;
        if (retro.Phase != RetroPhase.Done)
            return Results.Problem(title: "Not in this phase.", detail: "A retrospective's summary is written once it is done.",
                type: ProblemTypes.RetroPhase, statusCode: StatusCodes.Status409Conflict);

        // Nothing on the retro changes: the save writes only the request to the outbox.
        retro.SummaryRequested(user.UserId!, postToChat: false);
        await db.SaveChangesAsync(ct);
        return Results.Accepted();
    }
}
