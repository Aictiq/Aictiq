using Aictiq.Modules.Tenancy;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Aictiq.Modules.WorkItems;

public sealed record BoardMoveCommand(uint Version, Guid? ToStateId = null, Guid? ToColumnId = null,
    string? Column = null, string? AfterKey = null, bool Force = false);

public enum BoardMoveError { NotFound, NoTeam, NoBoard, VersionConflict, Validation, Transition, WipLimit }
public sealed record BoardMoveFailure(BoardMoveError Error, string Message, string? Field = null);
public sealed record BoardMoveResult(WorkItem? Item, WorkflowState? State, BoardColumnConfig? Column, BoardMoveFailure? Failure)
{
    public static BoardMoveResult Failed(BoardMoveError error, string message, string? field = null) =>
        new(null, null, null, new(error, message, field));
}

/// <summary>One serialized move path for board drag-and-drop and agent column moves.</summary>
public sealed class BoardMoveService(WorkItemsDbContext db, TenancyDbContext tenancy, IAgentIdentities agents,
    IProjectAccess access, ICurrentUser user, TimeProvider clock)
{
    /// <summary>The one column a name picks on the board, case-insensitively, or why there is none.</summary>
    internal static (BoardColumnConfig? Column, BoardMoveFailure? Failure) ColumnByName(Board board, string name)
    {
        var matches = board.Config.Columns.Where(x => x.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count switch
        {
            0 => (null, new BoardMoveFailure(BoardMoveError.Validation, $"column '{name}' not found on the item's team board", "column")),
            > 1 => (null, new BoardMoveFailure(BoardMoveError.Validation, $"column '{name}' is ambiguous; column names must be unique to move by name", "column")),
            _ => (matches[0], null),
        };
    }

    public async Task<BoardMoveResult> MoveAsync(string key, BoardMoveCommand request, CancellationToken ct)
    {
        var item = await WorkItemEndpoints.FindWritable(db, access, user, key, ct);
        if (item is null) return BoardMoveResult.Failed(BoardMoveError.NotFound, $"item '{key}' not found or no access");
        if (item.TeamId is null) return BoardMoveResult.Failed(BoardMoveError.NoTeam, "The item has no team.");

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext({item.ProjectId.ToString()}))", ct);
        db.ChangeTracker.Clear();
        item = await WorkItemEndpoints.FindWritable(db, access, user, key, ct);
        if (item is null) return BoardMoveResult.Failed(BoardMoveError.NotFound, $"item '{key}' not found or no access");
        if (item.TeamId is null) return BoardMoveResult.Failed(BoardMoveError.NoTeam, "The item has no team.");
        if (item.Version != request.Version) return BoardMoveResult.Failed(BoardMoveError.VersionConflict, "conflict: version changed");

        var board = await BoardEndpoints.FindAsync(db, item.TeamId.Value, ct);
        // A column named (by an agent) or given by id without a state (a taskboard drop): the
        // state is picked from the column's states under the workflow's rules.
        var byColumn = request.Column is not null || request is { ToStateId: null, ToColumnId: not null };
        if (board is null)
            return byColumn
                ? BoardMoveResult.Failed(BoardMoveError.NoBoard, "The item's team has no board.")
                : BoardMoveResult.Failed(BoardMoveError.Validation, "The target state is not on this team's board.", "toStateId");

        BoardColumnConfig column;
        WorkflowState target;
        if (byColumn)
        {
            if (request.Column is not null)
            {
                var (named, unnamed) = ColumnByName(board, request.Column);
                if (unnamed is not null) return new(null, null, null, unnamed);
                column = named!;
            }
            else if (BoardEndpoints.ColumnFor(board, request.ToColumnId) is { } found) column = found;
            else return BoardMoveResult.Failed(BoardMoveError.Validation, "The target column is not on this team's board.", "toColumnId");
            var states = await db.WorkflowStates.Where(x => column.StateIds.Contains(x.Id)
                && db.Workflows.Any(w => w.Id == x.WorkflowId && w.ProjectId == item.ProjectId)).ToDictionaryAsync(x => x.Id, ct);
            var workflowIds = states.Values.Select(x => x.WorkflowId).Distinct().ToArray();
            var transitions = await db.WorkflowTransitions.Where(x => workflowIds.Contains(x.WorkflowId)).ToListAsync(ct);
            var currentWorkflowId = await db.WorkflowStates.Where(x => x.Id == item.StateId).Select(x => (Guid?)x.WorkflowId).FirstOrDefaultAsync(ct);
            // A column can share a state with another column. Preserve that state before
            // considering the mapped states reachable under their workflow's rules: the item's
            // own workflow first, then a state that does not cancel it, then the column's order.
            var selected = states.GetValueOrDefault(item.StateId) ?? column.StateIds.Select(id => states.GetValueOrDefault(id)).OfType<WorkflowState>()
                .Select((state, index) => (state, index))
                .OrderBy(x => x.state.WorkflowId == currentWorkflowId ? 0 : 1)
                .ThenBy(x => x.state.Category == WorkflowStateCategory.Removed ? 1 : 0)
                .ThenBy(x => x.index)
                .Select(x => x.state)
                .FirstOrDefault(state => !transitions.Any(t => t.WorkflowId == state.WorkflowId)
                    || transitions.Any(t => t.WorkflowId == state.WorkflowId && t.ToStateId == state.Id && (t.FromStateId == null || t.FromStateId == item.StateId)));
            if (selected is null) return BoardMoveResult.Failed(BoardMoveError.Transition, "That transition is not allowed: no state in the destination column is reachable.");
            target = selected;
        }
        else
        {
            if (request.ToStateId is not { } stateId || !BoardEndpoints.ContainsState(board, stateId))
                return BoardMoveResult.Failed(BoardMoveError.Validation, "The target state is not on this team's board.", "toStateId");
            var state = await db.WorkflowStates.FirstOrDefaultAsync(x => x.Id == stateId
                && db.Workflows.Any(w => w.Id == x.WorkflowId && w.ProjectId == item.ProjectId), ct);
            if (state is null) return BoardMoveResult.Failed(BoardMoveError.Validation, "Unknown project workflow state.", "toStateId");
            target = state;
            var transitions = db.WorkflowTransitions.Where(x => x.WorkflowId == target.WorkflowId);
            if (item.StateId != target.Id && await transitions.AnyAsync(ct)
                && !await transitions.AnyAsync(x => x.ToStateId == target.Id && (x.FromStateId == null || x.FromStateId == item.StateId), ct))
                return BoardMoveResult.Failed(BoardMoveError.Transition, "That transition is not allowed.");
            column = BoardEndpoints.ColumnFor(board, request.ToColumnId) ?? BoardEndpoints.ColumnFor(board, target.Id)!;
            if (!column.StateIds.Contains(target.Id))
                return BoardMoveResult.Failed(BoardMoveError.Validation, "The target column does not allow this workflow state.", "toColumnId");
        }

        var boardItems = await db.Items.Where(x => x.TeamId == item.TeamId && x.Id != item.Id && x.Rank != null).OrderBy(x => x.Rank).ToListAsync(ct);
        var count = boardItems.Count(x => BoardEndpoints.ColumnFor(x, board)?.Id == column.Id && x.Type is WorkItemType.Story or WorkItemType.Bug);
        // Only stories and bugs count toward a column's WIP limit, so only they are held by it:
        // a task dropped on the taskboard is not refused by its story's column being full.
        if (column.WipLimit is { } limit && item.Type is WorkItemType.Story or WorkItemType.Bug && count >= limit)
        {
            var team = await tenancy.Teams.AsNoTracking().SingleOrDefaultAsync(x => x.Id == item.TeamId, ct);
            if (!request.Force || team is null || !await TeamAuthority.CanManageAsync(tenancy, access, agents, user.UserId, team.ProjectId, team.Id, ct))
                return BoardMoveResult.Failed(BoardMoveError.WipLimit, "The destination column has reached its WIP limit.");
        }
        var after = request.AfterKey is null ? null : await WorkItemEndpoints.FindVisible(db, access, user, request.AfterKey, ct);
        if (after is not null && (after.ProjectId != item.ProjectId || BoardEndpoints.ColumnFor(after, board)?.Id != column.Id))
            return BoardMoveResult.Failed(BoardMoveError.Validation, "The preceding card must be in the destination column.", "afterKey");
        var before = boardItems.FirstOrDefault(x => BoardEndpoints.ColumnFor(x, board)?.Id == column.Id && (after == null || string.CompareOrdinal(x.Rank, after.Rank) > 0));
        var rank = ItemRanking.Between(after?.Rank, before?.Rank);
        while (await db.Items.AnyAsync(x => x.ProjectId == item.ProjectId && x.Id != item.Id && x.Rank == rank, ct))
            rank = ItemRanking.Between(rank, before?.Rank);

        db.Entry(item).Property(x => x.Version).OriginalValue = request.Version;
        var now = clock.GetUtcNow();
        if (item.StateId != target.Id) item.Transition(target.Id, target.Category, user.UserId!, now);
        else item.UpdatedAt = now;
        item.BoardColumnId = column.Id;
        item.Rank = rank;
        item.Moved(user.UserId!);
        try { await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct); }
        catch (DbUpdateConcurrencyException) { return BoardMoveResult.Failed(BoardMoveError.VersionConflict, "conflict: version changed"); }
        return new(item, target, column, null);
    }
}
