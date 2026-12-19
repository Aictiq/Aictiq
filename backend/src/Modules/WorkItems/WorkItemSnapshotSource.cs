using Microsoft.EntityFrameworkCore;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Tenancy;

namespace Aictiq.Modules.WorkItems;

internal sealed class WorkItemSnapshotSource(WorkItemsDbContext db, ICurrentTenant tenant) : IWorkItemSnapshotSource
{
    public async Task<IReadOnlyList<WorkItemSnapshot>> ListAsync(Guid organizationId, Guid? afterId, int take,
        CancellationToken cancellationToken = default)
    {
        if (organizationId == Guid.Empty) return [];
        using var scope = tenant is AmbientCurrentTenant ambient ? ambient.Use(organizationId) : null;
        return await db.Items.AsNoTracking()
            // Cancelled work is not sampled. The state decides, not RemovedAt: a reopened item
            // keeps the time it was cancelled at, and its remaining work is real again.
            .Where(item => !db.WorkflowStates.Any(state => state.Id == item.StateId && state.Category == WorkflowStateCategory.Removed)
                && (afterId == null || item.Id.CompareTo(afterId.Value) > 0))
            .OrderBy(item => item.Id).Take(Math.Clamp(take, 1, 1000))
            .Select(item => new WorkItemSnapshot(item.Id, item.OrganizationId, item.ProjectId,
                item.SprintId == null ? item.TeamId : db.Sprints.Where(sprint => sprint.Id == item.SprintId).Select(sprint => (Guid?)sprint.TeamId).FirstOrDefault(),
                item.StateId,
                item.SprintId, item.Points, item.EstimateHours, item.RemainingHours, item.CompletedHours, item.UpdatedAt))
            .ToListAsync(cancellationToken);
    }
}
