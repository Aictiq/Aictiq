using System.IO.Compression;
using System.Text.Json;
using Aictiq.Modules.WorkItems.Domain;

namespace Aictiq.Modules.WorkItems.Archives;

/// <summary>What an uploaded archive holds, read from its manifests before anything is imported.</summary>
public sealed record ArchiveContents(ArchiveScope Scope, int SchemaVersion, string? SourceOrganization, DateTimeOffset ExportedAt,
    IReadOnlyList<ArchiveImportProject> Projects);

/// <summary>
/// Reads an Aictiq archive. Every path is resolved inside the archive's own folder for the
/// project, so a crafted manifest cannot point the import at another project's files, and every
/// file is size-checked before it is parsed.
/// </summary>
public sealed class ArchiveReader(ZipArchive zip)
{
    /// <summary>JSON files are parsed whole; nothing a real export writes comes close to this.</summary>
    private const long MaxJsonBytes = 1L * 1024 * 1024 * 1024;

    public ZipArchive Zip => zip;

    public static ArchiveContents Inspect(ZipArchive zip)
    {
        var reader = new ArchiveReader(zip);
        var manifest = reader.Read<ArchiveManifest>("", ArchiveFormat.Manifest) ?? throw new ArchiveException("This is not an Aictiq archive: it has no manifest.json.");
        if (!string.Equals(manifest.Format, ArchiveFormat.Format, StringComparison.Ordinal))
            throw new ArchiveException("This is not an Aictiq archive: its manifest.json is not one Aictiq wrote.");
        if (manifest.SchemaVersion < 1 || manifest.SchemaVersion > ArchiveFormat.SchemaVersion)
            throw new ArchiveException($"This archive uses format version {manifest.SchemaVersion}, which this version of Aictiq cannot read. Update Aictiq, then import it again.");

        var projects = new List<ArchiveImportProject>();
        if (manifest.Scope == ArchiveScope.Project)
        {
            projects.Add(reader.Describe("", manifest));
        }
        else
        {
            foreach (var entry in manifest.Projects ?? [])
            {
                var prefix = NormalizeFolder(entry.Path);
                var inner = reader.Read<ArchiveManifest>(prefix, ArchiveFormat.Manifest)
                    ?? throw new ArchiveException($"The archive lists project {entry.Key}, but its folder has no manifest.json.");
                if (inner.Scope != ArchiveScope.Project || inner.Project is null) throw new ArchiveException($"The manifest of project {entry.Key} is not a project manifest.");
                projects.Add(reader.Describe(prefix, inner));
            }
        }
        if (projects.Count == 0) throw new ArchiveException("The archive holds no projects.");
        if (projects.Select(p => p.SourceKey).Distinct(StringComparer.OrdinalIgnoreCase).Count() != projects.Count)
            throw new ArchiveException("The archive lists the same project key twice.");
        return new ArchiveContents(manifest.Scope, manifest.SchemaVersion, manifest.Organization?.Name, manifest.ExportedAt, projects);
    }

    private ArchiveImportProject Describe(string prefix, ArchiveManifest manifest)
    {
        if (manifest.Project is not { } project || string.IsNullOrWhiteSpace(project.Key))
            throw new ArchiveException("A project manifest in this archive names no project.");
        foreach (var required in new[] { ArchiveFormat.Items, ArchiveFormat.Workflow })
            if (Entry(prefix, required) is null) throw new ArchiveException($"Project {project.Key} has no {required} in the archive.");
        var counts = manifest.Counts ?? new ArchiveCounts(0, 0, 0, 0, 0, 0, 0, 0);
        return new ArchiveImportProject(project.Key.Trim().ToUpperInvariant(), prefix, string.IsNullOrWhiteSpace(project.Name) ? project.Key : project.Name.Trim(),
            counts.Items, counts.Attachments, counts.WikiPages);
    }

    public T? Read<T>(string prefix, string name)
    {
        var entry = Entry(prefix, name);
        if (entry is null) return default;
        if (entry.Length > MaxJsonBytes) throw new ArchiveException($"{prefix}{name} is too large to read.");
        try
        {
            using var stream = entry.Open();
            return JsonSerializer.Deserialize<T>(stream, ArchiveFormat.Json);
        }
        catch (JsonException exception)
        {
            throw new ArchiveException($"{prefix}{name} could not be read: {exception.Message}");
        }
        catch (InvalidDataException)
        {
            throw new ArchiveException($"{prefix}{name} is damaged in the archive.");
        }
    }

    public string? ReadText(string prefix, string path)
    {
        var entry = Entry(prefix, path);
        if (entry is null) return null;
        if (entry.Length > MaxJsonBytes) throw new ArchiveException($"{prefix}{path} is too large to read.");
        using var stream = entry.Open();
        using var text = new StreamReader(stream);
        return text.ReadToEnd();
    }

    /// <summary>The file at <paramref name="path"/> inside the project's folder, or null. Paths that climb out are refused.</summary>
    public ZipArchiveEntry? Entry(string prefix, string path)
    {
        var relative = path.Replace('\\', '/').TrimStart('/');
        if (relative.Split('/').Any(segment => segment is ".." or ".")) return null;
        return zip.GetEntry(prefix + relative);
    }

    private static string NormalizeFolder(string path)
    {
        var folder = path.Replace('\\', '/').Trim('/');
        if (folder.Length == 0 || folder.Split('/').Any(segment => segment is ".." or "." or "")) throw new ArchiveException($"The archive names a project folder \"{path}\" that is not valid.");
        return folder + "/";
    }
}
