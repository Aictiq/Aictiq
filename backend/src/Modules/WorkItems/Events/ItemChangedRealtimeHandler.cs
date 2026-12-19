using Aictiq.Modules.WorkItems.Contracts;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Events;

namespace Aictiq.Modules.WorkItems.Events;

/// <summary>
/// Tells the people looking at a project that an item changed. <see cref="ItemChanged"/> is
/// an integration event, so this runs in Workers from the outbox - registered with the
/// API's in-process handlers it never ran at all, and no item edit reached a browser.
///
/// At-least-once delivery needs no database guard here: the message is an instruction to
/// refetch, and a replay only refetches again.
/// </summary>
public sealed class ItemChangedRealtimeHandler(IRealtimePublisher publisher) : IDomainEventHandler<ItemChanged>
{
    public Task HandleAsync(ItemChanged e, CancellationToken ct) => publisher.PublishAsync(e.ProjectId, "item.changed",
        new { id = e.ItemId, key = e.Key, actorId = e.ActorId, changedFields = e.ChangedFields }, ct);
}

/// <summary>
/// A bulk edit changes priority, assignee, team, sprint and labels without an
/// <see cref="ItemChanged"/> per row (only a state change raises one), so its one summary
/// event is what tells other browsers to refetch. One message for the whole batch: the
/// screens refetch their lists once rather than once per selected row.
/// </summary>
/// <remarks>Keys ride along so open item pages refresh too, but only up to the bulk edit's own
/// limit: a NOTIFY payload is capped at 8000 bytes, and an empty list still refetches every list.
/// Older outbox rows, or a caller past the limit, get the empty list rather than a dead letter.</remarks>
public sealed class ItemsBulkUpdatedRealtimeHandler(IRealtimePublisher publisher) : IDomainEventHandler<ItemsBulkUpdated>
{
    public const int MaxKeys = 100;

    public Task HandleAsync(ItemsBulkUpdated e, CancellationToken ct) => publisher.PublishAsync(e.ProjectId, "items.changed",
        new { keys = e.Keys.Count <= MaxKeys ? e.Keys : [], actorId = e.ActorId }, ct);
}

/// <summary>Deleted items leave every backlog, board and sprint they were on. Their keys are gone with
/// the rows, so the message names none: the lists refetch, and an item page open on one finds it missing.</summary>
public sealed class WorkItemsDeletedRealtimeHandler(IRealtimePublisher publisher) : IDomainEventHandler<WorkItemsDeleted>
{
    public Task HandleAsync(WorkItemsDeleted e, CancellationToken ct) => publisher.PublishAsync(e.ProjectId, "items.changed",
        new { keys = Array.Empty<string>(), actorId = e.ActorId }, ct);
}
