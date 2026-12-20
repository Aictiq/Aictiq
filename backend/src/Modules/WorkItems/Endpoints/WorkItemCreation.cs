using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel.Contracts;

namespace Aictiq.Modules.WorkItems.Endpoints;

/// <summary>
/// Creating an item the way the items endpoint does, for every door that creates one from a
/// request: the endpoint itself and a retro's actions. It never opens or commits a transaction
/// and never saves: the caller does, so whatever else it writes with the item lands in the same
/// commit.
/// </summary>
/// <remarks>
/// In this order: <see cref="ValidateAsync"/>, <see cref="InitialStateAsync"/> and
/// <see cref="WithTeamAsync"/> before the caller's transaction (the state may save the
/// project's default workflow, and a lost race there would abort a transaction), then
/// <see cref="AddAsync"/> inside it.
/// </remarks>
internal static class WorkItemCreation
{
    /// <summary>What is wrong with the request, by field; empty when the item may be created.</summary>
    public static async Task<Dictionary<string, string[]>> ValidateAsync(WorkItemsDbContext db, TenancyDbContext tenancy, IProjectAccess access,
        Guid projectId, CreateWorkItemRequest request, CancellationToken ct)
    {
        var errors = await WorkItemEndpoints.ValidateAsync(db, tenancy, access, request.Type, request.Title, request.StateId, request.AssigneeId, request.TeamId,
            request.ParentId, request.Points, request.EstimateHours, request.RemainingHours, request.CompletedHours, projectId, ct);
        if (request.LabelIds is { Count: > 0 } && await WorkItemEndpoints.ValidateLabelIdsAsync(db, projectId, request.LabelIds, ct) is { } labelIdsError)
            errors["labelIds"] = [labelIdsError];
        return errors;
    }

    /// <summary>
    /// The state the item starts in: the one asked for, or the default workflow's initial state,
    /// creating that workflow first if the project has none. Null while another request is still
    /// creating it. Call it before the transaction.
    /// </summary>
    public static async Task<Guid?> InitialStateAsync(WorkItemsDbContext db, Guid organizationId, Guid projectId, Guid? requested, CancellationToken ct)
    {
        await WorkflowEndpoints.EnsureDefaultAsync(db, organizationId, projectId, ct);
        var defaultWorkflowId = await db.Workflows.Where(x => x.ProjectId == projectId && x.IsDefault).Select(x => x.Id).SingleOrDefaultAsync(ct);
        if (defaultWorkflowId == Guid.Empty) return null;
        return requested ?? await db.WorkflowStates.Where(x => x.WorkflowId == defaultWorkflowId && x.IsInitial).Select(x => x.Id).SingleAsync(ct);
    }

    /// <summary>
    /// The request with the team the item joins: the one asked for, else its parent's, else the
    /// project's default team (none when the project has no default). Call it before the transaction.
    /// </summary>
    public static async Task<CreateWorkItemRequest> WithTeamAsync(WorkItemsDbContext db, TenancyDbContext tenancy, Guid projectId,
        CreateWorkItemRequest request, CancellationToken ct) =>
        request.TeamId is not null ? request
            : request with { TeamId = await WorkItemEndpoints.DefaultTeamAsync(db, tenancy, request.ParentId, projectId, ct) };

    /// <summary>
    /// Adds the validated item, inside the caller's transaction: numbered, ranked last, assigned,
    /// in its parent's open sprint when it is a task, labelled, watched by its author and
    /// assignee, and raising its <c>created</c> change. Nothing is saved yet.
    /// </summary>
    /// <param name="request">Validated, with its team settled by <see cref="WithTeamAsync"/>.</param>
    public static async Task<WorkItem> AddAsync(WorkItemsDbContext db, Guid organizationId, Guid projectId, string projectKey,
        CreateWorkItemRequest request, Guid stateId, string actorId, DateTimeOffset now, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("An item is numbered inside the transaction that inserts it: open one first.");
        var number = await WorkItemEndpoints.NextNumberAsync(db, organizationId, projectId, ct);
        var markdown = request.DescriptionMarkdown?.Trim() ?? "";
        var item = new WorkItem { OrganizationId = organizationId, ProjectId = projectId, ProjectKey = projectKey, Number = number, Type = request.Type, Title = request.Title!.Trim(), DescriptionMarkdown = markdown, DescriptionHtml = WorkItemEndpoints.Render(markdown), StateId = stateId, Priority = request.Priority ?? WorkItemPriority.None, TeamId = request.TeamId, ParentId = request.ParentId, Rank = await ItemRanking.AfterLastAsync(db, projectId, ct), Points = request.Points, EstimateHours = request.EstimateHours, RemainingHours = request.RemainingHours ?? (request.Type is WorkItemType.Task or WorkItemType.Bug ? request.EstimateHours : null), CompletedHours = request.CompletedHours, DueDate = request.DueDate, CreatedBy = actorId, CreatedAt = now, UpdatedAt = now };
        item.Assign(request.AssigneeId, actorId, now);
        db.Items.Add(item);
        // A task created under a story that is in an open sprint is part of that sprint's
        // work; left in the backlog it would be missing from the taskboard and capacity.
        if (item.Type == WorkItemType.Task && item.ParentId is { } parentId
            && await db.Items.Where(x => x.Id == parentId && x.TeamId == item.TeamId && x.SprintId != null).Select(x => x.SprintId).FirstOrDefaultAsync(ct) is { } parentSprint
            && await db.Sprints.AnyAsync(x => x.Id == parentSprint && x.State != SprintState.Completed, ct))
        { item.SprintId = parentSprint; await SprintEndpoints.LogScopeAsync(db, item, null, parentSprint, now, ct); }
        if (request.LabelIds is { Count: > 0 })
            foreach (var labelId in request.LabelIds.Distinct())
                db.ItemLabels.Add(new ItemLabel { OrganizationId = organizationId, ItemId = item.Id, LabelId = labelId, AddedAt = now, AddedBy = actorId });
        await ItemWatcherRules.AddAsync(db, item, actorId, ItemWatchReason.Author, now, ct);
        await ItemWatcherRules.AddAsync(db, item, item.AssigneeId, ItemWatchReason.Assignee, now, ct);
        item.Changed(actorId, "created");
        return item;
    }
}
