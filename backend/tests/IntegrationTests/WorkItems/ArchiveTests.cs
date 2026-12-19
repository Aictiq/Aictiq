using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Aictiq.IntegrationTests.Storage;
using Aictiq.Modules.Analytics.Endpoints;
using Aictiq.Modules.Tenancy.Domain;
using Aictiq.Modules.Tenancy.Endpoints;
using Aictiq.Modules.Wiki.Endpoints;
using Aictiq.Modules.WorkItems.Archives;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Contracts;
using Aictiq.Modules.WorkItems.Workers;
using Aictiq.SharedKernel.Outbox;
using Aictiq.SharedKernel.Authorization;
using Aictiq.SharedKernel.Storage;

namespace Aictiq.IntegrationTests.WorkItems;

/// <summary>
/// Project and organization archives end to end: an export run by the worker, the ZIP it
/// leaves, an import of that ZIP under a new key, and the second export that must say the same
/// thing. Then who may do which, expiry, and an import that fails half way and keeps nothing.
/// </summary>
[Trait("Category", "WorkItems")]
public sealed class ArchiveTests(PostgresFixture postgres, GarageFixture garage) : IAsyncLifetime
{
    private const string Slug = "archive-co";
    private static readonly byte[] Notes = Encoding.UTF8.GetBytes("release notes, byte for byte\n");

    private ApiTestContext _context = null!;
    private HttpClient _owner = null!;
    private ProjectView _project = null!;
    private Guid _organizationId;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string Org => $"/api/v1/orgs/{Slug}";

    public async ValueTask InitializeAsync()
    {
        _context = await ApiTestContext.CreateAsync(postgres, garage, "archives", configureServices: services => Analytics.ScopeAnalyticsInApi.AddScopeAnalyticsHandler(services));
        var owner = await _context.RegisterAsync($"archive-owner-{Guid.NewGuid():N}@test.local", "Olga", "Owner");
        _owner = _context.ClientFor(owner);
        (await _owner.PostAsJsonAsync("/api/v1/orgs", new CreateOrganizationRequest("Archive Co", Slug, null, null), ApiTestContext.Json, Ct)).EnsureSuccessStatusCode();
        _project = await CreateProjectAsync("Archived work", "ARC", ProjectVisibility.Organization);
        _organizationId = await ScalarAsync<Guid>("SELECT id FROM tenancy.organizations WHERE slug = @p0", Slug);
    }

    public async ValueTask DisposeAsync()
    {
        _owner.Dispose();
        await _context.DisposeAsync();
    }

    [Fact]
    public async Task a_project_round_trips_through_an_archive_with_everything_it_had()
    {
        var seeded = await SeedAsync(_project.Key);

        // Export.
        var export = await StartExportAsync(_owner, $"{Org}/projects/ARC/archive-exports");
        Assert.True(await Worker().RunExportOnceAsync(Ct));
        var done = (await _owner.GetFromJsonAsync<ArchiveExportView>($"{Org}/projects/ARC/archive-exports/{export.Id}", ApiTestContext.Json, Ct))!;
        Assert.Equal(ArchiveExportStatus.Completed, done.Status);
        Assert.Equal((4, 1, 0), (done.Items, done.Attachments, done.MissingAttachments));
        Assert.NotNull(done.DownloadUrl);
        Assert.True(done.ExpiresAt > DateTimeOffset.UtcNow.AddDays(6));
        var archive = await DownloadAsync(_owner, done.DownloadUrl!);

        using (var zip = new ZipArchive(new MemoryStream(archive)))
        {
            var manifest = Json(zip, "manifest.json");
            Assert.Equal("aictiq-archive", manifest.GetProperty("format").GetString());
            Assert.Equal(ArchiveFormat.SchemaVersion, manifest.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("ARC", manifest.GetProperty("project").GetProperty("key").GetString());
            Assert.Equal(4, manifest.GetProperty("counts").GetProperty("items").GetInt32());
            foreach (var file in new[] { "items.json", "sprints.json", "labels.json", "workflow.json", "templates.json", "teams.json", "members.json", "wiki/pages.json", "wiki/guide.md", "wiki/guide/setup.md" })
                Assert.NotNull(zip.GetEntry(file));
            var story = Json(zip, "items.json").EnumerateArray().Single(i => i.GetProperty("key").GetString() == seeded.StoryKey);
            Assert.Equal(2, story.GetProperty("comments").GetArrayLength());
            Assert.Equal(seeded.EpicKey, story.GetProperty("parent").GetString());
            Assert.Equal("backend", story.GetProperty("labels")[0].GetString());
            Assert.Equal(seeded.BugKey, story.GetProperty("relations")[0].GetProperty("target").GetString());
            var path = story.GetProperty("attachments")[0].GetProperty("path").GetString()!;
            Assert.Equal($"attachments/{seeded.StoryKey}/notes.txt", path);
            Assert.Equal(Notes, Bytes(zip, path));
            Assert.Contains("ARC", Encoding.UTF8.GetString(Bytes(zip, "wiki/guide/setup.md")));
        }

        // Import under a new key: the archived one is taken, by the project it came from.
        var uploaded = await UploadAsync(archive);
        Assert.Equal(ArchiveImportStatus.Uploaded, uploaded.Status);
        var preview = Assert.Single(uploaded.Projects);
        Assert.Equal(("ARC", true, "ARC2", 4), (preview.SourceKey, preview.KeyTaken, preview.SuggestedKey, preview.Items));
        var taken = await _owner.PostAsJsonAsync($"{Org}/archive-imports/{uploaded.Id}/start", new { keys = new Dictionary<string, string> { ["ARC"] = "ARC" } }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, taken.StatusCode);
        Assert.Contains("keys.ARC", await taken.Content.ReadAsStringAsync(Ct));
        var started = await _owner.PostAsJsonAsync($"{Org}/archive-imports/{uploaded.Id}/start", new { keys = new Dictionary<string, string> { ["ARC"] = "rst" } }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        Assert.True(await Worker().RunImportOnceAsync(Ct));
        var imported = (await _owner.GetFromJsonAsync<ArchiveImportView>($"{Org}/archive-imports/{uploaded.Id}", ApiTestContext.Json, Ct))!;
        Assert.True(imported.Status == ArchiveImportStatus.Completed, imported.Error + JsonSerializer.Serialize(imported.Failures));
        Assert.Empty(imported.Failures);
        Assert.Equal(("RST", true), (imported.Projects[0].TargetKey, imported.Projects[0].Created));
        Assert.Null(await ScalarAsync<string?>("SELECT object_key FROM work.archive_import_jobs WHERE id = @p0", uploaded.Id));

        // The restored project reads as the original did, under its own key.
        var restoredId = await ScalarAsync<Guid>("SELECT id FROM tenancy.projects WHERE key = 'RST'");
        Assert.Equal((short)ProjectVisibility.Organization, await ScalarAsync<short>("SELECT visibility FROM tenancy.projects WHERE id = @p0", restoredId));
        var storyNumber = int.Parse(seeded.StoryKey.Split('-')[1]);
        var restoredStory = await ScalarAsync<Guid>("SELECT id FROM work.items WHERE project_id = @p0 AND number = @p1", restoredId, storyNumber);
        var description = await ScalarAsync<string>("SELECT description_markdown FROM work.items WHERE id = @p0", restoredStory);
        var attachmentId = await ScalarAsync<Guid>("SELECT id FROM work.attachments WHERE item_id = @p0 AND status = 1", restoredStory);
        Assert.Contains($"/api/v1/orgs/{Slug}/attachments/{attachmentId}/download", description);
        Assert.DoesNotContain(seeded.AttachmentId.ToString(), description);
        var download = await _owner.GetAsync($"{Org}/attachments/{attachmentId}/download", Ct);
        Assert.Equal(Notes, await download.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(await ScalarAsync<Guid>("SELECT id FROM work.items WHERE project_id = @p0 AND number = @p1", restoredId, int.Parse(seeded.EpicKey.Split('-')[1])),
            await ScalarAsync<Guid>("SELECT parent_id FROM work.items WHERE id = @p0", restoredStory));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM work.sprints s JOIN tenancy.teams t ON t.id = s.team_id WHERE t.project_id = @p0", restoredId));
        Assert.Contains("RST-", await ScalarAsync<string>("""
            SELECT r.content_markdown FROM wiki.pages p JOIN wiki.page_revisions r ON r.id = p.current_revision_id
            WHERE p.project_id = @p0 AND p.slug = 'setup'
            """, restoredId));
        Assert.Equal(await ScalarAsync<long>("SELECT max(number)::bigint FROM work.items WHERE project_id = @p0", restoredId) + 1,
            (long)await ScalarAsync<int>("SELECT next_number FROM work.project_sequences WHERE project_id = @p0", restoredId));

        // Exported again, it says the same thing: only ids, keys and times differ.
        var again = await StartExportAsync(_owner, $"{Org}/projects/RST/archive-exports");
        Assert.True(await Worker().RunExportOnceAsync(Ct));
        var second = (await _owner.GetFromJsonAsync<ArchiveExportView>($"{Org}/projects/RST/archive-exports/{again.Id}", ApiTestContext.Json, Ct))!;
        using (var first = new ZipArchive(new MemoryStream(archive)))
        using (var copy = new ZipArchive(new MemoryStream(await DownloadAsync(_owner, second.DownloadUrl!))))
        {
            foreach (var file in new[] { "items.json", "sprints.json", "labels.json", "workflow.json", "templates.json", "wiki/pages.json" })
                Assert.Equal(Normalize(Encoding.UTF8.GetString(Bytes(first, file)), "ARC"), Normalize(Encoding.UTF8.GetString(Bytes(copy, file)), "RST"));
            Assert.Equal(Normalize(Encoding.UTF8.GetString(Bytes(first, "wiki/guide/setup.md")), "ARC"), Normalize(Encoding.UTF8.GetString(Bytes(copy, "wiki/guide/setup.md")), "RST"));
            Assert.Equal(Bytes(first, $"attachments/{seeded.StoryKey}/notes.txt"), Bytes(copy, $"attachments/RST-{storyNumber}/notes.txt"));
        }

        // Each export and the import are in the audit log.
        Assert.Equal(2L, await ScalarAsync<long>("SELECT count(*) FROM audit.audit_log WHERE entity_type = 'ArchiveExport' AND field = '(created)' AND organization_id = @p0", _organizationId));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM audit.audit_log WHERE entity_type = 'ArchiveImport' AND field = '(created)' AND organization_id = @p0", _organizationId));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM audit.audit_log WHERE entity_type = 'ArchiveImport' AND new_value = 'Completed'"));
    }

    [Fact]
    public async Task a_completed_sprint_keeps_its_velocity_and_scope_history_through_an_archive_even_one_without_its_history()
    {
        await CreateProjectAsync("Velocity", "VEL", ProjectVisibility.Organization);
        var teamId = await DefaultTeamAsync("VEL");
        var sprint = await PostAsync<SprintView>($"{Org}/teams/{teamId}/sprints", new CreateSprintRequest("Sprint 1", "", new DateOnly(2030, 3, 4), new DateOnly(2030, 3, 18)));
        var finished = await PostAsync<WorkItemView>($"{Org}/projects/VEL/items", Item(WorkItemType.Story, "Finished", null) with { Points = 5 });
        var unfinished = await PostAsync<WorkItemView>($"{Org}/projects/VEL/items", Item(WorkItemType.Story, "Unfinished", null) with { Points = 3 });
        var planned = await BulkAsync("VEL", [finished, unfinished], new BulkItemSet(null, null, null, teamId, sprint.Id, null, null));
        (await _owner.PostAsync($"{Org}/sprints/{sprint.Id}/start", null, Ct)).EnsureSuccessStatusCode();
        var doneState = await ScalarAsync<Guid>("""
            SELECT s.id FROM work.workflow_states s JOIN work.workflows w ON w.id = s.workflow_id JOIN tenancy.projects p ON p.id = w.project_id
            WHERE p.key = 'VEL' AND w.is_default AND s.category = @p0 ORDER BY s.position LIMIT 1
            """, (short)WorkflowStateCategory.Completed);
        await BulkAsync("VEL", [planned[0]], new BulkItemSet(doneState, null, null, null, null, null, null));
        (await _owner.PostAsJsonAsync($"{Org}/sprints/{sprint.Id}/complete", new CompleteSprintRequest(null, true), ApiTestContext.Json, Ct)).EnsureSuccessStatusCode();
        Assert.Equal((8m, 5m), await VelocityAsync(teamId));

        var export = await StartExportAsync(_owner, $"{Org}/projects/VEL/archive-exports");
        Assert.True(await Worker().RunExportOnceAsync(Ct));
        var archive = await DownloadAsync(_owner, (await _owner.GetFromJsonAsync<ArchiveExportView>($"{Org}/projects/VEL/archive-exports/{export.Id}", ApiTestContext.Json, Ct))!.DownloadUrl!);
        var sourceScope = await ScalarAsync<long>("SELECT count(*) FROM work.sprint_scope_log WHERE sprint_id = @p0", sprint.Id);
        Assert.True(sourceScope >= 3, $"Expected the joins and the carry-over in the scope log, found {sourceScope}");

        // The archive carries the sprint's figures and scope history, and a restore keeps both.
        await ImportAsync(archive, "VEL", "VEX");
        var restoredTeam = await DefaultTeamAsync("VEX");
        var restoredSprint = await ScalarAsync<Guid>("SELECT id FROM work.sprints WHERE team_id = @p0", restoredTeam);
        Assert.Equal((8m, 5m), await VelocityAsync(restoredTeam));
        Assert.Equal("2,8.00,1,5.00,1,3.00", await OutcomeAsync(restoredSprint));
        Assert.Equal(sourceScope, await ScalarAsync<long>("SELECT count(*) FROM work.sprint_scope_log WHERE sprint_id = @p0", restoredSprint));
        // Analytics, which burndown and velocity read, gets the history at its original times.
        await DrainOutboxAsync();
        Assert.Equal(sourceScope, await ScalarAsync<long>("SELECT count(*) FROM analytics.sprint_scope_log a JOIN work.sprint_scope_log l ON l.sprint_id = a.sprint_id "
            + "AND l.item_id = a.item_id AND l.at = a.at AND a.added = (l.change = 0) WHERE a.sprint_id = @p0", restoredSprint));

        // An archive from before the sprint carried them still restores what the sprint holds:
        // its finished work counts as completed, each item in it as joined when it was created.
        var older = Rewrite(archive, ArchiveFormat.Sprints, json =>
        {
            var sprints = JsonNode.Parse(json)!.AsArray();
            foreach (var entry in sprints.Select(x => x!.AsObject()))
                foreach (var field in new[] { "scope", "committedItems", "committedPoints", "completedItems", "completedPoints", "carriedOverItems", "carriedOverPoints" })
                    entry.Remove(field);
            return sprints.ToJsonString();
        });
        Assert.DoesNotContain("committedPoints", Encoding.UTF8.GetString(Bytes(new ZipArchive(new MemoryStream(older)), ArchiveFormat.Sprints)));
        await ImportAsync(older, "VEL", "VEY");
        var olderSprint = await ScalarAsync<Guid>("SELECT id FROM work.sprints WHERE team_id = @p0", await DefaultTeamAsync("VEY"));
        Assert.Equal(",,1,5.00,,", await OutcomeAsync(olderSprint));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM work.sprint_scope_log l JOIN work.items i ON i.id = l.item_id AND i.created_at = l.at WHERE l.sprint_id = @p0 AND l.change = 0", olderSprint));

        // An empty history is no history either: the item left in the sprint still joins it.
        var emptied = Rewrite(archive, ArchiveFormat.Sprints, json =>
        {
            var sprints = JsonNode.Parse(json)!.AsArray();
            foreach (var entry in sprints.Select(x => x!.AsObject())) entry["scope"] = new JsonArray();
            return sprints.ToJsonString();
        });
        await ImportAsync(emptied, "VEL", "VEZ");
        var emptiedSprint = await ScalarAsync<Guid>("SELECT id FROM work.sprints WHERE team_id = @p0", await DefaultTeamAsync("VEZ"));
        Assert.Equal("2,8.00,1,5.00,1,3.00", await OutcomeAsync(emptiedSprint));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM work.sprint_scope_log WHERE sprint_id = @p0", emptiedSprint));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM work.sprint_scope_log l JOIN work.items i ON i.id = l.item_id AND i.created_at = l.at WHERE l.sprint_id = @p0 AND l.change = 0", emptiedSprint));
    }

    /// <summary>Runs the Workers' outbox consumer over the API's container, where Analytics' handlers are registered.</summary>
    private async Task DrainOutboxAsync()
    {
        var services = _context.Factory.Services;
        var processor = new OutboxProcessor(services.GetRequiredService<NpgsqlDataSource>(), services.GetRequiredService<IServiceScopeFactory>(),
            new IntegrationEventTypeRegistry([typeof(SprintScopeChanged).Assembly]), NullLogger<OutboxProcessor>.Instance);
        // Events other modules handle may fail here and are retried until dead-lettered, so the
        // loop waits on the scope events themselves rather than on an empty queue.
        for (var round = 0; round < 200; round++)
        {
            await processor.ProcessPendingAsync(Ct);
            if (await ScalarAsync<long>("SELECT count(*) FROM shared.outbox_messages WHERE type LIKE '%SprintScopeChanged%' AND processed_at IS NULL AND dead_lettered_at IS NULL") == 0) break;
        }
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM shared.outbox_messages WHERE type LIKE '%SprintScopeChanged%' AND processed_at IS NULL"));
    }

    private async Task<Guid> DefaultTeamAsync(string projectKey) =>
        await ScalarAsync<Guid>("SELECT t.id FROM tenancy.teams t JOIN tenancy.projects p ON p.id = t.project_id WHERE p.key = @p0 AND t.is_default", projectKey);

    private async Task<(decimal, decimal)> VelocityAsync(Guid teamId)
    {
        var sprint = Assert.Single((await _owner.GetFromJsonAsync<TeamVelocityView>($"{Org}/teams/{teamId}/velocity", ApiTestContext.Json, Ct))!.Sprints);
        return (sprint.CommittedPoints, sprint.CompletedPoints);
    }

    private Task<string> OutcomeAsync(Guid sprintId) => ScalarAsync<string>("SELECT concat_ws(',', coalesce(committed_items::text, ''), coalesce(committed_points::text, ''), "
        + "coalesce(completed_items::text, ''), coalesce(completed_points::text, ''), coalesce(carried_over_items::text, ''), coalesce(carried_over_points::text, '')) FROM work.sprints WHERE id = @p0", sprintId);

    private async Task<List<WorkItemView>> BulkAsync(string projectKey, IReadOnlyList<WorkItemView> items, BulkItemSet set)
    {
        var response = await _owner.PostAsJsonAsync($"{Org}/projects/{projectKey}/items/bulk", new BulkUpdateItemsRequest(items.Select(x => x.Key).ToList(), set,
            items.ToDictionary(x => x.Key, x => x.Version)), ApiTestContext.Json, Ct);
        response.EnsureSuccessStatusCode();
        var results = (await response.Content.ReadFromJsonAsync<BulkUpdateItemsResponse>(ApiTestContext.Json, Ct))!.Results;
        Assert.All(results, r => Assert.True(r.Item is not null, $"{r.Key}: {r.Status} {r.Detail}"));
        return results.Select(r => r.Item!).ToList();
    }

    private async Task ImportAsync(byte[] archive, string sourceKey, string key)
    {
        var uploaded = await UploadAsync(archive);
        var started = await _owner.PostAsJsonAsync($"{Org}/archive-imports/{uploaded.Id}/start", new { keys = new Dictionary<string, string> { [sourceKey] = key } }, Ct);
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        Assert.True(await Worker().RunImportOnceAsync(Ct));
        var imported = (await _owner.GetFromJsonAsync<ArchiveImportView>($"{Org}/archive-imports/{uploaded.Id}", ApiTestContext.Json, Ct))!;
        Assert.True(imported.Status == ArchiveImportStatus.Completed && imported.Failures.Count == 0, imported.Error + JsonSerializer.Serialize(imported.Failures));
    }

    private static byte[] Rewrite(byte[] archive, string path, Func<string, string> change)
    {
        using var output = new MemoryStream();
        using (var source = new ZipArchive(new MemoryStream(archive)))
        using (var target = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var entry in source.Entries)
            {
                var bytes = Bytes(source, entry.FullName);
                if (entry.FullName == path) bytes = Encoding.UTF8.GetBytes(change(Encoding.UTF8.GetString(bytes)));
                using var stream = target.CreateEntry(entry.FullName).Open();
                stream.Write(bytes);
            }
        return output.ToArray();
    }

    [Fact]
    public async Task only_members_export_a_project_and_only_admins_export_or_import_the_organization()
    {
        var member = await JoinAsync(OrgRole.Member);
        var guest = await JoinAsync(OrgRole.Guest);
        var secret = await CreateProjectAsync("Secret", "SEC", ProjectVisibility.Private);

        Assert.Equal(HttpStatusCode.Forbidden, (await guest.PostAsync($"{Org}/projects/ARC/archive-exports", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.PostAsync($"{Org}/projects/{secret.Key}/archive-exports", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsync($"{Org}/archive-exports", null, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync($"{Org}/archive-imports", Ct)).StatusCode);
        using (var form = Form([1, 2, 3]))
            Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsync($"{Org}/archive-imports", form, Ct)).StatusCode);

        // A member exports a project they are on; the archive is theirs alone.
        var mine = await StartExportAsync(member, $"{Org}/projects/ARC/archive-exports");
        Assert.Equal(HttpStatusCode.Conflict, (await member.PostAsync($"{Org}/projects/ARC/archive-exports", null, Ct)).StatusCode);
        Assert.True(await Worker().RunExportOnceAsync(Ct));
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync($"{Org}/projects/ARC/archive-exports/{mine.Id}/download", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _owner.GetAsync($"{Org}/projects/ARC/archive-exports/{mine.Id}/download", Ct)).StatusCode);
        Assert.Empty((await _owner.GetFromJsonAsync<List<ArchiveExportView>>($"{Org}/projects/ARC/archive-exports", ApiTestContext.Json, Ct))!);
        Assert.Equal(HttpStatusCode.Forbidden, (await guest.GetAsync($"{Org}/projects/ARC/archive-exports/{mine.Id}/download", Ct)).StatusCode);

        // The owner exports the whole organization, private projects included.
        var org = await StartExportAsync(_owner, $"{Org}/archive-exports");
        Assert.True(await Worker().RunExportOnceAsync(Ct));
        var finished = (await _owner.GetFromJsonAsync<ArchiveExportView>($"{Org}/archive-exports/{org.Id}", ApiTestContext.Json, Ct))!;
        using var zip = new ZipArchive(new MemoryStream(await DownloadAsync(_owner, finished.DownloadUrl!)));
        Assert.Equal(["ARC", "SEC"], Json(zip, "manifest.json").GetProperty("projects").EnumerateArray().Select(p => p.GetProperty("key").GetString()).Order());
        Assert.NotNull(zip.GetEntry("projects/SEC/items.json"));
        Assert.NotNull(zip.GetEntry("members.json"));
    }

    [Fact]
    public async Task an_export_expires_and_its_file_is_deleted()
    {
        var export = await StartExportAsync(_owner, $"{Org}/projects/ARC/archive-exports");
        Assert.True(await Worker().RunExportOnceAsync(Ct));
        var key = await ScalarAsync<string>("SELECT object_key FROM work.archive_export_jobs WHERE id = @p0", export.Id);
        var storage = _context.Factory.Services.GetRequiredService<IBlobStorage>();
        Assert.True(await storage.ExistsAsync(key, Ct));

        await ExecuteAsync("UPDATE work.archive_export_jobs SET expires_at = now() - interval '1 minute' WHERE id = @p0", export.Id);
        Assert.Equal(HttpStatusCode.Gone, (await _owner.GetAsync($"{Org}/projects/ARC/archive-exports/{export.Id}/download", Ct)).StatusCode);
        Assert.True(await Worker().SweepAsync(Ct) >= 1);
        Assert.False(await storage.ExistsAsync(key, Ct));
        var view = (await _owner.GetFromJsonAsync<ArchiveExportView>($"{Org}/projects/ARC/archive-exports/{export.Id}", ApiTestContext.Json, Ct))!;
        Assert.Equal((ArchiveExportStatus.Expired, (string?)null), (view.Status, view.DownloadUrl));
    }

    [Fact]
    public async Task an_organization_archive_imports_as_all_its_projects_and_a_failed_import_keeps_nothing()
    {
        await SeedAsync(_project.Key);
        await CreateProjectAsync("Second", "SND", ProjectVisibility.Organization);
        var export = await StartExportAsync(_owner, $"{Org}/archive-exports");
        Assert.True(await Worker().RunExportOnceAsync(Ct));
        var archive = await DownloadAsync(_owner, $"{Org}/archive-exports/{export.Id}/download");

        // The second key is taken after the import was started: the first project is created,
        // the second cannot be, and the first is removed again.
        var failing = await UploadAsync(archive);
        Assert.Equal(ArchiveScope.Organization, failing.Scope);
        (await _owner.PostAsJsonAsync($"{Org}/archive-imports/{failing.Id}/start", new { keys = new Dictionary<string, string> { ["ARC"] = "NEWA", ["SND"] = "NEWB" } }, Ct)).EnsureSuccessStatusCode();
        await CreateProjectAsync("Squatter", "NEWB", ProjectVisibility.Organization);
        Assert.True(await Worker().RunImportOnceAsync(Ct));
        var failed = (await _owner.GetFromJsonAsync<ArchiveImportView>($"{Org}/archive-imports/{failing.Id}", ApiTestContext.Json, Ct))!;
        Assert.Equal(ArchiveImportStatus.Failed, failed.Status);
        Assert.Contains("NEWB", failed.Error);
        Assert.All(failed.Projects, p => Assert.False(p.Created));
        Assert.Equal(0L, await ScalarAsync<long>("SELECT count(*) FROM tenancy.projects WHERE key = 'NEWA'"));
        Assert.Equal(1L, await ScalarAsync<long>("SELECT count(*) FROM shared.outbox_messages WHERE type LIKE '%ProjectDeleted%' AND payload::text LIKE '%NEWA%'"));

        var again = await UploadAsync(archive);
        (await _owner.PostAsJsonAsync($"{Org}/archive-imports/{again.Id}/start", new { keys = new Dictionary<string, string> { ["ARC"] = "NEWA", ["SND"] = "NEWC" } }, Ct)).EnsureSuccessStatusCode();
        Assert.True(await Worker().RunImportOnceAsync(Ct));
        var ok = (await _owner.GetFromJsonAsync<ArchiveImportView>($"{Org}/archive-imports/{again.Id}", ApiTestContext.Json, Ct))!;
        Assert.True(ok.Status == ArchiveImportStatus.Completed, ok.Error);
        Assert.Equal(["NEWA", "NEWC"], ok.Projects.Where(p => p.Created).Select(p => p.TargetKey!).Order());
        Assert.Equal(4L, await ScalarAsync<long>("SELECT count(*) FROM work.items i JOIN tenancy.projects p ON p.id = i.project_id WHERE p.key = 'NEWA'"));
    }

    [Fact]
    public async Task a_file_that_is_not_an_aictiq_archive_is_refused_and_an_upload_can_be_discarded()
    {
        using (var form = Form(Encoding.UTF8.GetBytes("not a zip")))
        {
            var response = await _owner.PostAsync($"{Org}/archive-imports", form, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("not a ZIP archive", await response.Content.ReadAsStringAsync(Ct));
        }
        var empty = new MemoryStream();
        using (var zip = new ZipArchive(empty, ZipArchiveMode.Create, leaveOpen: true)) zip.CreateEntry("readme.txt");
        using (var form = Form(empty.ToArray()))
        {
            var response = await _owner.PostAsync($"{Org}/archive-imports", form, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("no manifest.json", await response.Content.ReadAsStringAsync(Ct));
        }
        var future = new MemoryStream();
        using (var zip = new ZipArchive(future, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open()))
            writer.Write("""{"format":"aictiq-archive","schemaVersion":99,"scope":"project","exportedAt":"2026-01-01T00:00:00Z","exportedBy":{"name":"x"},"organization":{"slug":"x","name":"x"},"missingAttachments":[]}""");
        using (var form = Form(future.ToArray()))
            Assert.Contains("format version 99", await (await _owner.PostAsync($"{Org}/archive-imports", form, Ct)).Content.ReadAsStringAsync(Ct));

        Assert.True(await Worker().RunExportOnceAsync(Ct) is false);
        var export = await StartExportAsync(_owner, $"{Org}/projects/ARC/archive-exports");
        Assert.True(await Worker().RunExportOnceAsync(Ct));
        var uploaded = await UploadAsync(await DownloadAsync(_owner, $"{Org}/projects/ARC/archive-exports/{export.Id}/download"));
        var key = await ScalarAsync<string>("SELECT object_key FROM work.archive_import_jobs WHERE id = @p0", uploaded.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await _owner.DeleteAsync($"{Org}/archive-imports/{uploaded.Id}", Ct)).StatusCode);
        Assert.False(await _context.Factory.Services.GetRequiredService<IBlobStorage>().ExistsAsync(key, Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await _owner.GetAsync($"{Org}/archive-imports/{uploaded.Id}", Ct)).StatusCode);
    }

    // Seeding.

    private sealed record Seeded(string EpicKey, string StoryKey, string TaskKey, string BugKey, Guid AttachmentId);

    private async Task<Seeded> SeedAsync(string projectKey)
    {
        var project = $"{Org}/projects/{projectKey}";
        var label = await PostAsync<LabelView>($"{project}/labels", new CreateLabelRequest("backend", "#336699", "Server side", null));
        var epic = await PostAsync<WorkItemView>($"{project}/items", Item(WorkItemType.Epic, "Ship archives", null));
        var bug = await PostAsync<WorkItemView>($"{project}/items", Item(WorkItemType.Bug, "Export forgets wiki", null));
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Notes); file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(file, "file", "notes.txt");
        var uploaded = (await (await _owner.PostAsync($"{project}/attachments", form, Ct)).Content.ReadFromJsonAsync<AttachmentView>(ApiTestContext.Json, Ct))!;
        var story = await PostAsync<WorkItemView>($"{project}/items", Item(WorkItemType.Story, "Export a project", epic.Id) with
        {
            LabelIds = [label.Id], Points = 5, DescriptionMarkdown = $"See [notes](/api/v1/orgs/{Slug}/attachments/{uploaded.Id}/download) and {bug.Key}.",
        });
        (await _owner.PostAsJsonAsync($"{Org}/attachments/{uploaded.Id}/commit", new CommitAttachmentRequest(story.Id, null), ApiTestContext.Json, Ct)).EnsureSuccessStatusCode();
        var task = await PostAsync<WorkItemView>($"{project}/items", Item(WorkItemType.Task, "Write the ZIP", story.Id) with { EstimateHours = 3 });
        (await _owner.PutAsJsonAsync($"{Org}/items/{story.Key}/relations", new PutItemRelationRequest(bug.Key, ItemRelationKind.Blocks), ApiTestContext.Json, Ct)).EnsureSuccessStatusCode();

        var root = await PostAsync<CommentView>($"{Org}/items/{story.Key}/comments", new CreateCommentRequest($"First pass done, see {task.Key}."));
        await PostAsync<CommentView>($"{Org}/items/{story.Key}/comments", new CreateCommentRequest("Looks good.", root.Id));

        var guide = await PostAsync<WikiPageView>($"{project}/wiki/pages", new CreateWikiPageRequest(null, "Guide", "# Guide\n\nHow we work."));
        await PostAsync<WikiPageView>($"{project}/wiki/pages", new CreateWikiPageRequest(guide.Id, "Setup", $"Start with {story.Key}, then {task.Key}."));

        var teamId = await ScalarAsync<Guid>("SELECT t.id FROM tenancy.teams t JOIN tenancy.projects p ON p.id = t.project_id WHERE p.key = @p0 AND t.is_default", projectKey);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await PostAsync<SprintView>($"{Org}/teams/{teamId}/sprints", new CreateSprintRequest("Sprint 1", "Archives", today, today.AddDays(14)));
        return new Seeded(epic.Key, story.Key, task.Key, bug.Key, uploaded.Id);
    }

    private static CreateWorkItemRequest Item(WorkItemType type, string title, Guid? parentId) =>
        new(type, title, null, null, null, null, null, parentId, null, null, null, null, null, null);

    private async Task<T> PostAsync<T>(string url, object body)
    {
        var response = await _owner.PostAsJsonAsync(url, body, ApiTestContext.Json, Ct);
        Assert.True(response.IsSuccessStatusCode, $"{url}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<T>(ApiTestContext.Json, Ct))!;
    }

    private async Task<ProjectView> CreateProjectAsync(string name, string key, ProjectVisibility visibility)
    {
        var response = await _owner.PostAsJsonAsync($"{Org}/projects", new CreateProjectRequest(name, key, null, visibility, null, null), ApiTestContext.Json, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ProjectView>(ApiTestContext.Json, Ct))!;
    }

    private async Task<HttpClient> JoinAsync(OrgRole role)
    {
        var user = await _context.RegisterAsync($"archive-{role}-{Guid.NewGuid():N}@test.local", role.ToString(), "Person");
        await ExecuteAsync("INSERT INTO tenancy.organization_members (organization_id, user_id, role, joined_at, can_operate_factory) VALUES (@p0, @p1, @p2, now(), @p3)",
            _organizationId, user.User.Id, (short)role, role != OrgRole.Guest);
        return _context.ClientFor(user);
    }

    // Archives.

    private static async Task<ArchiveExportView> StartExportAsync(HttpClient client, string url)
    {
        var response = await client.PostAsync(url, null, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"{url}: {response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        var view = (await response.Content.ReadFromJsonAsync<ArchiveExportView>(ApiTestContext.Json, Ct))!;
        Assert.Equal(ArchiveExportStatus.Pending, view.Status);
        return view;
    }

    private static async Task<byte[]> DownloadAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url, Ct);
        Assert.True(response.IsSuccessStatusCode, $"{url}: {response.StatusCode}");
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadAsByteArrayAsync(Ct);
    }

    private async Task<ArchiveImportView> UploadAsync(byte[] archive)
    {
        using var form = Form(archive);
        var response = await _owner.PostAsync($"{Org}/archive-imports", form, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"{response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<ArchiveImportView>(ApiTestContext.Json, Ct))!;
    }

    private static MultipartFormDataContent Form(byte[] bytes)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes); file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        form.Add(file, "file", "archive.zip");
        return form;
    }

    private static JsonElement Json(ZipArchive zip, string path) => JsonDocument.Parse(Bytes(zip, path)).RootElement.Clone();

    private static byte[] Bytes(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path) ?? throw new Xunit.Sdk.XunitException($"{path} is not in the archive");
        using var stream = entry.Open(); using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    /// <summary>The archive with what may differ between two copies blanked out: ids, keys and times.</summary>
    private static string Normalize(string json, string key)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(json, "[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", "<id>");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\d{4}-\d{2}-\d{2}T[0-9:.]+(Z|[+-]\d{2}:\d{2})", "<time>");
        text = System.Text.RegularExpressions.Regex.Replace(text, "\"updatedAt\": \"<time>\"", "\"updatedAt\": \"<time>\"");
        return text.Replace(key + "-", "<key>-").Replace($"\"{key}\"", "\"<key>\"").Replace($"/orgs/{Slug}/", "/orgs/<org>/");
    }

    private ArchiveWorker Worker() => new(_context.Factory.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System,
        Options.Create(new ArchiveOptions()), NullLogger<ArchiveWorker>.Instance);

    private async Task<T> ScalarAsync<T>(string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(_context.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"p{i}", values[i]);
        var value = await command.ExecuteScalarAsync(Ct);
        return value is DBNull or null ? default! : (T)value;
    }

    private async Task ExecuteAsync(string sql, params object[] values)
    {
        await using var connection = new NpgsqlConnection(_context.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"p{i}", values[i]);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
