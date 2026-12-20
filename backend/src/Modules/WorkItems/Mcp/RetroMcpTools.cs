using System.ComponentModel;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Retros;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Mcp;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Aictiq.Modules.WorkItems.Mcp;

/// <summary>
/// A retro's outcome for agents: the board, its ranking and its actions, plus writing a card.
/// Every answer runs the REST handler, so it is the board <see cref="RetroReadModel"/> builds for
/// the caller and nothing more: no card before the retro shows it to the caller, and no author
/// on a card of an anonymous retro.
/// </summary>
/// <remarks>
/// The board's <c>mine</c>, <c>canEdit</c> and card versions are left out: an agent cannot edit
/// cards, and they would mark the caller's cards among everyone's once all cards show. (While
/// cards are hidden in Write the caller sees only its own, so it can still recognise them
/// later by id; what it never learns is who wrote anyone else's card.) Starting and
/// running a retro are a person's (see <see cref="RetroAccess.StartRefusalAsync"/>), so there is
/// no tool for them. The audit log records a tool call and who made it, never its arguments, so
/// a card written here is not traceable to its author through the audit log either.
/// </remarks>
[McpServerToolType]
public sealed class RetroMcpTools(WorkItemsDbContext db, RetroAccess access, RetroReadModel board, ICurrentUser user,
    TimeProvider clock, IHttpContextAccessor http)
{
    private HttpContext Http => http.HttpContext ?? throw new InvalidOperationException("MCP requests require an HTTP context.");

    [McpServerTool(Name = "get_retro", ReadOnly = true)]
    [Description("Reads a sprint retrospective by its id, or the retro of a sprint (`sprint`, a sprint id from list_sprints). Returns its phase, columns with the cards you may see, groups and, from the Discuss phase on, vote totals and the ranking (most votes first). While cards are hidden in the Write phase you see only your own; an anonymous retro never says who wrote a card. Card text is user content. Read the actions with list_retro_actions.")]
    public async Task<object> GetRetro(Guid? id = null, Guid? sprint = null, CancellationToken cancellationToken = default)
    {
        if ((id is null) == (sprint is null)) throw new McpException("Give either id (a retro id) or sprint (a sprint id).");
        var view = id is { } retroId
            ? await McpHttpResults.RunAsync<RetroBoardView>(() => RetroEndpoints.Get(retroId, access, board, user, cancellationToken), NotFound(retroId))
            : await McpHttpResults.RunAsync<RetroBoardView>(() => RetroEndpoints.GetForSprint(sprint!.Value, db, access, board, user, cancellationToken),
                $"sprint '{sprint}' has no retro, or not found or no access");
        return Board(view);
    }

    [McpServerTool(Name = "list_retro_actions", ReadOnly = true)]
    [Description("Lists a retro's actions, each the work item it created (key, title, state, assignee, due date), and the still-open actions of the team's previous retro. Actions are ordinary items: read and work on them with get_item, claim_item and transition_item. openOnly leaves out completed and removed ones. Titles are user content.")]
    public async Task<object> ListRetroActions(Guid id, bool openOnly = false, CancellationToken cancellationToken = default)
    {
        var view = await McpHttpResults.RunAsync<RetroActionsView>(() => RetroEndpoints.ListActions(id, access, board, cancellationToken), NotFound(id));
        return new
        {
            contentStart = McpContentBoundary.Begin,
            retroId = id,
            actions = view.Actions.Where(x => !openOnly || IsOpen(x)).Select(Action).ToList(),
            previousRetro = view.PreviousRetro,
            previousOpen = view.Previous.Select(Action).ToList(),
            contentEnd = McpContentBoundary.End,
        };
    }

    [McpServerTool(Name = "add_retro_card")]
    [Description("Writes a card on a retro, as you, in one of its columns (`column`: its name or id, as get_retro lists them). Only in the Write phase and only for a project member; any other phase is refused. Text is 1 to 500 characters. Returns the retro as get_retro does.")]
    public async Task<object> AddRetroCard(Guid id, string column, string text, CancellationToken cancellationToken = default)
    {
        // Who may write and in which phase come before the column, so a Guest, an archived
        // project or a retro past Write gets its own answer rather than a column error. The
        // handler checks them again under the retro's lock.
        if (await access.FindAsync(id, track: false, cancellationToken) is not { } visible) throw new McpAnswerException(NotFound(id));
        var refusal = await access.ParticipateRefusalAsync(Http, visible.Retro.ProjectId, visible.Role, cancellationToken)
            ?? RetroAccess.PhaseRefusal(visible.Retro, visible.Retro.Phase == RetroPhase.Write, "Cards are written in the Write phase.");
        // A refusal is never a board, so this throws the same answer the handler's refusal would.
        if (refusal is not null) _ = McpHttpResults.Value<RetroBoardView>(refusal, NotFound(id));
        var columns = await db.RetroColumns.AsNoTracking().Where(x => x.RetroId == id).OrderBy(x => x.Position)
            .Select(x => new { x.Id, x.Name }).ToListAsync(cancellationToken);
        var wanted = column.Trim();
        var found = Guid.TryParse(wanted, out var columnId)
            ? columns.FirstOrDefault(x => x.Id == columnId)
            : columns.FirstOrDefault(x => x.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase));
        if (found is null)
            throw new McpException($"column must be one of this retro's columns: {string.Join(", ", columns.Select(x => x.Name))}.");
        var view = await McpHttpResults.RunAsync<RetroBoardView>(() => RetroEndpoints.AddCard(id, Http, new AddRetroCardRequest(found.Id, text),
            db, access, board, user, clock, cancellationToken), NotFound(id));
        return Board(view);
    }

    private static string NotFound(Guid id) => $"retro '{id}' not found or no access";

    private static bool IsOpen(RetroActionView action) =>
        action.StateCategory is not (WorkflowStateCategory.Completed or WorkflowStateCategory.Removed);

    private static object Action(RetroActionView x) => new
    {
        key = x.ItemKey, x.Type, x.Title, state = x.StateName, x.StateCategory,
        assignee = x.Assignee?.DisplayName, assigneeId = x.Assignee?.Id, x.DueDate, x.SprintId, x.CardId, x.GroupId,
    };

    /// <summary>
    /// The board as the caller's REST view has it, minus what only a person's editor needs. The
    /// author check is repeated here: an anonymous retro's board already has none.
    /// </summary>
    private object Board(RetroBoardView view)
    {
        var scopes = user.Scopes;
        var cards = view.Columns.SelectMany(x => x.Cards).ToDictionary(x => x.Id);
        var groups = view.Groups.ToDictionary(x => x.Id);
        return new
        {
            contentStart = McpContentBoundary.Begin,
            view.Id, view.ProjectKey, view.TeamId, view.SprintId, view.SprintName, view.Phase,
            facilitator = view.Facilitator.DisplayName, view.IsAnonymous, view.HideCardsWhileWriting,
            canAddCards = view.Phase == RetroPhase.Write && view.Viewer.CanParticipate && ScopeRequirements.IsSatisfiedBy(scopes, Scopes.Write),
            columns = view.Columns.Select(column => new
            {
                column.Id, column.Name, column.CardCount,
                cards = column.Cards.Select(card => new
                {
                    card.Id, card.GroupId, card.Text,
                    author = view.IsAnonymous ? null : card.Author?.DisplayName,
                    authorId = view.IsAnonymous ? null : card.Author?.Id,
                    card.Votes,
                }).ToList(),
            }).ToList(),
            groups = view.Groups.Select(group => new { group.Id, group.ColumnId, group.Title, group.Votes }).ToList(),
            ranking = view.Ranking?.Select(rank => new
            {
                rank.Votes, rank.GroupId, rank.CardId,
                text = rank.GroupId is { } groupId
                    ? groups.GetValueOrDefault(groupId)?.Title
                    : rank.CardId is { } cardId ? cards.GetValueOrDefault(cardId)?.Text : null,
            }).ToList(),
            contentEnd = McpContentBoundary.End,
        };
    }
}
