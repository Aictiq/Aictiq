using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Aictiq.Modules.Tenancy;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.SharedKernel.Contracts;
using Aictiq.SharedKernel.Persistence;
using Aictiq.SharedKernel.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aictiq.Modules.WorkItems.Archives;

/// <summary>
/// Builds one queued export. The archive is written to a local temporary file, never held in
/// memory, then stored as one object; items are read in batches, and attachments are copied
/// from storage one at a time, so a project of any size exports in bounded memory.
///
/// An attachment that is no longer in storage is listed in the manifest and does not fail the
/// export: an archive of everything that still exists is worth more than none.
/// </summary>
public sealed class ArchiveExporter(WorkItemsDbContext db, TenancyDbContext tenancy, IUserDirectory directory, IWikiArchive wiki,
    IProjectAccess access, IBlobStorage storage, IOptions<ArchiveOptions> options, TimeProvider clock)
{
    private const int Batch = 500;
    private ArchiveOptions Policy => options.Value;

    public async Task RunAsync(ArchiveExportJob job, CancellationToken ct)
    {
        var path = Policy.TempFile();
        try
        {
            var organization = await tenancy.Organizations.AsNoTracking().SingleAsync(x => x.Id == job.OrganizationId, ct);
            var projects = job.Scope == ArchiveScope.Project
                ? await tenancy.Projects.AsNoTracking().Where(x => x.Id == job.ProjectId).ToListAsync(ct)
                : await tenancy.Projects.AsNoTracking().OrderBy(x => x.Key).ToListAsync(ct);
            if (projects.Count == 0 && job.Scope == ArchiveScope.Project) throw new ArchiveException("The project no longer exists.");
            var projectIds = projects.Select(x => x.Id).ToArray();
            job.TotalSteps = await db.Items.CountAsync(x => projectIds.Contains(x.ProjectId), ct)
                + await db.Attachments.CountAsync(x => projectIds.Contains(x.ProjectId) && x.Status == AttachmentStatus.Committed && x.ChatMessageId == null, ct)
                + projects.Count;
            job.ProcessedSteps = 0;
            await TouchAsync(job, ct);

            var people = new People(directory);
            await people.LoadAsync([job.RequestedBy], ct);
            var orgRef = new ArchiveOrganizationRef(organization.Slug, organization.Name);
            var exportedAt = clock.GetUtcNow();
            var exportedBy = people.Get(job.RequestedBy)!;

            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
                {
                    if (job.Scope == ArchiveScope.Project)
                    {
                        var result = await WriteProjectAsync(zip, "", projects[0], job, people, orgRef, exportedAt, exportedBy, ct);
                        job.MissingAttachments = result.Missing;
                    }
                    else
                    {
                        var entries = new List<ArchiveProjectEntry>();
                        var missing = new List<ArchiveMissingAttachment>();
                        foreach (var project in projects)
                        {
                            var prefix = $"projects/{project.Key}/";
                            var result = await WriteProjectAsync(zip, prefix, project, job, people, orgRef, exportedAt, exportedBy, ct);
                            entries.Add(new ArchiveProjectEntry(project.Key, project.Name, prefix));
                            missing.AddRange(result.MissingList.Select(x => x with { Path = prefix + x.Path }));
                        }
                        var members = await tenancy.Members.AsNoTracking().OrderBy(x => x.JoinedAt).ToListAsync(ct);
                        await people.LoadAsync(members.Select(x => x.UserId), ct);
                        await WriteJsonAsync(zip, ArchiveFormat.Members, members.Select(m => people.Member(m.UserId, null, m.Role.ToString())).ToList(), ct);
                        await WriteJsonAsync(zip, ArchiveFormat.Manifest, new ArchiveManifest(ArchiveFormat.Format, ArchiveFormat.SchemaVersion, ArchiveScope.Organization,
                            exportedAt, exportedBy, orgRef, null, null, entries, missing), ct);
                        job.MissingAttachments = missing.Count;
                    }
                }
                await file.FlushAsync(ct);
                job.SizeBytes = file.Length;
                file.Position = 0;
                var stamp = exportedAt.UtcDateTime.ToString("yyyyMMdd-HHmm");
                job.FileName = job.Scope == ArchiveScope.Project ? $"aictiq-{job.ProjectKey!.ToLowerInvariant()}-{stamp}.zip" : $"aictiq-{job.OrganizationSlug}-{stamp}.zip";
                var key = ObjectKey(job);
                await storage.PutAsync(key, file, "application/zip", ct);
                job.ObjectKey = key;
            }

            var now = clock.GetUtcNow();
            job.Status = ArchiveExportStatus.Completed;
            job.ProcessedSteps = job.TotalSteps;
            job.CompletedAt = now;
            job.ExpiresAt = now + Policy.DownloadLifetime;
            db.Set<AuditLogEntry>().Add(ArchiveAudit.Entry(job.OrganizationId, "ArchiveExport", job.Id, "Status", ArchiveExportStatus.Running.ToString(),
                ArchiveExportStatus.Completed.ToString(), job.RequestedBy, now));
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Project exports live beside the project, so deleting it deletes them; organization exports beside the organization.</summary>
    internal static string ObjectKey(ArchiveExportJob job) => job.Scope == ArchiveScope.Project
        ? $"org/{job.OrganizationId}/project/{job.ProjectId}/exports/{job.Id}/{job.FileName}"
        : $"org/{job.OrganizationId}/exports/{job.Id}/{job.FileName}";

    private sealed record ProjectResult(int Missing, List<ArchiveMissingAttachment> MissingList);

    private sealed record PendingFile(string Path, string ObjectKey, ArchiveAttachment Entry, string? Item, string? WikiPage);

    private async Task<ProjectResult> WriteProjectAsync(ZipArchive zip, string prefix, Project project, ArchiveExportJob job, People people,
        ArchiveOrganizationRef organization, DateTimeOffset exportedAt, ArchivePerson exportedBy, CancellationToken ct)
    {
        var files = new List<PendingFile>();
        var canOperateFactory = await access.CanOperateFactoryAsync(job.RequestedBy, job.OrganizationId, ct);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int itemCount = 0, commentCount = 0;

        // Teams, boards and their members.
        var teams = await tenancy.Teams.AsNoTracking().Where(x => x.ProjectId == project.Id).OrderByDescending(x => x.IsDefault).ThenBy(x => x.CreatedAt).ToListAsync(ct);
        var teamIds = teams.Select(x => x.Id).ToArray();
        var teamKeys = teams.ToDictionary(x => x.Id, x => x.Key);
        var teamMembers = await tenancy.TeamMembers.AsNoTracking().Where(x => teamIds.Contains(x.TeamId)).ToListAsync(ct);
        var boards = await db.Boards.AsNoTracking().Where(x => teamIds.Contains(x.TeamId)).ToListAsync(ct);
        var projectMembers = await tenancy.ProjectMembers.AsNoTracking().Where(x => x.ProjectId == project.Id).OrderBy(x => x.AddedAt).ToListAsync(ct);
        var sprints = await db.Sprints.AsNoTracking().Where(x => teamIds.Contains(x.TeamId)).OrderBy(x => x.StartsOn).ToListAsync(ct);
        var sprintIds = sprints.Select(x => x.Id).ToArray();
        var capacities = await db.SprintCapacities.AsNoTracking().Where(x => sprintIds.Contains(x.SprintId)).ToListAsync(ct);
        var scope = (await db.SprintScopeLog.AsNoTracking().Where(x => sprintIds.Contains(x.SprintId))
            .Join(db.Items, log => log.ItemId, item => item.Id, (log, item) => new { log.SprintId, item.ProjectKey, item.Number, log.Change, log.Points, log.RemainingHours, log.At })
            .OrderBy(x => x.At).ToListAsync(ct)).ToLookup(x => x.SprintId);
        var wikiPages = await wiki.ExportAsync(project.Id, job.RequestedBy, ct);
        await people.LoadAsync(teamMembers.Select(x => x.UserId).Concat(projectMembers.Select(x => x.UserId)).Concat(capacities.Select(x => x.UserId))
            .Concat(wikiPages.Select(x => x.CreatedBy)).Concat(wikiPages.SelectMany(x => x.Permissions).Where(x => x.Subject == WikiArchiveSubject.User).Select(x => x.SubjectId)), ct);

        await WriteJsonAsync(zip, prefix + ArchiveFormat.Teams, teams.Select(team => new ArchiveTeam(team.Id, team.Key, team.Name, team.IsDefault, team.SprintLengthDays,
            team.WorkingDays, team.EstimationUnit.ToString(), team.TimeZone,
            teamMembers.Where(m => m.TeamId == team.Id).OrderBy(m => m.AddedAt).Select(m => new ArchiveTeamMember(people.Get(m.UserId)!, m.IsLead, m.CapacityHoursPerDay)).ToList(),
            boards.Where(b => b.TeamId == team.Id).Select(b => new ArchiveBoard(b.Kind, b.Config)).ToList())).ToList(), ct);
        await WriteJsonAsync(zip, prefix + ArchiveFormat.Members, projectMembers.Select(m => people.Member(m.UserId, m.Role.ToString(), null)).ToList(), ct);
        await WriteJsonAsync(zip, prefix + ArchiveFormat.Sprints, sprints.Select(s => new ArchiveSprint(s.Id, teamKeys.GetValueOrDefault(s.TeamId, ""), s.Name, s.Goal,
            s.StartsOn, s.EndsOn, s.State, s.AutoCreateNext, s.CreatedAt, s.StartedAt, s.CompletedAt,
            capacities.Where(c => c.SprintId == s.Id).Select(c => new ArchiveCapacity(people.Get(c.UserId)!, c.HoursPerDay, c.DaysOff)).ToList(),
            scope[s.Id].Select(x => new ArchiveScopeChange($"{x.ProjectKey}-{x.Number}", x.Change == SprintScopeChange.Added, x.Points, x.RemainingHours, x.At)).ToList(),
            s.CommittedItems, s.CommittedPoints, s.CompletedItems, s.CompletedPoints, s.CarriedOverItems, s.CarriedOverPoints)).ToList(), ct);

        // Labels, workflows and templates.
        var labels = await db.Labels.AsNoTracking().Where(x => x.ProjectId == project.Id).OrderBy(x => x.Name).ToListAsync(ct);
        var labelNames = labels.ToDictionary(x => x.Id, x => x.Name);
        await WriteJsonAsync(zip, prefix + ArchiveFormat.Labels, labels.Select(l => new ArchiveLabel(l.Name, l.Color, l.Description, l.Group)).ToList(), ct);
        var workflows = await db.Workflows.AsNoTracking().Where(x => x.ProjectId == project.Id).OrderByDescending(x => x.IsDefault).ThenBy(x => x.Name).ToListAsync(ct);
        var workflowIds = workflows.Select(x => x.Id).ToArray();
        var states = await db.WorkflowStates.AsNoTracking().Where(x => workflowIds.Contains(x.WorkflowId)).ToListAsync(ct);
        var transitions = await db.WorkflowTransitions.AsNoTracking().Where(x => workflowIds.Contains(x.WorkflowId)).ToListAsync(ct);
        var stateNames = states.ToDictionary(x => x.Id, x => x.Name);
        await WriteJsonAsync(zip, prefix + ArchiveFormat.Workflow, workflows.Select(w => new ArchiveWorkflow(w.Name, w.IsDefault,
            states.Where(s => s.WorkflowId == w.Id).OrderBy(s => s.Position).Select(s => new ArchiveState(s.Id, s.Name, s.Category, s.Position, s.Color, s.IsInitial)).ToList(),
            transitions.Where(t => t.WorkflowId == w.Id).Select(t => new ArchiveTransition(t.FromStateId, t.ToStateId)).ToList())).ToList(), ct);
        var templates = await db.ItemTemplates.AsNoTracking().Where(x => x.ProjectId == project.Id).OrderBy(x => x.Name).ToListAsync(ct);
        await WriteJsonAsync(zip, prefix + ArchiveFormat.Templates, templates.Select(t => new ArchiveTemplate(t.Type, t.Name, t.DescriptionMarkdown,
            t.DefaultLabelIds.Select(id => labelNames.GetValueOrDefault(id)).OfType<string>().ToList(), t.DefaultPriority, t.IsDefault)).ToList(), ct);

        // Items, in batches, streamed into items.json. Attachment bytes follow once it is closed:
        // a ZIP being written has one entry open at a time.
        var entry = zip.CreateEntry(prefix + ArchiveFormat.Items, CompressionLevel.Optimal);
        await using (var stream = entry.Open())
        await using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = ArchiveFormat.Json.Encoder }))
        {
            writer.WriteStartArray();
            var lastNumber = 0;
            var keysById = new Dictionary<Guid, string>();
            while (true)
            {
                var items = await db.Items.AsNoTracking().Where(x => x.ProjectId == project.Id && x.Number > lastNumber).OrderBy(x => x.Number).Take(Batch).ToListAsync(ct);
                if (items.Count == 0) break;
                lastNumber = items[^1].Number;
                var ids = items.Select(x => x.Id).ToArray();
                var parentIds = items.Where(x => x.ParentId is not null).Select(x => x.ParentId!.Value).Where(id => !keysById.ContainsKey(id)).Distinct().ToArray();
                foreach (var parent in await db.Items.AsNoTracking().Where(x => parentIds.Contains(x.Id)).Select(x => new { x.Id, x.ProjectKey, x.Number }).ToListAsync(ct))
                    keysById[parent.Id] = $"{parent.ProjectKey}-{parent.Number}";
                foreach (var item in items) keysById[item.Id] = item.Key;
                var itemLabels = (await db.ItemLabels.AsNoTracking().Where(x => ids.Contains(x.ItemId)).ToListAsync(ct)).ToLookup(x => x.ItemId, x => labelNames.GetValueOrDefault(x.LabelId));
                // What the requester could read on the item page is what they get: a stakeholder's
                // export leaves out the factory's comments, as the item page does.
                var commentQuery = db.Comments.AsNoTracking().Where(x => ids.Contains(x.ItemId));
                if (!canOperateFactory)
                    commentQuery = commentQuery.WithoutFactory(db, await FactoryVisibility.HiddenAgentsAsync(access, directory, job.RequestedBy, job.OrganizationId, commentQuery, ct));
                var comments = await commentQuery.OrderBy(x => x.CreatedAt).ToListAsync(ct);
                var commentIds = comments.Select(x => x.Id).ToArray();
                var reactions = (await db.CommentReactions.AsNoTracking().Where(x => commentIds.Contains(x.CommentId) && x.RemovedAt == null).ToListAsync(ct)).ToLookup(x => x.CommentId);
                var relations = await db.ItemRelations.AsNoTracking().Where(x => ids.Contains(x.SourceId)).ToListAsync(ct);
                var targetIds = relations.Select(x => x.TargetId).Where(id => !keysById.ContainsKey(id)).Distinct().ToArray();
                var targets = await db.Items.AsNoTracking().Where(x => targetIds.Contains(x.Id)).Select(x => new { x.Id, x.ProjectKey, x.Number }).ToDictionaryAsync(x => x.Id, x => $"{x.ProjectKey}-{x.Number}", ct);
                var links = (await db.ItemLinks.AsNoTracking().Where(x => ids.Contains(x.ItemId)).OrderBy(x => x.CreatedAt).ToListAsync(ct)).ToLookup(x => x.ItemId);
                var attachments = await db.Attachments.AsNoTracking().Where(x => x.ProjectId == project.Id && x.Status == AttachmentStatus.Committed
                    && (x.ItemId != null && ids.Contains(x.ItemId.Value) || x.CommentId != null && commentIds.Contains(x.CommentId.Value))).OrderBy(x => x.CreatedAt).ToListAsync(ct);
                await people.LoadAsync(items.SelectMany(x => new[] { x.AssigneeId, x.CreatedBy }).OfType<string>()
                    .Concat(comments.SelectMany(c => c.MentionedUserIds.Append(c.AuthorId)))
                    .Concat(reactions.SelectMany(g => g.Select(r => r.UserId))).Concat(attachments.Select(x => x.UploadedBy)), ct);

                ArchiveAttachment Attach(Attachment attachment, string itemKey)
                {
                    var path = UniquePath(paths, $"attachments/{itemKey}/", attachment.FileName);
                    var file = new ArchiveAttachment(attachment.Id, path, attachment.FileName, attachment.ContentType, attachment.SizeBytes, attachment.Sha256,
                        people.Get(attachment.UploadedBy), attachment.CreatedAt, false);
                    files.Add(new PendingFile(path, attachment.ObjectKey, file, itemKey, null));
                    return file;
                }

                foreach (var item in items)
                {
                    var itemComments = comments.Where(c => c.ItemId == item.Id).Select(c => new ArchiveComment(c.Id, c.ParentCommentId, people.Get(c.AuthorId)!,
                        c.BodyMarkdown, c.CreatedAt, c.EditedAt, c.DeletedAt, c.MentionedUserIds.Select(people.Get).OfType<ArchivePerson>().ToList(),
                        reactions[c.Id].OrderBy(r => r.CreatedAt).Select(r => new ArchiveReaction(r.Emoji, people.Get(r.UserId)!, r.CreatedAt)).ToList(),
                        attachments.Where(a => a.CommentId == c.Id).Select(a => Attach(a, item.Key)).ToList())).ToList();
                    var archived = new ArchiveItem(item.Key, item.Number, item.Type, item.Title, item.DescriptionMarkdown, item.StateId,
                        stateNames.GetValueOrDefault(item.StateId, ""), item.Priority, people.Get(item.AssigneeId), people.Get(item.CreatedBy),
                        item.TeamId is { } teamId ? teamKeys.GetValueOrDefault(teamId) : null, item.BoardColumnId, item.SprintId,
                        item.ParentId is { } parentId ? keysById.GetValueOrDefault(parentId) : null, item.Rank, item.ExternalRef,
                        itemLabels[item.Id].OfType<string>().Order(StringComparer.OrdinalIgnoreCase).ToList(), item.Points, item.EstimateHours, item.RemainingHours, item.CompletedHours,
                        item.DueDate, item.Resolution, item.ResolvedAt, item.CompletedAt, item.RemovedAt, item.CreatedAt, item.UpdatedAt,
                        itemComments,
                        relations.Where(r => r.SourceId == item.Id).Select(r => new ArchiveRelation(r.Kind, keysById.GetValueOrDefault(r.TargetId) ?? targets.GetValueOrDefault(r.TargetId) ?? "")).Where(r => r.Target.Length > 0).ToList(),
                        links[item.Id].Select(l => new ArchiveLink(l.Kind, l.Provider, l.ExternalId, l.Url, l.Title, l.State, l.Meta, l.CreatedAt)).ToList(),
                        attachments.Where(a => a.ItemId == item.Id).Select(a => Attach(a, item.Key)).ToList());
                    JsonSerializer.Serialize(writer, archived, ArchiveFormat.Json);
                    itemCount++;
                    commentCount += itemComments.Count;
                }
                await writer.FlushAsync(ct);
                job.Items += items.Count;
                job.ProcessedSteps += items.Count;
                await TouchAsync(job, ct);
            }
            writer.WriteEndArray();
        }

        // The wiki: one Markdown file per page, in folders that follow the tree, and an index.
        var visiblePages = wikiPages.Select(p => p.Id).ToArray();
        var pageAttachments = (await db.Attachments.AsNoTracking().Where(x => x.ProjectId == project.Id && x.Status == AttachmentStatus.Committed
            && x.WikiPageId != null && visiblePages.Contains(x.WikiPageId.Value)).OrderBy(x => x.CreatedAt).ToListAsync(ct)).ToLookup(x => x.WikiPageId!.Value);
        await people.LoadAsync(pageAttachments.SelectMany(g => g.Select(a => a.UploadedBy)), ct);
        var folders = new Dictionary<Guid, string>();
        var index = new List<ArchiveWikiPage>();
        foreach (var page in wikiPages)
        {
            var parentFolder = page.ParentId is { } parentId && folders.TryGetValue(parentId, out var folder) ? folder : "wiki/";
            var stem = SafeName(page.Slug.Length > 0 ? page.Slug : "page");
            var file = UniquePath(paths, parentFolder, stem + ".md");
            folders[page.Id] = file[..^3] + "/";
            var entryPath = prefix + file;
            await WriteTextAsync(zip, entryPath, page.Markdown, ct);
            var pageFiles = pageAttachments[page.Id].Select(a =>
            {
                var path = UniquePath(paths, "attachments/" + folders[page.Id], a.FileName);
                var archived = new ArchiveAttachment(a.Id, path, a.FileName, a.ContentType, a.SizeBytes, a.Sha256, people.Get(a.UploadedBy), a.CreatedAt, false);
                files.Add(new PendingFile(path, a.ObjectKey, archived, null, page.Title));
                return archived;
            }).ToList();
            index.Add(new ArchiveWikiPage(page.Id, page.ParentId, page.Slug, page.Title, page.Position, page.IsFactorySection, file, people.Get(page.CreatedBy),
                page.CreatedAt, page.UpdatedAt,
                page.Permissions.Select(rule => rule.Subject switch
                {
                    WikiArchiveSubject.Team => new ArchiveWikiPermission(teamKeys.GetValueOrDefault(Guid.TryParse(rule.SubjectId, out var t) ? t : Guid.Empty) ?? rule.SubjectId, null, null, rule.Write),
                    WikiArchiveSubject.User => new ArchiveWikiPermission(null, people.Get(rule.SubjectId) ?? new ArchivePerson("Unknown user", null), null, rule.Write),
                    _ => new ArchiveWikiPermission(null, null, rule.SubjectId, rule.Write),
                }).ToList(), pageFiles));
        }

        // Attachment bytes, copied from storage as they are; what is gone is recorded, not fatal.
        var missing = new List<ArchiveMissingAttachment>();
        var missingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var done = 0;
        foreach (var pending in files)
        {
            var blob = await storage.OpenReadAsync(pending.ObjectKey, ct);
            if (blob is null)
            {
                missing.Add(new ArchiveMissingAttachment(pending.Item, pending.WikiPage, pending.Entry.FileName, pending.Path));
                missingPaths.Add(pending.Path);
            }
            else
            {
                await using (blob.Content)
                {
                    var fileEntry = zip.CreateEntry(prefix + pending.Path, Compressible(pending.Entry.ContentType) ? CompressionLevel.Optimal : CompressionLevel.NoCompression);
                    fileEntry.LastWriteTime = pending.Entry.CreatedAt;
                    await using var target = fileEntry.Open();
                    await blob.Content.CopyToAsync(target, ct);
                }
                job.Attachments++;
            }
            job.ProcessedSteps++;
            if (++done % 25 == 0) await TouchAsync(job, ct);
        }

        // The wiki index is written last, so each attachment says whether it made it into the archive.
        await WriteJsonAsync(zip, prefix + ArchiveFormat.WikiIndex, index.Select(p => p with
        {
            Attachments = p.Attachments.Select(a => missingPaths.Contains(a.Path) ? a with { Missing = true } : a).ToList(),
        }).ToList(), ct);

        var info = new ArchiveProjectInfo(project.Key, project.Name, project.Description, project.Visibility.ToString(), project.Icon, project.Color, project.IsArchived);
        var archiveCounts = new ArchiveCounts(itemCount, commentCount, files.Count - missing.Count, sprints.Count, labels.Count, wikiPages.Count, teams.Count, projectMembers.Count);
        await WriteJsonAsync(zip, prefix + ArchiveFormat.Manifest, new ArchiveManifest(ArchiveFormat.Format, ArchiveFormat.SchemaVersion, ArchiveScope.Project,
            exportedAt, exportedBy, organization, info, archiveCounts, null, missing), ct);
        job.ProcessedSteps++;
        await TouchAsync(job, ct);
        return new ProjectResult(missing.Count, missing);
    }

    private async Task TouchAsync(ArchiveExportJob job, CancellationToken ct)
    {
        job.HeartbeatAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    private static async Task WriteJsonAsync<T>(ZipArchive zip, string path, T value, CancellationToken ct)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await JsonSerializer.SerializeAsync(stream, value, ArchiveFormat.Json, ct);
    }

    private static async Task WriteTextAsync(ZipArchive zip, string path, string text, CancellationToken ct)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await stream.WriteAsync(new UTF8Encoding(false).GetBytes(text), ct);
    }

    private static bool Compressible(string contentType) =>
        contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) || contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
        || contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) || contentType == "application/pdf";

    /// <summary>A path no other file of the archive has: "name (2).ext" when the name is taken.</summary>
    internal static string UniquePath(HashSet<string> used, string folder, string fileName)
    {
        var clean = SafeName(fileName);
        var stem = Path.GetFileNameWithoutExtension(clean); var extension = Path.GetExtension(clean);
        var candidate = folder + clean;
        for (var n = 2; !used.Add(candidate); n++) candidate = $"{folder}{stem} ({n}){extension}";
        return candidate;
    }

    /// <summary>One path segment: no separators, control characters or dot-only names.</summary>
    internal static string SafeName(string name)
    {
        var clean = string.Concat(name.Trim().Select(c => c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || char.IsControl(c) ? '_' : c)).Trim('.', ' ');
        if (clean.Length == 0) clean = "file";
        return clean.Length <= 180 ? clean : clean[..(180 - Math.Min(Path.GetExtension(clean).Length, 20))] + Path.GetExtension(clean)[..Math.Min(Path.GetExtension(clean).Length, 20)];
    }

    /// <summary>Names and addresses of everyone an archive mentions, looked up in batches.</summary>
    internal sealed class People(IUserDirectory directory)
    {
        private readonly Dictionary<string, ArchivePerson> _known = new(StringComparer.Ordinal);
        private readonly HashSet<string> _agents = new(StringComparer.Ordinal);

        public async Task LoadAsync(IEnumerable<string?> ids, CancellationToken ct)
        {
            var wanted = ids.OfType<string>().Where(id => id.Length > 0 && !_known.ContainsKey(id)).Distinct(StringComparer.Ordinal).ToList();
            foreach (var chunk in wanted.Chunk(1000))
            {
                var profiles = await directory.GetDeliveryProfilesAsync(chunk, ct);
                var summaries = await directory.GetAsync(chunk.Where(id => !profiles.ContainsKey(id)).ToList(), ct);
                foreach (var id in chunk)
                {
                    if (profiles.TryGetValue(id, out var profile))
                    {
                        _known[id] = new ArchivePerson(profile.DisplayName, profile.Email);
                        if (profile.IsAgent) _agents.Add(id);
                    }
                    else _known[id] = new ArchivePerson(summaries.GetValueOrDefault(id)?.DisplayName ?? "Unknown user", null);
                }
            }
        }

        public ArchivePerson? Get(string? id) => id is null ? null : _known.GetValueOrDefault(id) ?? new ArchivePerson("Unknown user", null);

        public ArchiveMember Member(string id, string? projectRole, string? organizationRole)
        {
            var person = Get(id)!;
            return new ArchiveMember(person.Name, person.Email, _agents.Contains(id), projectRole, organizationRole);
        }
    }
}

/// <summary>An export or import stopped for a reason its requester should read.</summary>
public sealed class ArchiveException(string message) : Exception(message);

internal static class ArchiveAudit
{
    public static AuditLogEntry Entry(Guid organizationId, string entityType, Guid id, string field, string? oldValue, string? newValue, string? userId, DateTimeOffset at) => new()
    {
        OrganizationId = organizationId, EntityType = entityType, EntityId = id.ToString(), Field = field,
        OldValue = oldValue, NewValue = newValue, UserId = userId, At = at,
    };
}
