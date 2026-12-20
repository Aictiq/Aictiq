using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Events;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.EntityFrameworkCore;
using Npgsql;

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
            catch (DbUpdateException ex) when (attempt < Attempts && LostRace(ex))
            {
                // Someone else wrote the page or the section first. Any other failure is the
                // outbox's to retry or dead-letter.
                db.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>A stale page (its xmin moved) or a page or section another publication inserted first.</summary>
    private static bool LostRace(DbUpdateException ex) =>
        ex is DbUpdateConcurrencyException || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
