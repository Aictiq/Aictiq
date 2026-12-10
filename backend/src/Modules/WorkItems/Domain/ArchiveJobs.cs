using Aictiq.SharedKernel.Domain;

namespace Aictiq.Modules.WorkItems.Domain;

public enum ArchiveScope : short { Project, Organization }

public enum ArchiveExportStatus : short { Pending, Running, Completed, Failed, Expired }

/// <summary>
/// One requested export of a project, or of the whole organization, into a ZIP archive. The API
/// queues it; Workers write the archive to object storage and record where. Only the person who
/// asked for it can download it, and only until <see cref="ExpiresAt"/>: after that the object is
/// deleted and the row stays as the record that the export happened.
/// </summary>
public sealed class ArchiveExportJob : TenantEntity
{
    public ArchiveScope Scope { get; init; }
    /// <summary>Null for an organization export.</summary>
    public Guid? ProjectId { get; init; }
    public string? ProjectKey { get; init; }
    public required string OrganizationSlug { get; init; }
    public required string RequestedBy { get; init; }
    public ArchiveExportStatus Status { get; set; }
    public int TotalSteps { get; set; }
    public int ProcessedSteps { get; set; }
    public int Items { get; set; }
    public int Attachments { get; set; }
    public int MissingAttachments { get; set; }
    /// <summary>Where the finished archive is stored; null until it is, and again once it expired.</summary>
    public string? ObjectKey { get; set; }
    public string? FileName { get; set; }
    public long? SizeBytes { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; set; }
    /// <summary>Touched as the export makes progress, so one whose worker died is picked up again.</summary>
    public DateTimeOffset? HeartbeatAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
}

public enum ArchiveImportStatus : short { Uploaded, Pending, Running, Completed, Failed }

/// <summary>What an uploaded archive holds, read from its manifest when it was uploaded.</summary>
/// <param name="TargetKey">The key the project is created under, once the import was started.</param>
/// <param name="ProjectId">The project the import created; null until then, and again if it was rolled back.</param>
public sealed record ArchiveImportProject(string SourceKey, string Path, string Name, int Items, int Attachments, int WikiPages,
    string? TargetKey = null, Guid? ProjectId = null, bool Created = false);

/// <summary>Something one project of an import could not bring across; the rest carried on.</summary>
public sealed record ArchiveImportFailure(string? Project, string Kind, string Reason);

/// <summary>
/// An uploaded Aictiq archive and its import into new projects. Upload and start are separate
/// steps so the admin sees what is in the archive, and picks a new key for any that is taken,
/// before anything is created. An import never merges into an existing project, and one that
/// fails removes every project it created.
/// </summary>
public sealed class ArchiveImportJob : TenantEntity
{
    public required string OrganizationSlug { get; init; }
    public required string RequestedBy { get; init; }
    public ArchiveScope Scope { get; init; }
    public required string FileName { get; init; }
    public long SizeBytes { get; init; }
    /// <summary>The uploaded archive in object storage; deleted, and cleared, once the import ended.</summary>
    public string? ObjectKey { get; set; }
    public string? SourceOrganization { get; init; }
    public DateTimeOffset? ExportedAt { get; init; }
    public int SchemaVersion { get; init; }
    public List<ArchiveImportProject> Projects { get; set; } = [];
    public ArchiveImportStatus Status { get; set; }
    public int TotalSteps { get; set; }
    public int ProcessedSteps { get; set; }
    public List<ArchiveImportFailure> Failures { get; set; } = [];
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? HeartbeatAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}
