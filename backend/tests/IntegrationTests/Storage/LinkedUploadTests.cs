using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Aictiq.IntegrationTests.WorkItems;
using Aictiq.Modules.Wiki.Endpoints;
using Aictiq.Modules.WorkItems;
using Aictiq.Modules.WorkItems.Domain;
using Aictiq.Modules.WorkItems.Endpoints;
using Aictiq.Modules.WorkItems.Workers;
using Aictiq.SharedKernel.Storage;

namespace Aictiq.IntegrationTests.Storage;

/// <summary>
/// A saved body keeps the uploads it links to (AICTIQ-166): an agent that pasted the Markdown
/// <c>aictiq attachment upload</c> printed, without committing the id, saw its images 404 once
/// the sweeper ran an hour later.
/// </summary>
[Trait("Category", "Storage")]
public sealed class LinkedUploadTests(PostgresFixture postgres, GarageFixture garage) : WorkItemsTestBase(postgres, garage)
{
    [Fact]
    public async Task a_comment_keeps_the_upload_its_body_links_to_through_the_sweep()
    {
        var item = await CreateAsync(WorkItemType.Bug, "Screenshot proof");
        var upload = await UploadAsync("shot.txt");

        var posted = await Client.PostAsJsonAsync(ItemPath(item.Key, "comments"), new CreateCommentRequest($"Proof: {Link(upload)}"),
            ApiTestContext.Json, CancellationToken);

        Assert.Equal(HttpStatusCode.Created, posted.StatusCode);
        var comment = (await posted.Content.ReadFromJsonAsync<CommentView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Null(comment.AttachmentWarnings);
        Assert.Equal((AttachmentStatus.Committed, (Guid?)comment.Id), await StateAsync(upload));
        await SweepAsOfTwoHoursLaterAsync(upload);
        Assert.Equal(HttpStatusCode.OK, (await Client.GetAsync(DownloadPath(upload), CancellationToken)).StatusCode);

        // The editor and the CLI still commit explicitly after the save; that is now a no-op.
        var again = await Client.PostAsJsonAsync(AttachmentPath(upload, "commit"), new CommitAttachmentRequest(null, comment.Id),
            ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        // Moving it somewhere else is still refused.
        var moved = await Client.PostAsJsonAsync(AttachmentPath(upload, "commit"), new CommitAttachmentRequest(item.Id, null),
            ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, moved.StatusCode);
    }

    [Fact]
    public async Task editing_a_comment_commits_a_newly_linked_upload_and_an_old_broken_link_does_not_block_it()
    {
        var item = await CreateAsync(WorkItemType.Bug, "Repair a comment");
        var gone = Guid.CreateVersion7();
        var comment = await CommentAsync(item.Key, "First draft");
        // A comment that already shows a deleted upload, as the ones this bug broke do.
        await ExecuteAsync("UPDATE work.comments SET body_markdown = @body WHERE id = @id",
            ("body", $"Old: ![x](/api/v1/orgs/work-items/attachments/{gone}/download)"), ("id", comment.Id));
        var upload = await UploadAsync("fixed.txt");

        var edited = await Client.PatchAsJsonAsync(ItemPath(item.Key, $"comments/{comment.Id}"),
            new UpdateCommentRequest($"Old: ![x](/api/v1/orgs/work-items/attachments/{gone}/download)\n\nNew: {Link(upload)}"),
            ApiTestContext.Json, CancellationToken);

        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        Assert.Equal((AttachmentStatus.Committed, (Guid?)comment.Id), await StateAsync(upload));
    }

    [Fact]
    public async Task a_body_that_links_an_upload_the_caller_cannot_commit_is_refused_before_anything_is_saved()
    {
        var item = await CreateAsync(WorkItemType.Bug, "Refusals");
        var theirs = await UploadAsync("theirs.txt");
        await ExecuteAsync("UPDATE work.attachments SET uploaded_by = 'someone-else' WHERE id = @id", ("id", theirs));

        var someoneElses = await Client.PostAsJsonAsync(ItemPath(item.Key, "comments"), new CreateCommentRequest(Link(theirs)),
            ApiTestContext.Json, CancellationToken);
        var missing = await Client.PostAsJsonAsync(ItemPath(item.Key, "comments"), new CreateCommentRequest(Link(Guid.CreateVersion7())),
            ApiTestContext.Json, CancellationToken);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, someoneElses.StatusCode);
        Assert.Contains("another person's upload", await someoneElses.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing.StatusCode);
        Assert.Contains("does not exist", await missing.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.Equal(0L, await ScalarAsync("SELECT count(*) FROM work.comments WHERE item_id = @id", ("id", item.Id)));
        Assert.Equal(AttachmentStatus.Pending, (await StateAsync(theirs)).Status);
    }

    [Fact]
    public async Task an_item_description_keeps_the_uploads_it_links_on_create_and_on_update()
    {
        var onCreate = await UploadAsync("created.txt");
        var created = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/items/",
            new CreateWorkItemRequest(WorkItemType.Bug, "Described", $"See {Link(onCreate)}", null, null, null, null, null, null, null, null, null, null, null),
            ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var item = (await created.Content.ReadFromJsonAsync<WorkItemView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(item.Id, await ItemOfAsync(onCreate));

        var onUpdate = await UploadAsync("updated.txt");
        var updated = await Client.PatchAsJsonAsync(ItemPath(item.Key), new UpdateWorkItemRequest(item.Type, item.Title,
            $"See {Link(onCreate)} and {Link(onUpdate)}", null, null, null, null, null, null, null, null, null, null, null, item.Version),
            ApiTestContext.Json, CancellationToken);
        Assert.True(updated.IsSuccessStatusCode, await updated.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal(item.Id, await ItemOfAsync(onUpdate));

        var theirs = await UploadAsync("theirs.txt");
        await ExecuteAsync("UPDATE work.attachments SET uploaded_by = 'someone-else' WHERE id = @id", ("id", theirs));
        var current = (await Client.GetFromJsonAsync<WorkItemView>(ItemPath(item.Key), ApiTestContext.Json, CancellationToken))!;
        var refused = await Client.PatchAsJsonAsync(ItemPath(item.Key), new UpdateWorkItemRequest(item.Type, item.Title,
            Link(theirs), null, null, null, null, null, null, null, null, null, null, null, current.Version), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Contains("descriptionMarkdown", await refused.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task a_wiki_page_keeps_the_uploads_it_links_on_create_and_on_update()
    {
        var onCreate = await UploadAsync("page.txt");
        var created = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/wiki/pages",
            new CreateWikiPageRequest(null, "Runbook", $"Diagram: {Link(onCreate)}"), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var page = (await created.Content.ReadFromJsonAsync<WikiPageView>(ApiTestContext.Json, CancellationToken))!;
        Assert.Equal(page.Id, await PageOfAsync(onCreate));

        var onUpdate = await UploadAsync("page-2.txt");
        var updated = await Client.PatchAsJsonAsync($"/api/v1/orgs/work-items/wiki/pages/{page.Id}",
            new UpdateWikiPageRequest(null, $"Diagram: {Link(onCreate)}\n\nAnd {Link(onUpdate)}", page.Version, null), ApiTestContext.Json, CancellationToken);
        Assert.True(updated.IsSuccessStatusCode, await updated.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal(page.Id, await PageOfAsync(onUpdate));

        var refused = await Client.PostAsJsonAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/wiki/pages",
            new CreateWikiPageRequest(null, "Broken", Link(Guid.CreateVersion7())), ApiTestContext.Json, CancellationToken);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Contains("contentMd", await refused.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task a_link_to_an_upload_already_committed_elsewhere_is_left_alone()
    {
        var design = await CreateAsync(WorkItemType.Story, "Design");
        var image = await UploadAsync("design.txt");
        (await Client.PostAsJsonAsync(AttachmentPath(image, "commit"), new CommitAttachmentRequest(design.Id, null),
            ApiTestContext.Json, CancellationToken)).EnsureSuccessStatusCode();
        var item = await CreateAsync(WorkItemType.Bug, "Implementation");

        var posted = await Client.PostAsJsonAsync(ItemPath(item.Key, "comments"), new CreateCommentRequest($"| Design |\n| --- |\n| {Link(image)} |"),
            ApiTestContext.Json, CancellationToken);

        Assert.Equal(HttpStatusCode.Created, posted.StatusCode);
        Assert.Equal(design.Id, await ItemOfAsync(image));
    }

    private static string Link(Guid id) => $"![shot](/api/v1/orgs/work-items/attachments/{id}/download)";
    private static string AttachmentPath(Guid id, string suffix) => $"/api/v1/orgs/work-items/attachments/{id}/{suffix}";
    private static string DownloadPath(Guid id) => AttachmentPath(id, "download");

    private async Task<Guid> UploadAsync(string name)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent("screenshot"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(file, "file", name);
        var response = await Client.PostAsync($"/api/v1/orgs/work-items/projects/{Project.Key}/attachments", form, CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await response.Content.ReadFromJsonAsync<AttachmentView>(ApiTestContext.Json, CancellationToken))!.Id;
    }

    private async Task<CommentView> CommentAsync(string key, string body)
    {
        var response = await Client.PostAsJsonAsync(ItemPath(key, "comments"), new CreateCommentRequest(body), ApiTestContext.Json, CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await response.Content.ReadFromJsonAsync<CommentView>(ApiTestContext.Json, CancellationToken))!;
    }

    /// <summary>Backdates the upload rather than moving the clock, so a parallel test's fresh uploads are not swept.</summary>
    private async Task SweepAsOfTwoHoursLaterAsync(Guid id)
    {
        await ExecuteAsync("UPDATE work.attachments SET created_at = now() - interval '2 hours' WHERE id = @id", ("id", id));
        var service = new AttachmentCleanupService(Context.Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            Context.Factory.Services.GetRequiredService<IBlobStorage>(),
            Options.Create(new AttachmentsOptions { PendingLifetime = TimeSpan.FromHours(1) }), TimeProvider.System,
            NullLogger<AttachmentCleanupService>.Instance);
        await service.RunOnceAsync(CancellationToken);
    }

    private async Task<(AttachmentStatus Status, Guid? CommentId)> StateAsync(Guid id)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand("SELECT status, comment_id FROM work.attachments WHERE id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(CancellationToken);
        Assert.True(await reader.ReadAsync(CancellationToken), $"attachment {id} is gone");
        return ((AttachmentStatus)reader.GetInt16(0), reader.IsDBNull(1) ? null : reader.GetGuid(1));
    }

    private async Task<Guid?> ItemOfAsync(Guid id) =>
        await ScalarAsync("SELECT item_id FROM work.attachments WHERE id = @id AND status = 1", ("id", id)) as Guid?;

    private async Task<Guid?> PageOfAsync(Guid id) =>
        await ScalarAsync("SELECT wiki_page_id FROM work.attachments WHERE id = @id AND status = 1", ("id", id)) as Guid?;

    private async Task<object?> ScalarAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return await command.ExecuteScalarAsync(CancellationToken);
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var connection = new NpgsqlConnection(Context.ConnectionString);
        await connection.OpenAsync(CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(CancellationToken);
    }
}
