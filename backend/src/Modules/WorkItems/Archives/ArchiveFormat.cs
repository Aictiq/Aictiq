using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.SharedKernel.Contracts;

namespace Aictiq.Modules.WorkItems.Archives;

/// <summary>
/// The shape of an Aictiq archive: a ZIP of JSON files, Markdown wiki pages and the attachments
/// byte for byte. <see cref="SchemaVersion"/> is written into every manifest and checked on
/// import; a change that an older importer could not read raises it, and the importer keeps
/// reading every version up to its own.
///
/// People are written as name and email, never as internal ids, so an archive means the same
/// thing in another organization or on another instance: an import matches them to members by
/// email. Items are named by key; sprints, teams, workflow states and board columns by the id
/// they had in the exported project, which only ties the files of one archive together.
/// </summary>
public static class ArchiveFormat
{
    public const string Format = "aictiq-archive";
    public const int SchemaVersion = 1;

    public const string Manifest = "manifest.json";
    public const string Members = "members.json";
    public const string Items = "items.json";
    public const string Sprints = "sprints.json";
    public const string Labels = "labels.json";
    public const string Workflow = "workflow.json";
    public const string Templates = "templates.json";
    public const string Teams = "teams.json";
    public const string WikiIndex = "wiki/pages.json";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        // Titles and Markdown stay readable in the file: "café", not "café".
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}

public sealed record ArchivePerson(string Name, string? Email);

public sealed record ArchiveOrganizationRef(string Slug, string Name);

public sealed record ArchiveProjectInfo(string Key, string Name, string? Description, string Visibility, string? Icon, string? Color, bool Archived);

public sealed record ArchiveCounts(int Items, int Comments, int Attachments, int Sprints, int Labels, int WikiPages, int Teams, int Members);

public sealed record ArchiveMissingAttachment(string? Item, string? WikiPage, string FileName, string Path);

public sealed record ArchiveProjectEntry(string Key, string Name, string Path);

/// <summary>
/// <c>manifest.json</c>. A project archive has <see cref="Project"/> and <see cref="Counts"/>;
/// an organization archive has <see cref="Projects"/>, each a folder holding its own project manifest.
/// </summary>
public sealed record ArchiveManifest(
    string Format, int SchemaVersion, ArchiveScope Scope, DateTimeOffset ExportedAt, ArchivePerson ExportedBy,
    ArchiveOrganizationRef Organization, ArchiveProjectInfo? Project, ArchiveCounts? Counts,
    IReadOnlyList<ArchiveProjectEntry>? Projects, IReadOnlyList<ArchiveMissingAttachment> MissingAttachments);

/// <param name="ProjectRole">Their explicit role on the project; null in an organization's list.</param>
/// <param name="OrganizationRole">Their role in the organization; only in an organization's list.</param>
public sealed record ArchiveMember(string Name, string? Email, bool IsAgent, string? ProjectRole, string? OrganizationRole);

/// <param name="Id">The attachment's id where it was exported, which its download links in Markdown carry.</param>
public sealed record ArchiveAttachment(Guid Id, string Path, string FileName, string ContentType, long SizeBytes, string? Sha256,
    ArchivePerson? UploadedBy, DateTimeOffset CreatedAt, bool Missing);

public sealed record ArchiveReaction(string Emoji, ArchivePerson User, DateTimeOffset CreatedAt);

public sealed record ArchiveComment(Guid Id, Guid? ParentId, ArchivePerson Author, string Body, DateTimeOffset CreatedAt,
    DateTimeOffset? EditedAt, DateTimeOffset? DeletedAt, IReadOnlyList<ArchivePerson> Mentions,
    IReadOnlyList<ArchiveReaction> Reactions, IReadOnlyList<ArchiveAttachment> Attachments);

/// <param name="Target">The other item's key; it may be in another project.</param>
public sealed record ArchiveRelation(ItemRelationKind Kind, string Target);

public sealed record ArchiveLink(ItemLinkKind Kind, string Provider, string ExternalId, string Url, string? Title, string? State, string? Meta, DateTimeOffset CreatedAt);

public sealed record ArchiveItem(
    string Key, int Number, WorkItemType Type, string Title, string Description,
    Guid StateId, string State, WorkItemPriority Priority, ArchivePerson? Assignee, ArchivePerson? Reporter,
    string? Team, Guid? BoardColumnId, Guid? SprintId, string? Parent, string? Rank, string? ExternalRef,
    IReadOnlyList<string> Labels, decimal? Points, decimal? EstimateHours, decimal? RemainingHours, decimal? CompletedHours,
    DateOnly? DueDate, string? Resolution, DateTimeOffset? ResolvedAt, DateTimeOffset? CompletedAt, DateTimeOffset? RemovedAt,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    IReadOnlyList<ArchiveComment> Comments, IReadOnlyList<ArchiveRelation> Relations, IReadOnlyList<ArchiveLink> Links,
    IReadOnlyList<ArchiveAttachment> Attachments);

public sealed record ArchiveCapacity(ArchivePerson User, decimal HoursPerDay, int DaysOff);

/// <param name="Scope">Every item that joined or left the sprint, oldest first, which burndown and
/// velocity are computed from. Absent in an archive written before it was added.</param>
/// <param name="CommittedItems">The sprint report's fixed figures, where the sprint recorded them.</param>
public sealed record ArchiveSprint(Guid Id, string Team, string Name, string Goal, DateOnly StartsOn, DateOnly EndsOn, SprintState State,
    bool AutoCreateNext, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, IReadOnlyList<ArchiveCapacity> Capacities,
    IReadOnlyList<ArchiveScopeChange>? Scope = null, int? CommittedItems = null, decimal? CommittedPoints = null, int? CompletedItems = null,
    decimal? CompletedPoints = null, int? CarriedOverItems = null, decimal? CarriedOverPoints = null);

/// <param name="Item">The item's key.</param>
public sealed record ArchiveScopeChange(string Item, bool Added, decimal? Points, decimal? RemainingHours, DateTimeOffset At);

public sealed record ArchiveLabel(string Name, string? Color, string? Description, string? Group);

public sealed record ArchiveState(Guid Id, string Name, WorkflowStateCategory Category, int Position, string? Color, bool IsInitial);

public sealed record ArchiveTransition(Guid? From, Guid To);

public sealed record ArchiveWorkflow(string Name, bool IsDefault, IReadOnlyList<ArchiveState> States, IReadOnlyList<ArchiveTransition> Transitions);

public sealed record ArchiveTemplate(WorkItemType Type, string Name, string Description, IReadOnlyList<string> DefaultLabels, WorkItemPriority? DefaultPriority, bool IsDefault);

public sealed record ArchiveTeamMember(ArchivePerson User, bool IsLead, decimal? CapacityHoursPerDay);

public sealed record ArchiveBoard(BoardKind Kind, BoardConfig Config);

public sealed record ArchiveTeam(Guid Id, string Key, string Name, bool IsDefault, int SprintLengthDays, int[] WorkingDays, string EstimationUnit,
    string? TimeZone, IReadOnlyList<ArchiveTeamMember> Members, IReadOnlyList<ArchiveBoard> Boards);

/// <param name="Path">The page's Markdown file in the archive.</param>
/// <param name="Permissions">Who may read or write the page; empty means everyone on the project.</param>
public sealed record ArchiveWikiPage(Guid Id, Guid? ParentId, string Slug, string Title, int Position, bool IsFactorySection, string Path,
    ArchivePerson? CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IReadOnlyList<ArchiveWikiPermission> Permissions,
    IReadOnlyList<ArchiveAttachment> Attachments);

/// <param name="Team">The team's key, for a rule naming a team.</param>
/// <param name="User">The person, for a rule naming one.</param>
/// <param name="Role">The project role, for a rule naming one.</param>
public sealed record ArchiveWikiPermission(string? Team, ArchivePerson? User, string? Role, bool Write);

internal static class ArchiveSubjects
{
    public static WikiArchiveSubject Kind(ArchiveWikiPermission rule) =>
        rule.Team is not null ? WikiArchiveSubject.Team : rule.User is not null ? WikiArchiveSubject.User : WikiArchiveSubject.ProjectRole;
}
