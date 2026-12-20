using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;

namespace Aictiq.Modules.WorkItems.Endpoints;

/// <param name="Score">How the sprint felt, <see cref="RetroMood.MinScore"/> (bad) to <see cref="RetroMood.MaxScore"/> (great).</param>
public sealed record SetRetroMoodRequest(int Score);

/// <summary>
/// The retro's optional mood check: each person scores the sprint once, 1 to 5, while it is open
/// (Setup and Write), and may change their score until then. The facilitator turns it on or off
/// in Setup through the retro's settings (<see cref="UpdateRetroSettingsRequest.MoodCheck"/>).
/// What anyone reads back is <see cref="RetroReadModel.MoodAsync"/>: whether they scored, never
/// what, and the team's result only once the check has closed.
/// </summary>
public static class RetroMoodEndpoints
{
    public static IEndpointRouteBuilder MapRetroMoodEndpoints(this IEndpointRouteBuilder api)
    {
        var retros = api.MapGroup("/orgs/{orgSlug}/retros").WithTags("Retrospectives").RequireAuthorization();
        retros.MapGet("/{retroId:guid}/mood", Get).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        retros.MapPut("/{retroId:guid}/mood", Set).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        return api;
    }

    private static async Task<IResult> Get(Guid retroId, RetroAccess access, RetroReadModel board, ICurrentUser user, CancellationToken ct) =>
        await access.FindAsync(retroId, track: false, ct) is { } visible
            ? Results.Ok(await board.MoodAsync(visible.Retro, user.UserId, ct))
            : Results.NotFound();

    /// <summary>
    /// Records the caller's score, or replaces it. Anyone who can take part may, a person: an
    /// agent gets 403, since a mood is a person's. Outside Setup and Write, or with the check off,
    /// a 409 <c>retro-mood-closed</c> (<c>retro-done</c> once the retro is done).
    /// </summary>
    /// <remarks>
    /// The rule is the database's too (<c>work.check_retro_mood()</c>), under the retro's share
    /// lock, so a score racing a phase move or the check being turned off is refused, never kept.
    /// No version, like a vote: the request says the score it wants. No <c>retro.changed</c>
    /// either: nothing anyone else sees changes but a count, and a push would only tell everyone
    /// when someone scored. Turning the check off or moving the phase on pushes as usual.
    /// </remarks>
    private static async Task<IResult> Set(Guid retroId, HttpContext http, SetRetroMoodRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, IAgentIdentities agents, CancellationToken ct)
    {
        // RetroAccess's order: 404 unseen, then 403 (an agent, or below Member), then 409 read-only.
        // Asked before the transaction, which would otherwise hold a connection while it waits.
        if (await access.FindAsync(retroId, track: false, ct) is not { } visible) return Results.NotFound();
        var userId = user.UserId!;
        if (user.IsAgent || await agents.FindAsync(userId, ct) is not null)
            return Results.Problem(title: "Insufficient permissions.", detail: "An agent has no mood to score: the mood check is for the people in the retrospective.",
                type: ProblemTypes.InsufficientRole, statusCode: StatusCodes.Status403Forbidden);
        if (await access.ParticipateRefusalAsync(http, visible.Retro.ProjectId, visible.Role, ct) is { } refusal) return refusal;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await access.LockAsync(retroId, exclusive: false, ct) is not { } retro) return Results.NotFound();
        if (RetroAccess.PhaseRefusal(retro, allowedNow: true, "") is { } done) return done;
        if (!RetroReadModel.MoodOpen(retro))
            return Results.Problem(title: "The mood check is not open.",
                detail: retro.MoodCheck ? "Scores are taken before grouping starts." : "This retrospective has no mood check.",
                type: ProblemTypes.RetroMoodClosed, statusCode: StatusCodes.Status409Conflict);
        if (request.Score is < RetroMood.MinScore or > RetroMood.MaxScore)
            return RetroEndpoints.Invalid("score", $"A score is {RetroMood.MinScore} to {RetroMood.MaxScore}.");

        // A random (v4) id, drawn by the database, never the entity's inherited time-ordered one:
        // a v7 id would say when someone scored.
        // The retro row is not updated here: the trigger holds its share lock, and two voters
        // upgrading it would deadlock.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO work.retro_moods (id, organization_id, retro_id, voter_id, score)
            VALUES (gen_random_uuid(), {retro.OrganizationId}, {retro.Id}, {userId}, {(short)request.Score})
            ON CONFLICT (organization_id, retro_id, voter_id) DO UPDATE SET score = EXCLUDED.score
            """, ct);
        await transaction.CommitAsync(ct);
        return Results.Ok(await board.MoodAsync(retro, userId, ct));
    }

    /// <summary>
    /// Saves a settings change that turns the mood check off, and clears every score with it, in
    /// one transaction: a check turned back on starts empty. The retro row is updated first, as a
    /// compare-and-swap on <paramref name="version"/>; that waits for any score in flight (the
    /// trigger holds the row's share lock), whose row the delete then sees, and any score after it
    /// waits for the commit and finds the check off.
    /// </summary>
    internal static async Task SaveTurningOffAsync(WorkItemsDbContext db, Retro retro, uint version, TimeProvider clock, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var entry = db.Entry(retro);
        entry.Property(x => x.Version).OriginalValue = version;
        retro.UpdatedAt = clock.GetUtcNow();
        entry.Property(x => x.UpdatedAt).IsModified = true;
        await db.SaveChangesAsync(ct);
        await db.RetroMoods.Where(x => x.RetroId == retro.Id).ExecuteDeleteAsync(ct);
        // Commits, then pushes retro.changed once the change is visible.
        await RetroEndpoints.CommitCardWriteAsync(db, transaction, retro, ct);
    }
}
