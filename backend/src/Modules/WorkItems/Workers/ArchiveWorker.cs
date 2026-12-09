using Aictiq.Modules.WorkItems.Archives;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel.Persistence;
using Aictiq.SharedKernel.Storage;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aictiq.Modules.WorkItems.Workers;

/// <summary>
/// Runs queued archive exports and imports one at a time, and deletes what has expired: finished
/// exports past their download lifetime and uploads nobody started. A job is claimed with a
/// conditional update, so two worker replicas never run the same one, and a running job whose
/// heartbeat stopped (its worker died) is claimed again from the start.
/// </summary>
public sealed class ArchiveWorker(IServiceScopeFactory scopes, TimeProvider clock, IOptions<ArchiveOptions> options, ILogger<ArchiveWorker> logger) : BackgroundService
{
    private DateTimeOffset _lastSweep = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var worked = await RunExportOnceAsync(token) | await RunImportOnceAsync(token);
                if (clock.GetUtcNow() - _lastSweep > TimeSpan.FromMinutes(5)) { await SweepAsync(token); _lastSweep = clock.GetUtcNow(); }
                if (worked) continue;
            }
            catch (Exception ex) when (!token.IsCancellationRequested) { logger.LogWarning(ex, "Archive worker sweep failed"); }
            try { await Task.Delay(options.Value.SweepInterval, clock, token); } catch (OperationCanceledException) { break; }
        }
    }

    /// <returns>Whether an export was run.</returns>
    public async Task<bool> RunExportOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<WorkItemsDbContext>();
        var now = clock.GetUtcNow(); var stale = now - options.Value.StaleAfter;
        var candidate = await db.ArchiveExportJobs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status == ArchiveExportStatus.Pending || x.Status == ArchiveExportStatus.Running && x.HeartbeatAt < stale)
            .OrderBy(x => x.CreatedAt).Select(x => new { x.Id, x.OrganizationId, x.HeartbeatAt }).FirstOrDefaultAsync(ct);
        if (candidate is null) return false;
        var claimed = await db.ArchiveExportJobs.IgnoreQueryFilters()
            .Where(x => x.Id == candidate.Id && (x.Status == ArchiveExportStatus.Pending || x.Status == ArchiveExportStatus.Running && x.HeartbeatAt == candidate.HeartbeatAt))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ArchiveExportStatus.Running).SetProperty(x => x.HeartbeatAt, now)
                .SetProperty(x => x.StartedAt, x => x.StartedAt ?? now).SetProperty(x => x.Items, 0).SetProperty(x => x.Attachments, 0), ct);
        if (claimed == 0) return false;

        using var current = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(candidate.OrganizationId);
        var job = await db.ArchiveExportJobs.SingleAsync(x => x.Id == candidate.Id, ct);
        logger.LogInformation("Archive export {JobId} started ({Scope})", job.Id, job.Scope);
        try
        {
            await scope.ServiceProvider.GetRequiredService<ArchiveExporter>().RunAsync(job, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            var stored = await db.ArchiveExportJobs.SingleAsync(x => x.Id == job.Id, CancellationToken.None);
            var at = clock.GetUtcNow();
            stored.Status = ArchiveExportStatus.Failed;
            stored.CompletedAt = at;
            stored.Error = exception is ArchiveException ? exception.Message : "The export stopped unexpectedly. Start it again.";
            db.Set<AuditLogEntry>().Add(ArchiveAudit.Entry(stored.OrganizationId, "ArchiveExport", stored.Id, "Status", ArchiveExportStatus.Running.ToString(),
                ArchiveExportStatus.Failed.ToString(), stored.RequestedBy, at));
            await db.SaveChangesAsync(CancellationToken.None);
            if (exception is not ArchiveException) logger.LogError(exception, "Archive export {JobId} failed", job.Id);
            return true;
        }
        logger.LogInformation("Archive export {JobId} completed: {Items} items, {Attachments} attachments, {Missing} missing", job.Id, job.Items, job.Attachments, job.MissingAttachments);
        return true;
    }

    /// <returns>Whether an import was run.</returns>
    public async Task<bool> RunImportOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<WorkItemsDbContext>();
        var now = clock.GetUtcNow(); var stale = now - options.Value.StaleAfter;
        var candidate = await db.ArchiveImportJobs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status == ArchiveImportStatus.Pending || x.Status == ArchiveImportStatus.Running && x.HeartbeatAt < stale)
            .OrderBy(x => x.CreatedAt).Select(x => new { x.Id, x.OrganizationId, x.HeartbeatAt }).FirstOrDefaultAsync(ct);
        if (candidate is null) return false;
        var claimed = await db.ArchiveImportJobs.IgnoreQueryFilters()
            .Where(x => x.Id == candidate.Id && (x.Status == ArchiveImportStatus.Pending || x.Status == ArchiveImportStatus.Running && x.HeartbeatAt == candidate.HeartbeatAt))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ArchiveImportStatus.Running).SetProperty(x => x.HeartbeatAt, now).SetProperty(x => x.StartedAt, x => x.StartedAt ?? now), ct);
        if (claimed == 0) return false;

        using var current = scope.ServiceProvider.GetRequiredService<AmbientCurrentTenant>().Use(candidate.OrganizationId);
        var job = await db.ArchiveImportJobs.SingleAsync(x => x.Id == candidate.Id, ct);
        logger.LogInformation("Archive import {JobId} started: {Projects} projects", job.Id, job.Projects.Count);
        try
        {
            await scope.ServiceProvider.GetRequiredService<ArchiveImporter>().RunAsync(job, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The importer has already rolled back and recorded the failure.
            logger.LogError(exception, "Archive import {JobId} failed", job.Id);
            return true;
        }
        var ended = await db.ArchiveImportJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id, CancellationToken.None);
        logger.LogInformation("Archive import {JobId} ended {Status} with {Failures} failures", ended.Id, ended.Status, ended.Failures.Count);
        return true;
    }

    /// <summary>Deletes expired downloads and abandoned uploads. Public for deterministic tests.</summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkItemsDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IBlobStorage>();
        var now = clock.GetUtcNow();
        var removed = 0;
        // A worker has no current tenant: a deliberate global scan, bounded by expiry.
        // A worker has no current tenant: a deliberate global scan, bounded by expiry, written
        // with set-based statements that name each row by id.
        var expired = await db.ArchiveExportJobs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.ObjectKey != null && x.ExpiresAt != null && x.ExpiresAt <= now).OrderBy(x => x.ExpiresAt).Take(100)
            .Select(x => new { x.Id, x.ObjectKey }).ToListAsync(ct);
        foreach (var job in expired)
        {
            await storage.DeleteAsync(job.ObjectKey!, ct);
            removed += await db.ArchiveExportJobs.IgnoreQueryFilters().Where(x => x.Id == job.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ObjectKey, (string?)null).SetProperty(x => x.Status, ArchiveExportStatus.Expired), ct);
        }
        var cutoff = now - options.Value.UploadLifetime;
        var abandoned = await db.ArchiveImportJobs.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Status == ArchiveImportStatus.Uploaded && x.CreatedAt < cutoff).OrderBy(x => x.CreatedAt).Take(100)
            .Select(x => new { x.Id, x.ObjectKey }).ToListAsync(ct);
        foreach (var job in abandoned)
        {
            if (job.ObjectKey is { } key) await storage.DeleteAsync(key, ct);
            removed += await db.ArchiveImportJobs.IgnoreQueryFilters().Where(x => x.Id == job.Id && x.Status == ArchiveImportStatus.Uploaded).ExecuteDeleteAsync(ct);
        }
        return removed;
    }
}
