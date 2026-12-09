using System.IO.Compression;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.WorkItems.Archives;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Persistence;
using Aictiq.SharedKernel.Storage;
using Aictiq.SharedKernel.Tenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Aictiq.Modules.WorkItems.Endpoints;

public sealed record ArchiveExportView(Guid Id, ArchiveScope Scope, string? ProjectKey, ArchiveExportStatus Status, int TotalSteps, int ProcessedSteps,
    int Items, int Attachments, int MissingAttachments, string? FileName, long? SizeBytes, string? Error,
    DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, DateTimeOffset? ExpiresAt, string? DownloadUrl);

public sealed record ArchiveImportProjectView(string SourceKey, string Name, int Items, int Attachments, int WikiPages,
    bool KeyTaken, string SuggestedKey, string? TargetKey, bool Created);

public sealed record ArchiveImportView(Guid Id, string FileName, long SizeBytes, ArchiveScope Scope, ArchiveImportStatus Status,
    string? SourceOrganization, DateTimeOffset? ExportedAt, IReadOnlyList<ArchiveImportProjectView> Projects, int TotalSteps, int ProcessedSteps,
    IReadOnlyList<ArchiveImportFailure> Failures, string? Error, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt);

/// <param name="Keys">The archived project key to the key its new project gets. A project left out keeps its archived key.</param>
public sealed record StartArchiveImportRequest(IReadOnlyDictionary<string, string>? Keys);

/// <summary>
/// Export a project or the whole organization as a ZIP archive, and import such an archive as
/// new projects. Both run in Workers; these endpoints queue them, report progress and hand out
/// the result.
///
/// A project export is for anyone who works on the project: Members and Admins, never Guests.
/// The organization export and every import are for its Owners and Admins. An export holds what
/// its requester can read, so it is theirs alone to download.
/// </summary>
public static class ArchiveEndpoints
{
    public const string ExportAudit = "ArchiveExport";
    public const string ImportAudit = "ArchiveImport";

    public static IEndpointRouteBuilder MapArchiveEndpoints(this IEndpointRouteBuilder api)
    {
        var project = api.MapGroup("/orgs/{orgSlug}/projects/{projectKey}/archive-exports").WithTags("Archives").RequireAuthorization();
        project.MapPost("", StartProjectExport).RequireProjectRole(ProjectRole.Member).RequireScope(Scopes.Read);
        project.MapGet("", ListProjectExports).RequireProjectRole(ProjectRole.Member).RequireScope(Scopes.Read);
        project.MapGet("/{exportId:guid}", GetProjectExport).RequireProjectRole(ProjectRole.Member).RequireScope(Scopes.Read);
        project.MapGet("/{exportId:guid}/download", DownloadProjectExport).RequireProjectRole(ProjectRole.Member).RequireScope(Scopes.Read);

        var organization = api.MapGroup("/orgs/{orgSlug}/archive-exports").WithTags("Archives").RequireAuthorization();
        organization.MapPost("", StartOrganizationExport).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Read);
        organization.MapGet("", ListOrganizationExports).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Read);
        organization.MapGet("/{exportId:guid}", GetOrganizationExport).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Read);
        organization.MapGet("/{exportId:guid}/download", DownloadOrganizationExport).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Read);

        var imports = api.MapGroup("/orgs/{orgSlug}/archive-imports").WithTags("Archives").RequireAuthorization();
        imports.MapPost("", Upload).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Write).DisableAntiforgery()
            .Accepts<IFormFile>("multipart/form-data").Produces<ArchiveImportView>(StatusCodes.Status201Created);
        imports.MapPost("/{importId:guid}/start", Start).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Write);
        imports.MapGet("", ListImports).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Read);
        imports.MapGet("/{importId:guid}", GetImport).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Read);
        imports.MapDelete("/{importId:guid}", Discard).RequireOrgRole(OrgRole.Admin).RequireScope(Scopes.Write);
        return api;
    }

    // Exports.

    private static Task<IResult> StartProjectExport(string orgSlug, HttpContext http, WorkItemsDbContext db, ICurrentUser user, ICurrentTenant tenant, TimeProvider clock, CancellationToken ct)
    {
        var project = http.ResolvedProject()!;
        return StartExportAsync(db, user, tenant, clock, orgSlug, ArchiveScope.Project, project.Id, project.Key, ct);
    }

    private static Task<IResult> StartOrganizationExport(string orgSlug, WorkItemsDbContext db, ICurrentUser user, ICurrentTenant tenant, TimeProvider clock, CancellationToken ct) =>
        StartExportAsync(db, user, tenant, clock, orgSlug, ArchiveScope.Organization, null, null, ct);

    private static async Task<IResult> StartExportAsync(WorkItemsDbContext db, ICurrentUser user, ICurrentTenant tenant, TimeProvider clock,
        string orgSlug, ArchiveScope scope, Guid? projectId, string? projectKey, CancellationToken ct)
    {
        var userId = user.UserId!;
        if (await db.ArchiveExportJobs.AnyAsync(x => x.RequestedBy == userId && x.Scope == scope && x.ProjectId == projectId
                && (x.Status == ArchiveExportStatus.Pending || x.Status == ArchiveExportStatus.Running), ct))
            return Results.Problem("An export you started is still running. Wait for it to finish.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);
        var now = clock.GetUtcNow();
        var job = new ArchiveExportJob
        {
            OrganizationId = tenant.OrganizationId!.Value, Scope = scope, ProjectId = projectId, ProjectKey = projectKey, OrganizationSlug = orgSlug.ToLowerInvariant(),
            RequestedBy = userId, Status = ArchiveExportStatus.Pending, CreatedAt = now,
        };
        db.ArchiveExportJobs.Add(job);
        db.Set<AuditLogEntry>().Add(ArchiveAudit.Entry(job.OrganizationId, ExportAudit, job.Id, AuditLogEntry.CreatedMarker, null,
            scope == ArchiveScope.Project ? $"Project {projectKey}" : "Organization", userId, now));
        await db.SaveChangesAsync(ct);
        var view = ExportView(job, orgSlug, now);
        return Results.Accepted(view.DownloadUrl ?? ExportUrl(job, orgSlug), view);
    }

    private static async Task<IResult> ListProjectExports(string orgSlug, HttpContext http, WorkItemsDbContext db, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        var projectId = http.ResolvedProjectId()!.Value;
        var jobs = await db.ArchiveExportJobs.AsNoTracking().Where(x => x.Scope == ArchiveScope.Project && x.ProjectId == projectId && x.RequestedBy == user.UserId)
            .OrderByDescending(x => x.CreatedAt).Take(10).ToListAsync(ct);
        var now = clock.GetUtcNow();
        return Results.Ok(jobs.Select(x => ExportView(x, orgSlug, now)).ToList());
    }

    private static async Task<IResult> ListOrganizationExports(string orgSlug, WorkItemsDbContext db, ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        var jobs = await db.ArchiveExportJobs.AsNoTracking().Where(x => x.Scope == ArchiveScope.Organization && x.RequestedBy == user.UserId)
            .OrderByDescending(x => x.CreatedAt).Take(10).ToListAsync(ct);
        var now = clock.GetUtcNow();
        return Results.Ok(jobs.Select(x => ExportView(x, orgSlug, now)).ToList());
    }

    private static async Task<IResult> GetProjectExport(Guid exportId, string orgSlug, HttpContext http, WorkItemsDbContext db, ICurrentUser user, TimeProvider clock, CancellationToken ct) =>
        await FindExportAsync(db, user, exportId, ArchiveScope.Project, http.ResolvedProjectId(), ct) is { } job ? Results.Ok(ExportView(job, orgSlug, clock.GetUtcNow())) : Results.NotFound();

    private static async Task<IResult> GetOrganizationExport(Guid exportId, string orgSlug, WorkItemsDbContext db, ICurrentUser user, TimeProvider clock, CancellationToken ct) =>
        await FindExportAsync(db, user, exportId, ArchiveScope.Organization, null, ct) is { } job ? Results.Ok(ExportView(job, orgSlug, clock.GetUtcNow())) : Results.NotFound();

    private static async Task<IResult> DownloadProjectExport(Guid exportId, HttpContext http, WorkItemsDbContext db, ICurrentUser user, IBlobStorage storage, TimeProvider clock, CancellationToken ct) =>
        await DownloadAsync(http, await FindExportAsync(db, user, exportId, ArchiveScope.Project, http.ResolvedProjectId(), ct), storage, clock, ct);

    private static async Task<IResult> DownloadOrganizationExport(Guid exportId, HttpContext http, WorkItemsDbContext db, ICurrentUser user, IBlobStorage storage, TimeProvider clock, CancellationToken ct) =>
        await DownloadAsync(http, await FindExportAsync(db, user, exportId, ArchiveScope.Organization, null, ct), storage, clock, ct);

    /// <summary>Only its requester's: an export holds what they may read, which another member may not.</summary>
    private static Task<ArchiveExportJob?> FindExportAsync(WorkItemsDbContext db, ICurrentUser user, Guid exportId, ArchiveScope scope, Guid? projectId, CancellationToken ct) =>
        db.ArchiveExportJobs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == exportId && x.Scope == scope && x.ProjectId == projectId && x.RequestedBy == user.UserId, ct);

    private static async Task<IResult> DownloadAsync(HttpContext http, ArchiveExportJob? job, IBlobStorage storage, TimeProvider clock, CancellationToken ct)
    {
        if (job is null) return Results.NotFound();
        if (job.Status == ArchiveExportStatus.Expired || job.Status == ArchiveExportStatus.Completed && job.ExpiresAt <= clock.GetUtcNow())
            return Results.Problem("This export has expired and its file was deleted. Start a new export.", statusCode: StatusCodes.Status410Gone);
        if (job.Status != ArchiveExportStatus.Completed || job.ObjectKey is null) return Results.NotFound();
        var blob = await storage.OpenReadAsync(job.ObjectKey, ct);
        if (blob is null) return Results.Problem("This export's file is no longer stored. Start a new export.", statusCode: StatusCodes.Status410Gone);
        http.Response.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileNameStar = job.FileName ?? "aictiq-export.zip" }.ToString();
        http.Response.Headers.CacheControl = "private, no-store";
        if (blob.ContentLength > 0) http.Response.ContentLength = blob.ContentLength;
        return Results.Stream(blob.Content, "application/zip");
    }

    private static string ExportUrl(ArchiveExportJob job, string orgSlug) => job.Scope == ArchiveScope.Project
        ? $"/api/v1/orgs/{orgSlug}/projects/{job.ProjectKey}/archive-exports/{job.Id}"
        : $"/api/v1/orgs/{orgSlug}/archive-exports/{job.Id}";

    internal static ArchiveExportView ExportView(ArchiveExportJob job, string orgSlug, DateTimeOffset now)
    {
        var expired = job.Status == ArchiveExportStatus.Expired || job.Status == ArchiveExportStatus.Completed && job.ExpiresAt <= now;
        var downloadable = job.Status == ArchiveExportStatus.Completed && !expired && job.ObjectKey is not null;
        return new(job.Id, job.Scope, job.ProjectKey, expired ? ArchiveExportStatus.Expired : job.Status, job.TotalSteps, job.ProcessedSteps,
            job.Items, job.Attachments, job.MissingAttachments, job.FileName, job.SizeBytes, job.Error, job.CreatedAt, job.StartedAt, job.CompletedAt,
            job.ExpiresAt, downloadable ? ExportUrl(job, orgSlug) + "/download" : null);
    }

    // Imports.

    /// <summary>
    /// Takes the archive as a stream, straight to a temporary file and on to storage: an archive
    /// can be far larger than anything a form should buffer. Its manifests are read here, so a
    /// file that is not an Aictiq archive is refused before anything is queued.
    /// </summary>
    private static async Task<IResult> Upload(string orgSlug, HttpContext http, WorkItemsDbContext db, TenancyDbContext tenancy, ICurrentUser user, ICurrentTenant tenant,
        IBlobStorage storage, IOptions<ArchiveOptions> options, TimeProvider clock, CancellationToken ct)
    {
        var policy = options.Value;
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit) bodyLimit.MaxRequestBodySize = policy.MaxImportBytes + 1024 * 1024;
        if (!MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var mediaType) || !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value is not { Length: > 0 } boundary)
            return FileProblem("Upload the archive as multipart/form-data, in a field named file.");

        var path = policy.TempFile();
        try
        {
            string? fileName = null; long size = 0;
            var reader = new MultipartReader(boundary, http.Request.Body);
            for (var section = await reader.ReadNextSectionAsync(ct); section is not null; section = await reader.ReadNextSectionAsync(ct))
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) || !disposition.IsFileDisposition()
                    || !string.Equals(HeaderUtilities.RemoveQuotes(disposition.Name).Value, "file", StringComparison.Ordinal))
                    continue;
                fileName = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value;
                await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                var buffer = new byte[81920];
                for (int read; (read = await section.Body.ReadAsync(buffer, ct)) > 0;)
                {
                    size += read;
                    if (size > policy.MaxImportBytes) return FileProblem($"Archives are limited to {policy.MaxImportBytes / 1024 / 1024 / 1024} GB.");
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                break;
            }
            if (fileName is null || size == 0) return FileProblem("Choose a non-empty Aictiq archive (.zip) to import.");

            ArchiveContents contents;
            await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous))
            {
                try
                {
                    using var zip = new ZipArchive(file, ZipArchiveMode.Read);
                    contents = ArchiveReader.Inspect(zip);
                }
                catch (ArchiveException exception) { return FileProblem(exception.Message); }
                catch (InvalidDataException) { return FileProblem("This file is not a ZIP archive, or it is damaged."); }
            }

            var now = clock.GetUtcNow();
            var name = Path.GetFileName(fileName.Replace('\\', '/'));
            var job = new ArchiveImportJob
            {
                OrganizationId = tenant.OrganizationId!.Value, OrganizationSlug = orgSlug.ToLowerInvariant(), RequestedBy = user.UserId!, Scope = contents.Scope,
                FileName = name.Length is > 0 and <= 255 ? name : "archive.zip", SizeBytes = size, SourceOrganization = contents.SourceOrganization is { Length: > 200 } s ? s[..200] : contents.SourceOrganization,
                ExportedAt = contents.ExportedAt, SchemaVersion = contents.SchemaVersion, Projects = [.. contents.Projects], Status = ArchiveImportStatus.Uploaded, CreatedAt = now,
            };
            job.ObjectKey = $"org/{job.OrganizationId}/imports/{job.Id}/archive.zip";
            await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous))
                await storage.PutAsync(job.ObjectKey, file, "application/zip", ct);
            db.ArchiveImportJobs.Add(job);
            db.Set<AuditLogEntry>().Add(ArchiveAudit.Entry(job.OrganizationId, ImportAudit, job.Id, AuditLogEntry.CreatedMarker, null,
                $"{job.FileName}: {string.Join(", ", job.Projects.Select(p => p.SourceKey))}", job.RequestedBy, now));
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/v1/orgs/{orgSlug}/archive-imports/{job.Id}", await ImportViewAsync(job, tenancy, ct));
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<IResult> Start(Guid importId, StartArchiveImportRequest request, WorkItemsDbContext db, TenancyDbContext tenancy,
        ICurrentUser user, TimeProvider clock, CancellationToken ct)
    {
        var job = await db.ArchiveImportJobs.FirstOrDefaultAsync(x => x.Id == importId, ct);
        if (job is null) return Results.NotFound();
        if (job.Status != ArchiveImportStatus.Uploaded)
            return Results.Problem("This import has already been started.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);
        var keys = new Dictionary<string, string>(request.Keys ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        var taken = (await tenancy.Projects.AsNoTracking().Select(p => p.Key).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var errors = new Dictionary<string, string[]>();
        var projects = new List<ArchiveImportProject>();
        foreach (var project in job.Projects)
        {
            var key = (keys.GetValueOrDefault(project.SourceKey) ?? project.SourceKey).Trim().ToUpperInvariant();
            var field = $"keys.{project.SourceKey}";
            if (!KeyFormat.IsWellFormed(key)) errors[field] = [$"Use {Project.MinKeyLength}-{Project.MaxKeyLength} letters and digits, starting with a letter."];
            else if (taken.Contains(key)) errors[field] = ["That key is already in use here. Pick another."];
            else if (!chosen.Add(key)) errors[field] = ["Two projects of this import cannot have the same key."];
            projects.Add(project with { TargetKey = key });
        }
        if (errors.Count > 0) return Results.ValidationProblem(errors, type: ProblemTypes.Validation);

        var now = clock.GetUtcNow();
        job.Projects = projects;
        job.Status = ArchiveImportStatus.Pending;
        job.TotalSteps = projects.Sum(p => p.Items + p.Attachments + 1);
        db.Set<AuditLogEntry>().Add(ArchiveAudit.Entry(job.OrganizationId, ImportAudit, job.Id, "Status", ArchiveImportStatus.Uploaded.ToString(),
            ArchiveImportStatus.Pending.ToString(), user.UserId, now));
        await db.SaveChangesAsync(ct);
        return Results.Accepted($"/api/v1/orgs/{job.OrganizationSlug}/archive-imports/{job.Id}", await ImportViewAsync(job, tenancy, ct));
    }

    private static async Task<IResult> ListImports(WorkItemsDbContext db, TenancyDbContext tenancy, CancellationToken ct)
    {
        var jobs = await db.ArchiveImportJobs.AsNoTracking().OrderByDescending(x => x.CreatedAt).Take(10).ToListAsync(ct);
        var views = new List<ArchiveImportView>();
        foreach (var job in jobs) views.Add(await ImportViewAsync(job, tenancy, ct));
        return Results.Ok(views);
    }

    private static async Task<IResult> GetImport(Guid importId, WorkItemsDbContext db, TenancyDbContext tenancy, CancellationToken ct) =>
        await db.ArchiveImportJobs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == importId, ct) is { } job
            ? Results.Ok(await ImportViewAsync(job, tenancy, ct)) : Results.NotFound();

    private static async Task<IResult> Discard(Guid importId, WorkItemsDbContext db, IBlobStorage storage, CancellationToken ct)
    {
        var job = await db.ArchiveImportJobs.FirstOrDefaultAsync(x => x.Id == importId, ct);
        if (job is null) return Results.NotFound();
        if (job.Status != ArchiveImportStatus.Uploaded)
            return Results.Problem("Only an import that has not been started can be discarded.", statusCode: StatusCodes.Status409Conflict, type: ProblemTypes.Conflict);
        if (job.ObjectKey is { } key) await storage.DeleteAsync(key, ct);
        db.ArchiveImportJobs.Remove(job);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    internal static async Task<ArchiveImportView> ImportViewAsync(ArchiveImportJob job, TenancyDbContext tenancy, CancellationToken ct)
    {
        var taken = job.Status == ArchiveImportStatus.Uploaded
            ? (await tenancy.Projects.AsNoTracking().Select(p => p.Key).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var suggested = new HashSet<string>(taken, StringComparer.OrdinalIgnoreCase);
        var projects = job.Projects.Select(p =>
        {
            var suggestion = Suggest(p.SourceKey, suggested);
            suggested.Add(suggestion);
            return new ArchiveImportProjectView(p.SourceKey, p.Name, p.Items, p.Attachments, p.WikiPages, taken.Contains(p.SourceKey), suggestion, p.TargetKey,
                p.Created && job.Status == ArchiveImportStatus.Completed);
        }).ToList();
        return new ArchiveImportView(job.Id, job.FileName, job.SizeBytes, job.Scope, job.Status, job.SourceOrganization, job.ExportedAt, projects,
            job.TotalSteps, job.ProcessedSteps, job.Failures, job.Error, job.CreatedAt, job.StartedAt, job.CompletedAt);
    }

    /// <summary>The archived key when it is free here, else the first free one made from it: ABC2, ABC3, ...</summary>
    internal static string Suggest(string key, IReadOnlySet<string> taken)
    {
        var stem = KeyFormat.IsWellFormed(key) ? key : "PRJ";
        if (!taken.Contains(stem)) return stem;
        for (var n = 2; n < 1000; n++)
        {
            var suffix = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var candidate = (stem.Length + suffix.Length > Project.MaxKeyLength ? stem[..(Project.MaxKeyLength - suffix.Length)] : stem) + suffix;
            if (!taken.Contains(candidate)) return candidate;
        }
        return stem;
    }

    private static IResult FileProblem(string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = [message] }, type: ProblemTypes.Validation);
}
