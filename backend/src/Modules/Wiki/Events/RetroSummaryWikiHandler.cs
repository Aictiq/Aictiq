using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Events;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace Aictiq.Modules.Wiki.Events;

/// <summary>
/// A done retro's summary becomes (or rewrites) its page in the project's Retros section. A
/// replay finds the page holding the same summary and adds nothing; a write that lost a race
/// is tried again from the start, with a fresh summary (<see cref="WikiRetroPages"/>).
/// </summary>
public sealed class RetroSummaryWikiHandler(WikiDbContext db, WikiRetroPages pages, ICurrentTenant currentTenant)
    : IDomainEventHandler<RetroSummaryRequested>
{
    /// <summary>Enough for every publication of one project's first retros landing at once: each loses at most once to the section and once to its page.</summary>
    private const int Attempts = 5;

    public async Task HandleAsync(RetroSummaryRequested @event, CancellationToken cancellationToken)
    {
        using var tenant = currentTenant is AmbientCurrentTenant ambient ? ambient.Use(@event.OrganizationId) : null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await pages.PublishAsync(@event.OrganizationId, @event.ProjectId, @event.RetroId, @event.ActorId, cancellationToken);
                return;
            }
            catch (DbUpdateException) when (attempt < Attempts)
            {
                // A concurrency or unique violation: someone else wrote the page or the section first.
                db.ChangeTracker.Clear();
            }
        }
    }
}
