using System.IO.Compression;
using System.Text.RegularExpressions;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.Tenancy.Access;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Outbox;
using Aictiq.SharedKernel.Persistence;
using Aictiq.SharedKernel.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Aictiq.Modules.WorkItems.Archives;

/// <summary>
/// Restores an uploaded archive as new projects. Rows are written directly, as the CSV and Jira
/// imports do, so restoring a thousand comments does not mail a thousand notifications.
///
/// All or nothing per import: when anything fails, every project this import created is deleted
/// the way a project is deleted by hand, and the modules that keep rows beside it purge them from
/// the same <see cref="ProjectDeleted"/> event. A project is created private, with only its
/// importer on it, and takes the visibility the archive gives it once everything is in.
///
/// People are matched by email to members of this organization. Anyone else is left out of the
/// field they held, and their name is kept in the text instead.
/// </summary>
public sealed partial class ArchiveImporter(WorkItemsDbContext db, TenancyDbContext tenancy, IUserDirectory directory, IWikiArchive wiki,
    IBlobStorage storage, IPlanLimits planLimits, IOptions<AttachmentsOptions> attachmentOptions, IOptions<ArchiveOptions> options,
    HybridCache cache, NpgsqlDataSource dataSource, TimeProvider clock)
{
    public const int MaxFailures = 500;
    private const int Batch = 200;
    private AttachmentsOptions AttachmentPolicy => attachmentOptions.Value;

    public async Task RunAsync(ArchiveImportJob job, CancellationToken ct)
    {
        var path = options.Value.TempFile();
        try
        {
            // A job picked up again after its worker died starts over from nothing.
            await RollbackAsync(job, ct);
            job.Failures = [];
            job.ProcessedSteps = 0;
            if (job.ObjectKey is null) throw new ArchiveException("The uploaded archive is no longer stored. Upload it again.");
            await using (var blob = await storage.OpenReadAsync(job.ObjectKey, ct) is { } found ? found.Content : throw new ArchiveException("The uploaded archive is no longer stored. Upload it again."))
            await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                await blob.CopyToAsync(target, ct);

            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
            using var zip = new ZipArchive(file, ZipArchiveMode.Read);
            var reader = new ArchiveReader(zip);
            var run = new Run(job, reader, await tenancy.Organizations.AsNoTracking().Where(x => x.Id == job.OrganizationId).Select(x => x.Slug).SingleAsync(ct),
                (await tenancy.Members.AsNoTracking().Select(x => x.UserId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal));
            foreach (var project in job.Projects)
                run.KeyMap[project.SourceKey] = project.TargetKey ?? throw new ArchiveException($"No key was chosen for project {project.SourceKey}.");
            job.TotalSteps = job.Projects.Sum(p => p.Items + p.Attachments + 1);
            await SaveJobAsync(job, ct);

            for (var index = 0; index < job.Projects.Count; index++)
                await ImportProjectAsync(run, index, ct);
            await LinkRelationsAsync(run, ct);

            // Only now are the projects opened to the people the archive gave them to.
            foreach (var (projectId, info) in run.Finish)
            {
                var project = await tenancy.Projects.SingleAsync(x => x.Id == projectId, ct);
                project.Visibility = Enum.TryParse<ProjectVisibility>(info.Visibility, true, out var visibility) ? visibility : ProjectVisibility.Organization;
                if (info.Archived) project.Archive(job.RequestedBy, clock.GetUtcNow());
                await tenancy.SaveChangesAsync(ct);
                await TenancyCache.InvalidateProjectAsync(cache, dataSource, job.OrganizationId, job.OrganizationSlug, project.Id, project.Key, ct);
            }

            var now = clock.GetUtcNow();
            job.Projects = [.. job.Projects.Select(p => p with { Created = true })];
            job.Status = ArchiveImportStatus.Completed;
            job.ProcessedSteps = job.TotalSteps;
            job.CompletedAt = now;
            db.Set<AuditLogEntry>().Add(ArchiveAudit.Entry(job.OrganizationId, "ArchiveImport", job.Id, "Status", ArchiveImportStatus.Running.ToString(),
                ArchiveImportStatus.Completed.ToString(), job.RequestedBy, now));
            await SaveJobAsync(job, ct);
            await DiscardUploadAsync(job, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            db.ChangeTracker.Clear();
            tenancy.ChangeTracker.Clear();
            var stored = await db.ArchiveImportJobs.SingleAsync(x => x.Id == job.Id, CancellationToken.None);
            await RollbackAsync(stored, CancellationToken.None);
            var now = clock.GetUtcNow();
            stored.Status = ArchiveImportStatus.Failed;
            stored.CompletedAt = now;
            stored.Error = Trim(exception is ArchiveException ? exception.Message : $"The import stopped unexpectedly ({Root(exception).Message}). Nothing was kept; fix the cause and import the archive again.", 2000);
            db.Set<AuditLogEntry>().Add(ArchiveAudit.Entry(stored.OrganizationId, "ArchiveImport", stored.Id, "Status", ArchiveImportStatus.Running.ToString(),
                ArchiveImportStatus.Failed.ToString(), stored.RequestedBy, now));
            await db.SaveChangesAsync(CancellationToken.None);
            await DiscardUploadAsync(stored, CancellationToken.None);
            if (exception is not ArchiveException) throw;
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private async Task DiscardUploadAsync(ArchiveImportJob job, CancellationToken ct)
    {
        if (job.ObjectKey is not { } key) return;
        await storage.DeleteAsync(key, ct);
        job.ObjectKey = null;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Forgets the rows written so far, keeping only the job, so a long import tracks one batch at a time.</summary>
    private void Detach(ArchiveImportJob job)
    {
        foreach (var entry in db.ChangeTracker.Entries().Where(e => !ReferenceEquals(e.Entity, job)).ToList()) entry.State = EntityState.Detached;
    }

    private async Task SaveJobAsync(ArchiveImportJob job, CancellationToken ct)
    {
        job.HeartbeatAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    private async Task StepAsync(Run run, int steps, CancellationToken ct)
    {
        run.Job.ProcessedSteps = Math.Min(run.Job.TotalSteps, run.Job.ProcessedSteps + steps);
        await SaveJobAsync(run.Job, ct);
    }

    private static void Fail(Run run, string? project, string kind, string reason)
    {
        if (run.Job.Failures.Count >= MaxFailures) return;
        run.Job.Failures = [.. run.Job.Failures, new ArchiveImportFailure(project, kind, Trim(reason, 500))];
    }

    /// <summary>Deletes every project this job created, as deleting a project by hand does.</summary>
    internal async Task RollbackAsync(ArchiveImportJob job, CancellationToken ct)
    {
        var created = job.Projects.Where(p => p.ProjectId is not null).ToList();
        if (created.Count == 0) return;
        foreach (var entry in created)
        {
            var projectId = entry.ProjectId!.Value;
            var project = await tenancy.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId, ct);
            if (project is not null)
            {
                await using var transaction = await tenancy.Database.BeginTransactionAsync(ct);
                var teamIds = await tenancy.Teams.Where(t => t.ProjectId == projectId).Select(t => t.Id).ToListAsync(ct);
                await tenancy.Database.ExecuteSqlAsync($"DELETE FROM tenancy.projects WHERE id = {projectId}", ct);
                await AuditPurge.EntitiesAsync(tenancy, job.OrganizationId, AuditEntityTypes.Project, [projectId], ct);
                await AuditPurge.EntitiesAsync(tenancy, job.OrganizationId, AuditEntityTypes.ProjectMember, [projectId], ct);
                await AuditPurge.EntitiesAsync(tenancy, job.OrganizationId, AuditEntityTypes.Team, teamIds, ct);
                await AuditPurge.EntitiesAsync(tenancy, job.OrganizationId, AuditEntityTypes.TeamMember, teamIds, ct);
                tenancy.Set<AuditLogEntry>().Add(AuditPurge.Tombstone(job.OrganizationId, AuditEntityTypes.Project, projectId, project.Key, job.RequestedBy, clock.GetUtcNow()));
                tenancy.Set<OutboxMessage>().Add(OutboxMessage.From(new ProjectDeleted(job.OrganizationId, projectId, project.Key, teamIds, job.RequestedBy)));
                await tenancy.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                await TenancyCache.InvalidateProjectAsync(cache, dataSource, job.OrganizationId, job.OrganizationSlug, projectId, project.Key, ct);
            }
        }
        job.Projects = [.. job.Projects.Select(p => p with { ProjectId = null, Created = false })];
        await db.SaveChangesAsync(ct);
    }

    private sealed class Run(ArchiveImportJob job, ArchiveReader reader, string organizationSlug, HashSet<string> organizationMembers)
    {
        public ArchiveImportJob Job { get; } = job;
        public ArchiveReader Reader { get; } = reader;
        public string OrganizationSlug { get; } = organizationSlug;
        public HashSet<string> OrganizationMembers { get; } = organizationMembers;
        /// <summary>Archived project key to the key it was imported under.</summary>
        public Dictionary<string, string> KeyMap { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Imported item key (new key) to its id, across every project of the import.</summary>
        public Dictionary<string, Guid> Items { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string?> People { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(Guid Source, string SourceKey, string TargetKey, ItemRelationKind Kind, string Project)> Relations { get; } = [];
        public List<(Guid ProjectId, ArchiveProjectInfo Info)> Finish { get; } = [];
    }

    /// <summary>What one project's restore maps from the archive's ids to the new ones.</summary>
    private sealed class Maps
    {
        public required string Prefix { get; init; }
        public required string SourceKey { get; init; }
        public required Guid ProjectId { get; init; }
        public required string ProjectKey { get; init; }
        public Dictionary<string, Guid> Teams { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<Guid, Guid> States { get; } = [];
        public Dictionary<Guid, Guid> Columns { get; } = [];
        public Dictionary<Guid, Guid> Sprints { get; } = [];
        public Dictionary<string, Guid> Labels { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<Guid, Guid> Comments { get; } = [];
        public Dictionary<Guid, Guid> Attachments { get; } = [];
        public Guid InitialState { get; set; }
    }

    private async Task ImportProjectAsync(Run run, int index, CancellationToken ct)
    {
        var job = run.Job;
        var entry = job.Projects[index];
        var reader = run.Reader;
        var prefix = entry.Path;
        var manifest = reader.Read<ArchiveManifest>(prefix, ArchiveFormat.Manifest) ?? throw new ArchiveException($"Project {entry.SourceKey} has no manifest.json.");
        var info = manifest.Project ?? throw new ArchiveException($"Project {entry.SourceKey} has no project in its manifest.");
        var teams = reader.Read<List<ArchiveTeam>>(prefix, ArchiveFormat.Teams) ?? [];
        var members = reader.Read<List<ArchiveMember>>(prefix, ArchiveFormat.Members) ?? [];
        var sprints = reader.Read<List<ArchiveSprint>>(prefix, ArchiveFormat.Sprints) ?? [];
        var labels = reader.Read<List<ArchiveLabel>>(prefix, ArchiveFormat.Labels) ?? [];
        var workflows = reader.Read<List<ArchiveWorkflow>>(prefix, ArchiveFormat.Workflow) ?? [];
        var templates = reader.Read<List<ArchiveTemplate>>(prefix, ArchiveFormat.Templates) ?? [];
        var items = reader.Read<List<ArchiveItem>>(prefix, ArchiveFormat.Items) ?? [];
        var pages = reader.Read<List<ArchiveWikiPage>>(prefix, ArchiveFormat.WikiIndex) ?? [];

        await MatchPeopleAsync(run, members.Select(m => new ArchivePerson(m.Name, m.Email))
            .Concat(teams.SelectMany(t => t.Members.Select(m => m.User)))
            .Concat(sprints.SelectMany(s => s.Capacities.Select(c => c.User)))
            .Concat(items.SelectMany(i => new[] { i.Assignee, i.Reporter }.Concat(i.Comments.SelectMany(c => c.Mentions.Append(c.Author).Concat(c.Reactions.Select(r => r.User))))).OfType<ArchivePerson>())
            .Concat(pages.SelectMany(p => p.Permissions.Select(r => r.User)).OfType<ArchivePerson>()), ct);

        var key = run.KeyMap[entry.SourceKey];
        var projectId = await CreateProjectAsync(run, index, key, info, teams, members, ct);
        var maps = new Maps { Prefix = prefix, SourceKey = entry.SourceKey, ProjectId = projectId, ProjectKey = key };
        foreach (var team in await tenancy.Teams.AsNoTracking().Where(t => t.ProjectId == projectId).ToListAsync(ct))
        {
            var archived = team.IsDefault ? teams.FirstOrDefault(t => t.IsDefault) : teams.FirstOrDefault(t => string.Equals(t.Key, team.Key, StringComparison.OrdinalIgnoreCase));
            if (archived is not null) maps.Teams[archived.Key] = team.Id;
        }

        await WorkflowAsync(job, maps, workflows, ct);
        await LabelsAndTemplatesAsync(job, maps, labels, templates, ct);
        await BoardsAndSprintsAsync(run, maps, teams, sprints, ct);

        // Every attachment gets its new id up front, so links to it can be rewritten as the
        // text that holds them is written.
        foreach (var attachment in items.SelectMany(i => i.Attachments.Concat(i.Comments.SelectMany(c => c.Attachments))).Concat(pages.SelectMany(p => p.Attachments)))
            if (!attachment.Missing) maps.Attachments.TryAdd(attachment.Id, Guid.CreateVersion7());

        var itemIds = await ItemsAsync(run, maps, items, ct);
        await SprintScopeAsync(run, maps, sprints, items, workflows, ct);
        await CommentsAndLinksAsync(run, maps, items, itemIds, ct);
        var pageIds = await WikiAsync(run, maps, pages, ct);
        await AttachmentsAsync(run, maps, items, itemIds, pages, pageIds, ct);

        run.Finish.Add((projectId, info));
        await StepAsync(run, 1, ct);
    }

    private async Task MatchPeopleAsync(Run run, IEnumerable<ArchivePerson> people, CancellationToken ct)
    {
        foreach (var email in people.Select(p => p.Email?.Trim()).OfType<string>().Where(e => e.Length is > 0 and <= 320).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (run.People.ContainsKey(email)) continue;
            var found = await directory.FindByEmailAsync(email, ct);
            run.People[email] = found is not null && run.OrganizationMembers.Contains(found.Id) ? found.Id : null;
        }
    }

    private static string? Match(Run run, ArchivePerson? person) =>
        person?.Email is { } email && run.People.TryGetValue(email.Trim(), out var id) ? id : null;

    private async Task<Guid> CreateProjectAsync(Run run, int index, string key, ArchiveProjectInfo info, List<ArchiveTeam> teams, List<ArchiveMember> members, CancellationToken ct)
    {
        var job = run.Job;
        if (!KeyFormat.IsWellFormed(key)) throw new ArchiveException($"{key} is not a valid project key.");
        if (await tenancy.Projects.AnyAsync(p => p.Key == key, ct)) throw new ArchiveException($"The key {key} is already in use here. Start the import again with another key.");
        var plan = await planLimits.CanCreateProjectAsync(job.OrganizationId, ct);
        if (!plan.Allowed) throw new ArchiveException(plan.Reason ?? "The organization's plan allows no more projects.");

        var stem = Trim(string.IsNullOrWhiteSpace(info.Name) ? key : info.Name.Trim(), Project.MaxNameLength);
        var name = stem;
        for (var n = 2; await tenancy.Projects.AnyAsync(p => p.Name.ToLower() == name.ToLower(), ct); n++)
            name = Trim(stem, Project.MaxNameLength - 6 - n.ToString().Length) + $" ({n})";

        var now = clock.GetUtcNow();
        var description = info.Description is { Length: > 0 } d ? Trim(d, Project.MaxDescriptionLength) : null;
        var color = info.Color is { } c && Regex.IsMatch(c, "^#[0-9a-fA-F]{6}$") ? c.ToLowerInvariant() : null;
        var icon = info.Icon is { Length: > 0 and <= 16 } i ? i : null;
        var project = Project.Create(job.OrganizationId, key, name, description, ProjectVisibility.Private, icon, color, job.RequestedBy, now);
        tenancy.Projects.Add(project);
        tenancy.ProjectMembers.Add(ProjectMember.Create(job.OrganizationId, project.Id, job.RequestedBy, ProjectRole.Admin, job.RequestedBy, now));
        var defaultTeam = teams.FirstOrDefault(t => t.IsDefault);
        var team = Team.Create(job.OrganizationId, project.Id, Trim(defaultTeam?.Name is { Length: > 0 } n1 ? n1 : name, Team.MaxNameLength), key, isDefault: true, now);
        Settle(team, defaultTeam, now);
        tenancy.Teams.Add(team);
        await tenancy.SaveChangesAsync(ct);

        // Recorded at once: a worker that dies from here on leaves a project the next attempt removes.
        job.Projects = [.. job.Projects.Select((p, i) => i == index ? p with { ProjectId = project.Id } : p)];
        await SaveJobAsync(job, ct);
        await TenancyCache.InvalidateProjectAsync(cache, dataSource, job.OrganizationId, job.OrganizationSlug, project.Id, project.Key, ct);

        var teamIds = new Dictionary<ArchiveTeam, Guid>();
        if (defaultTeam is not null) teamIds[defaultTeam] = team.Id;
        var usedKeys = new HashSet<string>([key], StringComparer.OrdinalIgnoreCase);
        foreach (var archived in teams.Where(t => !t.IsDefault))
        {
            var teamKey = (archived.Key ?? "").Trim().ToUpperInvariant();
            if (teamKey.Length == 0 || !usedKeys.Add(teamKey)) { Fail(run, run.Job.Projects[index].SourceKey, "team", $"Team \"{archived.Name}\" has a key that is missing or taken; it was not imported."); continue; }
            var created = Team.Create(job.OrganizationId, project.Id, Trim(archived.Name is { Length: > 0 } tn ? tn : teamKey, Team.MaxNameLength), teamKey, isDefault: false, now);
            Settle(created, archived, now);
            tenancy.Teams.Add(created);
            teamIds[archived] = created.Id;
        }
        foreach (var (archived, teamId) in teamIds)
            foreach (var member in archived.Members.Select(m => (m, id: Match(run, m.User))).Where(x => x.id is not null).DistinctBy(x => x.id))
                tenancy.TeamMembers.Add(TeamMember.Create(job.OrganizationId, teamId, member.id!, member.m.IsLead,
                    member.m.CapacityHoursPerDay is >= 0 and <= 24 ? member.m.CapacityHoursPerDay : null, now));

        foreach (var member in members.Where(m => m.ProjectRole is not null))
        {
            var userId = Match(run, new ArchivePerson(member.Name, member.Email));
            if (userId is null || userId == job.RequestedBy) continue;
            if (!Enum.TryParse<ProjectRole>(member.ProjectRole, true, out var role)) continue;
            tenancy.ProjectMembers.Add(ProjectMember.Create(job.OrganizationId, project.Id, userId, role, job.RequestedBy, now));
        }
        await tenancy.SaveChangesAsync(ct);
        return project.Id;
    }

    private static void Settle(Team team, ArchiveTeam? archived, DateTimeOffset now)
    {
        if (archived is null) return;
        team.Update(team.Name,
            Team.IsValidSprintLength(archived.SprintLengthDays) ? archived.SprintLengthDays : team.SprintLengthDays,
            archived.WorkingDays is { } days && Team.IsValidWorkingDays(days) ? days : team.WorkingDays,
            Enum.TryParse<EstimationUnit>(archived.EstimationUnit, true, out var unit) ? unit : team.EstimationUnit,
            archived.TimeZone is { Length: > 0 and <= 64 } zone ? zone : null, now);
    }

    /// <summary>
    /// The project's default workflow becomes the archived one. The default is made first, as the
    /// project's own creation would make it, so a creation handler that runs later finds it there.
    /// </summary>
    private async Task WorkflowAsync(ArchiveImportJob job, Maps maps, List<ArchiveWorkflow> workflows, CancellationToken ct)
    {
        await WorkflowEndpoints.EnsureDefaultAsync(db, job.OrganizationId, maps.ProjectId, ct);
        await ItemTemplateEndpoints.EnsureBuiltInsAsync(db, job.OrganizationId, maps.ProjectId, ct);
        Detach(job);
        var current = await db.Workflows.SingleAsync(w => w.ProjectId == maps.ProjectId && w.IsDefault, ct);
        await db.ItemTemplates.Where(t => t.ProjectId == maps.ProjectId).ExecuteDeleteAsync(ct);
        // A project exported before its workflow was ever made keeps the standard one.
        if (workflows.All(w => w.States.Count == 0))
        {
            maps.InitialState = await db.WorkflowStates.Where(s => s.WorkflowId == current.Id && s.IsInitial).Select(s => s.Id).SingleAsync(ct);
            return;
        }
        await db.WorkflowTransitions.Where(t => t.WorkflowId == current.Id).ExecuteDeleteAsync(ct);
        await db.WorkflowStates.Where(s => s.WorkflowId == current.Id).ExecuteDeleteAsync(ct);

        var archivedDefault = workflows.FirstOrDefault(w => w.IsDefault && w.States.Count > 0) ?? workflows.First(w => w.States.Count > 0);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var archived in workflows.Where(w => w.States.Count > 0).OrderByDescending(w => ReferenceEquals(w, archivedDefault)))
        {
            Workflow workflow;
            if (ReferenceEquals(archived, archivedDefault))
            {
                workflow = current;
                workflow.Name = Trim(archived.Name is { Length: > 0 } n ? n : "Default", 100);
            }
            else
            {
                workflow = new Workflow { OrganizationId = job.OrganizationId, ProjectId = maps.ProjectId, Name = Trim(archived.Name is { Length: > 0 } n ? n : "Workflow", 100), IsDefault = false };
                db.Workflows.Add(workflow);
            }
            for (var n = 2; !usedNames.Add(workflow.Name); n++) workflow.Name = Trim(archived.Name, 90) + $" ({n})";
            var states = archived.States.DistinctBy(s => s.Name.Trim(), StringComparer.OrdinalIgnoreCase).OrderBy(s => s.Position).ToList();
            var initial = states.FirstOrDefault(s => s.IsInitial) ?? states[0];
            foreach (var state in states)
            {
                var created = new WorkflowState
                {
                    WorkflowId = workflow.Id, Name = Trim(state.Name.Trim() is { Length: > 0 } sn ? sn : "State", 100), Category = state.Category,
                    Position = state.Position, Color = state.Color is { Length: <= 9 } color ? color : null, IsInitial = ReferenceEquals(state, initial),
                };
                db.WorkflowStates.Add(created);
                maps.States[state.Id] = created.Id;
                if (ReferenceEquals(archived, archivedDefault) && created.IsInitial) maps.InitialState = created.Id;
            }
            foreach (var transition in archived.Transitions.DistinctBy(t => (t.From, t.To)))
            {
                if (!maps.States.TryGetValue(transition.To, out var to)) continue;
                Guid? from = transition.From is { } f ? maps.States.TryGetValue(f, out var mapped) ? mapped : null : null;
                if (transition.From is not null && from is null) continue;
                db.WorkflowTransitions.Add(new WorkflowTransition { WorkflowId = workflow.Id, FromStateId = from, ToStateId = to });
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task LabelsAndTemplatesAsync(ArchiveImportJob job, Maps maps, List<ArchiveLabel> labels, List<ArchiveTemplate> templates, CancellationToken ct)
    {
        foreach (var archived in labels.Where(l => l.Name.Trim().Length is > 0 and <= 50).DistinctBy(l => l.Name.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var label = new Label
            {
                OrganizationId = job.OrganizationId, ProjectId = maps.ProjectId, Name = archived.Name.Trim(),
                Color = archived.Color is { } color && Regex.IsMatch(color, "^#[0-9A-Fa-f]{6}$") ? color : null,
                Description = archived.Description is { Length: > 0 } d ? Trim(d, 280) : null,
                Group = archived.Group?.Trim() is { Length: > 0 } g ? Trim(g, 50) : null,
            };
            db.Labels.Add(label);
            maps.Labels[label.Name] = label.Id;
        }
        var defaults = new HashSet<WorkItemType>();
        foreach (var archived in templates.Where(t => t.Name.Trim().Length > 0 && Enum.IsDefined(t.Type)).DistinctBy(t => t.Name.Trim(), StringComparer.OrdinalIgnoreCase))
            db.ItemTemplates.Add(new ItemTemplate
            {
                OrganizationId = job.OrganizationId, ProjectId = maps.ProjectId, Type = archived.Type, Name = Trim(archived.Name.Trim(), 100),
                DescriptionMarkdown = archived.Description, DefaultLabelIds = [.. archived.DefaultLabels.Select(n => maps.Labels.GetValueOrDefault(n)).Where(id => id != Guid.Empty)],
                DefaultPriority = archived.DefaultPriority, IsDefault = archived.IsDefault && defaults.Add(archived.Type),
            });
        await db.SaveChangesAsync(ct);
    }

    private async Task BoardsAndSprintsAsync(Run run, Maps maps, List<ArchiveTeam> teams, List<ArchiveSprint> sprints, CancellationToken ct)
    {
        var job = run.Job;
        foreach (var team in teams)
        {
            if (!maps.Teams.TryGetValue(team.Key, out var teamId)) continue;
            foreach (var board in team.Boards.DistinctBy(b => b.Kind))
            {
                var columns = board.Config.Columns.Select(column =>
                {
                    var id = Guid.NewGuid();
                    if (column.Id != Guid.Empty) maps.Columns[column.Id] = id;
                    return column with { Id = id, StateIds = column.StateIds.Where(maps.States.ContainsKey).Select(s => maps.States[s]).ToList() };
                }).ToList();
                db.Boards.Add(new Board { OrganizationId = job.OrganizationId, TeamId = teamId, Kind = board.Kind, Config = board.Config with { Columns = columns } });
            }
        }
        await db.SaveChangesAsync(ct);

        foreach (var archived in sprints)
        {
            if (!maps.Teams.TryGetValue(archived.Team, out var teamId)) { Fail(run, maps.SourceKey, "sprint", $"Sprint \"{archived.Name}\" belongs to a team that was not imported."); continue; }
            var sprint = new Sprint
            {
                OrganizationId = job.OrganizationId, TeamId = teamId, Name = Trim(archived.Name.Trim() is { Length: > 0 } n ? n : "Sprint", 100), Goal = Trim(archived.Goal ?? "", 2000),
                StartsOn = archived.StartsOn, EndsOn = archived.EndsOn > archived.StartsOn ? archived.EndsOn : archived.StartsOn.AddDays(1), State = archived.State,
                AutoCreateNext = archived.AutoCreateNext, CreatedAt = archived.CreatedAt, StartedAt = archived.StartedAt, CompletedAt = archived.CompletedAt,
                CommittedItems = archived.CommittedItems, CommittedPoints = archived.CommittedPoints, CompletedItems = archived.CompletedItems,
                CompletedPoints = archived.CompletedPoints, CarriedOverItems = archived.CarriedOverItems, CarriedOverPoints = archived.CarriedOverPoints,
            };
            db.Sprints.Add(sprint);
            foreach (var capacity in archived.Capacities.Select(c => (c, id: Match(run, c.User))).Where(x => x.id is not null).DistinctBy(x => x.id))
                db.SprintCapacities.Add(new SprintCapacity { OrganizationId = job.OrganizationId, SprintId = sprint.Id, UserId = capacity.id!,
                    HoursPerDay = Math.Clamp(capacity.c.HoursPerDay, 0, 24), DaysOff = Math.Max(0, capacity.c.DaysOff) });
            try
            {
                await db.SaveChangesAsync(ct);
                maps.Sprints[archived.Id] = sprint.Id;
            }
            catch (DbUpdateException exception) when (Root(exception) is PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation or PostgresErrorCodes.UniqueViolation })
            {
                foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList()) entry.State = EntityState.Detached;
                Fail(run, maps.SourceKey, "sprint", $"Sprint \"{archived.Name}\" overlaps another sprint of its team or is a second active one; its items stay in the backlog.");
            }
        }
    }

    /// <summary>
    /// Each sprint's scope history, replayed at the times it happened, so burndown and velocity read
    /// as they did where the archive was made. An item left in the sprint that the history never shows
    /// joining it (an archive written before the history was, or one that lost it) joins as of its
    /// creation; and a completed sprint without a recorded outcome counts
    /// the finished items it still holds, since the transitions it was computed from do not travel.
    /// </summary>
    private async Task SprintScopeAsync(Run run, Maps maps, List<ArchiveSprint> sprints, List<ArchiveItem> items, List<ArchiveWorkflow> workflows, CancellationToken ct)
    {
        var job = run.Job;
        var completedStates = workflows.SelectMany(w => w.States).Where(s => s.Category == WorkflowStateCategory.Completed).Select(s => s.Id).ToHashSet();
        foreach (var archived in sprints)
        {
            if (!maps.Sprints.TryGetValue(archived.Id, out var sprintId)) continue;
            var placed = items.Where(i => i.SprintId == archived.Id && run.Items.ContainsKey($"{maps.ProjectKey}-{i.Number}")).ToList();
            var changes = (archived.Scope ?? []).ToList();
            var joined = changes.Where(c => c.Added).Select(c => c.Item).ToHashSet(StringComparer.OrdinalIgnoreCase);
            changes.AddRange(placed.Where(i => !joined.Contains(i.Key)).Select(i => new ArchiveScopeChange(i.Key, true, i.Points, i.RemainingHours, i.CreatedAt)));
            var sprint = await db.Sprints.SingleAsync(x => x.Id == sprintId, ct);
            foreach (var change in changes)
            {
                if (!run.Items.TryGetValue(Rekey(run, change.Item), out var itemId)) continue;
                db.SprintScopeLog.Add(new SprintScopeLog { OrganizationId = job.OrganizationId, SprintId = sprintId, ItemId = itemId,
                    Change = change.Added ? SprintScopeChange.Added : SprintScopeChange.Removed, Points = change.Points, RemainingHours = change.RemainingHours, At = change.At });
                sprint.ScopeChanged(itemId, change.Added, change.Points, change.RemainingHours, change.At);
            }
            if (sprint.State == SprintState.Completed && sprint.CompletedItems is null)
            {
                var done = placed.Where(i => completedStates.Contains(i.StateId)).ToList();
                sprint.CompletedItems = done.Count; sprint.CompletedPoints = done.Sum(i => i.Points ?? 0);
            }
            await db.SaveChangesAsync(ct);
            Detach(job);
        }
    }

    /// <summary>The type order is the hierarchy's: every parent is written before its children.</summary>
    private static int Depth(WorkItemType type) => type switch
    {
        WorkItemType.Epic => 0, WorkItemType.Feature => 1, WorkItemType.Story => 2, WorkItemType.Bug => 3, _ => 4,
    };

    private async Task<Dictionary<string, Guid>> ItemsAsync(Run run, Maps maps, List<ArchiveItem> items, CancellationToken ct)
    {
        var job = run.Job;
        var ids = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        var types = items.GroupBy(i => i.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Type, StringComparer.OrdinalIgnoreCase);
        var numbers = new HashSet<int>();
        var ordered = items.Where(i => i.Number > 0 && numbers.Add(i.Number)).OrderBy(i => Depth(i.Type)).ThenBy(i => i.Number).ToList();
        var pending = 0;
        foreach (var archived in ordered)
        {
            var notes = new List<string>();
            var assignee = Match(run, archived.Assignee);
            if (archived.Assignee is not null && assignee is null) notes.Add($"Assignee in the archive: {Escape(archived.Assignee.Name)}");
            var reporter = Match(run, archived.Reporter);
            if (archived.Reporter is not null && reporter is null) notes.Add($"Reported by {Escape(archived.Reporter.Name)} in the archive");

            var type = Enum.IsDefined(archived.Type) ? archived.Type : WorkItemType.Story;
            Guid? parentId = null;
            if (archived.Parent is { } parentKey && ids.TryGetValue(Rekey(run, parentKey), out var parent) && types.TryGetValue(parentKey, out var parentType) && ItemHierarchy.Allows(parentType, type))
                parentId = parent;
            if (ItemHierarchy.RequiresParent(type) && parentId is null)
            {
                Fail(run, maps.SourceKey, "item", $"{archived.Key} is a {type} without a parent it can sit under; it was imported as a Story.");
                type = WorkItemType.Story;
            }
            var hours = type is WorkItemType.Task or WorkItemType.Bug;
            var title = archived.Title.Trim();
            if (title.Length == 0) title = archived.Key;
            if (title.Length > 500) { notes.Add($"The title was shortened; in full: {Escape(title)}"); title = title[..497] + "..."; }
            var description = Rewrite(run, maps, archived.Description ?? "");
            if (notes.Count > 0) description = (description.Length == 0 ? "" : description + "\n\n---\n\n") + string.Join("  \n", notes.Select(n => $"_{n}_"));

            var item = new WorkItem
            {
                OrganizationId = job.OrganizationId, ProjectId = maps.ProjectId, ProjectKey = maps.ProjectKey, Number = archived.Number, Type = type, Title = title,
                DescriptionMarkdown = description, DescriptionHtml = WorkItemEndpoints.Render(description),
                StateId = maps.States.TryGetValue(archived.StateId, out var state) ? state : maps.InitialState,
                Priority = Enum.IsDefined(archived.Priority) ? archived.Priority : WorkItemPriority.None, AssigneeId = assignee,
                TeamId = archived.Team is { } team && maps.Teams.TryGetValue(team, out var teamId) ? teamId : null,
                BoardColumnId = archived.BoardColumnId is { } column && maps.Columns.TryGetValue(column, out var columnId) ? columnId : null,
                SprintId = archived.SprintId is { } sprint && maps.Sprints.TryGetValue(sprint, out var sprintId) ? sprintId : null,
                ParentId = parentId, Rank = archived.Rank is { Length: <= 256 } rank ? rank : null,
                ExternalRef = archived.ExternalRef is { Length: > 0 and <= 256 } external ? external : null,
                Points = type is WorkItemType.Epic or WorkItemType.Feature or WorkItemType.Task ? null : archived.Points,
                EstimateHours = hours ? archived.EstimateHours : null, RemainingHours = hours ? archived.RemainingHours : null, CompletedHours = hours ? archived.CompletedHours : null,
                DueDate = archived.DueDate, Resolution = archived.Resolution is { Length: <= 64 } resolution ? resolution : null,
                ResolvedAt = archived.ResolvedAt, CompletedAt = archived.CompletedAt, RemovedAt = archived.RemovedAt,
                CreatedBy = reporter ?? job.RequestedBy, CreatedAt = archived.CreatedAt, UpdatedAt = archived.UpdatedAt,
            };
            db.Items.Add(item);
            ids[$"{maps.ProjectKey}-{archived.Number}"] = item.Id;
            run.Items[$"{maps.ProjectKey}-{archived.Number}"] = item.Id;
            foreach (var label in archived.Labels.Distinct(StringComparer.OrdinalIgnoreCase))
                if (maps.Labels.TryGetValue(label, out var labelId))
                    db.ItemLabels.Add(new ItemLabel { OrganizationId = job.OrganizationId, ItemId = item.Id, LabelId = labelId, AddedAt = archived.CreatedAt, AddedBy = job.RequestedBy });
            if (++pending == Batch)
            {
                await db.SaveChangesAsync(ct);
                Detach(job);
                await StepAsync(run, pending, ct);
                pending = 0;
            }
        }
        await db.SaveChangesAsync(ct);
        Detach(job);
        if (pending > 0) await StepAsync(run, pending, ct);

        var next = numbers.Count == 0 ? 1 : numbers.Max() + 1;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO work.project_sequences (project_id, organization_id, next_number, templates_seeded) VALUES ({maps.ProjectId}, {job.OrganizationId}, {next}, true)
            ON CONFLICT (project_id) DO UPDATE SET next_number = GREATEST(work.project_sequences.next_number, {next}), templates_seeded = true
            """, ct);
        return ids;
    }

    private async Task CommentsAndLinksAsync(Run run, Maps maps, List<ArchiveItem> items, Dictionary<string, Guid> ids, CancellationToken ct)
    {
        var job = run.Job;
        var pending = 0;
        foreach (var archived in items)
        {
            if (!ids.TryGetValue($"{maps.ProjectKey}-{archived.Number}", out var itemId)) continue;
            // Thread roots first: a reply names the comment it answers.
            foreach (var comment in archived.Comments.OrderBy(c => c.ParentId is null ? 0 : 1).ThenBy(c => c.CreatedAt))
            {
                Guid? parent = null;
                if (comment.ParentId is { } p) { if (!maps.Comments.TryGetValue(p, out var mapped)) continue; parent = mapped; }
                var author = Match(run, comment.Author);
                var body = Rewrite(run, maps, comment.Body ?? "");
                if (author is null && comment.DeletedAt is null) body = $"**{Escape(comment.Author.Name)}** wrote:\n\n{body}";
                var created = new Comment
                {
                    OrganizationId = job.OrganizationId, ItemId = itemId, ParentCommentId = parent, AuthorId = author ?? job.RequestedBy,
                    BodyMarkdown = body, BodyHtml = WorkItemEndpoints.Render(body), CreatedAt = comment.CreatedAt, EditedAt = comment.EditedAt, DeletedAt = comment.DeletedAt,
                    MentionedUserIds = [.. comment.Mentions.Select(m => Match(run, m)).OfType<string>().Distinct()],
                };
                db.Comments.Add(created);
                maps.Comments[comment.Id] = created.Id;
                foreach (var reaction in comment.Reactions.Select(r => (r, id: Match(run, r.User))).Where(x => x.id is not null && CommentReaction.AllowedEmoji.Contains(x.r.Emoji)).DistinctBy(x => (x.id, x.r.Emoji)))
                    db.CommentReactions.Add(new CommentReaction { OrganizationId = job.OrganizationId, CommentId = created.Id, UserId = reaction.id!, Emoji = reaction.r.Emoji, CreatedAt = reaction.r.CreatedAt });
                pending++;
            }
            foreach (var link in archived.Links.DistinctBy(l => (l.Provider, l.Kind, l.ExternalId)))
            {
                db.ItemLinks.Add(new ItemLink
                {
                    OrganizationId = job.OrganizationId, ItemId = itemId, Kind = link.Kind, Provider = Trim(link.Provider, 32), ExternalId = Trim(link.ExternalId, 2048),
                    Url = Trim(link.Url, 2048), Title = link.Title is null ? null : Trim(link.Title, 500), State = link.State is null ? null : Trim(link.State, 64),
                    Meta = link.Meta, CreatedAt = link.CreatedAt,
                });
                pending++;
            }
            foreach (var relation in archived.Relations)
                run.Relations.Add((itemId, archived.Key, relation.Target, relation.Kind, maps.SourceKey));
            if (pending >= Batch)
            {
                await db.SaveChangesAsync(ct);
                Detach(job);
                pending = 0;
            }
        }
        await db.SaveChangesAsync(ct);
        Detach(job);
    }

    /// <summary>Relations once every project of the import exists, so one between two of them is kept.</summary>
    private async Task LinkRelationsAsync(Run run, CancellationToken ct)
    {
        var seen = new HashSet<(Guid, Guid, ItemRelationKind)>();
        foreach (var (source, sourceKey, target, kind, project) in run.Relations)
        {
            if (!run.Items.TryGetValue(Rekey(run, target), out var targetId))
            {
                Fail(run, project, "relation", $"{sourceKey} was related to {target}, which is not in this import; the relation was left out.");
                continue;
            }
            if (targetId == source) continue;
            var (from, to) = kind == ItemRelationKind.Related && targetId.CompareTo(source) < 0 ? (targetId, source) : (source, targetId);
            if (!seen.Add((from, to, kind))) continue;
            db.ItemRelations.Add(new ItemRelation { OrganizationId = run.Job.OrganizationId, SourceId = from, TargetId = to, Kind = kind });
        }
        await db.SaveChangesAsync(ct);
        Detach(run.Job);
    }

    private async Task<IReadOnlyDictionary<Guid, Guid>> WikiAsync(Run run, Maps maps, List<ArchiveWikiPage> pages, CancellationToken ct)
    {
        if (pages.Count == 0) return new Dictionary<Guid, Guid>();
        var restored = new List<WikiArchivePage>();
        foreach (var page in pages)
        {
            var markdown = Rewrite(run, maps, run.Reader.ReadText(maps.Prefix, page.Path) ?? "");
            var rules = new List<WikiArchivePermission>();
            foreach (var rule in page.Permissions)
            {
                if (rule.Team is { } team) { if (maps.Teams.TryGetValue(team, out var teamId)) rules.Add(new(WikiArchiveSubject.Team, teamId.ToString(), rule.Write)); }
                else if (rule.User is { } user) { if (Match(run, user) is { } userId) rules.Add(new(WikiArchiveSubject.User, userId, rule.Write)); }
                else if (rule.Role?.Trim().ToLowerInvariant() is "guest" or "member" or "admin") rules.Add(new(WikiArchiveSubject.ProjectRole, rule.Role.Trim().ToLowerInvariant(), rule.Write));
            }
            // A page that was closed stays closed: if nobody its rules named is here, only admins keep it.
            if (page.Permissions.Count > 0 && rules.Count == 0)
            {
                rules.Add(new(WikiArchiveSubject.ProjectRole, "admin", true));
                Fail(run, maps.SourceKey, "wiki", $"Nobody the page \"{page.Title}\" was shared with is in this organization; only project admins can open it.");
            }
            restored.Add(new WikiArchivePage(page.Id, page.ParentId, page.Slug, page.Title, page.Position, page.IsFactorySection, markdown,
                run.Job.RequestedBy, page.CreatedAt, page.UpdatedAt, rules));
        }
        return await wiki.ImportAsync(run.Job.OrganizationId, maps.ProjectId, run.Job.RequestedBy, restored, ct);
    }

    private async Task AttachmentsAsync(Run run, Maps maps, List<ArchiveItem> items, Dictionary<string, Guid> itemIds,
        List<ArchiveWikiPage> pages, IReadOnlyDictionary<Guid, Guid> pageIds, CancellationToken ct)
    {
        var owned = new List<(ArchiveAttachment File, Guid? Item, Guid? Comment, Guid? Page, string Owner)>();
        foreach (var item in items)
        {
            if (!itemIds.TryGetValue($"{maps.ProjectKey}-{item.Number}", out var itemId)) continue;
            owned.AddRange(item.Attachments.Select(a => (a, (Guid?)itemId, (Guid?)null, (Guid?)null, item.Key)));
            foreach (var comment in item.Comments)
                if (maps.Comments.TryGetValue(comment.Id, out var commentId))
                    owned.AddRange(comment.Attachments.Select(a => (a, (Guid?)null, (Guid?)commentId, (Guid?)null, item.Key)));
        }
        foreach (var page in pages)
            if (pageIds.TryGetValue(page.Id, out var pageId))
                owned.AddRange(page.Attachments.Select(a => (a, (Guid?)null, (Guid?)null, (Guid?)pageId, page.Title)));

        var done = 0;
        foreach (var (file, item, comment, page, owner) in owned)
        {
            if (!file.Missing && maps.Attachments.TryGetValue(file.Id, out var id))
            {
                var failure = await StoreAsync(run, maps, file, id, item, comment, page, ct);
                if (failure is not null) Fail(run, maps.SourceKey, "attachment", $"{owner}: {file.FileName}: {failure}");
            }
            if (++done % 10 == 0) await StepAsync(run, 10, ct);
        }
        if (done % 10 != 0) await StepAsync(run, done % 10, ct);
    }

    /// <summary>
    /// Stores one archived file under the same rules as an upload: allowed type, size and the
    /// organization's storage allowance. A file Aictiq itself produced (a re-encoded WebP or an
    /// animated GIF) is kept byte for byte; any other image is re-encoded the way an upload is.
    /// </summary>
    private async Task<string?> StoreAsync(Run run, Maps maps, ArchiveAttachment file, Guid id, Guid? itemId, Guid? commentId, Guid? pageId, CancellationToken ct)
    {
        var job = run.Job;
        var entry = run.Reader.Entry(maps.Prefix, file.Path);
        if (entry is null) return "it is listed but not in the archive.";
        if (entry.Length == 0) return "the file is empty.";
        if (entry.Length > AttachmentPolicy.MaxBytes) return $"it is over the {AttachmentPolicy.MaxBytes / 1024 / 1024} MB attachment limit.";
        var fileName = ArchiveExporter.SafeName(file.FileName);
        if (fileName.Length > 255) fileName = fileName[..255];
        var contentType = AttachmentDocuments.ResolveContentType(fileName, file.ContentType?.Trim().ToLowerInvariant());
        if (string.IsNullOrWhiteSpace(contentType) || !AttachmentPolicy.AllowedContentTypes.Contains(contentType, StringComparer.OrdinalIgnoreCase))
            return "this file type is not allowed as an attachment.";

        byte[] bytes;
        await using (var source = entry.Open())
        using (var buffer = new MemoryStream((int)entry.Length))
        {
            await source.CopyToAsync(buffer, ct);
            bytes = buffer.ToArray();
        }
        if (AttachmentImages.IsImage(contentType))
        {
            switch (AttachmentImages.Process(bytes, AttachmentPolicy))
            {
                case AttachmentImages.Rejected rejected: return rejected.Reason;
                case AttachmentImages.Encoded encoded when !string.Equals(contentType, AttachmentImages.WebpContentType, StringComparison.OrdinalIgnoreCase):
                    bytes = encoded.Bytes; contentType = AttachmentImages.WebpContentType; fileName = AttachmentImages.WebpFileName(fileName);
                    break;
            }
        }

        var attachment = new Attachment
        {
            Id = id, OrganizationId = job.OrganizationId, ProjectId = maps.ProjectId, FileName = fileName, ContentType = contentType,
            SizeBytes = bytes.LongLength, Sha256 = file.Sha256 is { Length: <= 64 } sha ? sha : null,
            UploadedBy = Match(run, file.UploadedBy) ?? job.RequestedBy, CreatedAt = file.CreatedAt,
            ObjectKey = AttachmentEndpoints.ObjectKey(job.OrganizationId, maps.ProjectId, id, fileName),
        };
        db.Attachments.Add(attachment);
        await db.SaveChangesAsync(ct);
        try
        {
            using var content = new MemoryStream(bytes, writable: false);
            await storage.PutAsync(attachment.ObjectKey, content, contentType, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await DiscardAsync(attachment);
            return "it could not be stored.";
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtext({job.OrganizationId.ToString()}))", ct);
        var plan = await planLimits.CanStoreBytesAsync(job.OrganizationId, attachment.SizeBytes, ct);
        if (!plan.Allowed)
        {
            await transaction.RollbackAsync(ct);
            await DiscardAsync(attachment);
            return plan.Reason ?? "the organization's storage allowance is used up.";
        }
        attachment.ItemId = itemId; attachment.CommentId = commentId; attachment.WikiPageId = pageId;
        attachment.Status = AttachmentStatus.Committed; attachment.CommittedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        db.Entry(attachment).State = EntityState.Detached;
        return null;
    }

    private async Task DiscardAsync(Attachment attachment)
    {
        await storage.DeleteAsync(attachment.ObjectKey, CancellationToken.None);
        db.Attachments.Remove(attachment);
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>
    /// Text as it reads in its new project: links to attachments point at the restored copies,
    /// and keys of every project in this import name the key it was imported under.
    /// </summary>
    private static string Rewrite(Run run, Maps maps, string text)
    {
        if (text.Length == 0) return text;
        text = AttachmentLink().Replace(text, match => Guid.TryParse(match.Groups["id"].Value, out var old) && maps.Attachments.TryGetValue(old, out var id)
            ? $"/api/v1/orgs/{run.OrganizationSlug}/attachments/{id}/download" : match.Value);
        if (run.KeyMap.All(pair => string.Equals(pair.Key, pair.Value, StringComparison.Ordinal))) return text;
        return ItemKey().Replace(text, match => run.KeyMap.TryGetValue(match.Groups["project"].Value, out var key)
            ? $"{key}-{match.Groups["number"].Value}" : match.Value);
    }

    private static string Rekey(Run run, string key)
    {
        var dash = key.LastIndexOf('-');
        return dash > 0 && run.KeyMap.TryGetValue(key[..dash], out var mapped) ? $"{mapped}{key[dash..]}" : key;
    }

    [GeneratedRegex(@"/api/v1/orgs/[A-Za-z0-9-]+/attachments/(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/download")]
    private static partial Regex AttachmentLink();

    [GeneratedRegex("(?<![A-Za-z0-9-])(?<project>[A-Z][A-Z0-9]{1,9})-(?<number>[1-9][0-9]*)(?![A-Za-z0-9-])")]
    private static partial Regex ItemKey();

    private static string Trim(string text, int max) => text.Length <= max ? text : text[..max];
    private static string Escape(string text) => string.Concat(text.Select(c => "\\`*_[]()<>!#|".Contains(c) ? $"\\{c}" : c.ToString()));
    private static Exception Root(Exception exception) { while (exception.InnerException is not null) exception = exception.InnerException; return exception; }
}
