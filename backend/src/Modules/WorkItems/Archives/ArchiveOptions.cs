namespace Aictiq.Modules.WorkItems.Archives;

/// <summary>Limits and timings of archive export and import, bound from the <c>Archives</c> section.</summary>
public sealed class ArchiveOptions
{
    public const string SectionName = "Archives";

    /// <summary>How long a finished export can be downloaded before it is deleted.</summary>
    public TimeSpan DownloadLifetime { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How long an uploaded archive waits to be started before it is discarded.</summary>
    public TimeSpan UploadLifetime { get; set; } = TimeSpan.FromDays(1);

    /// <summary>The largest archive an import accepts.</summary>
    public long MaxImportBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    /// <summary>A running job whose heartbeat is older than this lost its worker and is claimed again.</summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromMinutes(10);

    public TimeSpan SweepInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Where archives are written while they are built or read. Defaults to the system temp folder.</summary>
    public string? WorkingDirectory { get; set; }

    internal string TempFile() => Path.Combine(
        string.IsNullOrWhiteSpace(WorkingDirectory) ? Path.GetTempPath() : WorkingDirectory, $"aictiq-archive-{Guid.NewGuid():N}.zip");
}
