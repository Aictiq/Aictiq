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

/// <summary>A comment on one discussion entry: a group or an ungrouped card, exactly one of them.</summary>
/// <param name="Text">Plain text, 1 to <see cref="RetroComment.MaxTextLength"/> characters once trimmed.</param>
public sealed record AddRetroCommentRequest(Guid? CardId, Guid? GroupId, string? Text);

/// <summary>The caller's reaction on one discussion entry: a group or an ungrouped card, exactly one of them.</summary>
/// <param name="Emoji">One of the item comments' reactions.</param>
/// <param name="Reacted">Whether the caller's reaction is on the entry from now on; false takes it back.</param>
public sealed record SetRetroReactionRequest(Guid? CardId, Guid? GroupId, string? Emoji, bool Reacted = true);

/// <summary>
/// A retro's discussion: comments and emoji reactions on the groups and ungrouped cards the team
/// discusses. Reading follows the retro (a Guest reads); writing is taking part (a project Member,
/// person or agent, as for cards) and only while discussing: the database refuses any other phase,
/// Done included (<c>work.check_retro_discussion()</c>). Every response is the caller's
/// discussion from <see cref="RetroReadModel.DiscussionAsync"/>, so in an anonymous retro no
/// answer names who wrote or reacted.
/// </summary>
/// <remarks>
/// Not item comments: no mention, no notification, no webhook, no audit row and no Markdown. A
/// write pushes <c>retro.changed</c> once it is committed, nothing more.
/// </remarks>
public static class RetroDiscussionEndpoints
{
    public static IEndpointRouteBuilder MapRetroDiscussionEndpoints(this IEndpointRouteBuilder api)
    {
        var retros = api.MapGroup("/orgs/{orgSlug}/retros").WithTags("Retrospectives").RequireAuthorization();
        retros.MapGet("/{retroId:guid}/discussion", Get).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        retros.MapPost("/{retroId:guid}/comments", AddComment).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapDelete("/{retroId:guid}/comments/{commentId:guid}", DeleteComment).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        retros.MapPut("/{retroId:guid}/reactions", SetReaction).RequireOrgRole(OrgRole.Member).RequireScope(Scopes.Write);
        return api;
    }

    private static async Task<IResult> Get(Guid retroId, RetroAccess access, RetroReadModel board, ICurrentUser user, CancellationToken ct) =>
        await access.FindAsync(retroId, track: false, ct) is { } visible
            ? Results.Ok(await board.DiscussionAsync(visible.Retro, user.UserId, ct))
            : Results.NotFound();

    /// <summary>Adds the caller's comment to a group or an ungrouped card, while discussing.</summary>
    private static async Task<IResult> AddComment(Guid retroId, HttpContext http, AddRetroCommentRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        if (await access.ParticipationRefusalAsync(http, retroId, ct) is { } refusal) return refusal;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await access.LockAsync(retroId, exclusive: false, ct) is not { } retro) return Results.NotFound();
        if (PhaseRefusal(retro) is { } wrong) return wrong;
        if (await TargetRefusalAsync(db, retro, request.CardId, request.GroupId, ct) is { } target) return target;
        if (request.Text?.Trim() is not { Length: > 0 and <= RetroComment.MaxTextLength } text)
            return RetroEndpoints.Invalid("text", $"A comment needs 1 to {RetroComment.MaxTextLength} characters of text.");
        // Counted under the share lock, like cards: two adds racing for the last place can both pass.
        var comments = db.RetroComments.Where(x => x.RetroId == retro.Id);
        if (await comments.CountAsync(x => x.AuthorId == user.UserId, ct) >= RetroComment.MaxPerAuthor)
            return RetroEndpoints.Invalid("text", $"You have written {RetroComment.MaxPerAuthor} comments on this retrospective, the most one person can.");
        if (await comments.CountAsync(ct) >= RetroComment.MaxPerRetro)
            return RetroEndpoints.Invalid("text", $"This retrospective has {RetroComment.MaxPerRetro} comments, the most it can hold.");

        db.RetroComments.Add(RetroComment.Create(retro, request.CardId, request.GroupId, user.UserId!, text, clock.GetUtcNow()));
        await RetroEndpoints.CommitCardWriteAsync(db, transaction, retro, ct);
        return Results.Created((string?)null, await board.DiscussionAsync(retro, user.UserId, ct));
    }

    /// <summary>
    /// Deletes one of the caller's own comments, while discussing. Anyone else's comment is a 404,
    /// the facilitator's request included: whether it exists is not their business, and in an
    /// anonymous retro a refusal would say whose it is not.
    /// </summary>
    private static async Task<IResult> DeleteComment(Guid retroId, Guid commentId, HttpContext http, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, CancellationToken ct)
    {
        if (await access.ParticipationRefusalAsync(http, retroId, ct) is { } refusal) return refusal;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await access.LockAsync(retroId, exclusive: false, ct) is not { } retro) return Results.NotFound();
        var own = db.RetroComments.Where(x => x.Id == commentId && x.RetroId == retro.Id && x.AuthorId == user.UserId);
        if (!await own.AnyAsync(ct)) return Results.NotFound();
        if (PhaseRefusal(retro) is { } wrong) return wrong;

        await own.ExecuteDeleteAsync(ct);
        await RetroEndpoints.CommitCardWriteAsync(db, transaction, retro, ct);
        return Results.Ok(await board.DiscussionAsync(retro, user.UserId, ct));
    }

    /// <summary>
    /// Puts the caller's reaction on a group or an ungrouped card, or takes it back, while
    /// discussing. No version: like a vote, the request says the result it wants, so sending the
    /// state it is already in changes nothing and pushes nothing.
    /// </summary>
    private static async Task<IResult> SetReaction(Guid retroId, HttpContext http, SetRetroReactionRequest request, WorkItemsDbContext db,
        RetroAccess access, RetroReadModel board, ICurrentUser user, CancellationToken ct)
    {
        if (await access.ParticipationRefusalAsync(http, retroId, ct) is { } refusal) return refusal;
        if (request.Emoji is not { } emoji || !CommentReaction.AllowedEmoji.Contains(emoji))
            return RetroEndpoints.Invalid("emoji", $"Choose {string.Join(", ", CommentReaction.AllowedEmoji)}.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (await access.LockAsync(retroId, exclusive: false, ct) is not { } retro) return Results.NotFound();
        if (PhaseRefusal(retro) is { } wrong) return wrong;
        if (await TargetRefusalAsync(db, retro, request.CardId, request.GroupId, ct) is { } target) return target;

        var userId = user.UserId!;
        // Inserted with a random (v4) id, never the time-ordered default: it would say when someone
        // reacted. Never through the change tracker, so two identical reactions racing are one row.
        int changed;
        if (!request.Reacted)
            changed = await db.RetroReactions.Where(x => x.RetroId == retro.Id && x.UserId == userId && x.Emoji == emoji
                && (request.CardId != null ? x.CardId == request.CardId : x.GroupId == request.GroupId)).ExecuteDeleteAsync(ct);
        else if (request.CardId is { } card)
            changed = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO work.retro_reactions (id, organization_id, retro_id, card_id, user_id, emoji)
                VALUES (gen_random_uuid(), {retro.OrganizationId}, {retro.Id}, {card}, {userId}, {emoji})
                ON CONFLICT (organization_id, retro_id, card_id, user_id, emoji) WHERE card_id IS NOT NULL DO NOTHING
                """, ct);
        else
            changed = await db.Database.ExecuteSqlAsync($"""
                INSERT INTO work.retro_reactions (id, organization_id, retro_id, group_id, user_id, emoji)
                VALUES (gen_random_uuid(), {retro.OrganizationId}, {retro.Id}, {request.GroupId}, {userId}, {emoji})
                ON CONFLICT (organization_id, retro_id, group_id, user_id, emoji) WHERE group_id IS NOT NULL DO NOTHING
                """, ct);

        if (changed == 0) await transaction.RollbackAsync(ct);
        else await RetroEndpoints.CommitCardWriteAsync(db, transaction, retro, ct);
        return Results.Ok(await board.DiscussionAsync(retro, userId, ct));
    }

    /// <summary>409 <c>retro-done</c> once the retro is done, 409 <c>retro-phase</c> before Discuss.</summary>
    private static IResult? PhaseRefusal(Retro retro) =>
        RetroAccess.PhaseRefusal(retro, retro.Phase == RetroPhase.Discuss, "Comments and reactions are added while discussing.");

    /// <summary>
    /// 422 unless exactly one of the two is set and names what the discussion lists: an
    /// ungrouped card or a group of this retro. The database checks the same
    /// (<c>work.check_retro_discussion()</c>); this is for the message.
    /// </summary>
    private static async Task<IResult?> TargetRefusalAsync(WorkItemsDbContext db, Retro retro, Guid? cardId, Guid? groupId, CancellationToken ct)
    {
        if ((cardId is null) == (groupId is null)) return RetroEndpoints.Invalid("cardId", "Discuss exactly one card or one group.");
        if (cardId is { } card)
        {
            var found = await db.RetroCards.AsNoTracking().Where(x => x.Id == card && x.RetroId == retro.Id)
                .Select(x => new { x.GroupId }).FirstOrDefaultAsync(ct);
            if (found is null) return RetroEndpoints.Invalid("cardId", "The card must be one of this retrospective's cards.");
            return found.GroupId is null ? null : RetroEndpoints.Invalid("cardId", "This card is in a group: discuss the group.");
        }
        return await db.RetroGroups.AnyAsync(x => x.Id == groupId && x.RetroId == retro.Id, ct)
            ? null
            : RetroEndpoints.Invalid("groupId", "The group must be one of this retrospective's groups.");
    }
}
