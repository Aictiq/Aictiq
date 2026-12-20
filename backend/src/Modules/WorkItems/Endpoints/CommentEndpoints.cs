using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Paging;
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.WorkItems.Endpoints;

public sealed record CommentAuthorView(string Id, string DisplayName, string? AvatarKey, bool IsAgent);
public sealed record CommentReactionView(string Emoji, int Count, bool ReactedByMe, IReadOnlyList<CommentAuthorView> Users);
public sealed record CommentRevisionView(Guid Id, string BodyMarkdown, string BodyHtml, string EditedBy, DateTimeOffset EditedAt);
public sealed record CommentView(Guid Id, CommentAuthorView Author, string BodyMarkdown, string BodyHtml,
    DateTimeOffset CreatedAt, DateTimeOffset? EditedAt, DateTimeOffset? DeletedAt,
    IReadOnlyList<string> Mentions, IReadOnlyList<CommentReactionView> Reactions,
    IReadOnlyList<CommentRevisionView> Revisions, Guid? ParentCommentId = null, bool CanReact = false,
    IReadOnlyList<string>? AmbiguousMentions = null, IReadOnlyList<string>? AttachmentWarnings = null);
/// <param name="ParentCommentId">The comment being answered. A reply to a reply joins the
/// same thread, under its first comment.</param>
public sealed record CreateCommentRequest(string? BodyMarkdown, Guid? ParentCommentId = null);
public sealed record UpdateCommentRequest(string? BodyMarkdown);
public sealed record ReactToCommentRequest(string? Emoji);

public static class CommentEndpoints
{
    // Letters in any script: a mention of @IvanaKovačević must not stop at the "č".
    private static readonly Regex Mention = new(@"(?<![\w@])@(?<name>[\p{L}\p{N}][\p{L}\p{N}-]{0,63})", RegexOptions.Compiled);
    private static readonly Regex NotMentionable = new(@"[^\p{L}\p{N}-]+", RegexOptions.Compiled);
    // "@AnaKovač-5d7f9d82": a name and the first hex digits of the person's id, for namesakes.
    private static readonly Regex IdSuffix = new(@"^(?<name>.+)-(?<id>[0-9a-fA-F]{8})$", RegexOptions.Compiled);

    public static IEndpointRouteBuilder MapCommentEndpoints(this IEndpointRouteBuilder api)
    {
        var comments = api.MapGroup("/orgs/{orgSlug}/items/{itemKey}/comments").WithTags("Comments").RequireAuthorization();
        comments.MapGet("/", List).Produces<PagedResult<CommentView>>().RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Read);
        comments.MapPost("/", Create).Produces<CommentView>(StatusCodes.Status201Created).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Write);
        comments.MapPatch("/{commentId:guid}", Edit).Produces<CommentView>().RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Write);
        comments.MapDelete("/{commentId:guid}", Delete).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Write);
        comments.MapPut("/{commentId:guid}/reactions", React).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Write);
        comments.MapDelete("/{commentId:guid}/reactions/{emoji}", Unreact).RequireOrgRole(OrgRole.Guest).RequireScope(Scopes.Write);
        return api;
    }

    private static async Task<IResult> List(string itemKey, WorkItemsDbContext db, IProjectAccess access,
        ICurrentUser user, IUserDirectory directory, int page = 1, int pageSize = 50, string? order = null, CancellationToken ct = default)
    {
        // Oldest first unless asked otherwise: the item page reads newest first, so its first
        // page is the latest conversation rather than the start of it.
        var newestFirst = order?.Trim().ToLowerInvariant() switch
        {
            null or "" or "asc" => false,
            "desc" => true,
            _ => (bool?)null,
        };
        if (newestFirst is null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["order"] = ["order must be asc or desc."] });
        var item = await WorkItemEndpoints.FindVisible(db, access, user, itemKey, ct);
        if (item is null) return Results.NotFound();
        var take = Math.Clamp(pageSize == 0 ? 50 : pageSize, 1, 100);
        var onItem = db.Comments.AsNoTracking().Where(x => x.ItemId == item.Id);
        var hidden = await FactoryVisibility.HiddenAgentsAsync(access, directory, user.UserId!, item.OrganizationId, onItem, ct);
        var visible = onItem.WithoutFactory(db, hidden);
        var query = newestFirst.Value
            ? visible.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
            : visible.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id);
        var total = await query.CountAsync(ct);
        var comments = await query.Skip(Math.Max(0, page - 1) * take).Take(take).ToListAsync(ct);
        var canReact = ScopeRequirements.IsSatisfiedBy(user.Scopes, Scopes.Write) && await ArchivedAsync(access, item, ct) is null;
        return Results.Ok(new PagedResult<CommentView>(await ViewsAsync(db, directory, user.UserId!, comments, ct, canReact), Math.Max(page, 1), take, total));
    }

    private static async Task<IResult> Create(string orgSlug, string itemKey, CreateCommentRequest request, WorkItemsDbContext db,
        IProjectAccess access, ICurrentUser user, IUserDirectory directory, ICurrentTenant tenant, TimeProvider clock,
        ILinkedUploads linkedUploads, CancellationToken ct)
    {
        var item = await WorkItemEndpoints.FindVisible(db, access, user, itemKey, ct);
        if (item is null) return Results.NotFound();
        if (await ArchivedAsync(access, item, ct) is { } archived) return archived;
        if (Validate(request.BodyMarkdown) is { } invalid) return invalid;
        Comment? thread = null;
        if (request.ParentCommentId is { } parentId)
        {
            var parent = await db.Comments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == parentId && x.ItemId == item.Id, ct);
            if (parent is null || await FactoryVisibility.HiddenAsync(access, directory, db, user.UserId!, parent, ct))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["parentCommentId"] = ["The comment being replied to is not on this item."] });
            thread = parent.ParentCommentId is { } rootId
                ? await db.Comments.AsNoTracking().FirstAsync(x => x.Id == rootId, ct)
                : parent;
            if (thread.DeletedAt is not null)
                return Results.Problem("A deleted comment's thread cannot be replied to.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);
        }
        var markdown = request.BodyMarkdown!.Trim();
        var uploads = await linkedUploads.CheckAsync(item.ProjectId, user.UserId!, markdown, null, ct);
        if (uploads.Refusal("bodyMarkdown") is { } refused) return refused;
        var (mentions, ambiguous) = await ResolveMentionsAsync(markdown, item, user.UserId!, access, directory, ct);
        var now = clock.GetUtcNow();
        var comment = new Comment { OrganizationId = tenant.OrganizationId!.Value, ItemId = item.Id, ParentCommentId = thread?.Id, AuthorId = user.UserId!, BodyMarkdown = markdown, BodyHtml = WorkItemEndpoints.Render(markdown), MentionedUserIds = mentions.ToArray(), CreatedAt = now };
        comment.Added(item, mentions, thread, now);
        db.Comments.Add(comment);
        await ItemWatcherRules.AddAsync(db, item, user.UserId, ItemWatchReason.Commenter, now, ct);
        foreach (var mentionedUserId in mentions)
            await ItemWatcherRules.AddAsync(db, item, mentionedUserId, ItemWatchReason.Mentioned, now, ct);
        await db.SaveChangesAsync(ct);
        var warnings = await linkedUploads.CommitAsync(uploads, user.UserId!, new LinkedUploadOwner(CommentId: comment.Id), ct);
        return Results.Created($"/api/v1/orgs/{orgSlug}/items/{item.Key}/comments/{comment.Id}", (await ViewsAsync(db, directory, user.UserId!, [comment], ct))[0]
            with { AmbiguousMentions = ambiguous, AttachmentWarnings = warnings.Count > 0 ? warnings : null });
    }

    private static async Task<IResult> Edit(string itemKey, Guid commentId, UpdateCommentRequest request,
        WorkItemsDbContext db, IProjectAccess access, ICurrentUser user, IUserDirectory directory, TimeProvider clock,
        IRealtimePublisher realtime, ILinkedUploads linkedUploads, CancellationToken ct)
    {
        var item = await WorkItemEndpoints.FindVisible(db, access, user, itemKey, ct);
        if (item is null) return Results.NotFound();
        if (await ArchivedAsync(access, item, ct) is { } archived) return archived;
        var comment = await db.Comments.FirstOrDefaultAsync(x => x.Id == commentId && x.ItemId == item.Id, ct);
        if (comment is null || await FactoryVisibility.HiddenAsync(access, directory, db, user.UserId!, comment, ct)) return Results.NotFound();
        if (comment.AuthorId != user.UserId) return Results.Forbid();
        if (comment.DeletedAt is not null) return Results.Problem("A deleted comment cannot be edited.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);
        if (Validate(request.BodyMarkdown) is { } invalid) return invalid;
        var markdown = request.BodyMarkdown!.Trim();
        // Also when the text is unchanged: saving it again is how a comment whose upload was
        // never attached gets it attached, before the sweeper takes it.
        var uploads = await linkedUploads.CheckAsync(item.ProjectId, user.UserId!, markdown, comment.BodyMarkdown, ct);
        if (uploads.Refusal("bodyMarkdown") is { } refused) return refused;
        IReadOnlyList<string> ambiguous = [];
        if (markdown != comment.BodyMarkdown)
        {
            var now = clock.GetUtcNow();
            db.CommentRevisions.Add(new CommentRevision { CommentId = comment.Id, BodyMarkdown = comment.BodyMarkdown, BodyHtml = comment.BodyHtml, EditedBy = user.UserId!, EditedAt = now });
            comment.BodyMarkdown = markdown; comment.BodyHtml = WorkItemEndpoints.Render(markdown);
            (var mentions, ambiguous) = await ResolveMentionsAsync(markdown, item, user.UserId!, access, directory, ct);
            var added = mentions.Except(comment.MentionedUserIds, StringComparer.Ordinal).ToArray();
            comment.MentionedUserIds = mentions.ToArray();
            var thread = added.Length > 0 && comment.ParentCommentId is { } rootId
                ? await db.Comments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == rootId, ct)
                : null;
            comment.Mentioned(item, added, thread, now);
            foreach (var mentionedUserId in mentions)
                await ItemWatcherRules.AddAsync(db, item, mentionedUserId, ItemWatchReason.Mentioned, now, ct);
            comment.EditedAt = now;
            await db.SaveChangesAsync(ct);
            await CommentChangedAsync(realtime, item, commentId, ct);
        }
        var warnings = await linkedUploads.CommitAsync(uploads, user.UserId!, new LinkedUploadOwner(CommentId: comment.Id), ct);
        return Results.Ok((await ViewsAsync(db, directory, user.UserId!, [comment], ct))[0]
            with { AmbiguousMentions = ambiguous, AttachmentWarnings = warnings.Count > 0 ? warnings : null });
    }

    private static async Task<IResult> Delete(string itemKey, Guid commentId, WorkItemsDbContext db, IProjectAccess access,
        ICurrentUser user, IUserDirectory directory, TimeProvider clock, IRealtimePublisher realtime, CancellationToken ct)
    {
        var item = await WorkItemEndpoints.FindVisible(db, access, user, itemKey, ct);
        if (item is null) return Results.NotFound();
        if (await ArchivedAsync(access, item, ct) is { } archived) return archived;
        var visible = await db.Comments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == commentId && x.ItemId == item.Id, ct);
        if (visible is null || await FactoryVisibility.HiddenAsync(access, directory, db, user.UserId!, visible, ct)) return Results.NotFound();
        if (visible.AuthorId != user.UserId) return Results.Forbid();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var comment = await LockCommentAsync(db, item, commentId, ct);
        if (comment is null) return Results.NotFound();
        var changed = comment.DeletedAt is null;
        if (changed)
        {
            comment.DeletedAt = clock.GetUtcNow();
            await db.CommentReactions.Where(x => x.CommentId == commentId).ExecuteDeleteAsync(ct);
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
        if (changed) await CommentChangedAsync(realtime, item, commentId, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> React(string itemKey, Guid commentId, ReactToCommentRequest request, WorkItemsDbContext db,
        IProjectAccess access, ICurrentUser user, IUserDirectory directory, ICurrentTenant tenant, TimeProvider clock,
        IRealtimePublisher realtime, CancellationToken ct)
    {
        var item = await WorkItemEndpoints.FindVisible(db, access, user, itemKey, ct);
        if (item is null) return Results.NotFound();
        if (await ArchivedAsync(access, item, ct) is { } archived) return archived;
        if (request.Emoji is null || !CommentReaction.AllowedEmoji.Contains(request.Emoji)) return InvalidEmoji();
        var visible = await db.Comments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == commentId && x.ItemId == item.Id, ct);
        if (visible is null || await FactoryVisibility.HiddenAsync(access, directory, db, user.UserId!, visible, ct)) return Results.NotFound();
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var comment = await LockCommentAsync(db, item, commentId, ct);
            if (comment is null) return Results.NotFound();
            if (comment.DeletedAt is not null) return DeletedComment();
            var reaction = await db.CommentReactions.FirstOrDefaultAsync(x => x.CommentId == commentId && x.UserId == user.UserId && x.Emoji == request.Emoji, ct);
            if (reaction is { RemovedAt: null }) return Results.NoContent();
            var now = clock.GetUtcNow();
            if (reaction is null)
            {
                reaction = new CommentReaction { OrganizationId = tenant.OrganizationId!.Value, CommentId = commentId, UserId = user.UserId!, Emoji = request.Emoji!, CreatedAt = now };
                reaction.Added(comment, item, now);
                db.CommentReactions.Add(reaction);
            }
            else reaction.RemovedAt = null;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        await ReactionsChangedAsync(realtime, item, commentId, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Unreact(string itemKey, Guid commentId, string emoji, WorkItemsDbContext db,
        IProjectAccess access, ICurrentUser user, IUserDirectory directory, TimeProvider clock, IRealtimePublisher realtime, CancellationToken ct)
    {
        var item = await WorkItemEndpoints.FindVisible(db, access, user, itemKey, ct);
        if (item is null) return Results.NotFound();
        if (await ArchivedAsync(access, item, ct) is { } archived) return archived;
        if (!CommentReaction.AllowedEmoji.Contains(emoji)) return InvalidEmoji();
        var visible = await db.Comments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == commentId && x.ItemId == item.Id, ct);
        if (visible is null || await FactoryVisibility.HiddenAsync(access, directory, db, user.UserId!, visible, ct)) return Results.NotFound();
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var comment = await LockCommentAsync(db, item, commentId, ct);
            if (comment is null) return Results.NotFound();
            if (comment.DeletedAt is not null) return DeletedComment();
            var reaction = await db.CommentReactions.FirstOrDefaultAsync(x => x.CommentId == commentId && x.UserId == user.UserId && x.Emoji == emoji, ct);
            if (reaction is null || reaction.RemovedAt is not null) return Results.NoContent();
            reaction.RemovedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        await ReactionsChangedAsync(realtime, item, commentId, ct);
        return Results.NoContent();
    }

    // One lock also coordinates soft deletion, so a concurrent add cannot leave reactions
    // on a tombstone. The normal tenant filter still applies to this composed query.
    private static Task<Comment?> LockCommentAsync(WorkItemsDbContext db, WorkItem item, Guid commentId, CancellationToken ct) =>
        db.Comments.FromSql($"SELECT * FROM work.comments WHERE id = {commentId} AND item_id = {item.Id} AND organization_id = {item.OrganizationId} FOR UPDATE")
            .FirstOrDefaultAsync(ct);

    private static Task ReactionsChangedAsync(IRealtimePublisher realtime, WorkItem item, Guid commentId, CancellationToken ct) =>
        realtime.PublishAsync(item.ProjectId, "comment.reactions.changed", new { itemKey = item.Key, commentId }, ct);

    private static Task CommentChangedAsync(IRealtimePublisher realtime, WorkItem item, Guid commentId, CancellationToken ct) =>
        realtime.PublishAsync(item.ProjectId, "comment.changed", new { itemId = item.Id, itemKey = item.Key, commentId }, ct);

    private static IResult InvalidEmoji() => Results.ValidationProblem(new Dictionary<string, string[]> { ["emoji"] = ["Choose 👍, 👎, ❤️, 🎉, 👀 or ✅."] });
    private static IResult DeletedComment() => Results.Problem("A deleted comment cannot be reacted to.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);

    private static IResult? Validate(string? markdown) => string.IsNullOrWhiteSpace(markdown) || markdown.Trim().Length > 20_000
        ? Results.ValidationProblem(new Dictionary<string, string[]> { ["bodyMarkdown"] = ["Comment text of 1-20,000 characters is required."] }) : null;

    private static async Task<IResult?> ArchivedAsync(IProjectAccess access, WorkItem item, CancellationToken ct)
    {
        var project = await access.FindProjectAsync(item.OrganizationId, item.ProjectKey, ct);
        return project is { IsArchived: true }
            ? Results.Problem(title: "This project is archived.", detail: $"{project.Key} is read-only until it is un-archived.", type: ProblemTypes.ProjectArchived, statusCode: StatusCodes.Status409Conflict)
            : null;
    }

    /// <summary>
    /// The project members <paramref name="markdown"/> tags, and the tokens that fit more than
    /// one of them. Those are kept out of the mentions but returned, so the author learns that
    /// nobody was told instead of waiting for an answer that never comes. Agents count only
    /// when the author may operate the factory: anyone else's agent mention could not ask it
    /// anything, and recording it would hide the author's own comment from them
    /// (<see cref="FactoryVisibility"/>). The author is never a candidate, so a second account
    /// under the same name does not make their tag of the other one ambiguous.
    /// </summary>
    private static async Task<(IReadOnlyList<string> Mentions, IReadOnlyList<string> Ambiguous)> ResolveMentionsAsync(
        string markdown, WorkItem item, string authorId, IProjectAccess access, IUserDirectory directory, CancellationToken ct)
    {
        var tokens = Mention.Matches(markdown).Select(x => x.Groups["name"].Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (tokens.Length == 0) return ([], []);
        var people = (await directory.GetAsync(await access.ListProjectMemberIdsAsync(item.ProjectId, ct), ct)).Values
            .Where(x => x.Id != authorId).ToArray();
        if (!await access.CanOperateFactoryAsync(authorId, item.OrganizationId, ct))
            people = people.Where(x => !x.IsAgent).ToArray();
        var matched = new HashSet<string>(StringComparer.Ordinal);
        var ambiguous = new List<string>();
        foreach (var token in tokens)
        {
            // The whole name first: "@Ana" is Ana when there is one, even beside an Ana Horvat.
            var candidates = Fitting(person => MatchesMention(MentionToken(person.DisplayName), token));
            if (candidates.Length == 0)
                candidates = Fitting(person => MatchesMention(FirstNameToken(person.DisplayName), token));
            if (candidates.Length == 0 && IdSuffix.Match(token) is { Success: true } suffixed)
                candidates = Fitting(person => MatchesMention(MentionToken(person.DisplayName), suffixed.Groups["name"].Value)
                    && IdStartsWith(person.Id, suffixed.Groups["id"].Value));
            if (candidates.Length == 1) matched.Add(candidates[0]);
            else if (candidates.Length > 1) ambiguous.Add(token);
        }
        return (matched.Order(StringComparer.Ordinal).ToArray(), ambiguous);

        string[] Fitting(Func<UserSummary, bool> fits) => people.Where(fits).Select(person => person.Id).Distinct().ToArray();
    }

    /// <summary>
    /// A token names someone by their whole display name with everything but letters, digits
    /// and hyphens dropped (the picker writes "@AnaKovač" for "Ana Kovač"), or by their first
    /// name alone. When two people share a name the picker adds the start of the chosen one's
    /// id, "@AnaKovač-5d7f9d82", which <see cref="IdSuffix"/> reads. A token that still fits
    /// more than one person is reported back to the author, never guessed at.
    /// </summary>
    private static string MentionToken(string displayName) => NotMentionable.Replace(displayName, "");

    private static string FirstNameToken(string displayName) =>
        MentionToken(displayName.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "");

    private static bool IdStartsWith(string id, string prefix) =>
        id.Replace("-", "", StringComparison.Ordinal).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    private static bool MatchesMention(string candidate, string token) =>
        candidate.Length > 0 && string.Equals(candidate, token, StringComparison.OrdinalIgnoreCase);

    private static async Task<List<CommentView>> ViewsAsync(WorkItemsDbContext db, IUserDirectory directory, string currentUserId, IReadOnlyList<Comment> comments, CancellationToken ct, bool canReact = true)
    {
        if (comments.Count == 0) return [];
        var ids = comments.Select(x => x.Id).ToArray();
        var reactions = await db.CommentReactions.AsNoTracking().Where(x => ids.Contains(x.CommentId) && x.RemovedAt == null).ToListAsync(ct);
        var authors = await directory.GetAsync(comments.Select(x => x.AuthorId).Concat(reactions.Select(x => x.UserId)).Distinct().ToArray(), ct);
        CommentAuthorView Person(string id) => authors.TryGetValue(id, out var person)
            ? new(person.Id, person.DisplayName, person.AvatarKey, person.IsAgent)
            : new(id, "Unknown user", null, false);
        var revisions = await db.CommentRevisions.AsNoTracking().Where(x => ids.Contains(x.CommentId)).OrderBy(x => x.EditedAt).ToListAsync(ct);
        return comments.Select(comment =>
        {
            var author = authors.TryGetValue(comment.AuthorId, out var summary) ? summary : new UserSummary(comment.AuthorId, "Unknown user", null, false);
            var grouped = reactions.Where(x => x.CommentId == comment.Id).GroupBy(x => x.Emoji).OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => new CommentReactionView(x.Key, x.Count(), x.Any(y => y.UserId == currentUserId), x.Select(y => Person(y.UserId)).OrderBy(y => y.DisplayName).ToArray())).ToArray();
            var history = revisions.Where(x => x.CommentId == comment.Id).Select(x => new CommentRevisionView(x.Id, x.BodyMarkdown, x.BodyHtml, x.EditedBy, x.EditedAt)).ToArray();
            return comment.DeletedAt is null
                ? new CommentView(comment.Id, new CommentAuthorView(author.Id, author.DisplayName, author.AvatarKey, author.IsAgent), comment.BodyMarkdown, comment.BodyHtml, comment.CreatedAt, comment.EditedAt, null, comment.MentionedUserIds, grouped, history, comment.ParentCommentId, canReact)
                : new CommentView(comment.Id, new CommentAuthorView(author.Id, author.DisplayName, author.AvatarKey, author.IsAgent), "", "", comment.CreatedAt, comment.EditedAt, comment.DeletedAt, [], [], history, comment.ParentCommentId);
        }).ToList();
    }
}
