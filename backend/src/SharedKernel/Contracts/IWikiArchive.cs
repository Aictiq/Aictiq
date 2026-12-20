namespace Aictiq.SharedKernel.Contracts;

/// <summary>Who a wiki page rule names, as the archive spells it.</summary>
public enum WikiArchiveSubject { Team, User, ProjectRole }

/// <param name="SubjectId">A team id, a user id or a project role name, in the project it was read from.</param>
/// <param name="Write">Whether the rule grants writing, not only reading.</param>
public sealed record WikiArchivePermission(WikiArchiveSubject Subject, string SubjectId, bool Write);

/// <summary>
/// One wiki page as an archive carries it: its place in the tree, its current Markdown and its
/// access rules. Ids are the ones of the project it came from; a restore maps them.
/// </summary>
public sealed record WikiArchivePage(
    Guid Id, Guid? ParentId, string Slug, string Title, int Position, bool IsFactorySection, string Markdown,
    string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IReadOnlyList<WikiArchivePermission> Permissions)
{
    /// <summary>
    /// The root of the project's Retros section, where done retros publish their summaries.
    /// False in an archive written before it existed. Which retro a page summarises is not
    /// carried: a restored page is an ordinary copy, and the restored project's retros write their own.
    /// </summary>
    public bool IsRetrosSection { get; init; }
}

/// <summary>
/// Reads a project's wiki for an export and writes one back for an import, answered by Wiki,
/// so WorkItems can build and restore a whole-project archive without Wiki's tables.
/// </summary>
public interface IWikiArchive
{
    /// <summary>Every page <paramref name="userId"/> may read, each parent before its children.</summary>
    Task<IReadOnlyList<WikiArchivePage>> ExportAsync(Guid projectId, string userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes <paramref name="pages"/> into a new project, keeping their tree, slugs, order and
    /// rules. A page the project already has at the same place and slug (the Home page made when
    /// the project was created) is given the archived content rather than duplicated.
    /// </summary>
    /// <returns>The archived page id to the id it has now.</returns>
    Task<IReadOnlyDictionary<Guid, Guid>> ImportAsync(
        Guid organizationId, Guid projectId, string actorId, IReadOnlyList<WikiArchivePage> pages,
        CancellationToken cancellationToken = default);
}

/// <summary>No Wiki module means no pages to export and none restored.</summary>
public sealed class NullWikiArchive : IWikiArchive
{
    public Task<IReadOnlyList<WikiArchivePage>> ExportAsync(Guid projectId, string userId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<WikiArchivePage>>([]);

    public Task<IReadOnlyDictionary<Guid, Guid>> ImportAsync(
        Guid organizationId, Guid projectId, string actorId, IReadOnlyList<WikiArchivePage> pages,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, Guid>>(new Dictionary<Guid, Guid>());
}
