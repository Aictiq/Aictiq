using System.ComponentModel;
using System.Text.Json.Serialization;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.WorkItems.Access;
using Aictiq.Modules.WorkItems.Contracts;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Mcp;
using Aictiq.SharedKernel.Outbox;
using Aictiq.SharedKernel.Tenancy;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Aictiq.Modules.WorkItems.Mcp;

public sealed record McpItem(string Key, string Title, WorkItemType Type, string State, uint Version,
    string? AssigneeId, string? ClaimedBy, DateTimeOffset? ClaimHeartbeatAt, decimal? RemainingHours);

public sealed record McpCreatedItem(string Key, uint Version, string Type,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ParentKey)
{
    /// <summary>Chat files copied onto the new item; absent when none were asked for.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<ChatAttachmentCopies.Copied>? Attachments { get; init; }
    /// <summary>Asked-for files the item did not get, each with why. The item exists regardless.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<ChatAttachmentCopies.Failed>? AttachmentFailures { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Warning { get; init; }
}

/// <summary>
/// Agent-facing work-item operations.  They deliberately use the same contexts and tenant
/// filter as HTTP endpoints, so a PAT cannot use MCP to reach a different organization.
///
/// Within the organization the rules are the REST rules, not weaker ones: a project is
/// addressed through <see cref="IProjectAccess"/> so a private project the agent is not on
/// is "not found", a write needs the project Member role and an un-archived project, and
/// an assignee has to be someone who can see the project. The tenant filter alone would
/// let any member of the organization read and write any project in it.
/// </summary>
[McpServerToolType]
public sealed class WorkItemMcpTools(WorkItemsDbContext db, ICurrentTenant tenant, ICurrentUser user,
    IProjectAccess access, TenancyDbContext tenancy, IWikiPageAccess pages, IUserDirectory directory, IBlobStorage storage, TimeProvider clock, IConfiguration configuration,
    IPlanLimits planLimits, IOptions<AttachmentsOptions> attachmentOptions, IProjectChatGrants chatGrants, BoardMoveService moves,
    ILinkedUploads linkedUploads, IOrganizationBillingState billing)
{
    private const int MaxMcpTextAttachmentBytes = 64 * 1024;
    private const int MaxCommentAttachments = 20;
    [McpServerTool(Name = "search_items", ReadOnly = true)]
    [Description("Searches work items in a project. Filter uses Aictiq's normal item-filter grammar.")]
    public async Task<IReadOnlyList<McpItem>> SearchItems(string project, string? filter = null, string? q = null, int limit = 25, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 200) throw new McpException("limit must be between 1 and 200.");
        // A bad filter is an error the agent can act on, not an empty result it would read as
        // "nothing matches". Filtering and searching happen before the limit, never after it:
        // filtering the first page would miss every match beyond it.
        var parsed = ItemFilter.Parse(filter); if (parsed.Error is not null) throw new McpException(parsed.Error);
        var visible = await ProjectAsync(project, write: false, cancellationToken); if (visible is null) return [];
        var (query, error) = await ItemQueries.ApplyFilterAsync(db.Items.AsNoTracking().Where(x => x.ProjectId == visible.Id), parsed, visible.Id, db, directory, user.UserId, cancellationToken);
        if (error is not null) throw new McpException(error);
        query = await ItemQueries.ApplySearchAsync(query, q, visible.Id, db, cancellationToken);
        var rows = await query.OrderBy(x => x.Rank).ThenBy(x => x.Number).Take(limit).ToListAsync(cancellationToken);
        return await Views(rows, cancellationToken);
    }

    /// <summary>
    /// The first call an agent makes after <c>whoami</c>: what could I pick up right now.
    ///
    /// "Ready" is unfinished work that nobody else holds and that is either unassigned or
    /// already mine - an agent resuming after a restart must find its own items, not an
    /// empty list. Blocked items are excluded: an agent that claims one is stuck by
    /// definition, and would then have to work that out from the relations itself.
    /// Sprint first, then rank: the team's own ordering is the answer to "what next".
    /// </summary>
    [McpServerTool(Name = "list_ready_work", ReadOnly = true)]
    [Description("Work in this project that is ready to pick up: unfinished, unblocked, unclaimed by anyone else, and either unassigned or assigned to you. Sprint work first, then backlog rank.")]
    public async Task<IReadOnlyList<McpItem>> ListReadyWork(string project, Guid? team = null, CancellationToken cancellationToken = default)
    {
        var me = user.UserId;
        var visible = await ProjectAsync(project, write: false, cancellationToken); if (visible is null) return [];
        var rows = await db.Items.AsNoTracking()
            .Where(x => x.ProjectId == visible.Id
                && (team == null || x.TeamId == team)
                && (x.AssigneeId == null || x.AssigneeId == me)
                && (x.ClaimedBy == null || x.ClaimedBy == me)
                && db.WorkflowStates.Any(s => s.Id == x.StateId
                    && (s.Category == WorkflowStateCategory.Proposed || s.Category == WorkflowStateCategory.Active))
                && !db.ItemRelations.Any(r => r.TargetId == x.Id && r.Kind == ItemRelationKind.Blocks))
            .OrderByDescending(x => x.SprintId != null).ThenBy(x => x.Rank).ThenByDescending(x => x.Priority)
            .Take(100)
            .ToListAsync(cancellationToken);
        return await Views(rows, cancellationToken);
    }

    [McpServerTool(Name = "get_item", ReadOnly = true)]
    public async Task<object?> GetItem(string key, string? range = null, CancellationToken cancellationToken = default)
    {
        var item = await Visible(key, cancellationToken); if (item is null) throw new McpAnswerException($"item '{key}' not found or no access");
        var board = item.TeamId is { } teamId
            ? await db.Boards.AsNoTracking().FirstOrDefaultAsync(x => x.TeamId == teamId && x.Kind == BoardKind.Kanban, cancellationToken)
            : null;
        var column = board is null ? null : BoardEndpoints.ColumnFor(item, board)?.Name;
        var chain = new List<string>();
        for (var parent = item.ParentId; parent is { } id && chain.Count < 10;)
        { var row = await db.Items.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, cancellationToken); if (row is null) break; chain.Add(row.Key); parent = row.ParentId; }
        var visibleComments = await VisibleCommentsAsync(item, cancellationToken);
        var comments = await visibleComments.Where(x => x.DeletedAt == null).OrderBy(x => x.CreatedAt).Take(200).Select(x => new { x.AuthorId, x.BodyMarkdown, x.CreatedAt }).ToListAsync(cancellationToken);
        var links = await db.ItemLinks.AsNoTracking().Where(x => x.ItemId == item.Id).Take(200).Select(x => new { x.Kind, x.Url, x.Title }).ToListAsync(cancellationToken);
        var attachments = await db.Attachments.AsNoTracking()
            .Where(x => x.Status == AttachmentStatus.Committed &&
                (x.ItemId == item.Id || x.CommentId != null && visibleComments.Any(comment => comment.Id == x.CommentId && comment.DeletedAt == null)))
            .OrderBy(x => x.CreatedAt)
            .Select(x => new { x.Id, x.FileName, x.ContentType, x.SizeBytes, x.CommentId })
            .ToListAsync(cancellationToken);
        var (start, length) = ParseRange(range); var body = item.DescriptionMarkdown;
        start = Math.Min(start, body.Length); var take = Math.Min(length ?? 20_000, body.Length - start);
        var truncated = start + take < body.Length;
        return new
        {
            contentStart = McpContentBoundary.Begin,
            item.Key, item.Title, descriptionMarkdown = body.Substring(start, take), truncated,
            range = truncated ? $"{start + take}:20000" : null,
            item.Version, column, parentChain = chain, comments, links, attachments,
            contentEnd = McpContentBoundary.End
        };
    }

    [McpServerTool(Name = "get_attachment", ReadOnly = true)]
    [Description("Returns an image attachment as image content, a small text attachment as text, or download instructions for other files.")]
    public async Task<CallToolResult> GetAttachment(Guid id, CancellationToken cancellationToken = default)
    {
        var attachment = await db.Attachments.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == id && x.Status == AttachmentStatus.Committed, cancellationToken);
        if (attachment is null || await access.GetProjectRoleAsync(user.UserId!, attachment.ProjectId, cancellationToken) is not { } role ||
            !role.Satisfies(ProjectRole.Guest))
            throw new McpAnswerException("attachment not found or no access");
        // A page attachment is part of that page. Project membership alone must not turn an
        // opaque attachment id into a bypass for a restricted wiki subtree; this mirrors the
        // HTTP download endpoint rather than giving MCP a broader read surface.
        if (attachment.WikiPageId is { } pageId && !await pages.CanReadAsync(pageId, attachment.ProjectId, user.UserId!, cancellationToken))
            throw new McpAnswerException("attachment not found or no access");
        if (!await ChatAttachmentAccess.CanReadAsync(attachment, user, chatGrants, cancellationToken))
            throw new McpAnswerException("attachment not found or no access");

        var blob = await storage.OpenReadAsync(attachment.ObjectKey, cancellationToken);
        if (blob is null) throw new McpAnswerException("attachment not found or no access");
        await using (blob.Content)
        {
            if (AttachmentImages.IsImage(attachment.ContentType))
            {
                using var bytes = new MemoryStream();
                await blob.Content.CopyToAsync(bytes, cancellationToken);
                return new CallToolResult { Content = [ImageContentBlock.FromBytes(bytes.ToArray(), attachment.ContentType)] };
            }

            if (attachment.ContentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) && attachment.SizeBytes <= MaxMcpTextAttachmentBytes)
            {
                using var reader = new StreamReader(blob.Content, detectEncodingFromByteOrderMarks: true, leaveOpen: false);
                var text = await reader.ReadToEndAsync(cancellationToken);
                return new CallToolResult { Content = [new TextContentBlock { Text = text }] };
            }
        }
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = $"{attachment.FileName} ({attachment.ContentType}, {attachment.SizeBytes} bytes). Download it with `aictiq attachment get {attachment.Id}`." }]
        };
    }

    [McpServerTool(Name = "claim_item")]
    public async Task<object?> ClaimItem(string key, uint version, CancellationToken cancellationToken = default)
    {
        var item = await WritableAsync(key, cancellationToken);
        var state = await db.WorkflowStates.Where(s => s.Category == WorkflowStateCategory.Active && db.Workflows.Any(w => w.Id == s.WorkflowId && w.ProjectId == item.ProjectId)).OrderBy(s => s.Position).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(cancellationToken);
        if (state is null) return new { conflict = "No Active workflow state exists." };
        var now = clock.GetUtcNow(); var stale = TimeSpan.FromMinutes(Math.Max(1, configuration.GetValue("Claims:StaleAfterMinutes", 30)));
        var updated = await db.Database.ExecuteSqlAsync($"""UPDATE work.items SET claimed_by = {user.UserId!}, claimed_at = {now}, claim_heartbeat_at = {now}, assignee_id = {user.UserId!}, state_id = {state.Value}, updated_at = {now} WHERE id = {item.Id} AND xmin::text::bigint = {(long)version} AND (claimed_by IS NULL OR claim_heartbeat_at < {now - stale})""", cancellationToken);
        return updated == 1 ? new { claimed = true } : new { conflict = "already-claimed" };
    }

    [McpServerTool(Name = "release_item")]
    public async Task<bool> ReleaseItem(string key, CancellationToken cancellationToken = default)
    { var item = await TryWritableAsync(key, cancellationToken); if (item is null || item.ClaimedBy != user.UserId) return false; item.ClaimedBy = null; item.ClaimedAt = null; item.ClaimHeartbeatAt = null; item.UpdatedAt = clock.GetUtcNow(); await db.SaveChangesAsync(cancellationToken); return true; }

    [McpServerTool(Name = "heartbeat")]
    public async Task<bool> Heartbeat(string key, CancellationToken cancellationToken = default)
    { var item = await TryWritableAsync(key, cancellationToken); if (item is null || item.ClaimedBy != user.UserId) return false; item.ClaimHeartbeatAt = clock.GetUtcNow(); item.UpdatedAt = item.ClaimHeartbeatAt.Value; await db.SaveChangesAsync(cancellationToken); return true; }

    /// <summary>
    /// An agent cannot stream image bytes through a tool call, so files arrive the way a
    /// person's do: uploaded as pending attachments (<c>aictiq attachment upload</c>), then
    /// committed here to the new comment through the same commit as the REST endpoint - the
    /// same project role, size, type and storage-allowance rules. The ids are checked before
    /// the comment exists, so a wrong id does not leave a comment with a broken image. Uploads
    /// the body links to without naming them in <c>attachmentIds</c> are committed too
    /// (<see cref="ILinkedUploads"/>), since an agent that forgets the ids otherwise posts
    /// images that break an hour later.
    /// </summary>
    [McpServerTool(Name = "add_comment")]
    [Description("Adds a comment to an item. attachmentIds commits files you uploaded with `aictiq attachment upload` (pending, in this item's project) to the comment; show an image inline with ![alt](/api/v1/orgs/{org}/attachments/{id}/download) in bodyMarkdown. An upload is deleted about an hour after upload unless something commits it; your uploads that bodyMarkdown links to are committed as well, and a link to an upload that cannot be (someone else's, another project's, or one already deleted) refuses the comment.")]
    public async Task<object?> AddComment(string key, string bodyMarkdown, IReadOnlyList<Guid>? attachmentIds = null, CancellationToken cancellationToken = default)
    {
        if (!ValidBody(bodyMarkdown)) throw new McpException("bodyMarkdown must contain 1 to 20,000 characters.");
        var ids = (attachmentIds ?? []).Distinct().ToArray();
        if (ids.Length > MaxCommentAttachments) throw new McpException($"attachmentIds may name at most {MaxCommentAttachments} files.");
        var item = await Visible(key, cancellationToken); if (item is null) throw new McpAnswerException($"item '{key}' not found or no access");
        await RefuseArchivedAsync(item, cancellationToken);
        if (ids.Length > 0)
        {
            var me = user.UserId;
            var pending = await db.Attachments.AsNoTracking()
                .Where(x => ids.Contains(x.Id) && x.Status == AttachmentStatus.Pending && x.UploadedBy == me && x.ProjectId == item.ProjectId)
                .Select(x => x.Id).ToListAsync(cancellationToken);
            if (ids.Except(pending).ToArray() is { Length: > 0 } missing)
                throw new McpAnswerException($"attachment {string.Join(", ", missing)} is not a pending upload of yours in project {item.ProjectKey}; upload it with `aictiq attachment upload --item {item.Key}` and pass the returned id. No comment was added.");
        }
        var linked = await linkedUploads.CheckAsync(item.ProjectId, user.UserId!, bodyMarkdown.Trim(), null, cancellationToken);
        if (linked.RefusalMessage is { } refusal) throw new McpAnswerException($"{refusal} No comment was added.");
        var comment = new Comment { OrganizationId = tenant.OrganizationId!.Value, ItemId = item.Id, AuthorId = user.UserId!, BodyMarkdown = bodyMarkdown.Trim(), BodyHtml = WorkItemEndpoints.Render(bodyMarkdown.Trim()), CreatedAt = clock.GetUtcNow() };
        db.Comments.Add(comment); await db.SaveChangesAsync(cancellationToken);
        foreach (var id in ids)
        {
            var outcome = await AttachmentEndpoints.CommitAsync(id, new CommitAttachmentRequest(null, comment.Id), db, user.UserId!, access, pages, storage,
                attachmentOptions.Value, planLimits, clock, cancellationToken);
            if (outcome is AttachmentEndpoints.CommitOutcome.Committed) continue;
            throw new McpAnswerException($"comment {comment.Id} was added, but attachment {id} could not be attached: {AttachmentEndpoints.Reason(outcome)}. Edit the comment with update_comment so it does not show a broken image.");
        }
        var warnings = await linkedUploads.CommitAsync(linked with { ToCommit = linked.ToCommit.Except(ids).ToArray() }, user.UserId!,
            new LinkedUploadOwner(CommentId: comment.Id), cancellationToken);
        return warnings.Count == 0 ? new { comment.Id, comment.CreatedAt } : new { comment.Id, comment.CreatedAt, attachmentWarnings = warnings };
    }

    [McpServerTool(Name = "list_comments", ReadOnly = true)]
    public async Task<IReadOnlyList<object>> ListComments(string key, int limit = 100, CancellationToken cancellationToken = default)
    { if (limit is < 1 or > 200) throw new McpException("limit must be between 1 and 200."); var item = await Visible(key, cancellationToken); if (item is null) return []; return await (await VisibleCommentsAsync(item, cancellationToken)).Where(x => x.DeletedAt == null).OrderBy(x => x.CreatedAt).Take(limit).Select(x => (object)new { contentStart = McpContentBoundary.Begin, x.Id, x.AuthorId, x.BodyMarkdown, x.CreatedAt, contentEnd = McpContentBoundary.End }).ToListAsync(cancellationToken); }

    /// <summary>The item's comments, less the factory's when the caller may not operate it (<see cref="FactoryVisibility"/>).</summary>
    private async Task<IQueryable<Comment>> VisibleCommentsAsync(WorkItem item, CancellationToken cancellationToken)
    {
        var onItem = db.Comments.AsNoTracking().Where(x => x.ItemId == item.Id);
        return onItem.WithoutFactory(db, await FactoryVisibility.HiddenAgentsAsync(access, directory, user.UserId!, item.OrganizationId, onItem, cancellationToken));
    }

    /// <summary>
    /// Editing a comment is what makes an agent's progress reporting idempotent: it finds
    /// its own marked comment with <c>list_comments</c> and rewrites it, instead of adding
    /// a line to the thread on every loop. Like the REST endpoint, the previous body is
    /// kept as a revision - an agent overwriting a person's paragraph must still be
    /// recoverable - and only the author may edit, so one agent cannot rewrite another's.
    /// </summary>
    [McpServerTool(Name = "update_comment")]
    [Description("Replaces the body of a comment this identity wrote. Use with a marker such as <!-- aictiq:progress --> to keep one editable progress comment per item instead of a new comment per step.")]
    public async Task<object?> UpdateComment(string key, Guid commentId, string bodyMarkdown, CancellationToken cancellationToken = default)
    {
        var item = await Visible(key, cancellationToken);
        if (!ValidBody(bodyMarkdown)) throw new McpException("bodyMarkdown must contain 1 to 20,000 characters.");
        if (item is null) throw new McpAnswerException($"item '{key}' not found or no access");
        await RefuseArchivedAsync(item, cancellationToken);
        var comment = await db.Comments.FirstOrDefaultAsync(x => x.Id == commentId && x.ItemId == item.Id && x.DeletedAt == null, cancellationToken);
        if (comment is null || comment.AuthorId != user.UserId) throw new McpAnswerException("comment not found or no access");
        var markdown = bodyMarkdown.Trim();
        var linked = await linkedUploads.CheckAsync(item.ProjectId, user.UserId!, markdown, comment.BodyMarkdown, cancellationToken);
        if (linked.RefusalMessage is { } refusal) throw new McpAnswerException($"{refusal} The comment was not changed.");
        // Unchanged text still commits what it links to: that is how a comment whose upload was
        // never attached keeps its image.
        if (markdown == comment.BodyMarkdown) return Edited(true, await linkedUploads.CommitAsync(linked, user.UserId!, new LinkedUploadOwner(CommentId: comment.Id), cancellationToken));
        var now = clock.GetUtcNow();
        db.CommentRevisions.Add(new CommentRevision { CommentId = comment.Id, BodyMarkdown = comment.BodyMarkdown, BodyHtml = comment.BodyHtml, EditedBy = user.UserId!, EditedAt = now });
        comment.BodyMarkdown = markdown;
        comment.BodyHtml = WorkItemEndpoints.Render(markdown);
        comment.EditedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        return Edited(false, await linkedUploads.CommitAsync(linked, user.UserId!, new LinkedUploadOwner(CommentId: comment.Id), cancellationToken));

        object Edited(bool unchanged, IReadOnlyList<string> warnings) => warnings.Count == 0
            ? new { comment.Id, comment.EditedAt, unchanged }
            : new { comment.Id, comment.EditedAt, unchanged, attachmentWarnings = warnings };
    }

    [McpServerTool(Name = "get_board", ReadOnly = true)]
    [Description("Gets the item's team board columns, including custom columns, with mapped workflow states and WIP limits. Does not create a board.")]
    public async Task<object> GetBoard(string key, CancellationToken cancellationToken = default)
    {
        var item = await Visible(key, cancellationToken) ?? throw new McpAnswerException($"item '{key}' not found or no access");
        if (item.TeamId is not { } teamId) throw new McpAnswerException("The item has no team.");
        var board = await db.Boards.AsNoTracking().FirstOrDefaultAsync(x => x.TeamId == teamId && x.Kind == BoardKind.Kanban, cancellationToken)
            ?? throw new McpAnswerException("The item's team has no board.");
        var ids = board.Config.Columns.SelectMany(x => x.StateIds).Distinct().ToArray();
        var states = await db.WorkflowStates.AsNoTracking().Where(x => ids.Contains(x.Id)
            && db.Workflows.Any(w => w.Id == x.WorkflowId && w.ProjectId == item.ProjectId)).ToDictionaryAsync(x => x.Id, cancellationToken);
        return new
        {
            board.TeamId,
            columns = board.Config.Columns.Select(column => new
            {
                column.Id, column.Name,
                states = column.StateIds.Where(states.ContainsKey).Select(id => new { id, states[id].Name }),
                column.WipLimit,
            }),
        };
    }

    [McpServerTool(Name = "move_item")]
    [Description("Moves an item to a named column on its team board, into a sprint, or both. A column move follows the same transition and WIP rules as dragging a card: use get_board(key) to find columns; it keeps the current state when the column shows it, otherwise uses its first reachable state. sprint is current, next (the team's earliest planned sprint), backlog, or a sprint id, for the item's own team; its open tasks follow a story or bug. Finished work of a completed sprint stays in it. Use get_item(key) for the version.")]
    public async Task<object> MoveItem(string key, uint version, string? column = null,
        [Description("current, next, backlog or a sprint id (list_sprints).")] string? sprint = null,
        CancellationToken cancellationToken = default)
    {
        sprint = string.IsNullOrWhiteSpace(sprint) ? null : sprint.Trim();
        var item = await WritableAsync(key, cancellationToken);
        if (column is null && sprint is null || column is not null && string.IsNullOrWhiteSpace(column))
            throw new McpAnswerException("column must name a column on the item's team board, or pass sprint");
        if (sprint is null) return await MoveToColumnAsync(key, version, column!, cancellationToken);

        var (target, error) = await SprintEndpoints.ResolveSprintAsync(db, item.TeamId, sprint, cancellationToken);
        if (error is not null) throw new McpAnswerException(error);
        // Both asked for: a column that cannot be found must not leave the item half moved.
        if (column is not null)
        {
            var board = item.TeamId is { } teamId ? await BoardEndpoints.FindAsync(db, teamId, cancellationToken) : null;
            if (item.TeamId is null) throw new McpAnswerException("The item has no team.");
            if (board is null) throw new McpAnswerException("The item's team has no board.");
            if (BoardMoveService.ColumnByName(board, column).Failure is { } unnamed) throw new McpAnswerException(unnamed.Message);
        }
        // Already there: no move, so no new rank and no new version.
        if (target != item.SprintId)
        {
            // The REST move itself, so the sprint checks, scope log and following tasks are its own.
            var planned = await McpHttpResults.RunAsync<WorkItemView>(() => WorkItemEndpoints.Move(key,
                new MoveItemRequest(null, null, target, null, null, version, RemoveSprint: target is null), db, tenancy, access, user, clock, cancellationToken),
                $"item '{key}' not found or no access");
            version = planned.Version;
        }
        else if (item.Version != version) throw new McpAnswerException("conflict: version changed");
        if (column is null) return new { item.Key, Version = version, sprint = (object?)target ?? "backlog" };
        var result = await moves.MoveAsync(key, new BoardMoveCommand(version, Column: column), cancellationToken);
        if (result.Failure is { } failure)
            throw new McpAnswerException($"{item.Key} is in the sprint (version {version}), but not in the column: {failure.Message}");
        return new { result.Item!.Key, result.Item.Version, column = result.Column!.Name, sprint = (object?)target ?? "backlog" };
    }

    private async Task<object> MoveToColumnAsync(string key, uint version, string column, CancellationToken ct)
    {
        var result = await moves.MoveAsync(key, new BoardMoveCommand(version, Column: column), ct);
        if (result.Failure is { } failure) throw new McpAnswerException(failure.Message);
        return new { result.Item!.Key, result.Item.Version, column = result.Column!.Name };
    }

    [McpServerTool(Name = "transition_item")]
    public async Task<object?> TransitionItem(string key, uint version, string toState, CancellationToken cancellationToken = default)
    { var item = await WritableAsync(key, cancellationToken); if (item.Version != version) throw new McpAnswerException("conflict: version changed"); var target = await db.WorkflowStates.FirstOrDefaultAsync(x => x.Name.ToLower() == toState.ToLower() && db.Workflows.Any(w => w.Id == x.WorkflowId && w.ProjectId == item.ProjectId), cancellationToken); if (target is null) throw new McpAnswerException($"state '{toState}' not found");
        // The workflow's transition rules bind an agent exactly as they bind the REST client.
        var rules = db.WorkflowTransitions.Where(x => x.WorkflowId == target.WorkflowId);
        if (await rules.AnyAsync(cancellationToken) && !await rules.AnyAsync(x => x.ToStateId == target.Id && (x.FromStateId == null || x.FromStateId == item.StateId), cancellationToken)) throw new McpAnswerException($"conflict: the workflow does not allow a transition to '{target.Name}' from the current state");
        item.Transition(target.Id, target.Category, user.UserId!, clock.GetUtcNow()); await db.SaveChangesAsync(cancellationToken); return new { item.Key, item.Version }; }

    [McpServerTool(Name = "set_remaining_hours")]
    public async Task<bool> SetRemainingHours(string key, uint version, decimal hours, CancellationToken cancellationToken = default)
    { var item = await TryWritableAsync(key, cancellationToken); if (item is null || item.Version != version || hours < 0) return false; item.RemainingHours = hours; item.UpdatedAt = clock.GetUtcNow(); await db.SaveChangesAsync(cancellationToken); return true; }

    // These compact aliases keep the complete documented v1 work-item tool surface
    // available to clients; richer validation remains in the matching REST endpoint.
    private const string ChatAttachmentIdsDescription = "Optional attachment ids of files shared in this project's chat (the ids its prompt lists, from this or earlier questions). Each is copied onto the new item as its own attachment, ZIPs as archives; the chat keeps its files. An id that is not one of the asker's chat files in this project creates nothing. The result lists the attached files and any attachmentFailures.";

    [McpServerTool(Name = "create_item")]
    [Description("Creates an Epic, Feature, Story, Task or Bug in a project (default Bug). Features require an Epic parent; Tasks require a Story or Bug parent. Ask for a missing or ambiguous required parent before calling. Without team, all item types follow their parent's team or the project's default. Returns the real key, type and parentKey, and the attachments it copied from chat.")]
    public Task<object?> CreateItem(string project, string title, string? description = null,
        [Description("Optional team key (such as CORE) or team id from get_project. Omit it to use the existing defaults for this type and parent.")] string? team = null,
        [Description("Epic, Feature, Story, Task or Bug (case-insensitive). Omit for Bug.")] string? type = null,
        [Description("Existing parent item key in this project. Epics cannot have a parent; Features require an Epic; Stories allow an Epic or Feature; Bugs allow an Epic, Feature or Story; Tasks require a Story or Bug.")] string? parentKey = null,
        [Description(ChatAttachmentIdsDescription)] IReadOnlyList<Guid>? attachmentIds = null,
        CancellationToken cancellationToken = default) => CreateBasic(project, title, parentKey, team, ParseType(type), cancellationToken, description, attachmentIds);
    [McpServerTool(Name = "create_subtask")]
    [Description("Creates a Task under a parent item. Without team it takes the parent's team, or the project's default team if the parent has none.")]
    public Task<object?> CreateSubtask(string parentKey, string title,
        [Description("Optional team key (such as CORE) or team id from get_project. Omit it to follow the parent's team.")] string? team = null,
        [Description(ChatAttachmentIdsDescription)] IReadOnlyList<Guid>? attachmentIds = null,
        CancellationToken cancellationToken = default) => CreateBasic(null, title, parentKey, team, WorkItemType.Task, cancellationToken, attachmentIds: attachmentIds);
    [McpServerTool(Name = "update_item")]
    [Description("Edits an existing item's title, description or parent. Pass the version from get_item; returns false on a version conflict or when the item is not writable. parentKey moves the item under another item in the same project, with the same rules as create_item: Epics cannot have a parent; Features require an Epic; Stories allow an Epic or Feature; Bugs allow an Epic, Feature or Story; Tasks require a Story or Bug; an item cannot go beneath itself. clearParent removes the parent of a Story or Bug.")]
    public async Task<bool> UpdateItem(string key, uint version, string? title = null, string? description = null,
        [Description("Existing item key to become this item's parent. Use get_item or search_items to find Epics and Features.")] string? parentKey = null,
        [Description("True to remove the item's parent. Features and Tasks always need one, so only Stories and Bugs can be cleared. Cannot be combined with parentKey.")] bool clearParent = false,
        CancellationToken cancellationToken = default)
    {
        if (title is { Length: > 500 }) throw new McpException("title must be 500 characters or fewer.");
        if (description is { Length: > 20_000 }) throw new McpException("description must be 20,000 characters or fewer.");
        var reparent = !string.IsNullOrWhiteSpace(parentKey);
        if (reparent && clearParent) throw new McpException("Pass either parentKey or clearParent, not both.");
        var item = await TryWritableAsync(key, cancellationToken); if (item is null || item.Version != version) return false;
        var linked = description is null ? LinkedUploads.None
            : await linkedUploads.CheckAsync(item.ProjectId, user.UserId!, description, item.DescriptionMarkdown, cancellationToken);
        if (linked.RefusalMessage is { } refusal) throw new McpAnswerException($"{refusal} The item was not changed.");
        string[] changed = ["updated"];
        if (reparent || clearParent)
        {
            Guid? parentId = null;
            if (reparent)
            {
                var parent = await Visible(parentKey!.Trim(), cancellationToken);
                if (parent is null || parent.ProjectId != item.ProjectId) throw new McpAnswerException($"parent '{parentKey}' not found in project '{item.ProjectKey}'");
                parentId = parent.Id;
            }
            // The REST reparent rules, so an agent cannot build a hierarchy a person could not.
            var error = await WorkItemEndpoints.ValidateParentAsync(db, item.Id, item.Type, parentId, item.ProjectId, cancellationToken);
            if (error is not null) throw new McpAnswerException(error);
            if (item.ParentId != parentId) { item.ParentId = parentId; changed = ["updated", "parentId"]; }
        }
        if (!string.IsNullOrWhiteSpace(title)) item.Title = title.Trim();
        if (description is not null) { item.DescriptionMarkdown = description; item.DescriptionHtml = WorkItemEndpoints.Render(description); }
        item.UpdatedAt = clock.GetUtcNow(); item.Changed(user.UserId!, changed); await db.SaveChangesAsync(cancellationToken);
        var warnings = await linkedUploads.CommitAsync(linked, user.UserId!, new LinkedUploadOwner(ItemId: item.Id), cancellationToken);
        if (warnings.Count > 0) throw new McpAnswerException($"{item.Key} was updated, but: {string.Join(" ", warnings)}");
        return true;
    }
    // http(s) only, like the REST endpoint: a stored javascript: or file: URL is rendered as a
    // link on the item page, and a private address is a way to point a person at a neighbour.
    [McpServerTool(Name = "link_item")] public async Task<bool> LinkItem(string key, string url, CancellationToken cancellationToken = default) { var item = await TryWritableAsync(key, cancellationToken); if (item is null || !LinkPreviewFetcher.TryParsePublicUrl(url, out var parsed, out _)) return false; var uri = parsed!; db.ItemLinks.Add(new ItemLink { OrganizationId = tenant.OrganizationId!.Value, ItemId = item.Id, Kind = ItemLinkKind.Url, Provider = "url", ExternalId = uri.AbsoluteUri, Url = uri.AbsoluteUri, CreatedAt = clock.GetUtcNow() }); try { await db.SaveChangesAsync(cancellationToken); return true; } catch (DbUpdateException) { return true; } }
    [McpServerTool(Name = "bulk_update")]
    [Description("Assigns and/or plans several items of one project; returns how many were updated. assigneeId assigns them; without sprint, leaving it out unassigns them, with sprint it leaves assignees alone. sprint plans each item into a sprint of its own team: current, next (the team's earliest planned sprint), backlog, or a sprint id; open tasks follow their story or bug. Items that cannot go (finished work of a completed sprint, no such open sprint for their team) are left unchanged and named in the answer.")]
    public async Task<int> BulkUpdate(string project, IReadOnlyList<string> keys, string? assigneeId = null,
        [Description("current, next, backlog or a sprint id (list_sprints).")] string? sprint = null,
        CancellationToken cancellationToken = default)
    {
        var writable = await ProjectAsync(project, write: true, cancellationToken)
            ?? throw new McpAnswerException($"project '{project}' not found or no access");
        // The REST bulk edit's limit: one bulk action is one summary event and one realtime message.
        if (keys is not { Count: > 0 } || keys.Count > WorkItemEndpoints.MaxBulkKeys)
            throw new McpException($"keys must name between 1 and {WorkItemEndpoints.MaxBulkKeys} items.");
        // A blank sprint is a mistake, not "no sprint": without one, a missing assignee unassigns.
        if (sprint is not null && string.IsNullOrWhiteSpace(sprint))
            throw new McpException("sprint must be current, next, backlog or a sprint id; leave it out to only assign.");
        sprint = sprint?.Trim();
        var plan = sprint is not null;
        var assign = assigneeId is not null || !plan;
        if (assign && !await WorkItemEndpoints.AssignableAsync(access, writable.Id, assigneeId, cancellationToken))
            throw new McpAnswerException("assigneeId must be someone who can see this project");
        var numbers = keys.Select(WorkItemEndpoints.ParseKey).Where(k => k.Number is not null && k.ProjectKey == writable.Key)
            .Select(k => k.Number!.Value).Distinct().ToArray();
        var rows = numbers.Length == 0 ? [] : await db.Items.Where(x => x.ProjectId == writable.Id && numbers.Contains(x.Number)).OrderBy(x => x.Number).ToListAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var targets = new Dictionary<Guid, (Guid? SprintId, string? Error)>();
        var refused = new List<string>();
        var updated = new List<string>();
        foreach (var row in rows)
        {
            if (plan)
            {
                var team = row.TeamId ?? Guid.Empty;
                if (!targets.TryGetValue(team, out var target))
                    targets[team] = target = await SprintEndpoints.ResolveSprintAsync(db, row.TeamId, sprint!, cancellationToken);
                // The REST bulk edit's own checks and changes: the sprint-history guard, an open
                // sprint of the item's team, the scope log and the tasks that follow a story.
                var set = new BulkItemSet(null, null, null, null, target.SprintId, null, null, RemoveSprint: target.SprintId is null);
                if ((target.Error ?? await WorkItemEndpoints.SprintChangeRefusalAsync(db, row, set, cancellationToken)) is { } reason)
                {
                    refused.Add($"{row.Key}: {reason}");
                    continue;
                }
                await WorkItemEndpoints.ApplyBulkSetAsync(db, row, set, null, user.UserId!, now, cancellationToken);
            }
            if (assign)
            {
                row.Assign(assigneeId, user.UserId!, now);
                row.UpdatedAt = now;
                await ItemWatcherRules.AddAsync(db, row, row.AssigneeId, ItemWatchReason.Assignee, now, cancellationToken);
            }
            updated.Add(row.Key);
        }
        // The same durable summary of a bulk action the REST bulk edit leaves; an assign-only
        // edit raises no ItemChanged either, so this is what tells other browsers too.
        if (updated.Count > 0)
            db.Set<OutboxMessage>().Add(OutboxMessage.From(new ItemsBulkUpdated(tenant.OrganizationId!.Value, writable.Id, updated, user.UserId!)));
        await McpHttpResults.GuardAsync(() => db.SaveChangesAsync(cancellationToken));
        if (refused.Count > 0)
            throw new McpAnswerException($"{updated.Count} updated; left unchanged: {string.Join("; ", refused)}");
        return updated.Count;
    }

    private static WorkItemType ParseType(string? type)
    {
        if (type is null) return WorkItemType.Bug;
        // Enum.TryParse alone also accepts numeric values and comma-separated names.
        if (Enum.GetNames<WorkItemType>().Any(name => name.Equals(type, StringComparison.OrdinalIgnoreCase))
            && Enum.TryParse<WorkItemType>(type, ignoreCase: true, out var parsed)) return parsed;
        throw new McpException("type must be Epic, Feature, Story, Task or Bug.");
    }

    private async Task<object?> CreateBasic(string? project, string title, string? parentKey, string? team, WorkItemType type, CancellationToken ct,
        string? description = null, IReadOnlyList<Guid>? attachmentIds = null)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Trim().Length > 500) throw new McpException("title must contain 1 to 500 characters.");
        if (description is { Length: > 20_000 }) throw new McpException("description must be 20,000 characters or fewer.");
        var fileIds = (attachmentIds ?? []).Distinct().ToArray();
        if (fileIds.Length > ChatAttachmentCopies.MaxPerItem) throw new McpException($"attachmentIds may name at most {ChatAttachmentCopies.MaxPerItem} files.");
        // Creating needs the Member role on the project - resolved through Tenancy, never by
        // finding some item that happens to carry the key - and a parent needs to be writable.
        WorkItem? parent = parentKey is null ? null : await WritableAsync(parentKey, ct);
        var writable = await ProjectAsync(project ?? parent?.ProjectKey, write: true, ct);
        if (writable is null) throw new McpAnswerException($"project '{project}' not found or no access");
        // Both creation tools must validate the chat grant, including when the project came
        // from a parent key. This permits creating a child, never editing its parent.
        var reporter = await ChatReporterAsync(writable, ct) ?? user.UserId!;
        var parentError = await WorkItemEndpoints.ValidateParentAsync(db, null, type, parent?.Id, writable.Id, ct);
        if (parentError is not null) throw new McpAnswerException(parentError);
        // Only the reporter's own chat files in this project, checked before the item exists so
        // a wrong id creates nothing rather than an item missing what it was asked to carry.
        var (files, missing) = await ChatAttachmentCopies.FindAsync(db, writable.Id, reporter, fileIds, ct);
        if (missing.Count > 0)
            throw new McpAnswerException($"attachment {string.Join(", ", missing)} is not a file shared in this person's chat in project {writable.Key}. No item was created.");
        var linked = string.IsNullOrWhiteSpace(description) ? LinkedUploads.None
            : await linkedUploads.CheckAsync(writable.Id, user.UserId!, description, null, ct);
        if (linked.RefusalMessage is { } refusal) throw new McpAnswerException($"{refusal} No item was created.");
        var projectKey = writable.Key; Guid? projectId = writable.Id;
        // As REST does: a project nobody has created an item in yet may have no workflow.
        await WorkflowEndpoints.EnsureDefaultAsync(db, tenant.OrganizationId!.Value, projectId.Value, ct);
        var state = await db.WorkflowStates.Where(s => s.IsInitial && db.Workflows.Any(w => w.Id == s.WorkflowId && w.ProjectId == projectId)).Select(s => s.Id).FirstOrDefaultAsync(ct); if (state == Guid.Empty) throw new McpAnswerException($"project '{projectKey}' has no initial workflow state");
        var teamId = string.IsNullOrWhiteSpace(team)
            ? await WorkItemEndpoints.DefaultTeamAsync(db, tenancy, parent?.Id, projectId.Value, ct)
            : await TeamAsync(team, projectId.Value, projectKey, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var number = await WorkItemEndpoints.NextNumberAsync(db, tenant.OrganizationId!.Value, projectId.Value, ct);
        var item = new WorkItem { OrganizationId = tenant.OrganizationId!.Value, ProjectId = projectId.Value, ProjectKey = projectKey, Number = number, Type = type, Title = title.Trim(), StateId = state, TeamId = teamId, ParentId = parent?.Id, Rank = "m", CreatedBy = reporter, CreatedAt = clock.GetUtcNow(), UpdatedAt = clock.GetUtcNow() }; if (!string.IsNullOrWhiteSpace(description)) { item.DescriptionMarkdown = description; item.DescriptionHtml = WorkItemEndpoints.Render(description); } db.Items.Add(item); await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        var created = new McpCreatedItem(item.Key, item.Version, item.Type.ToString(), parent?.Key);
        if (await linkedUploads.CommitAsync(linked, user.UserId!, new LinkedUploadOwner(ItemId: item.Id), ct) is { Count: > 0 } linkWarnings)
            created = created with { Warning = $"{item.Key} was created, but: {string.Join(" ", linkWarnings)}" };
        if (files.Count == 0) return created;
        var (copied, failed) = await ChatAttachmentCopies.CopyAsync(db, storage, planLimits, clock, item, reporter, files, ct);
        if (copied.Count > 0)
        {
            var slug = await tenancy.Organizations.AsNoTracking().Where(o => o.Id == item.OrganizationId).Select(o => o.Slug).SingleAsync(ct);
            var section = ChatAttachmentCopies.Section(slug, copied);
            item.DescriptionMarkdown = string.IsNullOrWhiteSpace(item.DescriptionMarkdown) ? section : $"{item.DescriptionMarkdown.TrimEnd()}\n\n{section}";
            item.DescriptionHtml = WorkItemEndpoints.Render(item.DescriptionMarkdown);
            await db.SaveChangesAsync(ct);
            created = created with { Version = item.Version };
        }
        return created with
        {
            Attachments = copied,
            AttachmentFailures = failed.Count == 0 ? null : failed,
            Warning = failed.Count == 0 ? created.Warning
                : $"{item.Key} was created, but {failed.Count} of {files.Count} files could not be attached: "
                  + string.Join("; ", failed.Select(x => $"{x.FileName} ({x.Reason})")) + "."
                  + (created.Warning is { } linkWarning ? $" {linkWarning}" : ""),
        };
    }
    /// <summary>
    /// For a project-chat run's token, which has no write scope: the person whose question the
    /// run answers, who becomes the reporter, once the project is the run's own and they may
    /// still create items in it. Null for any other caller, who reports as themselves.
    /// </summary>
    private async Task<string?> ChatReporterAsync(ProjectRef project, CancellationToken ct)
    {
        if (!user.Scopes.Contains(Scopes.ProjectChat, StringComparer.Ordinal) || ScopeRequirements.IsSatisfiedBy(user.Scopes, Scopes.Write)) return null;
        var grant = user.TokenId is { } tokenId ? await chatGrants.FindAsync(tokenId, ct) : null;
        if (grant is null || grant.ProjectId != project.Id
            || await access.GetProjectRoleAsync(grant.RequestedBy, project.Id, ct) is not { } role || !role.Satisfies(ProjectRole.Member))
            throw new McpAnswerException($"project '{project.Key}' not found or no access");
        return grant.RequestedBy;
    }
    /// <summary>A named team, by key or id; it has to be one of this project's, checked as REST checks a teamId.</summary>
    private async Task<Guid> TeamAsync(string team, Guid projectId, string projectKey, CancellationToken ct)
    {
        var value = team.Trim();
        var id = Guid.TryParse(value, out var parsed) ? parsed
            : await tenancy.Teams.AsNoTracking().Where(t => t.ProjectId == projectId && t.Key == value.ToUpperInvariant()).Select(t => (Guid?)t.Id).FirstOrDefaultAsync(ct);
        if (id is not { } teamId || !await WorkItemEndpoints.TeamInProjectAsync(tenancy, teamId, projectId, ct))
            throw new McpAnswerException($"team '{value}' not found in project '{projectKey}'; get_project lists its teams");
        return teamId;
    }
    private async Task<WorkItem?> Visible(string key, CancellationToken ct) { var item = await WorkItemEndpoints.FindVisible(db, access, user, key, ct); return item; }

    /// <summary>The project, if the caller may see it - or write to it, which also means it is not archived.</summary>
    private async Task<ProjectRef?> ProjectAsync(string? project, bool write, CancellationToken ct)
    {
        var key = project?.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(key) || tenant.OrganizationId is not { } organizationId) return null;
        var found = await access.FindProjectAsync(organizationId, key, ct);
        if (found is null || await access.GetProjectRoleAsync(user.UserId!, found.Id, ct) is not { } role) return null;
        if (!write) return found;
        if (!role.Satisfies(ProjectRole.Member)) return null;
        if (found.IsArchived) throw new McpAnswerException($"project '{found.Key}' is archived and read-only");
        await RefuseReadOnlyOrganizationAsync(organizationId, ct);
        return found;
    }

    /// <summary>
    /// Visible, writable (project Member), not in an archived project and not in a read-only
    /// organization; answers in words otherwise.
    /// </summary>
    private async Task<WorkItem> WritableAsync(string key, CancellationToken ct)
    {
        var item = await WorkItemEndpoints.FindWritable(db, access, user, key, ct) ?? throw new McpAnswerException($"item '{key}' not found or no access");
        await RefuseArchivedAsync(item, ct);
        await RefuseReadOnlyOrganizationAsync(item.OrganizationId, ct);
        return item;
    }

    /// <summary>For the boolean tools, whose contract is false rather than a message.</summary>
    private async Task<WorkItem?> TryWritableAsync(string key, CancellationToken ct)
    {
        var item = await WorkItemEndpoints.FindWritable(db, access, user, key, ct);
        if (item is null) return null;
        var project = await access.FindProjectAsync(item.OrganizationId, item.ProjectKey, ct);
        return project is { IsArchived: true } || await billing.IsReadOnlyAsync(item.OrganizationId, ct) ? null : item;
    }

    /// <summary>
    /// An organization whose evaluation or payment lapsed keeps its reads; its writes are
    /// refused, as REST's RequireProjectWritable refuses them. Comments follow REST, which
    /// checks only that the project is not archived.
    /// </summary>
    private async Task RefuseReadOnlyOrganizationAsync(Guid organizationId, CancellationToken ct)
    {
        if (await billing.IsReadOnlyAsync(organizationId, ct))
            throw new McpAnswerException("organization is read-only: reads still work, and an owner can choose a plan or update the payment method to make changes again");
    }

    private async Task RefuseArchivedAsync(WorkItem item, CancellationToken ct)
    {
        var project = await access.FindProjectAsync(item.OrganizationId, item.ProjectKey, ct);
        if (project is { IsArchived: true }) throw new McpAnswerException($"project '{item.ProjectKey}' is archived and read-only");
    }
    private async Task<IReadOnlyList<McpItem>> Views(IReadOnlyList<WorkItem> rows, CancellationToken ct) { var ids = rows.Select(x => x.StateId).Distinct().ToArray(); var states = await db.WorkflowStates.AsNoTracking().Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, ct); return rows.Select(x => new McpItem(x.Key, x.Title, x.Type, states.GetValueOrDefault(x.StateId, "Unknown"), x.Version, x.AssigneeId, x.ClaimedBy, x.ClaimHeartbeatAt, x.RemainingHours)).ToList(); }
    private static (int Start, int? Length) ParseRange(string? range)
    {
        if (string.IsNullOrWhiteSpace(range)) return (0, null);
        var parts = range.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 2 || !int.TryParse(parts[0], out var start) || start < 0 || parts.Length == 2 && (!int.TryParse(parts[1], out var length) || length is < 1 or > 20_000)) throw new McpException("range must be start:length, with a length from 1 to 20,000.");
        return (start, parts.Length == 2 ? int.Parse(parts[1]) : null);
    }
    private static bool ValidBody(string? body) => !string.IsNullOrWhiteSpace(body) && body.Trim().Length <= 20_000;
}
